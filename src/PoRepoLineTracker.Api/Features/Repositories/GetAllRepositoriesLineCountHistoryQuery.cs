using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace PoRepoLineTracker.Api.Features.Repositories;

public record GetAllRepositoriesLineCountHistoryQuery(int Days, UserId UserId);

public class GetAllRepositoriesLineCountHistoryQueryHandler
{
    private readonly IRepositoryDataService _repositoryDataService;

    public GetAllRepositoriesLineCountHistoryQueryHandler(IRepositoryDataService repositoryDataService)
    {
        _repositoryDataService = repositoryDataService;
    }

    public async Task<IEnumerable<RepositoryLineCountHistoryDto>> Handle(GetAllRepositoriesLineCountHistoryQuery request, CancellationToken cancellationToken = default)
    {
        var results = await _repositoryDataService.GetAllRepositoriesWithCommitsAsync(request.UserId);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-request.Days);

        return results.Select(r =>
        {
            var dailyLineCounts = r.Commits
                .Where(clc => clc.CommitDate >= cutoff)
                .GroupBy(clc => clc.CommitDate.Date)
                .Select(g => new DailyLineCountDto
                {
                    Date = g.Key,
                    // TotalLines is a per-commit snapshot; use the last commit of the day
                    TotalLines = g.MaxBy(clc => clc.CommitDate)!.TotalLines,
                    TotalLinesAdded = g.Sum(clc => clc.ActivityLinesAdded),
                    TotalLinesDeleted = g.Sum(clc => clc.ActivityLinesRemoved),
                    TotalLinesChanged = g.Sum(clc => clc.ActivityLinesAdded + clc.ActivityLinesRemoved)
                })
                .OrderBy(dlc => dlc.Date)
                .ToList();

            return new RepositoryLineCountHistoryDto
            {
                RepositoryId = r.Repository.Id,
                RepositoryName = r.Repository.Name,
                Owner = r.Repository.Owner,
                // From the UNFILTERED commit list, on purpose. The series above is windowed
                // because that is what a chart wants; the current size is not, because a
                // repository whose last commit predates the window still has its code. Deriving
                // this from the last point of the series is what made the Repositories page and
                // Insights print different numbers under the same label.
                TotalLines = RepositoryTotals.LatestTotalLines(r.Commits),
                DailyLineCounts = dailyLineCounts
            };
        });
    }
}
