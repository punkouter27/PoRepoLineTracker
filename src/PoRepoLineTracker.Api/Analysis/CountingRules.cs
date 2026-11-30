using System.Security.Cryptography;
using System.Text;

namespace PoRepoLineTracker.Api.Analysis;

/// <summary>
/// A fingerprint of everything that decides what is counted: the rules in the code (versioned by
/// hand) and the owner's settings (file types, ignore patterns, brace-only lines).
///
/// <para>Stored with each memoised Code Health report. The memo used to be keyed on the commit
/// alone, on the reasoning that a commit's tree never changes, but the figures derived from it
/// do whenever the rules or the settings do: a report measured before a rules change, or before
/// the owner dropped a file type, kept being served as if it were current.</para>
/// </summary>
internal static class CountingRules
{
    /// <summary>
    /// Bump whenever FileIgnoreFilter, SourceLineCounter or LineScanner change what they count.
    /// 3 (2026-11-30): strings spanning lines, Python docstrings as comments.
    /// </summary>
    internal const int Version = 3;

    internal static string Signature(UserPreferences preferences)
    {
        var text = string.Join('|',
            $"v{Version}",
            string.Join(',', preferences.FileExtensions.Select(e => e.ToLowerInvariant()).Order(StringComparer.Ordinal)),
            string.Join(';', preferences.CustomIgnoreGlobs ?? []),
            preferences.CountBraceOnlyLines ? "braces" : "no-braces");

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    /// <summary>The owner's preferences, or the defaults for a repository with no owner.</summary>
    internal static async Task<UserPreferences> PreferencesForAsync(IUserPreferencesService service, GitHubRepository repository) =>
        repository.UserId == UserId.Empty
            ? new UserPreferences()
            : await service.GetPreferencesAsync(repository.UserId) ?? new UserPreferences { UserId = repository.UserId };
}
