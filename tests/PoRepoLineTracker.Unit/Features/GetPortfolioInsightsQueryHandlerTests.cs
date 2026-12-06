using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PoRepoLineTracker.Api.Features.Insights;

namespace PoRepoLineTracker.Unit;

/// <summary>
/// Portfolio Insights dashboard arithmetic: totals, lifetime trend, movers, language mix/drift, and streaks.
/// </summary>
public class GetPortfolioInsightsQueryHandlerTests
{
    private readonly IRepositoryDataService _dataService = Substitute.For<IRepositoryDataService>();
    private readonly GetPortfolioInsightsQueryHandler _sut;
    private readonly UserId _userId = UserId.New();

    private static readonly DateTime Today = DateTime.UtcNow.Date;

    public GetPortfolioInsightsQueryHandlerTests()
    {
        _sut = new GetPortfolioInsightsQueryHandler(
            _dataService, Substitute.For<ILogger<GetPortfolioInsightsQueryHandler>>());
    }

    private GitHubRepository GivenRepository(string owner, string name, params CommitLineCount[] commits)
    {
        var repo = new GitHubRepository
        {
            Id = RepositoryId.New(),
            UserId = _userId,
            Owner = owner,
            Name = name,
            LastAnalyzedCommitDate = commits.Length > 0 ? commits.Max(c => c.CommitDate) : null
        };

        foreach (var commit in commits) commit.RepositoryId = repo.Id;
        _dataService.GetCommitLineCountsByRepositoryIdAsync(repo.Id).Returns(commits.ToList());
        return repo;
    }

    private void GivenRepositories(params GitHubRepository[] repositories)
    {
        _dataService.GetAllRepositoriesAsync(_userId).Returns(repositories.ToList());
        var pairs = repositories
            .Select(repo => (
                Repository: repo,
                Commits: (IReadOnlyList<CommitLineCount>)_dataService
                    .GetCommitLineCountsByRepositoryIdAsync(repo.Id)
                    .GetAwaiter()
                    .GetResult()
                    .OrderBy(c => c.CommitDate)
                    .ToList()))
            .ToList();

        _dataService.GetAllRepositoriesWithCommitsAsync(_userId).Returns(pairs);
    }

    private static CommitLineCount Commit(
        int daysAgo,
        int totalLines,
        int linesAdded = 0,
        int linesRemoved = 0,
        Dictionary<string, int>? byFileType = null) => new()
        {
            Id = Guid.NewGuid(),
            CommitSha = Guid.NewGuid().ToString("N")[..7],
            CommitDate = Today.AddDays(-daysAgo),
            TotalLines = totalLines,
            LinesAdded = linesAdded,
            LinesRemoved = linesRemoved,
            LinesByFileType = byFileType ?? []
        };

    private Task<PortfolioInsightsDto> WhenQueried() =>
        _sut.Handle(new GetPortfolioInsightsQuery(_userId), CancellationToken.None);

    [Fact]
    public async Task Totals_lifetime_and_trend_dates_compute_snapshots_and_ranges()
    {
        GivenRepositories();
        var empty = await WhenQueried();
        empty.RepositoryCount.Should().Be(0);
        empty.TotalLines.Should().Be(0);
        empty.Movers.Should().BeEmpty();
        empty.LanguageMix.Should().BeEmpty();
        empty.Activity.Should().BeEmpty();

        GivenRepositories(
            GivenRepository("acme", "api",
                Commit(daysAgo: 10, totalLines: 400),
                Commit(daysAgo: 5, totalLines: 700),
                Commit(daysAgo: 1, totalLines: 1_000)),
            GivenRepository("acme", "archived", Commit(daysAgo: 800, totalLines: 5_000)),
            GivenRepository("acme", "never-analyzed"));

        var snapshotInsights = await WhenQueried();
        snapshotInsights.TotalLines.Should().Be(6_000);
        snapshotInsights.RepositoryCount.Should().Be(3);
        snapshotInsights.AnalyzedCount.Should().Be(2);

        GivenRepositories(
            GivenRepository("acme", "api",
                Commit(daysAgo: 900, totalLines: 1_000, linesAdded: 1_000),
                Commit(daysAgo: 20, totalLines: 1_400, linesAdded: 500, linesRemoved: 100),
                Commit(daysAgo: 2, totalLines: 1_500, linesAdded: 150, linesRemoved: 50)),
            GivenRepository("acme", "web",
                Commit(daysAgo: 10, totalLines: 300, linesAdded: 300)));

        var lifetime = await WhenQueried();
        lifetime.CommitsAllTime.Should().Be(4);
        lifetime.LinesAddedAllTime.Should().Be(1_950);
        lifetime.LinesRemovedAllTime.Should().Be(150);
        lifetime.ActiveDaysAllTime.Should().Be(4);
        lifetime.FirstCommitDate.Should().Be(Today.AddDays(-900));
        lifetime.Commits30Days.Should().Be(3);
        lifetime.TrendLine.First().Date.Should().Be(Today.AddDays(-900));
        lifetime.TrendLine.Last().Date.Should().Be(Today);
        lifetime.TrendLine.First().TotalLines.Should().Be(1_000);
        lifetime.TrendLine.Last().TotalLines.Should().Be(1_800);
        lifetime.TrendLine.Should().HaveCountLessThanOrEqualTo(36);

        GetPortfolioInsightsQueryHandler.TrendDates(Today, Today).Should().Equal(Today);
        GetPortfolioInsightsQueryHandler.TrendDates(Today.AddMonths(-6), Today).Should().HaveCount(7);
        var decade = GetPortfolioInsightsQueryHandler.TrendDates(Today.AddYears(-10), Today);
        decade.Should().HaveCount(36).And.BeInAscendingOrder().And.OnlyHaveUniqueItems();
        decade[0].Should().Be(Today.AddYears(-10));
        decade[^1].Should().Be(Today);
    }

    [Fact]
    public async Task Movers_language_mix_and_language_drift_rank_accurately()
    {
        GivenRepositories(
            GivenRepository("acme", "shrinking",
                Commit(daysAgo: 40, totalLines: 1_000),
                Commit(daysAgo: 1, totalLines: 400)),
            GivenRepository("acme", "growing",
                Commit(daysAgo: 40, totalLines: 100),
                Commit(daysAgo: 1, totalLines: 900)),
            GivenRepository("acme", "empty"));

        var movers = await WhenQueried();
        movers.Movers.Should().HaveCount(2);
        movers.Movers[0].Name.Should().Be("growing");
        movers.Movers[0].NetChange30Days.Should().Be(800);
        movers.Movers[^1].Name.Should().Be("shrinking");
        movers.Movers[^1].NetChange30Days.Should().Be(-600);

        GivenRepositories(GivenRepository("acme", "api",
            Commit(daysAgo: 10, totalLines: 500, byFileType: new Dictionary<string, int> { [".js"] = 500 }),
            Commit(daysAgo: 1, totalLines: 1_000, byFileType: new Dictionary<string, int> { [".cs"] = 750, [".razor"] = 250 })));

        var mix = await WhenQueried();
        mix.LanguageMix.Select(l => l.Extension).Should().ContainInOrder(".cs", ".razor");
        mix.LanguageMix.Should().NotContain(l => l.Extension == ".js");
        mix.LanguageMix.Sum(l => l.Percentage).Should().BeApproximately(100, 0.1);
        mix.LanguageMix[0].Lines.Should().Be(750);

        var byFileType = Enumerable.Range(1, 12).ToDictionary(i => $".ext{i:00}", i => 100 - i);
        GivenRepositories(GivenRepository("acme", "api12",
            Commit(daysAgo: 1, totalLines: byFileType.Values.Sum(), byFileType: byFileType)));
        var topEight = await WhenQueried();
        topEight.LanguageMix.Should().HaveCount(9);
        topEight.LanguageMix[^1].Extension.Should().Be("Other");
        topEight.LanguageMix.Sum(l => l.Percentage).Should().BeApproximately(100, 0.2);

        GivenRepositories(GivenRepository("acme", "api",
            Commit(daysAgo: 400, totalLines: 400, byFileType: new Dictionary<string, int> { [".js"] = 400 }),
            Commit(daysAgo: 1, totalLines: 2_000, byFileType: new Dictionary<string, int> { [".cs"] = 1_500, [".js"] = 500 })));
        var drift = await WhenQueried();
        var js = drift.LanguageDrift.Single(d => d.Extension == ".js");
        js.EndLines.Should().BeGreaterThan(js.StartLines);
        js.PercentDelta.Should().BeNegative();
        drift.LanguageDrift[0].Extension.Should().Be(".cs");
        drift.RisingLanguage.Should().Be(".cs");
        drift.FadingLanguage.Should().Be(".js");

        GivenRepositories(GivenRepository("acme", "new",
            Commit(daysAgo: 1, totalLines: 900, byFileType: new Dictionary<string, int> { [".cs"] = 600, [".js"] = 300 })));
        var young = await WhenQueried();
        young.LanguageDrift.Should().BeEmpty();
        young.RisingLanguage.Should().BeNull();
        young.FadingLanguage.Should().BeNull();

        GivenRepositories(GivenRepository("acme", "steady",
            Commit(daysAgo: 400, totalLines: 1_000, byFileType: new Dictionary<string, int> { [".cs"] = 700, [".razor"] = 300 }),
            Commit(daysAgo: 1, totalLines: 3_000, byFileType: new Dictionary<string, int> { [".cs"] = 2_100, [".razor"] = 900 })));
        (await WhenQueried()).LanguageDrift.Should().BeEmpty();
    }

    [Fact]
    public async Task StreaksAndActivity_CalculatesRunsAndIncludesZeroCommitDays()
    {
        GivenRepositories(GivenRepository("acme", "missed",
            Commit(daysAgo: 5, totalLines: 100),
            Commit(daysAgo: 4, totalLines: 200)));
        (await WhenQueried()).CurrentStreakDays.Should().Be(0);

        GivenRepositories(GivenRepository("acme", "api",
            Commit(daysAgo: 203, totalLines: 10),
            Commit(daysAgo: 202, totalLines: 20),
            Commit(daysAgo: 201, totalLines: 30),
            Commit(daysAgo: 200, totalLines: 40),
            Commit(daysAgo: 2, totalLines: 50),
            Commit(daysAgo: 1, totalLines: 60)));

        var streaks = await WhenQueried();
        streaks.LongestStreakDays.Should().Be(4);
        streaks.CurrentStreakDays.Should().Be(2);
        streaks.Activity.Should().HaveCount(365);

        GivenRepositories(GivenRepository("acme", "api2",
            Commit(daysAgo: 400, totalLines: 50, linesAdded: 50),
            Commit(daysAgo: 45, totalLines: 100, linesAdded: 50),
            Commit(daysAgo: 3, totalLines: 150, linesAdded: 25),
            Commit(daysAgo: 3, totalLines: 175, linesAdded: 15),
            Commit(daysAgo: 1, totalLines: 235, linesAdded: 60)));

        var activity = await WhenQueried();
        activity.Activity.Should().HaveCount(401);
        activity.Activity.Select(a => a.Date).Should().BeInAscendingOrder();
        activity.Activity.Should().OnlyHaveUniqueItems(a => a.Date);
        activity.Activity.Count(a => a.Commits > 0).Should().Be(4);
        activity.LongestStreakDays.Should().Be(1);
        activity.ActiveDaysAllTime.Should().Be(4);
        activity.Activity.Single(a => a.Date == Today.AddDays(-1)).LinesAdded.Should().Be(60);
        activity.Commits30Days.Should().Be(3);
        activity.ActiveDays30.Should().Be(2);
        activity.LinesAdded30Days.Should().Be(100);
    }
}
