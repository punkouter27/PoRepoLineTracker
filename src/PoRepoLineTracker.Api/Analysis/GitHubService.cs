using System.Text;

namespace PoRepoLineTracker.Api.Analysis;

public sealed class GitHubService : IGitHubService, IDisposable
{
    /// <summary>The object reader the per-commit line count reuses, for the repository it was opened on.</summary>
    private GitObjectReader? _reader;
    private string? _readerPath;

    private readonly HttpClient _httpClient;
    private readonly ILogger<GitHubService> _logger;
    private readonly string _localReposPath;
    private readonly Dictionary<string, SourceLineCounter> _lineCounterMap;
    private readonly GitClient _gitClient;
    private readonly FileIgnoreFilter _fileIgnoreFilter;

    /// <inheritdoc />
    public bool CountBraceOnlyLines { get; set; } = true;

    /// <summary>
    /// Per-analysis memos, keyed by git object id. Safe to hold on the instance because this
    /// service is scoped and an analysis run owns its scope — see CountTreeAsync for what they buy
    /// and InvalidateCachesIfExtensionsChanged for when they are dropped.
    ///
    /// <para>Plain dictionaries, not concurrent ones: the analysis loop processes commits one at a
    /// time on a single background task, and a per-repository semaphore in the analyze handler
    /// keeps a second run off the same repository. Nothing here is touched from two threads.</para>
    /// </summary>
    private readonly Dictionary<string, Dictionary<string, LineBreakdown>> _treeLineCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LineBreakdown> _blobLineCounts = new(StringComparer.Ordinal);
    private string _memoExtensionSignature = string.Empty;

    /// <summary>
    /// Cap on either memo before it is cleared. Sized so an ordinary repository's whole history
    /// fits comfortably, while a bulk import of very large repositories still cannot grow the
    /// process without bound.
    /// </summary>
    private const int MaxMemoEntries = 200_000;

    public GitHubService(HttpClient httpClient, IConfiguration configuration, ILogger<GitHubService> logger, IEnumerable<SourceLineCounter> lineCounters, GitClient gitClient, FileIgnoreFilter fileIgnoreFilter)
    {
        _httpClient = httpClient;
        _logger = logger;
        _gitClient = gitClient;
        _fileIgnoreFilter = fileIgnoreFilter;

        // Determine the base path for local repository clones.
        //
        // Precedence: explicit config → Azure App Service convention → local default.
        //
        // The App Service branch used to key off `HOME` being set. That is not an App Service
        // signal — it is set on virtually every developer machine (Git for Windows sets it, and
        // .NET maps it to the user profile), so a local run resolved to
        // `C:\Users\<user>\site\wwwroot\temp_repos\` — a directory that means nothing on Windows,
        // is outside the project, and burns ~30 characters of the 260-char MAX_PATH budget before
        // the repository's own paths even begin. `WEBSITE_INSTANCE_ID` is injected by App Service
        // and by nothing else, which is the check that was intended.
        var configuredPath = configuration[ConfigKeys.GitHub.LocalReposPath];
        var isAzureAppService = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID"));

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            _localReposPath = configuredPath;
        }
        else if (isAzureAppService)
        {
            // App Service's writable, ephemeral per-app storage.
            var homePath = Environment.GetEnvironmentVariable("HOME") ?? "/home";
            _localReposPath = Path.Combine(homePath, "site", "wwwroot", "temp_repos");
        }
        else
        {
            _localReposPath = Path.Combine(Directory.GetCurrentDirectory(), "LocalRepos");
        }

        if (!Directory.Exists(_localReposPath))
        {
            Directory.CreateDirectory(_localReposPath);
        }

        _lineCounterMap = lineCounters.ToDictionary(lc => lc.FileExtension, lc => lc); // Initialize map
    }

    public async Task<string> CloneRepositoryAsync(string repoUrl, string localPath, string? accessToken = null)
    {
        return await Task.Run(() =>
        {
            var fullLocalPath = Path.Combine(_localReposPath, localPath);
            _logger.LogInformation("Attempting to clone repository {RepoUrl} to {LocalPath}", repoUrl, fullLocalPath);

            if (GitObjectReader.IsRepository(fullLocalPath))
            {
                _logger.LogInformation("Repository already exists at {LocalPath}. Skipping clone.", fullLocalPath);
                return fullLocalPath;
            }

            try
            {
                // Ensure the parent directory exists
                var parentDir = Path.GetDirectoryName(fullLocalPath);
                if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                _gitClient.Clone(repoUrl, fullLocalPath, accessToken);
                _logger.LogInformation("Successfully cloned repository {RepoUrl} to {LocalPath}", repoUrl, fullLocalPath);
                return fullLocalPath;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to clone repository {RepoUrl} to {LocalPath}. Error: {ErrorMessage}", repoUrl, fullLocalPath, ex.Message);
                throw;
            }
        });
    }

    /// <summary>
    /// Resolves a stored (relative) <c>LocalPath</c> against the clone base directory. The
    /// "absolute path is returned unchanged" branch this used to have served ZIP-uploaded
    /// repositories, a feature that no longer exists.
    /// </summary>
    public string ResolveRepositoryPath(string localPath) => Path.Combine(_localReposPath, localPath);

    public Task<bool> IsRepositoryValidAsync(string repositoryPath) =>
        Task.FromResult(GitObjectReader.IsRepository(repositoryPath));

    public async Task<IReadOnlyDictionary<string, FileChurn>> GetFileChurnAsync(string repositoryPath, DateTime sinceUtc)
    {
        if (!GitObjectReader.IsRepository(repositoryPath)) return new Dictionary<string, FileChurn>();

        // Off the request thread: the process wait is synchronous.
        return await Task.Run(() => _gitClient.FileChurnSince(repositoryPath, sinceUtc));
    }

    public Task DeleteLocalRepositoryAsync(string localPath)
    {
        var fullLocalPath = Path.Combine(_localReposPath, localPath);
        if (Directory.Exists(fullLocalPath))
        {
            _logger.LogInformation("Deleting local repository directory {LocalPath}", fullLocalPath);
            try
            {
                Directory.Delete(fullLocalPath, recursive: true);
            }
            catch (UnauthorizedAccessException)
            {
                // git marks object and pack files read-only, and on Windows Directory.Delete
                // refuses a read-only file — so clear the attributes and retry. Only on failure:
                // Linux (where this deploys) deletes them as-is, and the walk costs a stat per file.
                foreach (var file in Directory.EnumerateFiles(fullLocalPath, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(fullLocalPath, recursive: true);
            }
        }
        return Task.CompletedTask;
    }

    public async Task<string> PullRepositoryAsync(string localPath, string? accessToken = null)
    {
        return await Task.Run(() =>
        {
            var fullLocalPath = Path.Combine(_localReposPath, localPath);
            _logger.LogInformation("Attempting to pull repository at {LocalPath}", fullLocalPath);

            if (!GitObjectReader.IsRepository(fullLocalPath))
            {
                _logger.LogError("Local repository not found or invalid at {LocalPath}. Cannot pull.", fullLocalPath);
                throw new DirectoryNotFoundException($"Local repository not found or invalid at {fullLocalPath}");
            }

            _gitClient.Pull(fullLocalPath, accessToken);

            _logger.LogInformation("Successfully pulled repository at {LocalPath}", fullLocalPath);
            return fullLocalPath;
        });
    }

    /// <summary>
    /// Counts a commit's lines by extension. Reads directly from the git object store; no
    /// working-tree checkout is needed.
    /// </summary>
    public async Task<Dictionary<string, LineBreakdown>> CountLinesInCommitAsync(string repositoryPath, string commitSha, IEnumerable<string> fileExtensionsToCount)
    {
        if (!GitObjectReader.IsRepository(repositoryPath))
        {
            _logger.LogError("Local repository not found or invalid at {RepoPath}. Cannot count lines.", repositoryPath);
            return new Dictionary<string, LineBreakdown>();
        }

        // Hoisted into a set ONCE per commit. `fileExtensionsToCount` arrives as an
        // IEnumerable<string> and was tested with .Contains() against every blob in the tree —
        // a linear scan per file per commit, over a list the caller re-enumerates each time.
        //
        // OrdinalIgnoreCase is a fix, not a tidy-up: the lookup key is produced by
        // Path.GetExtension(name.ToLowerInvariant()) while the configured extensions come from
        // user preferences verbatim, so a preference saved as ".CS" silently matched nothing under
        // the default comparer.
        var extensionsToCount = new HashSet<string>(fileExtensionsToCount, StringComparer.OrdinalIgnoreCase);
        InvalidateCachesIfExtensionsChanged(extensionsToCount);

        // One cat-file process for the whole history walk, not one per commit.
        if (_readerPath != repositoryPath)
        {
            _reader?.Dispose();
            _reader = new GitObjectReader(repositoryPath);
            _readerPath = repositoryPath;
        }

        var tree = _reader!.ReadTree(commitSha);
        if (tree is null)
        {
            _logger.LogWarning("Commit {CommitSha} not found in repository at {RepoPath}", commitSha, repositoryPath);
            return new Dictionary<string, LineBreakdown>();
        }

        // A copy, because the walk returns cached dictionaries that must not be handed out for the
        // caller to mutate — the root tree of an unchanged commit returns the very instance held
        // in the cache.
        var counts = new Dictionary<string, LineBreakdown>(await CountTreeAsync(_reader, tree, string.Empty, extensionsToCount));

        _logger.LogDebug("Counted commit {CommitSha}: {LineCounts}", commitSha, counts);
        return counts;
    }

    /// <summary>
    /// Cap on a single file's size before it is skipped by <see cref="EnumerateSourceFiles"/>.
    /// A source file this large is a generated bundle, a vendored blob or a data table — none of
    /// which says anything about how the code is written, and all of which would dominate any
    /// average they were included in.
    /// </summary>
    private const long MaxAnalysableFileBytes = 2 * 1024 * 1024;

    public IEnumerable<SourceFile> EnumerateSourceFiles(string repositoryPath, string commitSha, IEnumerable<string> fileExtensionsToCount)
    {
        if (!GitObjectReader.IsRepository(repositoryPath))
        {
            _logger.LogError("Local repository not found or invalid at {RepoPath}. Cannot read source files.", repositoryPath);
            yield break;
        }

        var extensions = new HashSet<string>(fileExtensionsToCount, StringComparer.OrdinalIgnoreCase);

        using var reader = new GitObjectReader(repositoryPath);

        var tree = reader.ReadTree(commitSha);
        if (tree is null)
        {
            _logger.LogWarning("Commit {CommitSha} not found (or has no tree) at {RepoPath}", commitSha, repositoryPath);
            yield break;
        }

        foreach (var file in WalkSourceFiles(reader, tree, string.Empty, extensions))
        {
            yield return file;
        }
    }

    /// <summary>
    /// Depth-first walk yielding counted, non-ignored blobs. Applies exactly the ignore rules the
    /// line counter applies — a directory pruned from the totals must not turn up in the health
    /// report, or the two would describe different codebases under the same repository name.
    /// </summary>
    private IEnumerable<SourceFile> WalkSourceFiles(GitObjectReader reader, GitTree tree, string currentPath, HashSet<string> extensions)
    {
        foreach (var entry in tree.Entries)
        {
            var entryPath = string.IsNullOrEmpty(currentPath) ? entry.Name : $"{currentPath}/{entry.Name}";

            if (entry.IsTree)
            {
                var subTree = reader.ReadTree(entry.Sha);

                if (subTree is null
                        ? _fileIgnoreFilter.ShouldIgnoreDirectory(entryPath)
                        : _fileIgnoreFilter.ShouldIgnoreDirectory(entryPath, subTree.Entries.Select(e => e.Name), ReadEntry(reader, subTree)))
                {
                    continue;
                }

                if (subTree is null) continue;

                foreach (var file in WalkSourceFiles(reader, subTree, entryPath, extensions))
                {
                    yield return file;
                }
            }
            else if (entry.IsBlob)
            {
                if (_fileIgnoreFilter.ShouldIgnoreFile(entry.Name, entryPath)) continue;

                var extension = Path.GetExtension(entry.Name.ToLowerInvariant());
                if (!extensions.Contains(extension)) continue;

                if (reader.ReadBlob(entry.Sha) is not { } content) continue;
                if (content.Length > MaxAnalysableFileBytes)
                {
                    _logger.LogDebug("Skipping {Path} for analysis: {Size} bytes exceeds the cap", entryPath, content.Length);
                    continue;
                }

                // Binary content reaches here only if it carries a counted source extension, which
                // in practice it does not. UTF-8 decoding replaces rather than throws, so a stray
                // byte costs one garbled character, not the report.
                yield return new SourceFile(entryPath, extension, Encoding.UTF8.GetString(content));
            }
        }
    }

    /// <summary>
    /// Reads a file of <paramref name="tree"/> by name, for the ignore filter's content checks (an
    /// Unreal plugin's .uplugin). Null when there is no such file.
    /// </summary>
    private static Func<string, string?> ReadEntry(GitObjectReader reader, GitTree tree) => name =>
        tree.Entries.FirstOrDefault(e => e.IsBlob && e.Name == name) is { } entry && reader.ReadBlob(entry.Sha) is { } bytes
            ? Encoding.UTF8.GetString(bytes)
            : null;

    /// <summary>
    /// Line counts for one tree, memoised on the tree's own object id.
    ///
    /// <para><b>Why this is memoised rather than merely tidy.</b> Analysis replays a repository's
    /// entire history, and the previous implementation walked and decompressed EVERY blob of EVERY
    /// commit — so a 4,000-commit repository counted the same unchanged files four thousand times,
    /// and analysis time grew with commits × repository size rather than with the amount of code
    /// that actually changed.</para>
    ///
    /// <para>Git trees are content-addressed: two trees with the same object id have byte-identical
    /// contents, transitively. So an unchanged directory between two commits is one dictionary
    /// lookup instead of a full recursive walk, and a commit that touched nothing (or whose root
    /// tree is unchanged) costs a single lookup. Only the path from the root down to genuinely
    /// changed blobs is ever re-walked.</para>
    ///
    /// <para>The key includes the PATH as well as the object id. The ignore filter's decisions
    /// depend on where a directory sits, not just what it holds, so the identical subtree appearing
    /// at two paths is legitimately two different answers.</para>
    /// </summary>
    private async Task<Dictionary<string, LineBreakdown>> CountTreeAsync(GitObjectReader reader, GitTree tree, string currentPath, HashSet<string> fileExtensionsToCount)
    {
        var cacheKey = $"{tree.Sha}\0{currentPath}";
        if (_treeLineCounts.TryGetValue(cacheKey, out var memoised))
        {
            return memoised;
        }

        var counts = new Dictionary<string, LineBreakdown>();

        foreach (var entry in tree.Entries)
        {
            var entryPath = string.IsNullOrEmpty(currentPath) ? entry.Name : $"{currentPath}/{entry.Name}";

            if (entry.IsTree)
            {
                // The subtree is resolved BEFORE the ignore check so the filter can see what the
                // directory contains, not just what it is called. That is what identifies a
                // third-party repository copied in under a name the author chose — see
                // FileIgnoreFilter.IsEmbeddedRepositoryRoot.
                var subTree = reader.ReadTree(entry.Sha);

                if (subTree is null
                        ? _fileIgnoreFilter.ShouldIgnoreDirectory(entryPath)
                        : _fileIgnoreFilter.ShouldIgnoreDirectory(entryPath, subTree.Entries.Select(e => e.Name), ReadEntry(reader, subTree)))
                {
                    continue;
                }

                if (subTree is null) continue;

                foreach (var (extension, lines) in await CountTreeAsync(reader, subTree, entryPath, fileExtensionsToCount))
                {
                    counts[extension] = counts.GetValueOrDefault(extension) + lines;
                }
            }
            else if (entry.IsBlob)
            {
                if (_fileIgnoreFilter.ShouldIgnoreFile(entry.Name, entryPath))
                {
                    continue;
                }

                var fileExtension = Path.GetExtension(entry.Name.ToLowerInvariant());
                if (!fileExtensionsToCount.Contains(fileExtension)) continue;

                counts[fileExtension] = counts.GetValueOrDefault(fileExtension) + await CountBlobLinesAsync(reader, entry.Sha, fileExtension);
            }
        }

        Memoise(_treeLineCounts, cacheKey, counts);
        return counts;
    }

    /// <summary>
    /// Counts a single blob's lines with the strategy registered for its extension, falling back
    /// to the "*" strategy for anything without a dedicated one.
    ///
    /// <para>Memoised on the blob's object id AND its extension. The id alone is not enough:
    /// identical content stored as <c>.ts</c> and as <c>.css</c> is counted under different
    /// comment rules and legitimately yields different numbers. The subtree memo above already
    /// removes most of these calls; this one catches a file that merely MOVED, whose containing
    /// trees all changed while the blob did not.</para>
    /// </summary>
    private async Task<LineBreakdown> CountBlobLinesAsync(GitObjectReader reader, string blobSha, string fileExtension)
    {
        var cacheKey = $"{blobSha}\0{fileExtension}";
        if (_blobLineCounts.TryGetValue(cacheKey, out var memoised))
        {
            return memoised;
        }

        if (!_lineCounterMap.TryGetValue(fileExtension, out var lineCounter))
        {
            _lineCounterMap.TryGetValue("*", out lineCounter);
        }

        if (lineCounter == null)
        {
            _logger.LogWarning("No line counter found for file extension {FileExtension}.", fileExtension);
            return default;
        }

        if (reader.ReadBlob(blobSha) is not { } content)
        {
            _logger.LogWarning("Blob {BlobSha} is missing from the object store.", blobSha);
            return default;
        }

        using var contentStream = new MemoryStream(content, writable: false);
        var lines = await lineCounter.CountBreakdownAsync(contentStream, CountBraceOnlyLines);

        Memoise(_blobLineCounts, cacheKey, lines);
        return lines;
    }

    /// <summary>
    /// Adds to a memo, clearing it wholesale once it grows past <see cref="MaxMemoEntries"/>.
    ///
    /// <para>Cleared rather than evicted one entry at a time. History is replayed oldest-first and
    /// adjacent commits share nearly all their content, so a fresh memo re-fills from the commits
    /// being walked right now within a few iterations — where an LRU would cost bookkeeping on
    /// every hit to protect entries that are about to age out anyway. The cap exists so a bulk
    /// import of large repositories cannot grow this without limit; it is not expected to be hit
    /// on a normal analysis.</para>
    /// </summary>
    private void Memoise<T>(Dictionary<string, T> memo, string key, T value)
    {
        if (memo.Count >= MaxMemoEntries)
        {
            _logger.LogDebug("Line-count memo reached {Cap} entries — clearing", MaxMemoEntries);
            memo.Clear();
        }

        memo[key] = value;
    }

    /// <summary>
    /// Drops both memos when the set of counted extensions changes.
    ///
    /// <para>The memos hold counts computed under one extension set, and this service is scoped —
    /// one instance serves every repository in a bulk import. Two users' preferences never meet
    /// here (a scope belongs to one caller; the startup resume sweep opens one per repository),
    /// but the caller can change their settings between two repositories of the same import, and
    /// returning the previous answer would make the new setting appear to have done nothing.</para>
    ///
    /// <para>The signature includes the custom ignore globs and the brace-only setting for the
    /// same reason: they change which files, and which lines, are counted.</para>
    /// </summary>
    private void InvalidateCachesIfExtensionsChanged(HashSet<string> extensionsToCount)
    {
        var signature = string.Join(',', extensionsToCount.OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
                        + '|' + string.Join(';', _fileIgnoreFilter.CustomIgnoreGlobs)
                        + '|' + CountBraceOnlyLines;
        if (signature == _memoExtensionSignature) return;

        _treeLineCounts.Clear();
        _blobLineCounts.Clear();
        _memoExtensionSignature = signature;
    }

    public async Task<IEnumerable<CommitStatsDto>> GetCommitStatsAsync(
        string repositoryPath,
        DateTime? sinceDate = null,
        IEnumerable<string>? fileExtensions = null,
        Action<int, int>? onProgress = null)
    {
        // Off the request thread: the walk below waits on git processes over the whole
        // history, and it is called from a background analysis job that must not block on it.
        return await Task.Run(() => GetCommitStatsCore(repositoryPath, sinceDate, fileExtensions, onProgress));
    }

    /// <summary>Synchronous history walk, kept separate so the public method owns the threading.</summary>
    private IEnumerable<CommitStatsDto> GetCommitStatsCore(
        string fullRepoPath, DateTime? sinceDate, IEnumerable<string>? fileExtensions, Action<int, int>? onProgress)
    {
        // Pathspecs limiting each diff to the counted file types. Without them every commit was
        // diffed across ALL its files — package lock files, minified bundles, vendored code —
        // which is where nearly all of this step's time went, to produce a "lines added" figure
        // that then disagreed with a "total lines" figure that never counted those files.
        // An entry is either an extension (".cs" → "*.cs", matched at any depth) or already a
        // glob. ponytail: pathspecs match case-sensitively, so "Foo.CS" is not diffed though the
        // line counter would count it; add both casings if that ever matters.
        var pathspecs = fileExtensions?
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.StartsWith('.') ? "*" + e : e)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (pathspecs is { Count: 0 }) pathspecs = null;

        _logger.LogInformation("Getting commit stats for repository at {RepoPath} since {SinceDate}", fullRepoPath, sinceDate);

        if (!GitObjectReader.IsRepository(fullRepoPath))
        {
            _logger.LogError("Local repository not found or invalid at {RepoPath}. Cannot get commit stats.", fullRepoPath);
            return Enumerable.Empty<CommitStatsDto>();
        }

        IEnumerable<GitClient.CommitInfo> commits = _gitClient.Commits(fullRepoPath);
        if (sinceDate.HasValue)
        {
            // Author date in UTC: the date the charts plot and the incremental cut-off compares.
            var sinceDateUtc = sinceDate.Value.Kind == DateTimeKind.Utc ? sinceDate.Value : sinceDate.Value.ToUniversalTime();
            commits = commits.Where(c => c.AuthorDateUtc >= sinceDateUtc);
        }

        var commitsList = commits.ToList();
        _logger.LogInformation("Processing {CommitCount} commits after date filtering", commitsList.Count);
        onProgress?.Invoke(0, commitsList.Count);

        // One git process diffs every commit in the list. A merge is not diffed and counts zero:
        // diffing it against its first parent re-reported every line its branch's own commits
        // already reported, counting a merged feature branch twice in "lines added" and in
        // contributor share. A root commit diffs against the empty tree, so all its lines are added.
        var nonMerges = commitsList.Where(c => c.ParentCount <= 1).Select(c => c.Sha).ToList();
        var stats = nonMerges.Count == 0
            ? new Dictionary<string, (int Added, int Removed)>()
            : _gitClient.LineStats(fullRepoPath, nonMerges, pathspecs);
        onProgress?.Invoke(commitsList.Count, commitsList.Count);

        var commitStatsList = commitsList.Select(commit =>
        {
            var (added, removed) = stats.GetValueOrDefault(commit.Sha);
            return new CommitStatsDto
            {
                Sha = commit.Sha,
                CommitDate = commit.AuthorDateUtc,
                LinesAdded = added,
                LinesRemoved = removed,
                AuthorName = commit.AuthorName,
                AuthorEmail = commit.AuthorEmail
            };
        }).ToList();

        _logger.LogInformation("Found {CommitCount} commit stats for repository at {RepoPath}", commitStatsList.Count, fullRepoPath);
        return commitStatsList;
    }

    public async Task<IEnumerable<GitHubUserRepositoryDto>> GetUserRepositoriesAsync(string accessToken)
    {
        _logger.LogInformation("Fetching user repositories from GitHub API.");

        if (string.IsNullOrEmpty(accessToken))
        {
            _logger.LogError("Access token is required to fetch user repositories.");
            throw new InvalidOperationException("Access token is required to fetch user repositories.");
        }

        try
        {
            // Every page, not just the first. This asked for one page of 100 and stopped, so an
            // account with more repositories than that simply could not see — or track — the rest.
            // ponytail: capped at 10 pages (1,000 repositories); follow the Link header instead
            // if anyone has more.
            const int pageSize = 100;
            var repoData = new List<GitHubApiRepository>();
            for (var page = 1; page <= 10; page++)
            {
                // Relative: the named "GitHubClient" supplies the api.github.com base and User-Agent.
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"user/repos?type=owner&sort=name&direction=asc&per_page={pageSize}&page={page}");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

                using var response = await _httpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();

                var jsonContent = await response.Content.ReadAsStringAsync();
                var pageData = System.Text.Json.JsonSerializer.Deserialize(jsonContent, ApiJsonContext.Default.ListGitHubApiRepository) ?? [];
                repoData.AddRange(pageData);
                if (pageData.Count < pageSize) break;
            }

            var userRepositories = repoData.Select(repo =>
            {
                var fullName = repo.full_name ?? string.Empty;
                var slashIndex = fullName.IndexOf('/');
                var owner = slashIndex > 0 ? fullName[..slashIndex] : string.Empty;
                return new GitHubUserRepositoryDto
                {
                    Name = repo.name ?? string.Empty,
                    Owner = owner,
                    FullName = fullName,
                    CloneUrl = repo.clone_url ?? string.Empty,
                    Description = repo.description ?? string.Empty,
                    IsPrivate = repo.@private,
                    Language = repo.language ?? string.Empty,
                    IsFork = repo.fork,
                    IsArchived = repo.archived
                };
            }).ToList();

            _logger.LogInformation("Successfully fetched {RepositoryCount} user repositories from GitHub API.", userRepositories.Count);
            return userRepositories;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching user repositories from GitHub API: {ErrorMessage}", ex.Message);
            throw;
        }
    }

    public async Task<GitHubGraphQLResponse> PostGraphQLAsync(string accessToken, string requestJson, CancellationToken cancellationToken = default)
    {
        // Relative, like user/repos: the named "GitHubClient" supplies the base address, the
        // User-Agent and the resilience pipeline. Not EnsureSuccess: the caller maps GitHub's
        // status, rate-limit headers and GraphQL "errors" array to its own answer.
        using var request = new HttpRequestMessage(HttpMethod.Post, "graphql")
        {
            Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        int? retryAfter = response.Headers.RetryAfter?.Delta is { } delta ? (int)Math.Ceiling(delta.TotalSeconds) : null;
        // The primary limit says when it resets instead of how long to wait.
        if (retryAfter is null
            && Header(response, "X-RateLimit-Remaining") == "0"
            && long.TryParse(Header(response, "X-RateLimit-Reset"), out var resetEpoch))
            retryAfter = (int)Math.Max(1, resetEpoch - DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        return new GitHubGraphQLResponse(response.StatusCode, body, retryAfter, Header(response, "X-OAuth-Scopes"));

        static string? Header(HttpResponseMessage r, string name) =>
            r.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }

    public async Task<(string Description, string Readme)> GetRepositoryAboutAsync(
        string owner, string name, string? accessToken, int maxReadmeChars, CancellationToken cancellationToken = default)
    {
        // Owner/name go into a URL path: escape them, even though stored rows were validated.
        var path = $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}";

        string description = string.Empty;
        using (var response = await SendAsync(path, accessToken, accept: null, cancellationToken))
        {
            if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
                using var doc = await System.Text.Json.JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                if (doc.RootElement.TryGetProperty("description", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.String)
                    description = d.GetString() ?? string.Empty;
            }
        }

        string readme = string.Empty;
        // The raw media type returns the file itself rather than base64 inside JSON. Only the
        // first maxReadmeChars are read off the stream.
        using (var response = await SendAsync($"{path}/readme", accessToken, "application/vnd.github.raw+json", cancellationToken))
        {
            if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken), Encoding.UTF8);
                var buffer = new char[Math.Max(0, maxReadmeChars)];
                var read = await reader.ReadBlockAsync(buffer, cancellationToken);
                readme = new string(buffer, 0, read);
            }
        }

        return (description, readme);
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string? accessToken, string? accept, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        // No token: the named client's server PAT (if configured) or anonymous, which still
        // reads public repositories.
        if (!string.IsNullOrEmpty(accessToken))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        if (accept is not null)
            request.Headers.Accept.ParseAdd(accept);
        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    // Private class for deserializing GitHub API response

    public void Dispose() => _reader?.Dispose();
}

/// <summary>The fields of GitHub's repository JSON this app reads; named as GitHub spells them.</summary>
internal sealed class GitHubApiRepository
{
    public string? name { get; set; }
    public string? full_name { get; set; }
    public string? clone_url { get; set; }
    public string? description { get; set; }
    public bool @private { get; set; }
    public string? language { get; set; }
    public bool fork { get; set; }
    public bool archived { get; set; }
}

/// <summary>
/// A raw GitHub GraphQL reply: status, body, how long GitHub asked us to wait (Retry-After, or
/// the primary limit's reset), and the token's granted scopes (<c>X-OAuth-Scopes</c>; absent for
/// fine-grained tokens and GitHub Apps).
/// </summary>
public sealed record GitHubGraphQLResponse(System.Net.HttpStatusCode Status, string Body, int? RetryAfterSeconds, string? OAuthScopes);
