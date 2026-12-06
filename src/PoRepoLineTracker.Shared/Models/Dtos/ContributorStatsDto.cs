namespace PoRepoLineTracker.Shared.Models.Dtos;

public record ContributorStatsDto
{
    public string AuthorName { get; init; } = string.Empty;
    public string AuthorEmail { get; init; } = string.Empty;
    public int TotalCommits { get; init; }
    public int TotalLinesAdded { get; init; }
    public int TotalLinesRemoved { get; init; }
    public double PercentageOfTotalLines { get; init; }
    public List<DailyContributorStatsDto> DailyHistory { get; init; } = new();
}

public record DailyContributorStatsDto
{
    public DateTime Date { get; init; }
    public int LinesAdded { get; init; }
    public int Commits { get; init; }
}
