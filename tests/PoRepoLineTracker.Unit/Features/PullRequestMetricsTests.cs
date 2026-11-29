using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PoRepoLineTracker.Api.Features.PullRequests;
using MergedPr = PoRepoLineTracker.Api.Features.PullRequests.PullRequestGraphQL.MergedPr;
using OpenPr = PoRepoLineTracker.Api.Features.PullRequests.PullRequestGraphQL.OpenPr;

namespace PoRepoLineTracker.Unit;

public class PullRequestMetricsTests
{
    // A Wednesday, so week boundaries are not on "now".
    private static readonly DateTime Now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    private static MergedPr Merged(int n, double createdDaysAgo, double mergeHours, int size, double? reviewHours = null)
    {
        var created = Now.AddDays(-createdDaysAgo);
        return new MergedPr(n, created, created.AddHours(mergeHours), created.AddHours(mergeHours), size, 0,
            reviewHours is { } r ? created.AddHours(r) : null);
    }

    private static GitHubGraphQLResponse Ok(string json) => new(HttpStatusCode.OK, json, null, "repo, read:user, user:email");

    [Theory]
    [InlineData(new double[] { 5 }, 0.5, 5)]
    [InlineData(new double[] { 1, 3 }, 0.5, 2)]                   // even count: mean of the middle two
    [InlineData(new double[] { 9, 1, 5 }, 0.5, 5)]                // unsorted input
    [InlineData(new double[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, 0.9, 9.1)]
    [InlineData(new double[] { 10, 20, 30, 40, 50 }, 0.9, 46)]
    public void Percentile_interpolates_between_closest_ranks(double[] values, double p, double expected) =>
        PullRequestGraphQL.Percentile(values, p).Should().BeApproximately(expected, 1e-9);

    [Fact]
    public void Percentile_of_nothing_is_null() =>
        PullRequestGraphQL.Percentile([], 0.5).Should().BeNull();

    [Fact]
    public void Compute_takes_medians_and_p90_over_merged_prs()
    {
        var merged = new[]
        {
            Merged(1, 10, mergeHours: 2, size: 10, reviewHours: 1),
            Merged(2, 20, mergeHours: 4, size: 20, reviewHours: 3),
            Merged(3, 30, mergeHours: 6, size: 30),           // never reviewed
            Merged(4, 40, mergeHours: 8, size: 40),
            Merged(5, 50, mergeHours: 100, size: 1000, reviewHours: 50),
        };

        var dto = PullRequestGraphQL.Compute(merged, [], 0, isPrivate: true, truncated: false, days: 90, Now);

        dto.MergedCount.Should().Be(5);
        dto.IsPrivate.Should().BeTrue();
        dto.MedianSize.Should().Be(30);
        dto.P90Size.Should().BeApproximately(616, 1e-9);           // 40 + 0.6 × (1000 − 40)
        dto.MedianHoursToMerge.Should().Be(6);
        dto.ReviewedCount.Should().Be(3);
        dto.MedianHoursToFirstReview.Should().Be(3);               // unreviewed PRs are left out, not counted as 0
    }

    [Fact]
    public void Compute_with_no_reviews_and_no_prs_leaves_medians_null()
    {
        var unreviewed = PullRequestGraphQL.Compute([Merged(1, 5, 3, 12)], [], 0, false, false, 90, Now);
        unreviewed.MedianHoursToFirstReview.Should().BeNull();
        unreviewed.ReviewedCount.Should().Be(0);
        unreviewed.MedianHoursToMerge.Should().Be(3);

        var empty = PullRequestGraphQL.Compute([], [], 0, false, false, 90, Now);
        empty.MergedCount.Should().Be(0);
        empty.MedianSize.Should().BeNull();
        empty.P90Size.Should().BeNull();
        empty.MedianHoursToMerge.Should().BeNull();
        empty.Weekly.Should().NotBeEmpty().And.OnlyContain(w => w.Merged == 0);
    }

    [Fact]
    public void Compute_lists_open_prs_oldest_first_with_their_age()
    {
        var open = Enumerable.Range(1, 12)
            .Select(i => new OpenPr(i, $"PR {i}", $"https://github.com/o/r/pull/{i}", "me", i == 12, Now.AddDays(-i).AddHours(-12)))
            .ToList();

        var dto = PullRequestGraphQL.Compute([], open, openTotal: 37, false, false, 90, Now);

        dto.OpenCount.Should().Be(37);
        dto.OpenPullRequests.Should().HaveCount(10);
        dto.OpenPullRequests[0].Number.Should().Be(12);
        dto.OpenPullRequests[0].AgeDays.Should().Be(12.5);
        dto.OpenPullRequests[0].IsDraft.Should().BeTrue();
        dto.OpenPullRequests.Select(p => p.CreatedAt).Should().BeInAscendingOrder();
    }

    [Fact]
    public void Compute_buckets_merges_into_monday_weeks_including_empty_ones()
    {
        // Now is Wed 25 Nov; this week starts Mon 23 Nov.
        var merged = new[] { Merged(1, 1, 1, 1), Merged(2, 2, 1, 1), Merged(3, 9, 1, 1) };

        var dto = PullRequestGraphQL.Compute(merged, [], 0, false, false, 28, Now);

        dto.Weekly.Should().OnlyContain(w => w.WeekStart.DayOfWeek == DayOfWeek.Monday);
        dto.Weekly[^1].WeekStart.Should().Be(new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc));
        dto.Weekly[^1].Merged.Should().Be(2);
        dto.Weekly[^2].Merged.Should().Be(1);
        dto.Weekly.Sum(w => w.Merged).Should().Be(3);
        dto.Weekly[0].WeekStart.Should().Be(PullRequestGraphQL.WeekStart(Now.AddDays(-28)));
    }

    private const string PageJson = """
        {
          "data": {
            "repository": {
              "isPrivate": true,
              "merged": {
                "pageInfo": { "hasNextPage": true, "endCursor": "Y3Vyc29yOjE=" },
                "nodes": [
                  {
                    "number": 42, "createdAt": "2026-11-20T10:00:00Z", "mergedAt": "2026-11-21T10:00:00Z",
                    "updatedAt": "2026-11-21T10:05:00Z", "additions": 120, "deletions": 30,
                    "author": { "login": "alice" },
                    "reviews": { "nodes": [
                      { "submittedAt": "2026-11-20T11:00:00Z", "author": { "login": "Alice" } },
                      { "submittedAt": null, "author": { "login": "bob" } },
                      { "submittedAt": "2026-11-20T16:00:00Z", "author": { "login": "carol" } },
                      { "submittedAt": "2026-11-20T14:00:00Z", "author": { "login": "bob" } }
                    ] }
                  },
                  {
                    "number": 41, "createdAt": "2026-11-01T00:00:00Z", "mergedAt": "2026-11-02T00:00:00Z",
                    "updatedAt": "2026-11-02T00:00:00Z", "additions": 5, "deletions": 1,
                    "author": null, "reviews": { "nodes": [] }
                  }
                ]
              },
              "open": {
                "totalCount": 3,
                "nodes": [
                  { "number": 7, "title": "Old idea", "url": "https://github.com/o/r/pull/7", "isDraft": true,
                    "createdAt": "2026-09-01T00:00:00Z", "author": { "login": "dave" } },
                  { "number": 8, "title": "Ghost", "url": "https://github.com/o/r/pull/8", "isDraft": false,
                    "createdAt": "2026-10-01T00:00:00Z", "author": null }
                ]
              }
            }
          }
        }
        """;

    [Fact]
    public void Parse_reads_a_page_and_skips_the_authors_own_and_pending_reviews()
    {
        var page = PullRequestGraphQL.Parse(Ok(PageJson));

        page.IsPrivate.Should().BeTrue();
        page.HasNextPage.Should().BeTrue();
        page.EndCursor.Should().Be("Y3Vyc29yOjE=");
        page.Merged.Should().HaveCount(2);

        var first = page.Merged[0];
        first.Number.Should().Be(42);
        (first.Additions + first.Deletions).Should().Be(150);
        first.FirstReviewAt.Should().Be(new DateTime(2026, 11, 20, 14, 0, 0, DateTimeKind.Utc)); // bob, not alice's own
        first.MergedAt.Kind.Should().Be(DateTimeKind.Utc);
        page.Merged[1].FirstReviewAt.Should().BeNull();

        page.OpenTotal.Should().Be(3);
        page.Open.Select(o => o.Author).Should().Equal("dave", "ghost");
        page.Open[0].IsDraft.Should().BeTrue();
    }

    [Fact]
    public void Parse_without_the_open_block_reports_no_open_total()
    {
        var json = """{"data":{"repository":{"isPrivate":false,"merged":{"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[]}}}}""";
        var page = PullRequestGraphQL.Parse(Ok(json));
        page.OpenTotal.Should().BeNull();
        page.Merged.Should().BeEmpty();
        page.EndCursor.Should().BeNull();
    }

    public static TheoryData<GitHubGraphQLResponse, int, string> Failures => new()
    {
        { new(HttpStatusCode.Forbidden, """{"message":"You have exceeded a secondary rate limit."}""", 60, null), 429, "github_rate_limited" },
        { new(HttpStatusCode.TooManyRequests, "", null, null), 429, "github_rate_limited" },
        { new(HttpStatusCode.OK, """{"data":null,"errors":[{"type":"RATE_LIMITED","message":"API rate limit exceeded"}]}""", 1200, null), 429, "github_rate_limited" },
        { new(HttpStatusCode.OK, """{"data":{"repository":null},"errors":[{"type":"INSUFFICIENT_SCOPES","message":"needs repo"}]}""", null, "read:user"), 403, "github_missing_scope" },
        { new(HttpStatusCode.OK, """{"data":{"repository":null},"errors":[{"type":"NOT_FOUND","path":["repository"],"message":"Could not resolve"}]}""", null, "repo"), 404, "repository_not_visible" },
        { new(HttpStatusCode.Unauthorized, """{"message":"Bad credentials"}""", null, null), 403, "github_token_rejected" },
        { new(HttpStatusCode.Forbidden, """{"message":"Resource protected by organization SAML enforcement."}""", null, null), 403, "github_sso_required" },
        { new(HttpStatusCode.BadGateway, "<html>", null, null), 503, "github_unavailable" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Parse_maps_github_failures_to_a_status_and_code(GitHubGraphQLResponse reply, int status, string code)
    {
        var act = () => PullRequestGraphQL.Parse(reply);

        var ex = act.Should().Throw<PullRequestMetricsException>().Which;
        ex.Error.Status.Should().Be(status);
        ex.Error.Code.Should().Be(code);
        ex.Error.Detail.Should().NotBeNullOrWhiteSpace();
        if (reply.RetryAfterSeconds is { } wait) ex.RetryAfterSeconds.Should().Be(wait);
    }

    [Fact]
    public void Missing_scope_message_names_the_granted_scopes()
    {
        var reply = new GitHubGraphQLResponse(HttpStatusCode.OK, """{"errors":[{"type":"INSUFFICIENT_SCOPES"}]}""", null, "read:user");
        var act = () => PullRequestGraphQL.Parse(reply);
        act.Should().Throw<PullRequestMetricsException>().Which.Error.Detail.Should().Contain("read:user").And.Contain("repo");
    }

    [Fact]
    public void BuildRequest_is_json_with_variables()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(PullRequestGraphQL.BuildRequest("o\"wner", "r", null, withOpen: true));
        var vars = doc.RootElement.GetProperty("variables");
        vars.GetProperty("owner").GetString().Should().Be("o\"wner");
        vars.GetProperty("cursor").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        vars.GetProperty("withOpen").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("query").GetString().Should().Contain("pullRequests(states: MERGED");
    }

    [Fact]
    public async Task Handler_pages_until_the_window_start_and_fetches_open_prs_once()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var users = Substitute.For<IUserService>();
        var userId = new UserId(Guid.NewGuid());
        users.ResolveGitHubTokenAsync(userId).Returns("gho_token");

        static string Node(int n, DateTime merged) =>
            $$$"""{"number":{{{n}}},"createdAt":"{{{merged.AddHours(-5):O}}}","mergedAt":"{{{merged:O}}}","updatedAt":"{{{merged:O}}}","additions":10,"deletions":0,"author":{"login":"a"},"reviews":{"nodes":[]}}""";
        var now = DateTime.UtcNow;
        var page1 = """{"data":{"repository":{"isPrivate":false,"merged":{"pageInfo":{"hasNextPage":true,"endCursor":"c1"},"nodes":["""
            + Node(2, now.AddDays(-1)) + """]},"open":{"totalCount":0,"nodes":[]}}}}""";
        // The page reaching back before the window: one PR inside it, one before; the walk stops here.
        var page2 = """{"data":{"repository":{"isPrivate":false,"merged":{"pageInfo":{"hasNextPage":true,"endCursor":"c2"},"nodes":["""
            + Node(1, now.AddDays(-10)) + "," + Node(0, now.AddDays(-200)) + """]}}}}""";
        gitHub.PostGraphQLAsync("gho_token", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Ok(page1), Ok(page2), Ok(page2));

        var cache = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider().GetRequiredService<HybridCache>();
        var handler = new GetPullRequestMetricsQueryHandler(gitHub, users, cache);
        var repo = new GitHubRepository { Id = new RepositoryId(Guid.NewGuid()), Owner = "o", Name = "r", UserId = userId };

        var dto = await handler.Handle(new GetPullRequestMetricsQuery(repo, userId, 90));
        var again = await handler.Handle(new GetPullRequestMetricsQuery(repo, userId, 90));

        dto.MergedCount.Should().Be(2);
        dto.Truncated.Should().BeFalse();
        again.MergedCount.Should().Be(2);
        var calls = gitHub.ReceivedCalls().Select(c => (string)c.GetArguments()[1]!).ToList();
        calls.Should().HaveCount(2, "the second Handle is served from the cache and the walk stops at the window start");
        calls[0].Should().Contain("\"withOpen\":true");
        calls[1].Should().Contain("\"withOpen\":false").And.Contain("\"cursor\":\"c1\"");
    }

    [Fact]
    public async Task Handler_without_a_token_says_github_is_not_connected()
    {
        var handler = new GetPullRequestMetricsQueryHandler(Substitute.For<IGitHubService>(), Substitute.For<IUserService>(),
            new ServiceCollection().AddHybridCache().Services.BuildServiceProvider().GetRequiredService<HybridCache>());
        var act = () => handler.Handle(new GetPullRequestMetricsQuery(new GitHubRepository(), UserId.Empty, 90));
        (await act.Should().ThrowAsync<PullRequestMetricsException>()).Which.Error.Code.Should().Be("github_not_connected");
    }
}
