namespace PoRepoLineTracker.Shared.Models.Dtos;

public class CommitStatsDto
{
    public string Sha { get; set; } = string.Empty;
    public DateTime CommitDate { get; set; }
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
    public string AuthorName { get; set; } = string.Empty;
    public string AuthorEmail { get; set; } = string.Empty;
}
