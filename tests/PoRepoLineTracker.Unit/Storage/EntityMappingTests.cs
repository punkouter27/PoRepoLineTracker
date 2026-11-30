using System.Text.Json;
using FluentAssertions;

namespace PoRepoLineTracker.Unit;

public class CommitLineCountEntityTests
{
    [Fact]
    public void FromDomainModel_ToDomainModel_RoundTripAndEmptyJson()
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

        var emptyEntity = new CommitLineCountEntity { LinesByFileTypeJson = "", PartitionKey = "pk", RowKey = "rk" };
        emptyEntity.ToDomainModel().LinesByFileType.Should().BeEmpty();
    }

    [Fact]
    public void LineSplit_RoundTrips_AndOldRowsWithoutTheColumnsReadAsNull()
    {
        var domain = new CommitLineCount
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

        var roundTripped = CommitLineCountEntity.FromDomainModel(domain).ToDomainModel();
        roundTripped.TotalLines.Should().Be(500, "TotalLines stays the code count");
        roundTripped.CommentLines.Should().Be(120);
        roundTripped.BlankLines.Should().Be(80);
        roundTripped.CommentLinesByFileType.Should().BeEquivalentTo(domain.CommentLinesByFileType);
        roundTripped.BlankLinesByFileType.Should().BeEquivalentTo(domain.BlankLinesByFileType);

        // A row written before the split: Table Storage hands back only the columns it has.
        var old = new CommitLineCountEntity
        {
            PartitionKey = "pk",
            RowKey = "rk",
            TotalLines = 42,
            LinesByFileTypeJson = "{\".cs\":42}"
        }.ToDomainModel();
        old.TotalLines.Should().Be(42);
        old.CommentLines.Should().BeNull();
        old.BlankLines.Should().BeNull();
        old.CommentLinesByFileType.Should().BeNull();
        old.BlankLinesByFileType.Should().BeNull();

        // And a domain object without the split writes no split columns (null, not "null" or 0).
        var entity = CommitLineCountEntity.FromDomainModel(new CommitLineCount { RepositoryId = RepositoryId.New(), CommitSha = "x" });
        entity.CommentLines.Should().BeNull();
        entity.CommentLinesByFileTypeJson.Should().BeNull();
        entity.BlankLinesByFileTypeJson.Should().BeNull();
    }
}

public class GitHubRepositoryEntityTests
{
    [Fact]
    public void FromDomainModel_ToDomainModel_RoundTripAndRowKey()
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
    }
}

public class UserPreferencesEntityTests
{
    [Fact]
    public void Preferences_RoundTripAndEmptyExtensionsDefaults()
    {
        var empty = new UserPreferencesEntity { UserId = Guid.NewGuid(), FileExtensions = "", RowKey = Guid.NewGuid().ToString() };
        empty.ToDomainModel().FileExtensions.Should().BeEquivalentTo(UserPreferences.DefaultFileExtensions);

        var prefs = new UserPreferences
        {
            UserId = UserId.New(),
            FileExtensions = new List<string> { ".cs", ".js", ".py" },
            LastUpdated = DateTime.UtcNow
        };

        var entity = new UserPreferencesEntity(prefs);
        entity.FileExtensions.Should().Be(".cs,.js,.py");
        entity.UserId.Should().Be(prefs.UserId.Value);
        entity.ToDomainModel().FileExtensions.Should().BeEquivalentTo(prefs.FileExtensions);

        // Brace-only lines: stored inverted, so a row from before the setting reads as "counted".
        empty.ToDomainModel().CountBraceOnlyLines.Should().BeTrue();
        entity.ExcludeBraceOnlyLines.Should().BeFalse();
        var off = new UserPreferencesEntity(prefs with { CountBraceOnlyLines = false });
        off.ExcludeBraceOnlyLines.Should().BeTrue();
        off.ToDomainModel().CountBraceOnlyLines.Should().BeFalse();
    }
}
