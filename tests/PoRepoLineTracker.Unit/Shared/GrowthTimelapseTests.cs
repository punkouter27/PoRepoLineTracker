using FluentAssertions;
using PoRepoLineTracker.Client.Features.Charts;
using PoRepoLineTracker.Shared.Models.Dtos;

namespace PoRepoLineTracker.Unit.Shared;

public class GrowthTimelapseTests
{
    private static RepositoryLineCountHistoryDto Repo(string name, params DateTime[] days) => new()
    {
        RepositoryId = RepositoryId.New(),
        RepositoryName = name,
        DailyLineCounts = [.. days.Select((d, i) => new DailyLineCountDto { Date = d, TotalLines = 100 * (i + 1) })]
    };

    [Fact]
    public void Reveal_keeps_points_up_to_and_including_the_day_and_drops_series_not_started_yet()
    {
        var early = Repo("early", new DateTime(2026, 1, 1), new DateTime(2026, 1, 5, 18, 0, 0), new DateTime(2026, 1, 9));
        var late = Repo("late", new DateTime(2026, 1, 8));

        var shown = AllReposComparisonChart.Reveal([early, late], new DateTime(2026, 1, 5));

        shown.Should().ContainSingle().Which.RepositoryName.Should().Be("early");
        shown[0].DailyLineCounts.Select(d => d.TotalLines).Should().Equal(100, 200); // the 18:00 point is still 5 January
        early.DailyLineCounts.Should().HaveCount(3, "the page's history is not mutated");
    }

    [Theory]
    [InlineData(1200, 1, false, 10)]   // 120 ticks cover the range at 1x
    [InlineData(1200, 4, false, 40)]
    [InlineData(30, 1, false, 1)]      // never less than a day a tick
    [InlineData(365, 1, true, 46)]     // reduced motion: an eighth of the range per step
    [InlineData(365, 2, true, 92)]
    public void PlaybackStep_scales_with_speed_and_is_coarse_under_reduced_motion(int range, int speed, bool reduced, double expected) =>
        AllReposComparisonChart.PlaybackStep(range, speed, reduced).Should().Be(expected);
}
