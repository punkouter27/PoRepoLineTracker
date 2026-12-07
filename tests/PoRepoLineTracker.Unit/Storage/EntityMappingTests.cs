using FluentAssertions;
using Microsoft.Extensions.Configuration;
using PoRepoLineTracker.Api.Extensions;

namespace PoRepoLineTracker.Unit;

public class EntityMappingTests
{
    [Fact]
    public void CommitLineCountEntity_roundTrips_domain_lineSplit_and_legacy_rows()
    {
        var domain = new CommitLineCount
        {
            Id = Guid.NewGuid(),
            RepositoryId = RepositoryId.New(),
            CommitSha = "abc123def",
            CommitDate = new DateTime(2025, 6, 15, 10, 30, 0, DateTimeKind.Unspecified),
            TotalLines = 500,
            LinesAdded = 100,
            LinesRemoved = 50,
            LinesByFileType = new Dictionary<string, int> { { ".cs", 300 }, { ".js", 200 } }
        };

        var entity = CommitLineCountEntity.FromDomainModel(domain);
        var roundTripped = entity.ToDomainModel();
        entity.CommitDate.Kind.Should().Be(DateTimeKind.Utc);
        roundTripped.Id.Should().Be(domain.Id);
        roundTripped.RepositoryId.Should().Be(domain.RepositoryId);
        roundTripped.CommitSha.Should().Be(domain.CommitSha);
        roundTripped.TotalLines.Should().Be(500);
        roundTripped.LinesAdded.Should().Be(100);
        roundTripped.LinesRemoved.Should().Be(50);
        roundTripped.LinesByFileType.Should().BeEquivalentTo(domain.LinesByFileType);
        new CommitLineCountEntity { LinesByFileTypeJson = "", PartitionKey = "pk", RowKey = "rk" }.ToDomainModel().LinesByFileType.Should().BeEmpty();

        var splitDomain = new CommitLineCount
        {
            RepositoryId = RepositoryId.New(),
            CommitSha = "split",
            TotalLines = 500,
            LinesByFileType = new Dictionary<string, int> { { ".cs", 500 } },
            CommentLines = 120,
            BlankLines = 80,
            CommentLinesByFileType = new Dictionary<string, int> { { ".cs", 120 } },
            BlankLinesByFileType = new Dictionary<string, int> { { ".cs", 80 } }
        };
        var splitRoundTrip = CommitLineCountEntity.FromDomainModel(splitDomain).ToDomainModel();
        splitRoundTrip.TotalLines.Should().Be(500);
        splitRoundTrip.CommentLines.Should().Be(120);
        splitRoundTrip.BlankLines.Should().Be(80);
        splitRoundTrip.CommentLinesByFileType.Should().BeEquivalentTo(splitDomain.CommentLinesByFileType);
        splitRoundTrip.BlankLinesByFileType.Should().BeEquivalentTo(splitDomain.BlankLinesByFileType);

        var old = new CommitLineCountEntity { PartitionKey = "pk", RowKey = "rk", TotalLines = 42, LinesByFileTypeJson = "{\".cs\":42}" }.ToDomainModel();
        old.TotalLines.Should().Be(42);
        old.CommentLines.Should().BeNull();
        old.BlankLines.Should().BeNull();
        old.CommentLinesByFileType.Should().BeNull();
        old.BlankLinesByFileType.Should().BeNull();

        var bare = CommitLineCountEntity.FromDomainModel(new CommitLineCount { RepositoryId = RepositoryId.New(), CommitSha = "x" });
        bare.CommentLines.Should().BeNull();
        bare.CommentLinesByFileTypeJson.Should().BeNull();
        bare.BlankLinesByFileTypeJson.Should().BeNull();
    }

    [Fact]
    public void Repository_and_UserPreferences_entities_roundTrip_correctly()
    {
        var domain = new GitHubRepository
        {
            Id = RepositoryId.New(),
            UserId = UserId.New(),
            Owner = "testowner",
            Name = "testrepo",
            CloneUrl = "https://github.com/testowner/testrepo.git",
            LastAnalyzedCommitDate = DateTime.SpecifyKind(new DateTime(2025, 3, 15), DateTimeKind.Utc)
        };
        var entity = GitHubRepositoryEntity.FromDomainModel(domain);
        var roundTripped = entity.ToDomainModel();
        roundTripped.Id.Should().Be(domain.Id);
        roundTripped.UserId.Should().Be(domain.UserId);
        roundTripped.Owner.Should().Be("testowner");
        roundTripped.Name.Should().Be("testrepo");
        roundTripped.CloneUrl.Should().Be(domain.CloneUrl);
        entity.RowKey.Should().Be("testowner_testrepo");
        entity.PartitionKey.Should().Be(domain.UserId.ToString());

        var empty = new UserPreferencesEntity { UserId = Guid.NewGuid(), FileExtensions = "", RowKey = Guid.NewGuid().ToString() };
        empty.ToDomainModel().FileExtensions.Should().BeEquivalentTo(UserPreferences.DefaultFileExtensions);
        empty.ToDomainModel().CountBraceOnlyLines.Should().BeTrue();

        var prefs = new UserPreferences { UserId = UserId.New(), FileExtensions = [".cs", ".js", ".py"], LastUpdated = DateTime.UtcNow };
        var prefEntity = new UserPreferencesEntity(prefs);
        prefEntity.FileExtensions.Should().Be(".cs,.js,.py");
        prefEntity.UserId.Should().Be(prefs.UserId.Value);
        prefEntity.ToDomainModel().FileExtensions.Should().BeEquivalentTo(prefs.FileExtensions);

        // The switch is gone: a legacy row that had it off still reads as counting brace lines.
        var legacyOff = new UserPreferencesEntity { UserId = Guid.NewGuid(), FileExtensions = ".cs", ExcludeBraceOnlyLines = true };
        legacyOff.ToDomainModel().CountBraceOnlyLines.Should().BeTrue();
    }

    [Fact]
    public void CreateTableServiceClient_requires_real_Azure_Table_Storage_and_refuses_emulators()
    {
        static IConfiguration Config(params (string Key, string Value)[] pairs) =>
            new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => (string?)p.Value)).Build();

        var actEmpty = () => InfrastructureServiceExtensions.CreateTableServiceClient(Config());
        actEmpty.Should().Throw<InvalidOperationException>();

        var actDevStorage = () => InfrastructureServiceExtensions.CreateTableServiceClient(
            Config(("AzureTableStorage:ConnectionString", "UseDevelopmentStorage=true")));
        actDevStorage.Should().Throw<InvalidOperationException>().WithMessage("*emulators*");

        var actLoopback = () => InfrastructureServiceExtensions.CreateTableServiceClient(
            Config(("AzureTableStorage:ServiceUrl", "http://127.0.0.1:10002/devstoreaccount1")));
        actLoopback.Should().Throw<InvalidOperationException>().WithMessage("*emulators*");

        var realClient = InfrastructureServiceExtensions.CreateTableServiceClient(
            Config(("AzureTableStorage:ServiceUrl", "https://stporepolinetracker2.table.core.windows.net/")));
        realClient.Uri.Host.Should().Be("stporepolinetracker2.table.core.windows.net");
    }
}
