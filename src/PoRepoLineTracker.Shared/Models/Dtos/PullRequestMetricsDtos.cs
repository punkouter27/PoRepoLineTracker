namespace PoRepoLineTracker.Shared.Models.Dtos;

/// <summary>
/// Pull-request flow for one repository over a window, read live from GitHub's GraphQL API with
/// the signed-in user's token. Sizes are additions + deletions; times are hours. A null median
/// means there was nothing to take it over (no merged PR, or none reviewed).
/// </summary>
public sealed class PullRequestMetricsDto
{
    public int Days { get; set; }
    public DateTime GeneratedUtc { get; set; }
    public bool IsPrivate { get; set; }

    /// <summary>PRs merged inside the window (capped; see <see cref="Truncated"/>).</summary>
    public int MergedCount { get; set; }

    /// <summary>True when the window held more merged PRs than the server reads (500); figures cover the newest.</summary>
    public bool Truncated { get; set; }

    public double? MedianSize { get; set; }
    public double? P90Size { get; set; }

    /// <summary>Over merged PRs that got a review from someone other than their author.</summary>
    public double? MedianHoursToFirstReview { get; set; }

    /// <summary>How many of the merged PRs had such a review.</summary>
    public int ReviewedCount { get; set; }

    public double? MedianHoursToMerge { get; set; }

    /// <summary>Every open PR, however many; <see cref="OpenPullRequests"/> lists the oldest.</summary>
    public int OpenCount { get; set; }

    /// <summary>Oldest first, at most ten.</summary>
    public List<OpenPullRequestDto> OpenPullRequests { get; set; } = [];

    /// <summary>Merged PRs per ISO week (Monday, UTC), oldest first, zero weeks included.</summary>
    public List<PullRequestWeekDto> Weekly { get; set; } = [];
}

public sealed class OpenPullRequestDto
{
    public int Number { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public bool IsDraft { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Age in days when the figures were computed.</summary>
    public double AgeDays { get; set; }
}

public sealed class PullRequestWeekDto
{
    public DateTime WeekStart { get; set; }
    public int Merged { get; set; }
}
