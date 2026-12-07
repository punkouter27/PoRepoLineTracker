using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;

namespace PoRepoLineTracker.Api.Features.PullRequests;

public record GetPullRequestMetricsQuery(GitHubRepository Repository, UserId UserId, int Days);

/// <summary>
/// A GitHub failure the endpoint answers with as-is: the <see cref="ErrorResponse"/> (its
/// <c>Code</c> is what the client branches on) and, for a rate limit, how long to wait.
/// Thrown inside the cache factory so a failure is never cached.
/// </summary>
public sealed class PullRequestMetricsException(ErrorResponse error, int? retryAfterSeconds = null) : Exception(error.Detail)
{
    public ErrorResponse Error { get; } = error;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>
/// Pull-request metrics read live from GitHub's GraphQL API with the signed-in user's own token
/// (the OAuth <c>repo</c> scope covers private repositories). Nothing is stored: the answer is
/// cached for an hour per repository and window.
///
/// <para>Merged PRs are paged newest-updated first and the walk stops once a page's oldest
/// update falls before the window (a merge is an update, so nothing merged inside the window can
/// come later). Capped at <see cref="MaxMergedPullRequests"/> merged PRs and
/// <see cref="MaxPages"/> pages.</para>
/// </summary>
public sealed class GetPullRequestMetricsQueryHandler(IGitHubService gitHubService, IUserService userService, HybridCache cache)
{
    internal const int MaxMergedPullRequests = 500;

    /// <summary>Old PRs that are merely commented on also count as "updated", so pages can hold few hits.</summary>
    internal const int MaxPages = 10;

    internal const int OpenListed = 10;

    public async Task<PullRequestMetricsDto> Handle(GetPullRequestMetricsQuery request, CancellationToken cancellationToken = default)
    {
        var token = await userService.ResolveGitHubTokenAsync(request.UserId);
        if (string.IsNullOrEmpty(token))
            throw new PullRequestMetricsException(Error(StatusCodes.Status403Forbidden, "github_not_connected",
                "GitHub is not connected", "Sign in with GitHub to read pull requests."));

        // Per repository, not per token: a token in a cache key is a token written to a cache store,
        // and a tracked repository row belongs to exactly one user.
        return await cache.GetOrCreateAsync(
            $"pr-metrics:{request.Repository.Id}:{request.Days}",
            (Handler: this, request.Repository, Token: token, request.Days),
            static async (s, ct) => await s.Handler.FetchAsync(s.Repository.Owner, s.Repository.Name, s.Token, s.Days, ct),
            new HybridCacheEntryOptions { Expiration = TimeSpan.FromHours(1), LocalCacheExpiration = TimeSpan.FromHours(1) },
            cancellationToken: cancellationToken);
    }

    private async Task<PullRequestMetricsDto> FetchAsync(string owner, string name, string token, int days, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var since = now.AddDays(-days);
        var merged = new List<PullRequestGraphQL.MergedPr>();
        List<PullRequestGraphQL.OpenPr> open = [];
        var openTotal = 0;
        var isPrivate = false;
        var truncated = false;
        string? cursor = null;

        for (var page = 0; page < MaxPages; page++)
        {
            var reply = await gitHubService.PostGraphQLAsync(token, PullRequestGraphQL.BuildRequest(owner, name, cursor, withOpen: page == 0), ct);
            var result = PullRequestGraphQL.Parse(reply);

            if (page == 0)
            {
                isPrivate = result.IsPrivate;
                open = result.Open;
                openTotal = result.OpenTotal ?? 0;
            }

            merged.AddRange(result.Merged.Where(p => p.MergedAt >= since));

            var reachedWindowStart = result.Merged.Count == 0 || result.Merged[^1].UpdatedAt < since;
            if (!result.HasNextPage || reachedWindowStart) break;
            if (merged.Count >= MaxMergedPullRequests || page == MaxPages - 1) { truncated = true; break; }
            cursor = result.EndCursor;
        }

        if (merged.Count > MaxMergedPullRequests)
        {
            merged = merged.OrderByDescending(p => p.MergedAt).Take(MaxMergedPullRequests).ToList();
            truncated = true;
        }

        return PullRequestGraphQL.Compute(merged, open, openTotal, isPrivate, truncated, days, now);
    }

    internal static ErrorResponse Error(int status, string code, string title, string detail) =>
        new() { Status = status, Code = code, Title = title, Detail = detail };
}

/// <summary>The GraphQL query, its reply parser and the metric arithmetic: pure, so unit-tested with canned JSON.</summary>
internal static class PullRequestGraphQL
{
    internal sealed record MergedPr(int Number, DateTime CreatedAt, DateTime MergedAt, DateTime UpdatedAt, int Additions, int Deletions, DateTime? FirstReviewAt);

    internal sealed record OpenPr(int Number, string Title, string Url, string Author, bool IsDraft, DateTime CreatedAt);

    internal sealed record Page(bool IsPrivate, List<MergedPr> Merged, bool HasNextPage, string? EndCursor, int? OpenTotal, List<OpenPr> Open);

    /// <summary>
    /// reviews(first: 10): the first review by someone other than the author is almost always
    /// among them; an author's own replies are reviews too and must not count.
    /// </summary>
    internal const string Query = """
        query($owner: String!, $name: String!, $cursor: String, $withOpen: Boolean!) {
          repository(owner: $owner, name: $name) {
            isPrivate
            merged: pullRequests(states: MERGED, first: 100, after: $cursor, orderBy: {field: UPDATED_AT, direction: DESC}) {
              pageInfo { hasNextPage endCursor }
              nodes {
                number createdAt mergedAt updatedAt additions deletions
                author { login }
                reviews(first: 10) { nodes { submittedAt author { login } } }
              }
            }
            open: pullRequests(states: OPEN, first: 10, orderBy: {field: CREATED_AT, direction: ASC}) @include(if: $withOpen) {
              totalCount
              nodes { number title url isDraft createdAt author { login } }
            }
          }
        }
        """;

    internal static string BuildRequest(string owner, string name, string? cursor, bool withOpen)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("query", Query);
            w.WriteStartObject("variables");
            w.WriteString("owner", owner);
            w.WriteString("name", name);
            if (cursor is null) w.WriteNull("cursor"); else w.WriteString("cursor", cursor);
            w.WriteBoolean("withOpen", withOpen);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// The reply as a page, or a <see cref="PullRequestMetricsException"/> naming what went wrong.
    /// GraphQL reports most failures as HTTP 200 with an <c>errors</c> array, so both are read.
    /// </summary>
    internal static Page Parse(GitHubGraphQLResponse reply)
    {
        var status = (int)reply.Status;
        // Secondary limits arrive as 403 (or 429) with Retry-After and/or "secondary rate limit" in the body.
        if (status == 429 || (status == 403 && (reply.RetryAfterSeconds is not null || reply.Body.Contains("rate limit", StringComparison.OrdinalIgnoreCase))))
            throw RateLimited(reply.RetryAfterSeconds);
        if (reply.Status == HttpStatusCode.Unauthorized)
            throw Fail(StatusCodes.Status403Forbidden, "github_token_rejected", "GitHub rejected the sign-in",
                "GitHub no longer accepts your sign-in token. Sign out and sign in with GitHub again.");
        if (reply.Status == HttpStatusCode.Forbidden)
            throw reply.Body.Contains("SAML", StringComparison.OrdinalIgnoreCase)
                ? Fail(StatusCodes.Status403Forbidden, "github_sso_required", "Organisation sign-on needed",
                    "This organisation enforces SAML single sign-on. Authorise this app for the organisation on GitHub, then try again.")
                : Fail(StatusCodes.Status403Forbidden, "github_forbidden", "GitHub refused the request",
                    "GitHub refused to show this repository's pull requests to your account.");
        if (status is < 200 or >= 300)
            throw Fail(StatusCodes.Status503ServiceUnavailable, "github_unavailable", "GitHub is unavailable",
                $"GitHub answered {status}. Try again in a few minutes.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(reply.Body); }
        catch (JsonException)
        {
            throw Fail(StatusCodes.Status503ServiceUnavailable, "github_unavailable", "GitHub is unavailable", "GitHub sent a reply that is not JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            JsonElement repo = default;
            var hasRepo = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("repository", out repo) && repo.ValueKind == JsonValueKind.Object;

            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var types = errors.EnumerateArray().Select(e => e.TryGetProperty("type", out var t) ? t.GetString() : null).ToList();
                if (types.Contains("RATE_LIMITED")) throw RateLimited(reply.RetryAfterSeconds);
                if (types.Contains("INSUFFICIENT_SCOPES"))
                    throw Fail(StatusCodes.Status403Forbidden, "github_missing_scope", "Missing GitHub permission",
                        $"Your GitHub sign-in does not allow reading pull requests{(string.IsNullOrEmpty(reply.OAuthScopes) ? "" : $" (granted: {reply.OAuthScopes})")}. Sign out and sign in again to grant the 'repo' scope.");
                if (!hasRepo)
                {
                    throw types.Contains("NOT_FOUND")
                        ? Fail(StatusCodes.Status404NotFound, "repository_not_visible", "Repository not visible",
                            "GitHub does not show this repository to your account. It may have been renamed, deleted or made private, or its organisation has not approved this app.")
                        : types.Contains("FORBIDDEN")
                            ? Fail(StatusCodes.Status403Forbidden, "github_forbidden", "GitHub refused the request",
                                "GitHub refused to show this repository's pull requests to your account. An organisation may restrict third-party app access.")
                            : Fail(StatusCodes.Status503ServiceUnavailable, "github_unavailable", "GitHub query failed",
                                errors[0].TryGetProperty("message", out var m) ? m.GetString() ?? "GitHub could not answer." : "GitHub could not answer.");
                }
            }

            if (!hasRepo)
                throw Fail(StatusCodes.Status404NotFound, "repository_not_visible", "Repository not visible",
                    "GitHub does not show this repository to your account.");

            var mergedConn = repo.GetProperty("merged");
            var pageInfo = mergedConn.GetProperty("pageInfo");
            var merged = mergedConn.GetProperty("nodes").EnumerateArray()
                .Where(n => n.ValueKind == JsonValueKind.Object && n.TryGetProperty("mergedAt", out var ma) && ma.ValueKind == JsonValueKind.String)
                .Select(ReadMerged).ToList();

            int? openTotal = null;
            var open = new List<OpenPr>();
            if (repo.TryGetProperty("open", out var openConn) && openConn.ValueKind == JsonValueKind.Object)
            {
                openTotal = openConn.GetProperty("totalCount").GetInt32();
                open = openConn.GetProperty("nodes").EnumerateArray()
                    .Where(n => n.ValueKind == JsonValueKind.Object)
                    .Select(n => new OpenPr(
                        n.GetProperty("number").GetInt32(),
                        Str(n, "title"),
                        Str(n, "url"),
                        Login(n) ?? "ghost",
                        n.TryGetProperty("isDraft", out var d) && d.ValueKind == JsonValueKind.True,
                        Date(n, "createdAt")))
                    .ToList();
            }

            return new Page(
                repo.TryGetProperty("isPrivate", out var priv) && priv.ValueKind == JsonValueKind.True,
                merged,
                pageInfo.GetProperty("hasNextPage").GetBoolean(),
                pageInfo.TryGetProperty("endCursor", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                openTotal,
                open);
        }
    }

    private static MergedPr ReadMerged(JsonElement n)
    {
        var author = Login(n);
        DateTime? firstReview = null;
        if (n.TryGetProperty("reviews", out var reviews) && reviews.ValueKind == JsonValueKind.Object)
        {
            foreach (var r in reviews.GetProperty("nodes").EnumerateArray())
            {
                // Pending reviews have no submittedAt; the author's own replies are not reviews of their work.
                if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("submittedAt", out var s) || s.ValueKind != JsonValueKind.String) continue;
                if (author is not null && string.Equals(Login(r), author, StringComparison.OrdinalIgnoreCase)) continue;
                var at = s.GetDateTime().ToUniversalTime();
                if (firstReview is null || at < firstReview) firstReview = at;
            }
        }

        return new MergedPr(
            n.GetProperty("number").GetInt32(),
            Date(n, "createdAt"),
            Date(n, "mergedAt"),
            Date(n, "updatedAt"),
            n.TryGetProperty("additions", out var a) ? a.GetInt32() : 0,
            n.TryGetProperty("deletions", out var d) ? d.GetInt32() : 0,
            firstReview);
    }

    /// <summary>Null for a deleted account ("ghost"), which GraphQL returns as author: null.</summary>
    private static string? Login(JsonElement node) =>
        node.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var l) ? l.GetString() : null;

    private static string Str(JsonElement node, string name) =>
        node.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static DateTime Date(JsonElement node, string name) => node.GetProperty(name).GetDateTime().ToUniversalTime();

    private static PullRequestMetricsException RateLimited(int? retryAfter) =>
        new(GetPullRequestMetricsQueryHandler.Error(StatusCodes.Status429TooManyRequests, "github_rate_limited", "GitHub rate limit reached",
            retryAfter is > 0
                ? $"GitHub asked us to slow down. Try again in {(retryAfter >= 120 ? $"{Math.Ceiling(retryAfter.Value / 60.0)} minutes" : $"{retryAfter} seconds")}."
                : "GitHub asked us to slow down. Try again in a few minutes."),
            retryAfter);

    private static PullRequestMetricsException Fail(int status, string code, string title, string detail) =>
        new(GetPullRequestMetricsQueryHandler.Error(status, code, title, detail));

    internal static PullRequestMetricsDto Compute(
        IReadOnlyList<MergedPr> merged, IReadOnlyList<OpenPr> open, int openTotal, bool isPrivate, bool truncated, int days, DateTime nowUtc)
    {
        var reviewHours = merged.Where(p => p.FirstReviewAt is not null)
            .Select(p => Math.Max(0, (p.FirstReviewAt!.Value - p.CreatedAt).TotalHours)).ToList();

        var firstWeek = WeekStart(nowUtc.AddDays(-days));
        var byWeek = merged.GroupBy(p => WeekStart(p.MergedAt)).ToDictionary(g => g.Key, g => g.Count());
        var weekly = new List<PullRequestWeekDto>();
        for (var week = firstWeek; week <= nowUtc; week = week.AddDays(7))
            weekly.Add(new PullRequestWeekDto { WeekStart = week, Merged = byWeek.GetValueOrDefault(week) });

        var mergedSizes = merged.Select(p => (double)(p.Additions + p.Deletions)).Order().ToArray();

        return new PullRequestMetricsDto
        {
            Days = days,
            GeneratedUtc = nowUtc,
            IsPrivate = isPrivate,
            MergedCount = merged.Count,
            Truncated = truncated,
            MedianSize = PercentileSorted(mergedSizes, 0.5),
            P90Size = PercentileSorted(mergedSizes, 0.9),
            MedianHoursToFirstReview = Percentile(reviewHours, 0.5),
            ReviewedCount = reviewHours.Count,
            MedianHoursToMerge = Percentile(merged.Select(p => (p.MergedAt - p.CreatedAt).TotalHours), 0.5),
            OpenCount = Math.Max(openTotal, open.Count),
            OpenPullRequests = open.OrderBy(p => p.CreatedAt).Take(GetPullRequestMetricsQueryHandler.OpenListed).Select(p => new OpenPullRequestDto
            {
                Number = p.Number,
                Title = p.Title,
                Url = p.Url,
                Author = p.Author,
                IsDraft = p.IsDraft,
                CreatedAt = p.CreatedAt,
                AgeDays = Math.Round(Math.Max(0, (nowUtc - p.CreatedAt).TotalDays), 1)
            }).ToList(),
            Weekly = weekly
        };
    }

    /// <summary>Linear interpolation between closest ranks (Excel's PERCENTILE.INC), so the median of an even count is the mean of the middle two. Null when empty.</summary>
    internal static double? Percentile(IEnumerable<double> values, double p) =>
        PercentileSorted(values.Order().ToArray(), p);

    private static double? PercentileSorted(double[] sorted, double p)
    {
        if (sorted.Length == 0) return null;
        var rank = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
    }

    /// <summary>Monday 00:00 UTC of the week holding <paramref name="utc"/>.</summary>
    internal static DateTime WeekStart(DateTime utc)
    {
        var date = DateTime.SpecifyKind(utc.Date, DateTimeKind.Utc);
        return date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
    }
}
