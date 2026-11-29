namespace PoRepoLineTracker.Shared.Models.Dtos;

/// <summary>
/// Change coupling: files that keep changing in the same commits. Nodes are the most changed
/// files still at HEAD; an edge joins two files that changed together, weighted by how many
/// commits did so.
/// </summary>
public sealed class CoChangeGraphDto
{
    /// <summary>False when the server has no clone to read, or the repository is not analysed yet.</summary>
    public bool HasClone { get; set; }

    /// <summary>The newest analysed commit (full SHA).</summary>
    public string CommitSha { get; set; } = string.Empty;

    /// <summary>Commits read from history.</summary>
    public int CommitsScanned { get; set; }

    /// <summary>Commits left out of the edges because they touched too many files (mass renames, reformatting).</summary>
    public int CommitsSkipped { get; set; }

    public List<CoChangeNodeDto> Nodes { get; set; } = [];

    /// <summary>Heaviest first. <see cref="CoChangeEdgeDto.Source"/> and <see cref="CoChangeEdgeDto.Target"/> index <see cref="Nodes"/>.</summary>
    public List<CoChangeEdgeDto> Edges { get; set; } = [];
}

public sealed class CoChangeNodeDto
{
    /// <summary>Repository-relative, forward-slashed.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Top-level directory, or empty for a file at the root.</summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>Commits that touched this file.</summary>
    public int Changes { get; set; }
}

public sealed class CoChangeEdgeDto
{
    public int Source { get; set; }
    public int Target { get; set; }

    /// <summary>Commits that changed both files.</summary>
    public int Weight { get; set; }
}
