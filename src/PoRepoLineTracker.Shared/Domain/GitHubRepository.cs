using System.Text.Json.Serialization;

namespace PoRepoLineTracker.Shared.Domain;

/// <summary>
/// A tracked repository: the storage row's domain shape and also the API's wire shape (there is no
/// separate DTO). Server-only state carries <c>[JsonIgnore]</c>, so no response can hand it to a browser.
/// </summary>
public class GitHubRepository
{
    public RepositoryId Id { get; set; }

    /// <summary>
    /// The user who owns this repository tracking entry.
    /// Used to partition repositories by authenticated user.
    /// </summary>
    public UserId UserId { get; set; }

    public string Owner { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string CloneUrl { get; set; } = string.Empty;
    public DateTime? LastAnalyzedCommitDate { get; set; } // Nullable to avoid Azure Table Storage DateTime.MinValue issue
    [JsonIgnore] public string LocalPath { get; set; } = string.Empty;

    /// <summary>
    /// When the last analysis run finished, whether or not it succeeded. Distinct from
    /// <see cref="LastAnalyzedCommitDate"/>, which is the newest COMMIT's date and stays null for
    /// an empty repository or one that cannot be cloned — rows the startup resume sweep would
    /// otherwise retry on every restart.
    /// </summary>
    public DateTime? LastAnalysisAttemptUtc { get; set; }

    /// <summary>Why the last run failed; null when it succeeded or has not run.</summary>
    public string? LastAnalysisError { get; set; }

    /// <summary>
    /// When a run was queued that has not finished yet; null otherwise. Written before the job
    /// enters the in-memory queue and cleared after it ends, so a restart in between can see the
    /// job was lost and queue it again. Without it a re-analysis of an already-analysed repository
    /// died with the process: the startup sweep only looks for rows that were never attempted.
    /// </summary>
    [JsonIgnore] public DateTime? AnalysisQueuedUtc { get; set; }

    /// <summary>Whether the queued run is a full re-analysis, so a resumed job keeps that intent.</summary>
    [JsonIgnore] public bool QueuedFullReanalysis { get; set; }

    /// <summary>
    /// The owner's opt-in to the anonymous badge and share page. Off by default: those routes
    /// answer without a sign-in, so a repository's name and size are only published on request.
    /// </summary>
    public bool IsPublic { get; set; }

    /// <summary>GitHub's id for the push hook this app registered; null when there is none.</summary>
    public long? WebhookId { get; set; }

    /// <summary>
    /// The hook's HMAC secret, unique to this repository. Server-side only: never serialised, so
    /// no response that carries this type can hand it to a browser.
    /// </summary>
    [JsonIgnore]
    public string? WebhookSecret { get; set; }

    /// <summary>
    /// The <see cref="Owner"/> of a repository uploaded as a zip rather than cloned from GitHub.
    /// The underscore is the point: GitHub logins cannot contain one, so no GitHub repository can
    /// collide with an upload's <c>Owner_Name</c> row key, and the value doubles as the marker.
    /// </summary>
    public const string UploadOwner = "zip_upload";

    /// <summary>
    /// Uploaded from a zip: there is nothing on GitHub to clone, pull, hook or link to. Derived
    /// from <see cref="Owner"/>, so it needs no column of its own and both ends agree on it.
    /// </summary>
    [JsonIgnore] public bool IsUpload => Owner == UploadOwner;

    /// <summary>
    /// The only clone URL the server uses: built from owner/name, never accepted from a caller.
    /// The user's token is embedded in whatever URL git is handed, so a caller-supplied URL sent
    /// that token to a host of the caller's choosing. Validate owner/name
    /// (<c>RepositoryValidators.IsGitHubName</c>) before handing the result to git.
    /// </summary>
    public static string CloneUrlFor(string owner, string name) => $"https://github.com/{owner}/{name}.git";

    /// <summary>
    /// The clone's directory under the clone root, derived from the id alone so analysis can
    /// re-clone after an ephemeral-filesystem restart and delete can find it without the row.
    /// </summary>
    public static string CloneDirectoryName(RepositoryId id) => $"repo_{id}";
}
