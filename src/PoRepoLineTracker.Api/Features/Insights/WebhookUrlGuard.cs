using System.Net;
using System.Net.Sockets;

namespace PoRepoLineTracker.Api.Features.Insights;

/// <summary>
/// Keeps the digest's outbound POST pointed at the public internet.
///
/// <para><b>Why this exists.</b> The webhook URL is typed by a user and the server POSTs to it. Left
/// unchecked that is server-side request forgery: <c>https://169.254.169.254/…</c> (the cloud
/// metadata service), <c>https://localhost:…</c> (this app's own admin surface), or anything on the
/// App Service's private network, each reached with the server's network position. So every
/// address the host resolves to must be public, or nothing is sent.</para>
///
/// <para><b>Checked twice, on purpose.</b> <see cref="CheckAsync"/> runs on save and on "Send test
/// now" so the user hears why a URL is refused. That check alone is not enough: DNS can answer
/// differently a second later (rebinding), so the HTTP client connects through
/// <see cref="ConnectAsync"/>, which resolves, checks and dials the SAME addresses in one step.
/// Redirects are switched off on that client for the same reason; a 302 to an internal host would
/// otherwise walk straight past the first check.</para>
/// </summary>
internal static class WebhookUrlGuard
{
    /// <summary>The named HttpClient the digest posts through (see <see cref="WeeklyDigestRegistration"/>).</summary>
    internal const string ClientName = "DigestWebhook";

    /// <summary>
    /// Azure's wire server: in a public range, but only reachable from inside Azure, where it serves
    /// DHCP, health probes and VM agent traffic. Never a webhook.
    /// </summary>
    private static readonly IPAddress AzureWireServer = IPAddress.Parse("168.63.129.16");

    /// <summary>Null when the URL may be posted to; otherwise the reason, in words for the Settings page.</summary>
    internal static async Task<string?> CheckAsync(string? url, CancellationToken cancellationToken)
    {
        if (!DigestWebhookRules.IsWellFormed(url))
            return "Use the full https:// webhook URL from Slack, Discord or your service.";

        var host = new Uri(url!).DnsSafeHost;
        IPAddress[] addresses;
        try
        {
            addresses = await ResolveAsync(host, cancellationToken);
        }
        catch (SocketException)
        {
            return $"The host {host} does not resolve.";
        }

        if (addresses.Length == 0) return $"The host {host} does not resolve.";
        return addresses.All(IsPublic)
            ? null
            : $"The host {host} points at a private, loopback or link-local address, which the digest may not post to.";
    }

    /// <summary>
    /// <see cref="SocketsHttpHandler.ConnectCallback"/>: resolve, refuse unless every address is
    /// public, then connect to exactly those addresses. Throws <see cref="HttpRequestException"/>
    /// so the refusal reads like any other connection failure to the caller.
    /// </summary>
    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await ResolveAsync(context.DnsEndPoint.Host, cancellationToken);
        if (addresses.Length == 0 || !addresses.All(IsPublic))
            throw new HttpRequestException($"Refused: {context.DnsEndPoint.Host} does not resolve to a public address.");

        // Dual-mode by default, so one socket can dial both the IPv4 and IPv6 answers.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);

    /// <summary>
    /// False for every range a server must not be steered into: loopback, private (RFC 1918),
    /// carrier-grade NAT, link-local (which holds the 169.254.169.254 metadata endpoint), "this
    /// network", multicast and reserved, and the IPv6 equivalents. IPv6 forms that embed an IPv4
    /// address (mapped, NAT64, 6to4, Teredo, compatible) are judged by what they embed, or refused
    /// outright, because a gateway would forward them to that IPv4 host.
    /// </summary>
    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] is 0 or 10 or 127 or >= 224               // this-network, private, loopback, multicast + reserved
                     || (b[0] == 100 && b[1] is >= 64 and <= 127)   // carrier-grade NAT
                     || (b[0] == 169 && b[1] == 254)                // link-local, cloud metadata
                     || (b[0] == 172 && b[1] is >= 16 and <= 31)    // private
                     || (b[0] == 192 && b[1] == 168)                // private
                     || (b[0] == 192 && b[1] == 0 && b[2] == 0)     // IETF protocol assignments
                     || (b[0] == 198 && b[1] is 18 or 19)           // benchmarking
                     || address.Equals(AzureWireServer));
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;

        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal)
            return false;

        // ::, ::1 and the deprecated IPv4-compatible ::a.b.c.d all start with twelve zero bytes.
        if (b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0) return false;

        // NAT64 (64:ff9b::/96) and 6to4 (2002::/16) carry an IPv4 address a gateway forwards to.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return IsPublic(new IPAddress(b.AsSpan(12, 4)));
        if (b[0] == 0x20 && b[1] == 0x02) return IsPublic(new IPAddress(b.AsSpan(2, 4)));

        // Teredo (2001:0::/32) hides its IPv4 server and client behind XOR; not worth decoding.
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false;

        return true;
    }
}
