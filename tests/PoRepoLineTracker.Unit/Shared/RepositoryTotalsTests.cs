using FluentAssertions;

namespace PoRepoLineTracker.Unit;

public class RepositoryTotalsTests
{
    private static readonly DateTime Day0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static CommitLineCount At(int day, int totalLines) => new()
    {
        Id = Guid.NewGuid(),
        CommitDate = Day0.AddDays(day),
        TotalLines = totalLines
    };

    [Fact]
    public void RepositoryTotals_computes_latest_as_of_and_net_change_snapshots()
    {
        RepositoryTotals.LatestTotalLines([At(0, 100), At(1, 250), At(2, 400)]).Should().Be(400);
        RepositoryTotals.LatestTotalLines([At(1, 5_000), At(2, 1_200), At(0, 3_000)]).Should().Be(1_200);
        RepositoryTotals.LatestTotalLines([At(-900, 7_500)]).Should().Be(7_500);

        var commits = new[] { At(0, 100), At(5, 500), At(10, 900) };
        RepositoryTotals.TotalLinesAsOf(commits, Day0.AddDays(7)).Should().Be(500);
        RepositoryTotals.TotalLinesAsOf(commits, Day0.AddDays(5)).Should().Be(500);
        RepositoryTotals.TotalLinesAsOf([At(10, 900), At(20, 1_500)], Day0).Should().Be(0);

        RepositoryTotals.LatestTotalLines(null).Should().Be(0);
        RepositoryTotals.LatestTotalLines([]).Should().Be(0);
        RepositoryTotals.TotalLinesAsOf(null, Day0).Should().Be(0);
        RepositoryTotals.TotalLinesAsOf([], Day0).Should().Be(0);

        var netCommits = new[] { At(0, 1_000), At(5, 1_100), At(10, 1_450) };
        (RepositoryTotals.LatestTotalLines(netCommits) - RepositoryTotals.TotalLinesAsOf(netCommits, Day0.AddDays(3))).Should().Be(450);
    }
}
