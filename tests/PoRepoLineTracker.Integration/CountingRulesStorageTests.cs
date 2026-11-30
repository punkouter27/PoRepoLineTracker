using Azure.Data.Tables;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace PoRepoLineTracker.Integration;

/// <summary>
/// Storage behind the counting-accuracy changes, against real Table Storage: a commit's import
/// mark must outlive the full re-analysis that rewrites its row, and the defaults upgrade must
/// apply each pending step once, on top of what the user chose since.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class CountingRulesStorageTests
{
    private static IConfiguration Tables(string suffix) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        [ConfigKeys.AzureTableStorage.RepositoryTableName] = "RulesRepos" + suffix,
        [ConfigKeys.AzureTableStorage.CommitLineCountTableName] = "RulesCommits" + suffix,
        [ConfigKeys.AzureTableStorage.UserPreferencesTableName] = "RulesPrefs" + suffix
    }).Build();

    [Fact]
    public async Task ImportMark_SurvivesReanalysis_AndCanBeCleared()
    {
        // Without Docker the tier runs on substitutes (AzuriteFixture prints why).
        if (AzuriteState.ConnectionString is not { } connectionString) return;

        using var sut = new RepositoryDataService(new TableServiceClient(connectionString),
            Tables(Guid.NewGuid().ToString("N")[..12]), NullLogger<RepositoryDataService>.Instance);
        var repositoryId = RepositoryId.New();
        var sha = new string('a', 40);
        var commit = new CommitLineCount
        {
            Id = Guid.NewGuid(),
            RepositoryId = repositoryId,
            CommitSha = sha,
            CommitDate = DateTime.UtcNow,
            TotalLines = 5_000,
            LinesAdded = 5_000
        };

        await sut.AddCommitLineCountAsync(commit);
        await sut.SetImportMarkAsync(repositoryId, sha, true);

        var marked = (await sut.GetCommitLineCountsByRepositoryIdAsync(repositoryId)).Single();
        marked.IsImport.Should().BeTrue();
        marked.ActivityLinesAdded.Should().Be(0);
        marked.LinesAdded.Should().Be(5_000, "the raw figure stays, so the outliers list can still show it");

        // A full re-analysis deletes the commit rows and writes them again: the mark is not among them.
        await sut.DeleteCommitLineCountsForRepositoryAsync(repositoryId);
        await sut.AddCommitLineCountAsync(commit);
        (await sut.GetCommitLineCountsByRepositoryIdAsync(repositoryId)).Single().IsImport.Should().BeTrue();

        await sut.SetImportMarkAsync(repositoryId, sha, false);
        await sut.SetImportMarkAsync(repositoryId, sha, false); // clearing twice is not an error
        (await sut.GetCommitLineCountsByRepositoryIdAsync(repositoryId)).Single().IsImport.Should().BeFalse();
    }

    [Fact]
    public async Task UpgradeDefaults_AppliesPendingStepsOnce_OnTopOfTheUsersChoices()
    {
        if (AzuriteState.ConnectionString is not { } connectionString) return;

        var tables = new TableServiceClient(connectionString);
        var configuration = Tables(Guid.NewGuid().ToString("N")[..12]);
        var sut = new UserPreferencesService(tables, configuration, NullLogger<UserPreferencesService>.Instance);
        IReadOnlyList<DefaultsStep> steps =
        [
            new(1, [".cpp"], []),
            new(2, [".shader"], [".csproj"]),
        ];

        // A user at v1 who removed .cpp afterwards, and still has .csproj from the old defaults.
        var userId = UserId.New();
        var table = tables.GetTableClient(configuration[ConfigKeys.AzureTableStorage.UserPreferencesTableName]);
        await table.CreateIfNotExistsAsync();
        await table.UpsertEntityAsync(new UserPreferencesEntity(new UserPreferences
        {
            UserId = userId,
            FileExtensions = [".cs", ".csproj"],
            LastUpdated = DateTime.UtcNow
        })
        { DefaultsVersion = 1 });

        (await sut.UpgradeDefaultsAsync(userId, steps)).Should().BeTrue();
        var upgraded = await sut.GetPreferencesAsync(userId);
        upgraded.FileExtensions.Should().BeEquivalentTo([".cs", ".shader"], "v1 is not re-applied, so .cpp stays removed");

        (await sut.UpgradeDefaultsAsync(userId, steps)).Should().BeFalse("each step applies once");

        // No row yet: the current defaults already include every step.
        var fresh = UserId.New();
        (await sut.UpgradeDefaultsAsync(fresh, steps)).Should().BeTrue();
        (await sut.GetPreferencesAsync(fresh)).FileExtensions.Should().BeEquivalentTo(UserPreferences.DefaultFileExtensions);
    }
}
