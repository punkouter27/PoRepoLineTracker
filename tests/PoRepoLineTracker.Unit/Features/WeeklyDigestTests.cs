using System.Net;
using System.Text.Json;
using FluentAssertions;
using PoRepoLineTracker.Api.Features.Insights;

namespace PoRepoLineTracker.Unit;

/// <summary>The weekly digest's three rules: when it is due, what it posts, and where it may post.</summary>
public class WeeklyDigestTests
{
    // Wednesday 2026-11-25, 10:00 UTC.
    private static readonly DateTime Wednesday = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MondayMidnight = new(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Schedule_LatestOccurrence_and_IsDue_enforce_weekly_boundaries()
    {
        DigestSchedule.LatestOccurrence(DayOfWeek.Monday, Wednesday).Should().Be(new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc));
        DigestSchedule.LatestOccurrence(DayOfWeek.Wednesday, Wednesday).Should().Be(new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc));
        DigestSchedule.LatestOccurrence(DayOfWeek.Thursday, Wednesday).Should().Be(new DateTime(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc));

        // Never sent: due at once; switched off: never; already attempted: not again this week.
        DigestSchedule.IsDue(true, DayOfWeek.Monday, null, Wednesday).Should().BeTrue();
        DigestSchedule.IsDue(false, DayOfWeek.Monday, null, Wednesday).Should().BeFalse();
        DigestSchedule.IsDue(true, DayOfWeek.Monday, MondayMidnight.AddHours(1), Wednesday).Should().BeFalse();
        DigestSchedule.IsDue(true, DayOfWeek.Monday, MondayMidnight.AddDays(-7).AddHours(1), Wednesday).Should().BeTrue();
        DigestSchedule.IsDue(true, DayOfWeek.Thursday, MondayMidnight.AddHours(1), Wednesday).Should().BeFalse();
        DigestSchedule.IsDue(true, DayOfWeek.Thursday, MondayMidnight.AddHours(1), Wednesday.AddDays(1)).Should().BeTrue();
    }

    private static readonly DigestSummary Summary = new(
        MondayMidnight.AddDays(-7), MondayMidnight, RepositoryCount: 3, TotalLines: 120_000, LinesAdded: 1_234, Commits: 17,
        TopGrowing: [new DigestGrowth("acme/my_api", 900)],
        Failures: [new DigestFailure("acme/private", SignInNeeded: true)],
        HealthChanges: [new DigestHealthChange("acme/web", 71, 75, "B")],
        InsightsUrl: "https://example.test/insights?a=1&b=<2>");

    [Fact]
    public void Payload_renders_Slack_Discord_quiet_week_and_health_changes()
    {
        var slack = JsonDocument.Parse(DigestPayload.Build(Summary, new Uri("https://hooks.slack.com/services/T0/B0/secret"))).RootElement;
        slack.TryGetProperty("content", out _).Should().BeFalse();
        var text = slack.GetProperty("text").GetString()!;
        text.Should().Contain("+1,234 lines added in 17 commits").And.Contain("`acme/my_api` +900")
            .And.Contain("`acme/private` (sign-in needed)").And.Contain("71 → 75 (B)");
        text.Should().Contain("&amp;b=&lt;2&gt;").And.NotContain("<2>");
        var blocks = slack.GetProperty("blocks").EnumerateArray().ToList();
        blocks[0].GetProperty("type").GetString().Should().Be("header");
        blocks.Should().Contain(b => b.GetProperty("type").GetString() == "section");

        foreach (var discordUrl in new[] { "https://discord.com/api/webhooks/1/abc", "https://discordapp.com/api/webhooks/1/abc", "https://ptb.discord.com/api/webhooks/1/abc" })
        {
            var discord = JsonDocument.Parse(DigestPayload.Build(Summary, new Uri(discordUrl))).RootElement;
            discord.TryGetProperty("blocks", out _).Should().BeFalse();
            discord.GetProperty("content").GetString().Should().StartWith("**Weekly code digest**").And.Contain("`acme/my_api` +900");
            discord.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength().Should().Be(0);
        }

        DigestPayload.IsDiscord(new Uri("https://discord.com.evil.example/api/webhooks/1/abc")).Should().BeFalse();
        DigestPayload.IsDiscord(new Uri("https://evildiscord.com/api/webhooks/1/abc")).Should().BeFalse();
        DigestPayload.IsDiscord(new Uri("https://discord.com/channels/1")).Should().BeFalse();

        var quiet = Summary with { Commits = 0, LinesAdded = 0, TopGrowing = [], Failures = [], HealthChanges = [], InsightsUrl = null };
        var (_, _, lines) = DigestPayload.Render(quiet);
        lines.Should().Equal("A quiet week: no commits in 3 tracked repositories (120,000 lines in total).", "No analysis failures.");

        CodeHealthSnapshotEntity At(int daysFromSince, int score) =>
            new() { CommitDate = MondayMidnight.AddDays(daysFromSince), Score = score, Grade = score >= 75 ? "B" : "C" };
        WeeklyDigestBuilder.HealthChange([At(-20, 60), At(-3, 70), At(2, 76)], MondayMidnight).Should().Be((70, 76, "B"));
        WeeklyDigestBuilder.HealthChange([At(-3, 70), At(2, 70)], MondayMidnight).Should().BeNull();
        WeeklyDigestBuilder.HealthChange([At(2, 76)], MondayMidnight).Should().BeNull();
        WeeklyDigestBuilder.HealthChange([At(-3, 70)], MondayMidnight).Should().BeNull();
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("168.63.129.16", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:169.254.169.254", false)]
    [InlineData("64:ff9b::a9fe:a9fe", false)]
    [InlineData("2002:0a00:0001::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void IsPublic_distinguishes_public_and_non_public_addresses(string address, bool expected) =>
        WebhookUrlGuard.IsPublic(IPAddress.Parse(address)).Should().Be(expected);

    [Fact]
    public async Task UrlGuard_validator_and_mask_enforce_safe_urls_and_secret_masking()
    {
        string[] unsafeUrls =
        [
            "http://hooks.slack.com/services/x",
            "https://hooks.slack.com@127.0.0.1/x",
            "https://127.0.0.1/hook",
            "https://169.254.169.254/latest/meta-data",
            "https://[::1]:8443/hook",
            "https://localhost/hook",
            "ftp://example.com/x",
            "not a url",
            ""
        ];
        foreach (var url in unsafeUrls)
            (await WebhookUrlGuard.CheckAsync(url, CancellationToken.None)).Should().NotBeNull(url);

        (await WebhookUrlGuard.CheckAsync("https://8.8.8.8/hook", CancellationToken.None)).Should().BeNull();

        var validator = new DigestSettingsValidator();
        validator.Validate(new DigestSettingsDto { WebhookUrl = "http://hooks.slack.com/x" }).IsValid.Should().BeFalse();
        validator.Validate(new DigestSettingsDto { WebhookUrl = null, Enabled = true }).IsValid.Should().BeTrue();
        validator.Validate(new DigestSettingsDto { WebhookUrl = "https://hooks.slack.com/services/T/B/x" }).IsValid.Should().BeTrue();

        var masked = DigestSettingsStore.Mask("https://hooks.slack.com/services/T000/B000/abcdefSECRETwxyz");
        masked.Should().Be("https://hooks.slack.com/…wxyz").And.NotContain("SECRET");
    }
}
