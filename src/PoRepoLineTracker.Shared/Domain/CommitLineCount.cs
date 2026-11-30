namespace PoRepoLineTracker.Shared.Domain;

public class CommitLineCount
{
    public Guid Id { get; set; }
    public RepositoryId RepositoryId { get; set; }
    public string CommitSha { get; set; } = string.Empty;
    public DateTime CommitDate { get; set; }
    public int TotalLines { get; set; }
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
    public Dictionary<string, int> LinesByFileType { get; set; } = new(); // e.g., ".cs": 1000, ".js": 500

    // The code/comment/blank split. TotalLines and LinesByFileType stay the CODE lines (comment-only
    // and blank lines were always excluded); these carry the other two. Null on snapshots written
    // before the split existed — a full re-analysis rewrites them.
    public int? CommentLines { get; set; }
    public int? BlankLines { get; set; }
    public Dictionary<string, int>? CommentLinesByFileType { get; set; }
    public Dictionary<string, int>? BlankLinesByFileType { get; set; }

    /// <summary>
    /// The owner marked this commit as an import (a vendored library, an asset drop, code moved in
    /// from elsewhere): its lines stay in the repository's total, but it is left out of activity
    /// figures (lines added, contributors, punchcard, year in review). Stored apart from the
    /// commit row, so a re-analysis keeps it; set when commits are loaded.
    /// </summary>
    public bool IsImport { get; set; }

    /// <summary>Lines added as activity: zero for an <see cref="IsImport"/> commit.</summary>
    public int ActivityLinesAdded => IsImport ? 0 : LinesAdded;

    /// <summary>Lines removed as activity: zero for an <see cref="IsImport"/> commit.</summary>
    public int ActivityLinesRemoved => IsImport ? 0 : LinesRemoved;

    /// <summary>
    /// Author name from the commit.
    /// </summary>
    public string AuthorName { get; set; } = string.Empty;

    /// <summary>
    /// Author email from the commit.
    /// </summary>
    public string AuthorEmail { get; set; } = string.Empty;

    /// <summary>
    /// The grouping key used everywhere contributors are identified: falls back to
    /// <see cref="AuthorEmail"/> when the commit has no author name.
    /// </summary>
    public string AuthorDisplayName => string.IsNullOrEmpty(AuthorName) ? AuthorEmail : AuthorName;
}
