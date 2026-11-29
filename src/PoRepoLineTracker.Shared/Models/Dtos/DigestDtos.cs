namespace PoRepoLineTracker.Shared.Models.Dtos;

/// <summary>
/// Settings → Weekly digest: <c>GET</c>/<c>PUT /api/settings/digest</c>, and the body of
/// <c>POST /api/settings/digest/test</c>.
///
/// <para><b>The webhook URL only travels one way.</b> A Slack or Discord webhook URL is a bearer
/// secret: whoever holds it can post into the channel. So <see cref="WebhookUrl"/> is accepted on a
/// write and never returned; a read carries only <see cref="MaskedWebhookUrl"/>. A PUT that leaves
/// <see cref="WebhookUrl"/> empty keeps the stored one, which is what lets the page save the day or
/// the switch without the user re-pasting a secret it can no longer show them.</para>
/// </summary>
public sealed class DigestSettingsDto
{
    public bool Enabled { get; set; }

    /// <summary>The UTC day the digest goes out on.</summary>
    public DayOfWeek Day { get; set; } = DayOfWeek.Monday;

    /// <summary>Write-only. Empty on a PUT keeps the stored URL; never set on a response.</summary>
    public string? WebhookUrl { get; set; }

    /// <summary>Read-only: the stored URL's host and last four characters, or null when none is stored.</summary>
    public string? MaskedWebhookUrl { get; set; }

    /// <summary>When the last scheduled digest was delivered (UTC). A test send does not move it.</summary>
    public DateTime? LastSentUtc { get; set; }

    /// <summary>Why the last scheduled attempt failed; null when it succeeded or none has run.</summary>
    public string? LastError { get; set; }
}
