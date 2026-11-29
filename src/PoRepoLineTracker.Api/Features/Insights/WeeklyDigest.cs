using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PoRepoLineTracker.Api.Features.Insights;

/// <summary>
/// When a user's digest is owed. Pure, so the rule is pinned by unit tests rather than by waiting
/// a week.
///
/// <para><b>"Due" is "not attempted since the latest chosen day began", not "today is the
/// day".</b> The deployed app runs on App Service F1 with no Always On, so it sleeps when nobody is
/// using it and the hourly sweep may not run at all on a Monday. Comparing against the most recent
/// Monday 00:00 UTC means a Monday missed while asleep is sent at the next wake that week, and the
/// following Monday still starts a new week. A first-time switch-on is due at once, which is the
/// "you'll get one within the hour" the Settings card promises.</para>
///
/// <para>One attempt per week, delivered or not: a dead webhook would otherwise be retried every
/// hour until the week ran out. The failure is kept on the row and shown on the Settings card.</para>
/// </summary>
internal static class DigestSchedule
{
    /// <summary>00:00 UTC on the most recent <paramref name="day"/> at or before <paramref name="nowUtc"/>.</summary>
    internal static DateTime LatestOccurrence(DayOfWeek day, DateTime nowUtc)
    {
        var today = nowUtc.Date;
        var daysBack = ((int)today.DayOfWeek - (int)day + 7) % 7;
        return DateTime.SpecifyKind(today.AddDays(-daysBack), DateTimeKind.Utc);
    }

    internal static bool IsDue(bool enabled, DayOfWeek day, DateTime? lastAttemptUtc, DateTime nowUtc) =>
        enabled && (lastAttemptUtc is null || lastAttemptUtc.Value < LatestOccurrence(day, nowUtc));
}

/// <summary>What one digest says. Built by <see cref="WeeklyDigestBuilder"/>, rendered by <see cref="DigestPayload"/>.</summary>
internal sealed record DigestSummary(
    DateTime From,
    DateTime To,
    int RepositoryCount,
    long TotalLines,
    int LinesAdded,
    int Commits,
    IReadOnlyList<DigestGrowth> TopGrowing,
    IReadOnlyList<DigestFailure> Failures,
    IReadOnlyList<DigestHealthChange> HealthChanges,
    string? InsightsUrl);

internal sealed record DigestGrowth(string Repository, int NetChange);

/// <summary>A failing repository. The raw error is never sent: it is git's stderr, written for us, not for a channel.</summary>
internal sealed record DigestFailure(string Repository, bool SignInNeeded);

internal sealed record DigestHealthChange(string Repository, int FromScore, int ToScore, string Grade);

/// <summary>
/// Assembles a <see cref="DigestSummary"/> from what the app already computes: the portfolio
/// insights query (asked for a 7-day window), the stored analysis outcome on each repository, and
/// the code-health memo. Nothing here re-derives a figure another page shows.
/// </summary>
internal sealed class WeeklyDigestBuilder(
    GetPortfolioInsightsQueryHandler insightsHandler,
    IRepositoryDataService repositoryDataService,
    ICodeHealthSnapshotStore snapshotStore,
    IConfiguration configuration)
{
    internal const int WindowDays = 7;
    private const int TopCount = 3;

    public async Task<DigestSummary> BuildAsync(UserId userId, CancellationToken cancellationToken)
    {
        var insights = await insightsHandler.Handle(new GetPortfolioInsightsQuery(userId, WindowDays), cancellationToken);
        var repositories = (await repositoryDataService.GetAllRepositoriesAsync(userId)).ToList();

        // The same cutoff the insights query used for its "recent" fields.
        var to = DateTime.UtcNow;
        var from = to.Date.AddDays(-WindowDays);

        // Movers arrive sorted by net change, largest first; with RecentDays = 7 that field is the week's.
        var growing = insights.Movers
            .Where(m => m.NetChange30Days > 0)
            .Take(TopCount)
            .Select(m => new DigestGrowth($"{m.Owner}/{m.Name}", m.NetChange30Days))
            .ToList();

        var failures = repositories
            .Where(r => !string.IsNullOrEmpty(r.LastAnalysisError))
            .OrderBy(r => r.Owner, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => new DigestFailure($"{r.Owner}/{r.Name}", AnalysisFailure.IsAuth(r.LastAnalysisError)))
            .ToList();

        // Only repositories that moved this week can have a different score, so only those pay
        // for a memo read. ponytail: memoised scores only — a repository whose health nobody opened
        // has no snapshot and is left out. Scoring here would walk every tree on a 60-CPU-minute
        // F1 host; if it matters, queue the measurement through AnalysisQueue instead.
        var healthChanges = new List<DigestHealthChange>();
        foreach (var mover in insights.Movers.Where(m => m.Commits30Days > 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var memo = await snapshotStore.GetByRepositoryAsync(mover.RepositoryId);
            if (HealthChange(memo.Values, from) is { } change)
                healthChanges.Add(new DigestHealthChange($"{mover.Owner}/{mover.Name}", change.From, change.To, change.Grade));
        }

        var host = configuration[ConfigKeys.Hosting.PublicHostName];
        return new DigestSummary(
            from, to,
            insights.RepositoryCount,
            insights.TotalLines,
            insights.LinesAdded30Days,
            insights.Commits30Days,
            growing,
            failures,
            healthChanges.OrderByDescending(h => Math.Abs(h.ToScore - h.FromScore)).Take(TopCount).ToList(),
            string.IsNullOrWhiteSpace(host) ? null : $"https://{host}/insights");
    }

    /// <summary>
    /// The newest memoised score against the newest one from before <paramref name="since"/>;
    /// null when either is missing or the score did not move.
    /// </summary>
    internal static (int From, int To, string Grade)? HealthChange(IEnumerable<CodeHealthSnapshotEntity> snapshots, DateTime since)
    {
        CodeHealthSnapshotEntity? before = null, latest = null;
        foreach (var s in snapshots)
        {
            if (latest is null || s.CommitDate > latest.CommitDate) latest = s;
            if (s.CommitDate < since && (before is null || s.CommitDate > before.CommitDate)) before = s;
        }

        if (latest is null || before is null || latest.CommitDate < since || latest.Score == before.Score) return null;
        return (before.Score, latest.Score, latest.Grade);
    }
}

/// <summary>
/// The JSON body for the webhook. Slack (and anything Slack-compatible: Mattermost, Rocket.Chat,
/// most generic receivers) gets <c>text</c> plus simple <c>blocks</c>; a Discord webhook gets
/// <c>content</c>, because Discord rejects a body without it.
///
/// <para>Written with <see cref="Utf8JsonWriter"/> rather than a serializer: the shape is fixed,
/// and the API builds with the trim analyzers, so this needs no generated metadata.</para>
/// </summary>
internal static class DigestPayload
{
    /// <summary>Discord's limit on <c>content</c>.</summary>
    private const int DiscordMaxContent = 2000;

    internal static bool IsDiscord(Uri webhook) =>
        (webhook.Host is "discord.com" or "discordapp.com" || webhook.Host.EndsWith(".discord.com", StringComparison.Ordinal))
        && webhook.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal);

    internal static string Build(DigestSummary summary, Uri webhook)
    {
        var (title, subtitle, lines) = Render(summary);

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            if (IsDiscord(webhook))
            {
                var content = $"**{title}** · {subtitle}\n" + string.Join("\n", lines);
                json.WriteString("content", content.Length <= DiscordMaxContent ? content : content[..(DiscordMaxContent - 1)] + "…");
                // No @everyone / @here / role pings, whatever ends up in the text.
                json.WriteStartObject("allowed_mentions");
                json.WriteStartArray("parse");
                json.WriteEndArray();
                json.WriteEndObject();
            }
            else
            {
                json.WriteString("text", SlackEscape($"{title} · {subtitle}\n" + string.Join("\n", lines)));
                json.WriteStartArray("blocks");
                WriteBlock(json, "header", "plain_text", title);
                json.WriteStartObject();
                json.WriteString("type", "context");
                json.WriteStartArray("elements");
                json.WriteStartObject();
                json.WriteString("type", "mrkdwn");
                json.WriteString("text", SlackEscape(subtitle));
                json.WriteEndObject();
                json.WriteEndArray();
                json.WriteEndObject();
                foreach (var line in lines) WriteBlock(json, "section", "mrkdwn", SlackEscape(line));
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteBlock(Utf8JsonWriter json, string type, string textType, string text)
    {
        json.WriteStartObject();
        json.WriteString("type", type);
        json.WriteStartObject("text");
        json.WriteString("type", textType);
        json.WriteString("text", text);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>
    /// The words, shared by both shapes. Repository names go in backticks: GitHub allows '_' in
    /// them, and both Slack and Discord would read <c>my_repo_name</c> as italics.
    /// </summary>
    internal static (string Title, string Subtitle, List<string> Lines) Render(DigestSummary s)
    {
        var c = CultureInfo.InvariantCulture;
        var subtitle = $"{s.From.ToString("d MMM", c)} – {s.To.ToString("d MMM yyyy", c)} (UTC)";
        var lines = new List<string>
        {
            s.Commits > 0
                ? $"+{s.LinesAdded.ToString("N0", c)} lines added in {s.Commits.ToString("N0", c)} commits across {s.RepositoryCount} repositories ({s.TotalLines.ToString("N0", c)} lines in total)."
                : $"A quiet week: no commits in {s.RepositoryCount} tracked repositories ({s.TotalLines.ToString("N0", c)} lines in total)."
        };

        if (s.TopGrowing.Count > 0)
            lines.Add("Top growing: " + string.Join(" · ", s.TopGrowing.Select(g => $"`{g.Repository}` +{g.NetChange.ToString("N0", c)}")));

        lines.Add(s.Failures.Count == 0
            ? "No analysis failures."
            : $"Analysis failures ({s.Failures.Count}): " + string.Join(" · ", s.Failures.Take(5).Select(f =>
                f.SignInNeeded ? $"`{f.Repository}` (sign-in needed)" : $"`{f.Repository}`"))
              + (s.Failures.Count > 5 ? $" and {s.Failures.Count - 5} more" : string.Empty));

        if (s.HealthChanges.Count > 0)
            lines.Add("Code health: " + string.Join(" · ", s.HealthChanges.Select(h => $"`{h.Repository}` {h.FromScore} → {h.ToScore} ({h.Grade})")));

        if (s.InsightsUrl is not null) lines.Add($"Details: {s.InsightsUrl}");

        return ("Weekly code digest", subtitle, lines);
    }

    /// <summary>The three characters Slack's text fields require escaped.</summary>
    private static string SlackEscape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
}
