namespace PoRepoLineTracker.Shared.Models.Dtos;

public class DailyLineCountDto
{
    public DateTime Date { get; set; }
    public int TotalLines { get; set; }
    public int TotalLinesAdded { get; set; }
    public int TotalLinesDeleted { get; set; }
    public int TotalLinesChanged { get; set; }
    public Dictionary<string, int> LinesByFileType { get; set; } = new();
    public int CommitCount { get; set; }

    // The day's last snapshot split three ways. CodeLines equals TotalLines; CodeLines + CommentLines
    // + BlankLines is every physical line. All null when that snapshot predates the split (re-analyse).
    public int? CodeLines { get; set; }
    public int? CommentLines { get; set; }
    public int? BlankLines { get; set; }
}
