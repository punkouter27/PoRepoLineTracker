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
    // ─── GitHubService.GetRepositoryAboutAsync ───────────────────────────────────────────────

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
    public async Task About_ReadsDescriptionAndTruncatedRawReadme_WithTheCallersToken()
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
    }

    [Fact]
    public async Task About_NoReadmeOrDescription_IsEmptyNotAnError()
    {
        using var sut = ServiceOver(new StubHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/readme", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"description":null}""") }));

        var about = await sut.GetRepositoryAboutAsync("o", "n", null, 2048);

        about.Should().Be((string.Empty, string.Empty));
    }

    [Fact]
    public async Task About_ServerError_Throws()
    {
        using var sut = ServiceOver(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        await sut.Invoking(s => s.GetRepositoryAboutAsync("o", "n", "t", 2048)).Should().ThrowAsync<HttpRequestException>();
    }

    // ─── SimilarityEndpoints.GetTextsAsync ───────────────────────────────────────────────────

    private static HybridCache NewCache() =>
        new ServiceCollection().AddHybridCache().Services.BuildServiceProvider().GetRequiredService<HybridCache>();

    private static (GitHubRepository, IReadOnlyList<CommitLineCount>) Row(UserId user, string name, params (string Ext, int Lines)[] newest) =>
        (new GitHubRepository { Id = RepositoryId.New(), UserId = user, Owner = "octo", Name = name },
         [
             new CommitLineCount { CommitDate = DateTime.UtcNow.AddDays(-9), LinesByFileType = new() { [".old"] = 999 } },
             new CommitLineCount { CommitDate = DateTime.UtcNow, LinesByFileType = newest.ToDictionary(e => e.Ext, e => e.Lines) },
         ]);

    [Fact]
    public async Task Texts_ComposeEachRepository_FromGitHubAndTheNewestSnapshot_AndSurviveAGitHubFailure()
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
    }

    [Fact]
    public async Task Texts_AreCachedPerUser_SoOneUsersPrivateReadmeIsNeverServedToAnother()
    {
        var (alice, bob) = (UserId.New(), UserId.New());
        var data = Substitute.For<IRepositoryDataService>();
        data.GetAllRepositoriesWithCommitsAsync(alice).Returns([Row(alice, "same")]);
        data.GetAllRepositoriesWithCommitsAsync(bob).Returns([Row(bob, "same")]);
        var users = Substitute.For<IUserService>();
        users.ResolveGitHubTokenAsync(alice).Returns("alice-token");
        users.ResolveGitHubTokenAsync(bob).Returns("bob-token");
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetRepositoryAboutAsync("octo", "same", "alice-token", Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(("", "secret"));
        gitHub.GetRepositoryAboutAsync("octo", "same", "bob-token", Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(("", ""));
        var cache = NewCache();

        await SimilarityEndpoints.GetTextsAsync(alice, data, users, gitHub, cache, CancellationToken.None);
        await SimilarityEndpoints.GetTextsAsync(alice, data, users, gitHub, cache, CancellationToken.None);
        var bobs = await SimilarityEndpoints.GetTextsAsync(bob, data, users, gitHub, cache, CancellationToken.None);

        bobs.Single().Text.Should().NotContain("secret");
        await gitHub.Received(1).GetRepositoryAboutAsync("octo", "same", "alice-token", Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    // ─── CSP ──────────────────────────────────────────────────────────────────────────────────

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

    // ─── RepositorySimilarity ────────────────────────────────────────────────────────────────

    [Fact]
    public void BuildText_SkipsBlanks_AndCapsTheReadme()
    {
        RepositorySimilarity.BuildText("a_b.c", null, null, []).Should().Be("a b c");
        RepositorySimilarity.BuildText("x", "", new string('z', 3000), [".py"])
            .Should().Be("x\nFile types: .py\n" + new string('z', RepositorySimilarity.ReadmeChars));
    }

    [Fact]
    public void TopMatches_RanksByCosine_ExcludesTheTarget_AndCapsTheCount()
    {
        float[][] vectors =
        [
            [1, 0],      // target
            [0, 1],      // orthogonal: 0
            [2, 0.1f],   // nearly the same direction, different length
            [-1, 0],     // opposite: -1
            [1, 1],      // 45°: ~0.707
        ];

        var top = RepositorySimilarity.TopMatches(vectors, 0, count: 3);

        top.Select(m => m.Index).Should().Equal(2, 4, 1);
        top[0].Score.Should().BeApproximately(0.9988, 1e-3);
        RepositorySimilarity.Cosine([0, 0], [1, 0]).Should().Be(0);
        RepositorySimilarity.Cosine([1], [1, 0]).Should().Be(0);
    }

    [Fact]
    public void Tokenize_LowersSplitsCamelCase_AndDropsStopWordsAndSingleLetters()
    {
        RepositorySimilarity.Tokenize("The LineTracker for C# x2 and a README")
            .Should().Equal("line", "tracker", "x2");
    }

    [Fact]
    public void Vectorize_RanksTheRepositorySharingRareWords_AboveOneSharingOnlyCommonWords()
    {
        string[] texts =
        [
            "unity game physics engine tools",          // target
            "unity game physics engine editor",         // shares the rare words
            "tools tools tools web api",                // shares only "tools"
            "web api server tools",
        ];

        var top = RepositorySimilarity.TopMatches(RepositorySimilarity.Vectorize(texts), 0);

        top[0].Index.Should().Be(1);
        top[0].Score.Should().BeGreaterThan(top[1].Score);
    }

    [Fact]
    public void Rank_ListsOtherRepositoriesWithSomethingInCommon_AndIsNullForAnUnknownTarget()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => RepositoryId.New()).ToArray();
        SimilarityEndpoints.RepositoryText[] texts =
        [
            new(ids[0], "o", "a", "blazor charts dashboard"),
            new(ids[1], "o", "b", "blazor charts portfolio"),
            new(ids[2], "o", "c", "kernel driver"),
        ];

        var similar = SimilarityEndpoints.Rank(texts, ids[0])!;

        similar.Select(s => s.Id).Should().Equal(ids[1]);
        similar[0].Percent.Should().BeInRange(1, 100);
        SimilarityEndpoints.Rank(texts, RepositoryId.New()).Should().BeNull();
    }
}
