using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Hybrid;

namespace PoRepoLineTracker.Api.Storage;

public class RepositoryDataService : IRepositoryDataService
{
    private readonly TableClient _repositoryTableClient;
    private readonly TableClient _commitLineCountTableClient;
    private readonly ILogger<RepositoryDataService> _logger;

    /// <summary>
    /// The commit list of each repository, shared by the detail page's cards (each used to read
    /// the whole partition again). Cleared by every write below. HybridCache hands each caller a
    /// fresh copy (the type is mutable), so a handler that changes its list cannot change the
    /// cache. Null in storage tests that build the service directly: they always read the table.
    /// </summary>
    private readonly HybridCache? _cache;

    private static readonly HybridCacheEntryOptions CommitsCacheOptions =
        new() { Expiration = TimeSpan.FromMinutes(10), LocalCacheExpiration = TimeSpan.FromMinutes(10) };

    private static string CommitsKey(RepositoryId repositoryId) => $"commits:{repositoryId}";

    private ValueTask ForgetCommitsAsync(RepositoryId repositoryId) =>
        _cache?.RemoveAsync(CommitsKey(repositoryId)) ?? ValueTask.CompletedTask;

    public RepositoryDataService(TableServiceClient tableServiceClient, IConfiguration configuration, ILogger<RepositoryDataService> logger, HybridCache? cache = null)
    {
        _logger = logger;
        _cache = cache;
        var repositoryTableName = configuration[ConfigKeys.AzureTableStorage.RepositoryTableName] ?? "PoRepoLineTrackerRepositories";
        var commitLineCountTableName = configuration[ConfigKeys.AzureTableStorage.CommitLineCountTableName] ?? "PoRepoLineTrackerCommitLineCounts";

        _repositoryTableClient = tableServiceClient.GetTableClient(repositoryTableName);
        _commitLineCountTableClient = tableServiceClient.GetTableClient(commitLineCountTableName);
    }

    private async Task EnsureTablesExistAsync()
    {
        try
        {
            await TableInitializer.EnsureCreatedAsync(_repositoryTableClient);
            await TableInitializer.EnsureCreatedAsync(_commitLineCountTableClient);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error ensuring tables exist: {ErrorMessage}", ex.Message);
            throw;
        }
    }

    public async Task AddRepositoryAsync(GitHubRepository repository)
    {
        await EnsureTablesExistAsync();
        _logger.LogInformation("Adding repository {RepoName} to Table Storage.", repository.Name);
        try
        {
            var entity = GitHubRepositoryEntity.FromDomainModel(repository);
            _logger.LogInformation("About to call AddEntityAsync for {RepoName}", repository.Name);
            await _repositoryTableClient.AddEntityAsync(entity);
            _logger.LogInformation("AddEntityAsync completed for {RepoName}", repository.Name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FATAL ERROR in AddEntityAsync for {RepoName}: {Message}. Type: {ExceptionType}. Stack: {StackTrace}",
                repository.Name, ex.Message, ex.GetType().FullName, ex.StackTrace);
            throw; // Re-throw to propagate to caller
        }
        _logger.LogInformation("Repository {RepoName} added successfully.", repository.Name);
    }

    public async Task UpdateRepositoryAsync(GitHubRepository repository)
    {
        await EnsureTablesExistAsync();
        _logger.LogInformation("Updating repository {RepoName} in Table Storage.", repository.Name);

        // ETag.All: last write wins. This used to read the row first "for optimistic
        // concurrency" and pass back the ETag it had just fetched — a second round-trip that
        // protected nothing, since the caller's copy was never compared. UpdateEntity (not
        // Upsert) so updating a repository deleted mid-analysis still fails with 404.
        var entityToUpdate = GitHubRepositoryEntity.FromDomainModel(repository);
        await _repositoryTableClient.UpdateEntityAsync(entityToUpdate, ETag.All, TableUpdateMode.Replace);
        _logger.LogInformation("Repository {RepoName} updated successfully.", repository.Name);
    }

    public async Task<GitHubRepository?> GetRepositoryByIdAsync(RepositoryId id)
    {
        await EnsureTablesExistAsync();
        // ponytail: filters on a non-key property, so this is a table scan. Fine at portfolio
        // size (hundreds of rows); if it grows, take the UserId and query by PartitionKey.
        // Debug, not Information: every ownership check calls this, and two lines per request
        // were a measurable share of log ingestion.
        _logger.LogDebug("Getting repository by Id: {RepositoryId} from Table Storage.", id);
        await foreach (var entity in _repositoryTableClient.QueryAsync<GitHubRepositoryEntity>(e => e.Id == id.Value))
        {
            return entity.ToDomainModel();
        }
        _logger.LogWarning("Repository with Id {RepositoryId} not found.", id);
        return null;
    }

    public async Task<IEnumerable<GitHubRepository>> GetAllRepositoriesAsync(UserId userId)
    {
        await EnsureTablesExistAsync();
        _logger.LogInformation("Getting all repositories for user {UserId} from Table Storage.", userId);
        var repositories = (await QueryUserEntitiesAsync(userId)).Select(e => e.ToDomainModel()).ToList();
        _logger.LogInformation("Found {Count} repositories for user {UserId}.", repositories.Count, userId);
        return repositories;
    }

    /// <summary>The one "every repository row of this user" query, shared by read and remove-all.</summary>
    private async Task<List<GitHubRepositoryEntity>> QueryUserEntitiesAsync(UserId userId)
    {
        var entities = new List<GitHubRepositoryEntity>();
        await foreach (var entity in _repositoryTableClient.QueryAsync<GitHubRepositoryEntity>(e => e.PartitionKey == userId.ToString()))
            entities.Add(entity);
        return entities;
    }

    public async Task<IReadOnlyList<GitHubRepository>> GetEveryRepositoryAsync()
    {
        await EnsureTablesExistAsync();
        var repositories = new List<GitHubRepository>();
        await foreach (var entity in _repositoryTableClient.QueryAsync<GitHubRepositoryEntity>())
            repositories.Add(entity.ToDomainModel());
        return repositories;
    }

    public async Task<IEnumerable<GitHubRepository>> GetResumableRepositoriesAsync()
    {
        await EnsureTablesExistAsync();
        var repositories = new List<GitHubRepository>();
        // ponytail: cross-partition scan filtered in memory — the repository table is
        // portfolio-sized (hundreds of rows). If it ever outgrows that, push an OData filter
        // (LastAnalyzedCommitDate eq null) into QueryAsync instead.
        await foreach (var entity in _repositoryTableClient.QueryAsync<GitHubRepositoryEntity>())
        {
            // Never attempted, not merely "no commits yet": a repository whose analysis ran and
            // failed (or found an empty repo) has an attempt stamp and is the user's to retry.
            // Or queued and never finished: the stamp outlives the in-memory queue entry.
            if ((entity.LastAnalyzedCommitDate is null && entity.LastAnalysisAttemptUtc is null)
                || entity.AnalysisQueuedUtc is not null)
                repositories.Add(entity.ToDomainModel());
        }
        _logger.LogInformation("Found {Count} repositories with unfinished analysis across all users.", repositories.Count);
        return repositories;
    }

    public async Task<IReadOnlyList<(GitHubRepository Repository, IReadOnlyList<CommitLineCount> Commits)>> GetAllRepositoriesWithCommitsAsync(UserId userId)
    {
        var repositories = (await GetAllRepositoriesAsync(userId)).ToList();

        // One round-trip per repository, parallelised. A 50-repo portfolio pays 50 serial
        // round-trips otherwise, which is what makes these pages slow. Commits are ordered by
        // date ascending here so every caller can index them with [^1] for the newest and
        // sliding-window search by index rather than re-sorting.
        var pairs = await Task.WhenAll(repositories.Select(async repo => (
            repo,
            commits: (IReadOnlyList<CommitLineCount>)(await GetCommitLineCountsByRepositoryIdAsync(repo.Id))
                .OrderBy(c => c.CommitDate)
                .ToList())));

        return pairs
            .Select(p => (Repository: p.repo, Commits: p.commits))
            .ToList();
    }

    public async Task AddCommitLineCountAsync(CommitLineCount commitLineCount)
    {
        await EnsureTablesExistAsync();
        var entity = CommitLineCountEntity.FromDomainModel(commitLineCount);
        // Use UpsertEntityAsync to add or replace the entity
        // No per-commit log lines here: two Information entries per commit, per analysis, was
        // thousands of lines for one repository. The handler logs each processed commit once.
        await _commitLineCountTableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace);
        await ForgetCommitsAsync(commitLineCount.RepositoryId);
    }

    public async Task<IEnumerable<CommitLineCount>> GetCommitLineCountsByRepositoryIdAsync(RepositoryId repositoryId) =>
        _cache is null
            ? await ReadCommitLineCountsAsync(repositoryId)
            : await _cache.GetOrCreateAsync(CommitsKey(repositoryId), (Service: this, RepositoryId: repositoryId),
                static async (state, _) => await state.Service.ReadCommitLineCountsAsync(state.RepositoryId),
                CommitsCacheOptions);

    private async Task<List<CommitLineCount>> ReadCommitLineCountsAsync(RepositoryId repositoryId)
    {
        await EnsureTablesExistAsync();
        _logger.LogInformation("Getting commit line counts for repository {RepositoryId} from Table Storage.", repositoryId);
        var commitLineCounts = new List<CommitLineCount>();
        await foreach (var entity in _commitLineCountTableClient.QueryAsync<CommitLineCountEntity>(e => e.PartitionKey == repositoryId.ToString()))
        {
            commitLineCounts.Add(entity.ToDomainModel());
        }

        var imports = await GetImportMarksAsync(repositoryId);
        if (imports.Count > 0)
            foreach (var commit in commitLineCounts)
                commit.IsImport = imports.Contains(commit.CommitSha);
        _logger.LogInformation("Found {Count} commit line counts for repository {RepositoryId}.", commitLineCounts.Count, repositoryId);
        return commitLineCounts;
    }

    // CommitExistsAsync removed. It was a per-SHA point read used from inside the analysis loop,
    // so a repository with N commits cost N round-trips (and 2N Information-level log lines) to
    // answer a question that GetCommitLineCountsByRepositoryIdAsync already answers for the whole
    // repository in one query. The analysis handler pre-loads that set and looks SHAs up in it;
    // nothing else ever called this.

    public async Task DeleteCommitLineCountsForRepositoryAsync(RepositoryId repositoryId)
    {
        await EnsureTablesExistAsync();
        _logger.LogInformation("Deleting all commit line counts for repository {RepositoryId} from Table Storage.", repositoryId);
        var partition = repositoryId.ToString();
        var entitiesToDelete = new List<TableEntity>();
        await foreach (var entity in _commitLineCountTableClient.QueryAsync<TableEntity>(
                           e => e.PartitionKey == partition, select: ["PartitionKey", "RowKey"]))
        {
            entitiesToDelete.Add(entity);
        }

        if (entitiesToDelete.Count > 0)
        {
            // 100-row transactions (the service's limit; all rows share the repository's
            // partition), sequentially. This was one unbatched DeleteEntityAsync per commit, all
            // started at once — thousands of concurrent requests for a large repository.
            foreach (var batch in entitiesToDelete.Chunk(100))
            {
                await _commitLineCountTableClient.SubmitTransactionAsync(
                    batch.Select(entity => new TableTransactionAction(TableTransactionActionType.Delete, entity, ETag.All)));
            }
            _logger.LogInformation("Deleted {Count} commit line counts for repository {RepositoryId}.", entitiesToDelete.Count, repositoryId);
        }
        else
        {
            _logger.LogInformation("No commit line counts found to delete for repository {RepositoryId}.", repositoryId);
        }
        await ForgetCommitsAsync(repositoryId);
    }

    // ── Import marks ─────────────────────────────────────────────────────────────────────────
    //
    // Rows in the commit table under their own partition, "import_<repositoryId>", keyed by the
    // full SHA. Not a column on the commit row: a full re-analysis deletes the repository's
    // partition and writes every commit again, which would silently drop the owner's choice.

    private static string ImportPartition(RepositoryId repositoryId) => $"import_{repositoryId}";

    private async Task<HashSet<string>> GetImportMarksAsync(RepositoryId repositoryId)
    {
        var partition = ImportPartition(repositoryId);
        var marks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var entity in _commitLineCountTableClient.QueryAsync<TableEntity>(e => e.PartitionKey == partition, select: ["RowKey"]))
            marks.Add(entity.RowKey);
        return marks;
    }

    public async Task SetImportMarkAsync(RepositoryId repositoryId, string commitSha, bool isImport)
    {
        await EnsureTablesExistAsync();
        if (isImport)
            await _commitLineCountTableClient.UpsertEntityAsync(new TableEntity(ImportPartition(repositoryId), commitSha), TableUpdateMode.Replace);
        else
        {
            try
            {
                await _commitLineCountTableClient.DeleteEntityAsync(ImportPartition(repositoryId), commitSha, ETag.All);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Not marked: already the state asked for.
            }
        }
        await ForgetCommitsAsync(repositoryId);
    }

    private async Task DeleteImportMarksAsync(RepositoryId repositoryId)
    {
        var partition = ImportPartition(repositoryId);
        var marks = await GetImportMarksAsync(repositoryId);
        foreach (var batch in marks.Chunk(100))
        {
            await _commitLineCountTableClient.SubmitTransactionAsync(
                batch.Select(sha => new TableTransactionAction(
                    TableTransactionActionType.Delete,
                    new TableEntity(partition, sha),
                    ETag.All)));
        }
    }

    public async Task DeleteRepositoryAsync(RepositoryId repositoryId)
    {
        await EnsureTablesExistAsync();
        _logger.LogInformation("Deleting repository {RepositoryId} and all associated data from Table Storage.", repositoryId);

        // First, delete all commit line counts for this repository, and its import marks
        await DeleteCommitLineCountsForRepositoryAsync(repositoryId);
        await DeleteImportMarksAsync(repositoryId);

        // Then, find and delete the repository entity
        try
        {
            await foreach (var entity in _repositoryTableClient.QueryAsync<GitHubRepositoryEntity>(r => r.Id == repositoryId.Value))
            {
                await _repositoryTableClient.DeleteEntityAsync(entity.PartitionKey, entity.RowKey, ETag.All);
                _logger.LogInformation("Repository entity deleted successfully for repository {RepositoryId}.", repositoryId);
                break; // Should only be one match
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting repository {RepositoryId}. Error: {ErrorMessage}", repositoryId, ex.Message);
            throw;
        }
    }

    public async Task<GitHubRepository?> GetRepositoryByOwnerAndNameAsync(string owner, string name, UserId userId)
    {
        await EnsureTablesExistAsync();
        _logger.LogInformation("Getting repository by Owner: {Owner} and Name: {Name} for user {UserId} from Table Storage.", owner, name, userId);
        try
        {
            var rowKey = $"{owner}_{name}";
            var response = await _repositoryTableClient.GetEntityIfExistsAsync<GitHubRepositoryEntity>(userId.ToString(), rowKey);
            if (!response.HasValue || response.Value is null)
            {
                _logger.LogInformation("Repository with Owner {Owner} and Name {Name} not found for user {UserId}.", owner, name, userId);
                return null;
            }
            _logger.LogInformation("Found repository {RepoName} by Owner {Owner} and Name {Name} for user {UserId}.", name, owner, name, userId);
            return response.Value.ToDomainModel();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting repository by Owner {Owner} and Name {Name} for user {UserId}. Error: {ErrorMessage}", owner, name, userId, ex.Message);
            throw;
        }
    }

    public async Task<IEnumerable<DailyLineCountDto>> GetLineCountHistoryAsync(RepositoryId repositoryId, int days)
    {
        _logger.LogInformation("Getting line count history for repository {RepositoryId} for the last {Days} days from Table Storage.", repositoryId, days);

        // Get all commit line counts for the repository
        var commitLineCounts = await GetCommitLineCountsByRepositoryIdAsync(repositoryId);

        // Filter commits within the specified date range
        var cutoffDate = DateTime.UtcNow.AddDays(-days);
        var filteredCommits = commitLineCounts
            .Where(c => c.CommitDate >= cutoffDate)
            .OrderBy(c => c.CommitDate)
            .ToList();

        _logger.LogInformation("Found {Count} commits within the last {Days} days for repository {RepositoryId}.", filteredCommits.Count, days, repositoryId);

        // Group commits by date and aggregate the data.
        // TotalLines is a per-commit snapshot of the entire repo at that point, so use the
        // last commit of each day (highest CommitDate) rather than summing all snapshots.
        var dailyData = filteredCommits
            .GroupBy(c => c.CommitDate.Date)
            .Select(g =>
            {
                var last = g.Last();
                // A snapshot predating the split has neither column; report it as null, never 0.
                var split = last.CommentLines is not null && last.BlankLines is not null;
                return new DailyLineCountDto
                {
                    Date = g.Key,
                    TotalLines = last.TotalLines,
                    CodeLines = split ? last.TotalLines : null,
                    CommentLines = split ? last.CommentLines : null,
                    BlankLines = split ? last.BlankLines : null,
                    TotalLinesAdded = g.Sum(c => c.LinesAdded),
                    TotalLinesDeleted = g.Sum(c => c.LinesRemoved),
                    TotalLinesChanged = g.Sum(c => c.LinesAdded + c.LinesRemoved),
                    CommitCount = g.Count(),
                    LinesByFileType = g
                    .SelectMany(c => c.LinesByFileType)
                    .GroupBy(kvp => kvp.Key)
                    .ToDictionary(fileGroup => fileGroup.Key, fileGroup => fileGroup.Sum(kvp => kvp.Value))
                };
            })
            .OrderBy(d => d.Date)
            .ToList();

        _logger.LogInformation("Aggregated data into {Count} daily entries for repository {RepositoryId}.", dailyData.Count, repositoryId);
        return dailyData;
    }

    /// <summary>
    /// Removes all repository rows of a user and their commit rows, from ONE read of the user's
    /// partition — it used to be read three times (the handler, here, and the entity purge).
    /// </summary>
    public async Task<IReadOnlyList<GitHubRepository>> RemoveAllRepositoriesAsync(UserId userId)
    {
        await EnsureTablesExistAsync();
        _logger.LogInformation("Starting removal of all repositories and commit data for user {UserId} from Azure Table Storage.", userId);

        try
        {
            var entities = await QueryUserEntitiesAsync(userId);
            var repositories = entities.Select(e => e.ToDomainModel()).ToList();

            foreach (var repo in repositories)
            {
                await DeleteCommitLineCountsForRepositoryAsync(repo.Id);
                await DeleteImportMarksAsync(repo.Id);
            }

            await RemoveRepositoryEntitiesAsync(entities, userId);

            _logger.LogInformation("Successfully removed all repositories and commit data for user {UserId} from Azure Table Storage.", userId);
            return repositories;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred while removing all data for user {UserId} from Azure Table Storage: {ErrorMessage}", userId, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Strategy Pattern: Implements batch deletion strategy for repository entities for a specific user.
    /// </summary>
    private async Task RemoveRepositoryEntitiesAsync(List<GitHubRepositoryEntity> entitiesToDelete, UserId userId)
    {
        if (entitiesToDelete.Count > 0)
        {
            _logger.LogInformation("Found {Count} repository entities to delete for user {UserId}.", entitiesToDelete.Count, userId);

            // All rows belong to userId's partition, so 100-row entity group transactions delete them
            // in one round-trip per batch. ETag.All avoids 412 conflicts on concurrent writes.
            foreach (var batch in entitiesToDelete.Chunk(100))
            {
                await _repositoryTableClient.SubmitTransactionAsync(
                    batch.Select(entity => new TableTransactionAction(TableTransactionActionType.Delete, entity, ETag.All)));
                _logger.LogDebug("Deleted batch of {Count} repository entities.", batch.Length);
            }

            _logger.LogInformation("Successfully deleted {Count} repository entities for user {UserId}.", entitiesToDelete.Count, userId);
        }
        else
        {
            _logger.LogInformation("No repository entities found to delete for user {UserId}.", userId);
        }
    }
}
