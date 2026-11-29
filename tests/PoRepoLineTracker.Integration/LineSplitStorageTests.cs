using Azure.Data.Tables;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace PoRepoLineTracker.Integration;

/// <summary>
/// The code/comment/blank split against real Table Storage: a row written before the split
/// existed (no such columns) must come back through the history endpoint's query as null, not 0,
/// and a new row must round-trip all three numbers.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class LineSplitStorageTests
{
    [Fact]
    public async Task LineHistory_ReportsSplitForNewRows_AndNullForRowsWrittenBeforeIt()
    {
        // Without Docker the tier runs on substitutes (AzuriteFixture prints why); there is no
        // real table to read an old-shape row back from, so there is nothing to check here.
        if (AzuriteState.ConnectionString is not { } connectionString) return;

        var commitTable = "LineSplit" + Guid.NewGuid().ToString("N")[..12];
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ConfigKeys.AzureTableStorage.RepositoryTableName] = "LineSplitRepos" + Guid.NewGuid().ToString("N")[..12],
            [ConfigKeys.AzureTableStorage.CommitLineCountTableName] = commitTable
        }).Build();
        var tables = new TableServiceClient(connectionString);
        using var sut = new RepositoryDataService(tables, configuration, NullLogger<RepositoryDataService>.Instance);

        var repositoryId = RepositoryId.New();
        var today = DateTime.UtcNow.Date;

        // New row: written through the app's own path.
        await sut.AddCommitLineCountAsync(new CommitLineCount
        {
            Id = Guid.NewGuid(),
            RepositoryId = repositoryId,
            CommitSha = "new",
            CommitDate = today.AddHours(1),
            TotalLines = 100,
            LinesByFileType = new() { [".cs"] = 100 },
            CommentLines = 30,
            BlankLines = 20,
            CommentLinesByFileType = new() { [".cs"] = 30 },
            BlankLinesByFileType = new() { [".cs"] = 20 }
        });

        // Old row: only the columns that existed before the split.
        await tables.GetTableClient(commitTable).AddEntityAsync(new TableEntity(repositoryId.ToString(), "old")
        {
            ["Id"] = Guid.NewGuid(),
            ["RepositoryId"] = repositoryId.Value,
            ["CommitSha"] = "old",
            ["CommitDate"] = DateTime.SpecifyKind(today.AddDays(-1).AddHours(1), DateTimeKind.Utc),
            ["TotalLines"] = 80,
            ["LinesAdded"] = 0,
            ["LinesRemoved"] = 0,
            ["LinesByFileTypeJson"] = "{\".cs\":80}",
            ["AuthorName"] = "a",
            ["AuthorEmail"] = "a@example.com"
        });

        var history = (await sut.GetLineCountHistoryAsync(repositoryId, 30)).OrderBy(d => d.Date).ToList();

        history.Should().HaveCount(2);
        history[0].TotalLines.Should().Be(80);
        history[0].CodeLines.Should().BeNull();
        history[0].CommentLines.Should().BeNull();
        history[0].BlankLines.Should().BeNull();

        history[1].TotalLines.Should().Be(100);
        history[1].CodeLines.Should().Be(100);
        history[1].CommentLines.Should().Be(30);
        history[1].BlankLines.Should().Be(20);

        var stored = (await sut.GetCommitLineCountsByRepositoryIdAsync(repositoryId)).Single(c => c.CommitSha == "new");
        stored.BlankLinesByFileType.Should().BeEquivalentTo(new Dictionary<string, int> { [".cs"] = 20 });
    }
}
