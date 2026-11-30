
namespace PoRepoLineTracker.Api.Storage;

/// <summary>
/// Service for managing user preferences.
/// </summary>
public interface IUserPreferencesService
{
    /// <summary>
    /// Gets preferences for a user. Returns default preferences if none exist.
    /// </summary>
    Task<UserPreferences> GetPreferencesAsync(UserId userId);

    /// <summary>
    /// Saves user preferences.
    /// </summary>
    Task SavePreferencesAsync(UserPreferences preferences);

    /// <summary>
    /// Gets file extensions for a specific user.
    /// </summary>
    Task<List<string>> GetFileExtensionsAsync(UserId userId);

    /// <summary>Deletes the user's stored preferences. No-op when there are none.</summary>
    Task DeletePreferencesAsync(UserId userId);

    /// <summary>
    /// Applies each step newer than the user's stored defaults version, once: its types are added
    /// to and removed from the saved list. Creates the row (from the current defaults) if there is
    /// none. False when every step was already applied.
    /// </summary>
    Task<bool> UpgradeDefaultsAsync(UserId userId, IReadOnlyList<DefaultsStep> steps);
}

/// <summary>One change to the default file types, applied once to lists saved before it.</summary>
public sealed record DefaultsStep(int Version, IReadOnlyList<string> Added, IReadOnlyList<string> Removed);
