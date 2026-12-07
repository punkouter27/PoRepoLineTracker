using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace PoRepoLineTracker.Unit;

public class AnalyzeRepositoryCommitsCommandHandlerTests
{
    private readonly IGitHubService _gitHubService = Substitute.For<IGitHubService>();
    private readonly IRepositoryDataService _dataService = Substitute.For<IRepositoryDataService>();
    private readonly IUserService _userService = Substitute.For<IUserService>();
    private readonly IUserPreferencesService _prefsService = Substitute.For<IUserPreferencesService>();
    private readonly IAnalysisProgressService _progressService = Substitute.For<IAnalysisProgressService>();
    private readonly ILogger<AnalyzeRepositoryCommitsCommandHandler> _logger = Substitute.For<ILogger<AnalyzeRepositoryCommitsCommandHandler>>();
    private readonly AnalyzeRepositoryCommitsCommandHandler _sut;

    public AnalyzeRepositoryCommitsCommandHandlerTests()
    {
        _sut = new AnalyzeRepositoryCommitsCommandHandler(
            _gitHubService, _dataService,
            _userService, _prefsService, _progressService, _logger);
    }

    private void GivenStoredCommits(RepositoryId repositoryId, params CommitLineCount[] commits) =>
        _dataService.GetCommitLineCountsByRepositoryIdAsync(repositoryId).Returns(commits.ToList());

    private static CommitLineCount StoredCommit(string sha, int linesAdded = 0, int linesRemoved = 0) => new()
    {
        Id = Guid.NewGuid(),
        CommitSha = sha,
        CommitDate = DateTime.UtcNow,
        LinesAdded = linesAdded,
        LinesRemoved = linesRemoved
    };

    [Fact]
    public async Task Handle_reads_an_upload_in_place_and_never_goes_to_github()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var sut = new AnalyzeRepositoryCommitsCommandHandler(gitHub, _dataService, _userService, _prefsService, _progressService, _logger);
        gitHub.ResolveRepositoryPath(Arg.Any<string>()).Returns(c => "/clones/" + c.Arg<string>());
        gitHub.GetCommitStatsAsync(Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<Action<int, int>?>()).Returns(Enumerable.Empty<CommitStatsDto>());

        var presentId = RepositoryId.New();
        _dataService.GetRepositoryByIdAsync(presentId).Returns(new GitHubRepository { Id = presentId, Owner = GitHubRepository.UploadOwner, Name = "My app" });
        gitHub.IsRepositoryValidAsync($"/clones/repo_{presentId}").Returns(true);
        await sut.Handle(new AnalyzeRepositoryCommitsCommand(presentId), CancellationToken.None);
        await gitHub.Received(1).GetCommitStatsAsync($"/clones/repo_{presentId}", Arg.Any<DateTime?>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<Action<int, int>?>());

        // Files lost from disk: only the user has the zip, so the error says to upload it again.
        var goneId = RepositoryId.New();
        var gone = new GitHubRepository { Id = goneId, Owner = GitHubRepository.UploadOwner, Name = "gone" };
        _dataService.GetRepositoryByIdAsync(goneId).Returns(gone);
        await sut.Invoking(s => s.Handle(new AnalyzeRepositoryCommitsCommand(goneId), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
        gone.LastAnalysisError.Should().Contain("Upload the zip again");

        await gitHub.DidNotReceive().CloneRepositoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
        await gitHub.DidNotReceive().PullRepositoryAsync(Arg.Any<string>(), Arg.Any<string?>());
        await _userService.DidNotReceive().ResolveGitHubTokenAsync(Arg.Any<UserId>());
    }

    [Fact]
    public async Task Handle_clones_pulls_retries_network_failures_and_refuses_hostile_or_auth_retry()
    {
        var notFoundId = RepositoryId.New();
        _dataService.GetRepositoryByIdAsync(notFoundId).Returns((GitHubRepository?)null);
        await _sut.Handle(new AnalyzeRepositoryCommitsCommand(notFoundId), CancellationToken.None);
        await _gitHubService.DidNotReceive().CloneRepositoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());

        var newRepoId = RepositoryId.New();
        _dataService.GetRepositoryByIdAsync(newRepoId).Returns(new GitHubRepository
        {
            Id = newRepoId,
            Owner = "testowner",
            Name = "testrepo",
            CloneUrl = "https://github.com/testowner/testrepo.git",
            LocalPath = ""
        });
        _gitHubService.CloneRepositoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>()).Returns("cloned-path");
        _gitHubService.GetCommitStatsAsync(Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<Action<int, int>?>()).Returns(Enumerable.Empty<CommitStatsDto>());
        await _sut.Handle(new AnalyzeRepositoryCommitsCommand(newRepoId), CancellationToken.None);
        await _gitHubService.Received(1).CloneRepositoryAsync("https://github.com/testowner/testrepo.git", $"repo_{newRepoId}", Arg.Any<string?>());

        var hostileId = RepositoryId.New();
        _dataService.GetRepositoryByIdAsync(hostileId).Returns(new GitHubRepository { Id = hostileId, Owner = "evil.example/x", Name = "repo" });
        await _sut.Invoking(s => s.Handle(new AnalyzeRepositoryCommitsCommand(hostileId), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        var pullRepoId = RepositoryId.New();
        var userId = UserId.New();
        _dataService.GetRepositoryByIdAsync(pullRepoId).Returns(new GitHubRepository
        {
            Id = pullRepoId,
            Owner = "testowner",
            Name = "testrepo",
            CloneUrl = "https://github.com/testowner/testrepo.git",
            LocalPath = "/existing/path",
            UserId = userId
        });
        _userService.ResolveGitHubTokenAsync(userId).Returns("ghp_test_token");
        _gitHubService.IsRepositoryValidAsync(Arg.Any<string>()).Returns(true);
        _gitHubService.PullRepositoryAsync(Arg.Any<string>(), Arg.Any<string?>()).Returns("pulled");
        _prefsService.GetPreferencesAsync(userId).Returns(new UserPreferences { UserId = userId, FileExtensions = [".cs", ".ts"] });
        await _sut.Handle(new AnalyzeRepositoryCommitsCommand(pullRepoId), CancellationToken.None);
        await _gitHubService.Received(1).PullRepositoryAsync($"repo_{pullRepoId}", "ghp_test_token");

        var retryGh = Substitute.For<IGitHubService>();
        retryGh.GetCommitStatsAsync(Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<Action<int, int>?>()).Returns(Enumerable.Empty<CommitStatsDto>());
        var retrySut = new AnalyzeRepositoryCommitsCommandHandler(retryGh, _dataService, _userService, _prefsService, _progressService, _logger)
        {
            NetworkRetryDelays = [TimeSpan.Zero, TimeSpan.Zero]
        };
        var flakyId = RepositoryId.New();
        var flaky = new GitHubRepository { Id = flakyId, Owner = "testowner", Name = "flaky" };
        _dataService.GetRepositoryByIdAsync(flakyId).Returns(flaky);
        retryGh.CloneRepositoryAsync(Arg.Any<string>(), $"repo_{flakyId}", Arg.Any<string?>()).Returns(
            _ => Task.FromException<string>(new InvalidOperationException("git clone failed (exit 128): fatal: unable to access: Could not resolve host: github.com")),
            _ => Task.FromResult("cloned"));
        await retrySut.Handle(new AnalyzeRepositoryCommitsCommand(flakyId), CancellationToken.None);
        await retryGh.Received(2).CloneRepositoryAsync(Arg.Any<string>(), $"repo_{flakyId}", Arg.Any<string?>());
        flaky.LastAnalysisError.Should().BeNull();
        _progressService.Received(1).ReportComplete(flakyId);

        var revokedId = RepositoryId.New();
        _dataService.GetRepositoryByIdAsync(revokedId).Returns(new GitHubRepository { Id = revokedId, Owner = "testowner", Name = "revoked" });
        retryGh.CloneRepositoryAsync(Arg.Any<string>(), $"repo_{revokedId}", Arg.Any<string?>()).Returns(
            _ => Task.FromException<string>(new InvalidOperationException("git clone failed (exit 128): fatal: Authentication failed for 'https://github.com/testowner/revoked.git/'")));
        await retrySut.Invoking(s => s.Handle(new AnalyzeRepositoryCommitsCommand(revokedId), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
        await retryGh.Received(1).CloneRepositoryAsync(Arg.Any<string>(), $"repo_{revokedId}", Arg.Any<string?>());
    }

    [Fact]
    public async Task Handle_clears_data_safely_and_processes_new_commits_skipping_existing_and_failures()
    {
        var clearId = RepositoryId.New();
        var clearRepo = new GitHubRepository { Id = clearId, Owner = "o", Name = "n", CloneUrl = "url", LocalPath = "/path", LastAnalyzedCommitDate = DateTime.UtcNow };
        _dataService.GetRepositoryByIdAsync(clearId).Returns(clearRepo);
        _gitHubService.IsRepositoryValidAsync(Arg.Any<string>()).Returns(true);
        _gitHubService.PullRepositoryAsync(Arg.Any<string>(), Arg.Any<string?>()).Returns("ok");
        _gitHubService.GetCommitStatsAsync(Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<Action<int, int>?>()).Returns(Enumerable.Empty<CommitStatsDto>());

        await _sut.Handle(new AnalyzeRepositoryCommitsCommand(clearId, ClearExistingData: true), CancellationToken.None);
        await _dataService.Received(1).DeleteCommitLineCountsForRepositoryAsync(clearId);
        await _dataService.DidNotReceive().GetCommitLineCountsByRepositoryIdAsync(clearId);
        await _dataService.Received().UpdateRepositoryAsync(Arg.Is<GitHubRepository>(r => r.LastAnalyzedCommitDate == null));

        _dataService.ClearReceivedCalls();
        _gitHubService.PullRepositoryAsync(Arg.Any<string>(), Arg.Any<string?>()).ThrowsAsync(new InvalidOperationException("auth"));
        _gitHubService.CloneRepositoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>()).ThrowsAsync(new InvalidOperationException("auth"));
        await _sut.Invoking(s => s.Handle(new AnalyzeRepositoryCommitsCommand(clearId, ClearExistingData: true), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
        await _dataService.DidNotReceive().DeleteCommitLineCountsForRepositoryAsync(clearId);
        await _dataService.Received().UpdateRepositoryAsync(Arg.Is<GitHubRepository>(r => r.LastAnalysisError == "auth"));

        // Fresh handler for commit processing
        var gh = Substitute.For<IGitHubService>();
        var data = Substitute.For<IRepositoryDataService>();
        var sut2 = new AnalyzeRepositoryCommitsCommandHandler(gh, data, _userService, _prefsService, _progressService, _logger);
        var repoId = RepositoryId.New();
        var repo = new GitHubRepository { Id = repoId, Owner = "o", Name = "n", CloneUrl = "url", LocalPath = "/path" };
        var commitStats = new List<CommitStatsDto>
        {
            new() { Sha = "new-sha", CommitDate = DateTime.UtcNow, LinesAdded = 50, LinesRemoved = 10 },
            new() { Sha = "existing-sha", CommitDate = DateTime.UtcNow, LinesAdded = 10, LinesRemoved = 5 },
            new() { Sha = "fail-sha", CommitDate = DateTime.UtcNow, LinesAdded = 0, LinesRemoved = 0 }
        };
        data.GetRepositoryByIdAsync(repoId).Returns(repo);
        data.GetCommitLineCountsByRepositoryIdAsync(repoId).Returns([StoredCommit("existing-sha", linesAdded: 10, linesRemoved: 5)]);
        gh.IsRepositoryValidAsync(Arg.Any<string>()).Returns(true);
        gh.PullRepositoryAsync(Arg.Any<string>(), Arg.Any<string?>()).Returns("ok");
        gh.GetCommitStatsAsync(Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<IEnumerable<string>?>(), Arg.Any<Action<int, int>?>()).Returns(commitStats);
        gh.CountLinesInCommitAsync(Arg.Any<string>(), "new-sha", Arg.Any<IEnumerable<string>>())
            .Returns(new Dictionary<string, LineBreakdown> { { ".cs", new(100, 20, 10) }, { ".js", new(50, 5, 1) } });
        gh.CountLinesInCommitAsync(Arg.Any<string>(), "fail-sha", Arg.Any<IEnumerable<string>>()).ThrowsAsync(new InvalidOperationException("boom"));

        await sut2.Handle(new AnalyzeRepositoryCommitsCommand(repoId), CancellationToken.None);
        await data.Received(1).AddCommitLineCountAsync(Arg.Is<CommitLineCount>(c =>
            c.CommitSha == "new-sha" && c.TotalLines == 150 && c.CommentLines == 25 && c.BlankLines == 11
            && c.LinesByFileType[".cs"] == 100 && c.CommentLinesByFileType![".js"] == 5 && c.BlankLinesByFileType![".cs"] == 10));
        await gh.DidNotReceive().CountLinesInCommitAsync(Arg.Any<string>(), "existing-sha", Arg.Any<IEnumerable<string>>());
        await data.Received(1).UpdateRepositoryAsync(Arg.Is<GitHubRepository>(r =>
            r.LastAnalyzedCommitDate != null && r.LastAnalysisAttemptUtc != null && r.LastAnalysisError == null));
    }
}
