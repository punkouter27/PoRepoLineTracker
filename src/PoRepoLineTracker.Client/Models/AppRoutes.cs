using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoRepoLineTracker.Shared.Domain;

namespace PoRepoLineTracker.Client.Models;

/// <summary>
/// Every route the app has, declared once.
/// <para>
/// The routes used to be string literals sprinkled through eleven files. The worst of them was
/// <c>/repositories/{id}?tab=health</c> in the portfolio health list: it had to match the tab
/// array in <c>RepositoryDetail</c> by hand, and renaming a tab broke the link with no error
/// anywhere. Declaring the routes here means a link and the page it points at cannot drift apart.
/// </para>
/// </summary>
public static class AppRoutes
{
    // ─── Pages ───────────────────────────────────────────────────────────────────────────────

    /// <summary>The repository list — the app's front door, and the only page a new user needs.</summary>
    public const string Repositories = "/repositories";

    /// <summary>One repository's detail page. Use <see cref="ForRepository"/> for a real id.</summary>
    public const string RepositoryDetail = "/repositories/{id}";

    /// <summary>The yearly recap, plus "All time" and "Code health". Also answers <c>/insights/{year}</c>, <c>/insights/all</c> and <c>/insights/health</c>.</summary>
    public const string Insights = "/insights";

    /// <summary>File counting, exports, and account controls.</summary>
    public const string Settings = "/settings";

    /// <summary>The System status page (Po /diag contract). Works signed-out. Not in the sidebar.</summary>
    public const string Diag = "/diag";

    /// <summary>Where the sign-in link and the auth middleware both send an anonymous visitor.</summary>
    public const string Login = "/login";

    // ─── Repository detail ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// The repository detail page's tabs, in render order. The page validates <c>?tab=</c> against
    /// this list, so a link that names a tab and the page that renders it agree by construction.
    /// </summary>
    public static readonly string[] RepositoryTabs = ["activity", "code", "hotspots", "explore"];

    /// <summary>The detail page of one repository.</summary>
    public static string ForRepository(RepositoryId id) => $"/repositories/{id.Value}";

    /// <summary>Browser download URL for the portfolio export (JSON by default, or <c>"csv"</c>).</summary>
    public static string ExportUrl(string? format = null) =>
        string.IsNullOrEmpty(format) ? "/api/repositories/export" : $"/api/repositories/export?format={format}";

    // ─── Query-only navigation ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes one query parameter (null removes it) without a history entry and without moving the
    /// page. RadzenBody scrolls the page back to the top on every navigation, so a tab click or a range pick
    /// halfway down a page jumped back up. <c>keepScroll</c> (index.html) puts the position back
    /// once the router is done; decoration-grade, so a failure only means the old jump.
    /// </summary>
    public static async Task ReplaceQueryAsync(this NavigationManager navigation, IJSRuntime js, string name, string? value)
    {
        try { await js.InvokeVoidAsync("keepScroll"); }
        catch (JSException) { }
        navigation.NavigateTo(navigation.GetUriWithQueryParameter(name, value), replace: true);
    }
}
