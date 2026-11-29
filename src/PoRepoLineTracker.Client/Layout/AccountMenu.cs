using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoRepoLineTracker.Shared.Models;

namespace PoRepoLineTracker.Client.Layout;

/// <summary>
/// Account display for the header and Settings, and the dev persona definitions for the X-Fake-User switcher outside
/// Production (Rule 16; in Settings' account card since the header became the Po shell).
/// </summary>
public static class AccountMenu
{
    public sealed record DevPersona(string Label, string? FakeUserHeader);

    public static readonly IReadOnlyList<DevPersona> Personas =
    [
        new("Cookie Session", null),
        new("e2e-ui", "e2e-ui"),
        new("alice", "alice"),
    ];

    /// <summary>
    /// Who is signed in, as the header shows it: the email GitHub shared (the user:email scope), else the GitHub login.
    /// Never the display name.
    /// </summary>
    public static string Identity(AuthResponse? user) =>
        !string.IsNullOrWhiteSpace(user?.Email) ? user.Email
        : !string.IsNullOrWhiteSpace(user?.Username) ? user.Username
        : "Signed in";

    /// <summary>
    /// Sign out, from the header's account menu or Settings' account card. The service worker keeps this user's
    /// /auth/me, repositories and insights for offline reads (apiCacheName in service-worker.published.js; keep the name
    /// in step). Left behind, the next person on this browser would get them served back while offline. Best-effort:
    /// no Cache API means there is nothing cached.
    /// </summary>
    public static async Task SignOutAsync(IJSRuntime js, NavigationManager navigation)
    {
        try { await js.InvokeVoidAsync("caches.delete", "porepolinetracker-api-cache"); }
        catch (JSException) { }

        navigation.NavigateTo("auth/logout", forceLoad: true);
    }
}
