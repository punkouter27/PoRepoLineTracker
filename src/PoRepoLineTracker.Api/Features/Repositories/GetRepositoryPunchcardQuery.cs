namespace PoRepoLineTracker.Api.Features.Repositories;

public record GetRepositoryPunchcardQuery(RepositoryId RepositoryId, int Days = 365);

public class GetRepositoryPunchcardQueryHandler
{
    private readonly IRepositoryDataService _repositoryDataService;
    private readonly ILogger<GetRepositoryPunchcardQueryHandler> _logger;

    public GetRepositoryPunchcardQueryHandler(
        IRepositoryDataService repositoryDataService,
        ILogger<GetRepositoryPunchcardQueryHandler> logger)
    {
        _repositoryDataService = repositoryDataService;
        _logger = logger;
    }

    public async Task<List<PunchcardItemDto>> Handle(GetRepositoryPunchcardQuery request, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Getting commit punchcard for repository {RepositoryId} for last {Days} days",
            request.RepositoryId, request.Days);

        var commits = await _repositoryDataService.GetCommitLineCountsByRepositoryIdAsync(request.RepositoryId);
        var cutoffDate = DateTime.UtcNow.AddDays(-request.Days);

        return AggregatePunchcard(commits.Where(c => c.CommitDate >= cutoffDate));
    }

    public static List<PunchcardItemDto> AggregatePunchcard(IEnumerable<CommitLineCount> commits)
    {
        // 7 days x 24 hours grid
        var grid = new (int Commits, int Added, int Removed)[7, 24];

        foreach (var c in commits)
        {
            ref var cell = ref grid[(int)c.CommitDate.DayOfWeek, c.CommitDate.Hour];
            cell.Commits++;
            cell.Added += c.ActivityLinesAdded;
            cell.Removed += c.ActivityLinesRemoved;
        }

        var results = new List<PunchcardItemDto>(168);
        for (int day = 0; day < 7; day++)
        {
            for (int hour = 0; hour < 24; hour++)
            {
                var (count, added, removed) = grid[day, hour];
                results.Add(new PunchcardItemDto
                {
                    DayOfWeek = day,
                    HourOfDay = hour,
                    CommitCount = count,
                    LinesAdded = added,
                    LinesRemoved = removed
                });
            }
        }

        return results;
    }
}

