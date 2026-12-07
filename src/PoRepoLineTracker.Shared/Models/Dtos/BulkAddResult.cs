using PoRepoLineTracker.Shared.Domain;

namespace PoRepoLineTracker.Shared.Models.Dtos;

/// <summary>
/// Returned by the bulk-add endpoint so the caller can show distinct banners
/// for newly added vs. already-tracked repositories.
/// </summary>
public class BulkAddResult
{
    public List<GitHubRepository> Added { get; init; } = [];
    public List<GitHubRepository> AlreadyTracked { get; init; } = [];
}

/// <summary>Returned by <c>POST /api/repositories/upload</c>.</summary>
public sealed class UploadRepositoryResult
{
    public GitHubRepository Repository { get; init; } = new();

    /// <summary>True: the zip carried a <c>.git</c> folder and its whole history was imported.
    /// False: plain source, recorded as one snapshot commit.</summary>
    public bool HasHistory { get; init; }

    /// <summary>True when an upload of the same name already existed and this one replaced
    /// (history) or extended (snapshot) it.</summary>
    public bool Updated { get; init; }
}

/// <summary>Returned by <c>POST /api/repositories/reanalyze-all</c>: how many repositories were queued.</summary>
public sealed class ReanalyzeAllResult
{
    public int Queued { get; init; }
}
