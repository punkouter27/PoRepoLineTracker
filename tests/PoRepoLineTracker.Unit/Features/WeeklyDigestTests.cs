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

    // ─── Due date ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(DayOfWeek.Monday, 23)]    // two days back
    [InlineData(DayOfWeek.Wednesday, 25)] // today counts from 00:00
    [InlineData(DayOfWeek.Thursday, 19)]  // tomorrow's has not come, so last week's
    public void LatestOccurrence_is_midnight_of_the_most_recent_chosen_day(DayOfWeek day, int expectedNovemberDay)
    {
        DigestSchedule.LatestOccurrence(day, Wednesday).Should().Be(new DateTime(2026, 11, expectedNovemberDay, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void IsDue_follows_the_last_attempt_against_the_latest_chosen_day()
    {
        // Never sent: due at once (the "within the hour" promise).
        DigestSchedule.IsDue(true, DayOfWeek.Monday, null, Wednesday).Should().BeTrue();
        // Switched off: never.
        DigestSchedule.IsDue(false, DayOfWeek.Monday, null, Wednesday).Should().BeFalse();
        // Already attempted this Monday (or later): not again this week.
        DigestSchedule.IsDue(true, DayOfWeek.Monday, MondayMidnight.AddHours(1), Wednesday).Should().BeFalse();
        // Last attempt was the Monday before: this Monday was missed while the host slept, catch up now.
        DigestSchedule.IsDue(true, DayOfWeek.Monday, MondayMidnight.AddDays(-7).AddHours(1), Wednesday).Should().BeTrue();
        // Day moved to Thursday after Monday's send: waits for Thursday rather than sending twice.
        DigestSchedule.IsDue(true, DayOfWeek.Thursday, MondayMidnight.AddHours(1), Wednesday).Should().BeFalse();
        DigestSchedule.IsDue(true, DayOfWeek.Thursday, MondayMidnight.AddHours(1), Wednesday.AddDays(1)).Should().BeTrue();
    }

    // ─── Payload ────────────────────────────────────────────────────────

    private static readonly DigestSummary Summary = new(
        MondayMidnight.AddDays(-7), MondayMidnight, RepositoryCount: 3, TotalLines: 120_000, LinesAdded: 1_234, Commits: 17,
        TopGrowing: [new DigestGrowth("acme/my_api", 900)],
        Failures: [new DigestFailure("acme/private", SignInNeeded: true)],
        HealthChanges: [new DigestHealthChange("acme/web", 71, 75, "B")],
        InsightsUrl: "https://example.test/insights?a=1&b=<2>");

    [Fact]
    public void Slack_and_generic_webhooks_get_text_and_blocks()
    {
        var json = JsonDocument.Parse(DigestPayload.Build(Summary, new Uri("https://hooks.slack.com/services/T0/B0/secret"))).RootElement;

        json.TryGetProperty("content", out _).Should().BeFalse();
        var text = json.GetProperty("text").GetString()!;
        text.Should().Contain("+1,234 lines added in 17 commits").And.Contain("`acme/my_api` +900")
            .And.Contain("`acme/private` (sign-in needed)").And.Contain("71 → 75 (B)");
        // Slack's three reserved characters are escaped, so a link or name cannot become markup.
        text.Should().Contain("&amp;b=&lt;2&gt;").And.NotContain("<2>");

        var blocks = json.GetProperty("blocks").EnumerateArray().ToList();
        blocks[0].GetProperty("type").GetString().Should().Be("header");
        blocks.Should().Contain(b => b.GetProperty("type").GetString() == "section");
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/1/abc")]
    [InlineData("https://discordapp.com/api/webhooks/1/abc")]
    [InlineData("https://ptb.discord.com/api/webhooks/1/abc")]
    public void Discord_webhooks_get_content_and_no_pings(string url)
    {
        var json = JsonDocument.Parse(DigestPayload.Build(Summary, new Uri(url))).RootElement;

        json.TryGetProperty("blocks", out _).Should().BeFalse();
        json.GetProperty("content").GetString().Should().StartWith("**Weekly code digest**").And.Contain("`acme/my_api` +900");
        json.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void Look_alike_hosts_are_not_treated_as_Discord()
    {
        DigestPayload.IsDiscord(new Uri("https://discord.com.evil.example/api/webhooks/1/abc")).Should().BeFalse();
        DigestPayload.IsDiscord(new Uri("https://evildiscord.com/api/webhooks/1/abc")).Should().BeFalse();
        DigestPayload.IsDiscord(new Uri("https://discord.com/channels/1")).Should().BeFalse();
    }

    [Fact]
    public void A_quiet_week_says_so()
    {
        var quiet = Summary with { Commits = 0, LinesAdded = 0, TopGrowing = [], Failures = [], HealthChanges = [], InsightsUrl = null };
        var (_, _, lines) = DigestPayload.Render(quiet);

        lines.Should().Equal("A quiet week: no commits in 3 tracked repositories (120,000 lines in total).", "No analysis failures.");
    }

    [Fact]
    public void Health_change_compares_the_newest_snapshot_with_the_last_one_before_the_week()
    {
        var since = MondayMidnight;
        CodeHealthSnapshotEntity At(int daysFromSince, int score) =>
            new() { CommitDate = since.AddDays(daysFromSince), Score = score, Grade = score >= 75 ? "B" : "C" };

        WeeklyDigestBuilder.HealthChange([At(-20, 60), At(-3, 70), At(2, 76)], since).Should().Be((70, 76, "B"));
        // Unchanged, nothing before the week, or nothing measured this week: no line.
        WeeklyDigestBuilder.HealthChange([At(-3, 70), At(2, 70)], since).Should().BeNull();
        WeeklyDigestBuilder.HealthChange([At(2, 76)], since).Should().BeNull();
        WeeklyDigestBuilder.HealthChange([At(-3, 70)], since).Should().BeNull();
    }

    // ─── URL validation and the SSRF guard ──────────────────────────────

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")] // cloud metadata
    [InlineData("168.63.129.16")]   // Azure wire server
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:127.0.0.1")]  // IPv4-mapped loopback
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a9fe:a9fe")] // NAT64 of 169.254.169.254
    [InlineData("2002:0a00:0001::1")]  // 6to4 of 10.0.0.1
    public void Non_public_addresses_are_refused(string address)
    {
        WebhookUrlGuard.IsPublic(IPAddress.Parse(address)).Should().BeFalse();
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("2606:4700:4700::1111")]
    public void Public_addresses_are_allowed(string address)
    {
        WebhookUrlGuard.IsPublic(IPAddress.Parse(address)).Should().BeTrue();
    }

    [Theory]
    [InlineData("http://hooks.slack.com/services/x")]           // not https
    [InlineData("https://hooks.slack.com@127.0.0.1/x")]         // userinfo look-alike
    [InlineData("https://127.0.0.1/hook")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]:8443/hook")]
    [InlineData("https://localhost/hook")]                     // resolved by the OS, no network
    [InlineData("ftp://example.com/x")]
    [InlineData("not a url")]
    [InlineData("")]
    public async Task CheckAsync_refuses_unsafe_urls(string url)
    {
        (await WebhookUrlGuard.CheckAsync(url, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task CheckAsync_allows_a_public_https_address()
    {
        (await WebhookUrlGuard.CheckAsync("https://8.8.8.8/hook", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public void Validator_and_mask_keep_the_secret_shape_rules()
    {
        var validator = new DigestSettingsValidator();
        validator.Validate(new DigestSettingsDto { WebhookUrl = "http://hooks.slack.com/x" }).IsValid.Should().BeFalse();
        validator.Validate(new DigestSettingsDto { WebhookUrl = null, Enabled = true }).IsValid.Should().BeTrue(); // keep the saved one
        validator.Validate(new DigestSettingsDto { WebhookUrl = "https://hooks.slack.com/services/T/B/x" }).IsValid.Should().BeTrue();

        var masked = DigestSettingsStore.Mask("https://hooks.slack.com/services/T000/B000/abcdefSECRETwxyz");
        masked.Should().Be("https://hooks.slack.com/…wxyz").And.NotContain("SECRET");
    }
}
