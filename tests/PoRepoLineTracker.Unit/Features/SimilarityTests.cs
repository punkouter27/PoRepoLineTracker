using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PoRepoLineTracker.Api.Features.Similarity;

namespace PoRepoLineTracker.Unit;

/// <summary>
/// "Similar repositories": the GitHub description/README read, the per-user texts, and the
/// server-side TF-IDF ranking.
/// </summary>
public sealed class SimilarityTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static GitHubService ServiceOver(HttpMessageHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") },
        new ConfigurationBuilder().AddInMemoryCollection([]).Build(),
        Substitute.For<ILogger<GitHubService>>(),
        SourceLineCounter.DefaultSet(),
        new GitClient(Substitute.For<ILogger<GitClient>>()),
        new FileIgnoreFilter(Substitute.For<ILogger<FileIgnoreFilter>>()));

    [Fact]
    public async Task About_reads_description_handles_missing_and_throws_on_server_error()
    {
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/readme", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('r', 5000)) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"description":"Counts lines"}""") });
        using var sut = ServiceOver(handler);

        var (description, readme) = await sut.GetRepositoryAboutAsync("octo", "my repo", "tok", 2048);
        description.Should().Be("Counts lines");
        readme.Should().HaveLength(2048);
        handler.Requests.Select(r => r.RequestUri!.AbsolutePath)
            .Should().Equal("/repos/octo/my%20repo", "/repos/octo/my%20repo/readme");
        handler.Requests.Should().OnlyContain(r => r.Headers.Authorization!.Parameter == "tok");
        handler.Requests[1].Headers.Accept.ToString().Should().Contain("application/vnd.github.raw");

        using var missingSut = ServiceOver(new StubHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/readme", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"description":null}""") }));
        (await missingSut.GetRepositoryAboutAsync("o", "n", null, 2048)).Should().Be((string.Empty, string.Empty));

        using var errSut = ServiceOver(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        await errSut.Invoking(s => s.GetRepositoryAboutAsync("o", "n", "t", 2048)).Should().ThrowAsync<HttpRequestException>();
    }

    private static HybridCache NewCache() =>
        new ServiceCollection().AddHybridCache().Services.BuildServiceProvider().GetRequiredService<HybridCache>();

    private static (GitHubRepository, IReadOnlyList<CommitLineCount>) Row(UserId user, string name, params (string Ext, int Lines)[] newest) =>
        (new GitHubRepository { Id = RepositoryId.New(), UserId = user, Owner = "octo", Name = name },
         [
             new CommitLineCount { CommitDate = DateTime.UtcNow.AddDays(-9), LinesByFileType = new() { [".old"] = 999 } },
             new CommitLineCount { CommitDate = DateTime.UtcNow, LinesByFileType = newest.ToDictionary(e => e.Ext, e => e.Lines) },
         ]);

    [Fact]
    public async Task Texts_compose_survive_github_failures_and_cache_per_user()
    {
        var user = UserId.New();
        var data = Substitute.For<IRepositoryDataService>();
        data.GetAllRepositoriesWithCommitsAsync(user).Returns(
        [
            Row(user, "line-tracker", (".cs", 500), (".razor", 200), (".md", 0)),
            Row(user, "broken"),
        ]);
        var users = Substitute.For<IUserService>();
        users.ResolveGitHubTokenAsync(user).Returns("tok");
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetRepositoryAboutAsync("octo", "line-tracker", "tok", RepositorySimilarity.ReadmeChars, Arg.Any<CancellationToken>())
            .Returns(("Tracks lines", "# Readme"));
        gitHub.GetRepositoryAboutAsync("octo", "broken", "tok", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("boom"));

        var texts = await SimilarityEndpoints.GetTextsAsync(user, data, users, gitHub, NewCache(), CancellationToken.None);
        texts.Select(t => t.Name).Should().Equal("line-tracker", "broken");
        texts[0].Text.Should().Be("line tracker\nTracks lines\nFile types: .cs .razor\n# Readme");
        texts[1].Text.Should().Be("broken", "a README that cannot be read leaves the name, never an error");

        var (alice, bob) = (UserId.New(), UserId.New());
        data.GetAllRepositoriesWithCommitsAsync(alice).Returns([Row(alice, "same")]);
        data.GetAllRepositoriesWithCommitsAsync(bob).Returns([Row(bob, "same")]);
        users.ResolveGitHubTokenAsync(alice).Returns("alice-token");
        users.ResolveGitHubTokenAsync(bob).Returns("bob-token");
        gitHub.GetRepositoryAboutAsync("octo", "same", "alice-token", Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(("", "secret"));
        gitHub.GetRepositoryAboutAsync("octo", "same", "bob-token", Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(("", ""));
        var cache = NewCache();

        await SimilarityEndpoints.GetTextsAsync(alice, data, users, gitHub, cache, CancellationToken.None);
        await SimilarityEndpoints.GetTextsAsync(alice, data, users, gitHub, cache, CancellationToken.None);
        var bobs = await SimilarityEndpoints.GetTextsAsync(bob, data, users, gitHub, cache, CancellationToken.None);

        bobs.Single().Text.Should().NotContain("secret");
        await gitHub.Received(1).GetRepositoryAboutAsync("octo", "same", "alice-token", Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Csp_InProduction_ConnectsOnlyToThisSite()
    {
        var env = Substitute.For<Microsoft.Extensions.Hosting.IHostEnvironment>();
        env.EnvironmentName.Returns("Production");
        var middleware = new PoRepoLineTracker.Api.Middleware.SecurityHeadersMiddleware(
            _ => Task.CompletedTask, Substitute.For<ILogger<PoRepoLineTracker.Api.Middleware.SecurityHeadersMiddleware>>(), env);
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();

        await middleware.InvokeAsync(ctx);

        var directives = ctx.Response.Headers.ContentSecurityPolicy.ToString().Split(';').Select(d => d.Trim()).ToList();
        directives.Should().Contain("script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'");
        directives.Should().Contain("connect-src 'self' wss:");
    }

    [Fact]
    public void RepositorySimilarity_builds_tokenizes_vectorizes_and_ranks()
    {
        RepositorySimilarity.BuildText("a_b.c", null, null, []).Should().Be("a b c");
        RepositorySimilarity.BuildText("x", "", new string('z', 3000), [".py"])
            .Should().Be("x\nFile types: .py\n" + new string('z', RepositorySimilarity.ReadmeChars));

        float[][] vectors = [[1, 0], [0, 1], [2, 0.1f], [-1, 0], [1, 1]];
        var top = RepositorySimilarity.TopMatches(vectors, 0, count: 3);
        top.Select(m => m.Index).Should().Equal(2, 4, 1);
        top[0].Score.Should().BeApproximately(0.9988, 1e-3);
        RepositorySimilarity.Cosine([0, 0], [1, 0]).Should().Be(0);
        RepositorySimilarity.Cosine([1], [1, 0]).Should().Be(0);

        RepositorySimilarity.Tokenize("The LineTracker for C# x2 and a README")
            .Should().Equal("line", "tracker", "x2");

        string[] corpus =
        [
            "unity game physics engine tools",
            "unity game physics engine editor",
            "tools tools tools web api",
            "web api server tools",
        ];
        var vecTop = RepositorySimilarity.TopMatches(RepositorySimilarity.Vectorize(corpus), 0);
        vecTop[0].Index.Should().Be(1);
        vecTop[0].Score.Should().BeGreaterThan(vecTop[1].Score);

        var ids = Enumerable.Range(0, 3).Select(_ => RepositoryId.New()).ToArray();
        SimilarityEndpoints.RepositoryText[] repoTexts =
        [
            new(ids[0], "o", "a", "blazor charts dashboard"),
            new(ids[1], "o", "b", "blazor charts portfolio"),
            new(ids[2], "o", "c", "kernel driver"),
        ];
        var similar = SimilarityEndpoints.Rank(repoTexts, ids[0])!;
        similar.Select(s => s.Id).Should().Equal(ids[1]);
        similar[0].Percent.Should().BeInRange(1, 100);
        SimilarityEndpoints.Rank(repoTexts, RepositoryId.New()).Should().BeNull();
    }
}
