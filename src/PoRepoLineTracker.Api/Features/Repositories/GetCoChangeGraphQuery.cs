using Microsoft.Extensions.Caching.Hybrid;

namespace PoRepoLineTracker.Api.Features.Repositories;

public record GetCoChangeGraphQuery(RepositoryId RepositoryId, GitHubRepository? Repository = null);

/// <summary>
/// Change coupling: which files keep changing together. Read from the clone's history
/// (<c>git log --name-only</c>) like Hotspots, because stored commit rows carry no per-file data.
///
/// <para>Nodes are the most changed files that are still at HEAD and pass the same
/// <see cref="FileIgnoreFilter"/> the line counter uses (with the owner's custom globs); an edge
/// joins two of them for every commit that changed both. Commits touching more than
/// <see cref="MaxFilesPerCommit"/> counted files (mass renames, reformatting, vendoring) are left
/// out of the edges: they couple everything to everything and drown the real signal.</para>
///
/// <para>Returns null for an unknown repository (the endpoint's 404) and
/// <see cref="CoChangeGraphDto.HasClone"/> false when nothing is analysed or the clone is gone.</para>
/// </summary>
public sealed class GetCoChangeGraphQueryHandler(
    IRepositoryDataService repositoryDataService,
    IGitHubService gitHubService,
    GitClient gitClient,
    FileIgnoreFilter fileIgnoreFilter,
    IUserPreferencesService userPreferencesService,
    HybridCache cache)
{
    internal const int MaxNodes = 300;
    internal const int MaxFilesPerCommit = 50;
    internal const int MinWeight = 2;
    internal const int MaxEdges = 2000;

    /// <summary>
    /// ponytail: newest 5,000 commits only. Coupling is about how the code moves now, and this
    /// bounds the log on decade-old monorepos; take a date window instead if that ever matters.
    /// </summary>
    internal const int MaxCommits = 5000;

    public async Task<CoChangeGraphDto?> Handle(GetCoChangeGraphQuery request, CancellationToken cancellationToken = default)
    {
        var repository = request.Repository ?? await repositoryDataService.GetRepositoryByIdAsync(request.RepositoryId);
        if (repository is null) return null;

        var commits = await repositoryDataService.GetCommitLineCountsByRepositoryIdAsync(request.RepositoryId);
        var newest = commits.MaxBy(c => c.CommitDate);
        if (newest is null) return new CoChangeGraphDto();

        var globs = repository.UserId != UserId.Empty
            ? (await userPreferencesService.GetPreferencesAsync(repository.UserId))?.CustomIgnoreGlobs ?? []
            : [];

        // Keyed on the newest SHA (a re-analysis is a new answer) and the custom globs (editing
        // them in Settings is too). Nothing else moves between re-analyses.
        return await cache.GetOrCreateAsync(
            $"cochange:{request.RepositoryId}:{newest.CommitSha}:{string.Join(';', globs)}",
            async ct => await BuildAsync(repository, newest.CommitSha, globs, ct),
            new HybridCacheEntryOptions { Expiration = TimeSpan.FromHours(1), LocalCacheExpiration = TimeSpan.FromHours(1) },
            cancellationToken: cancellationToken);
    }

    private async Task<CoChangeGraphDto> BuildAsync(GitHubRepository repository, string commitSha, List<string> globs, CancellationToken cancellationToken)
    {
        var repositoryPath = gitHubService.ResolveRepositoryPath(repository.LocalPath);
        if (!await gitHubService.IsRepositoryValidAsync(repositoryPath)) return new CoChangeGraphDto();

        fileIgnoreFilter.CustomIgnoreGlobs = globs;

        // Off the request thread: both git calls wait on a process synchronously.
        var graph = await Task.Run(() =>
        {
            var tracked = new HashSet<string>(gitClient.TrackedFiles(repositoryPath), StringComparer.Ordinal);
            var changeSets = ParseChangeSets(gitClient.ChangedFilesLog(repositoryPath, MaxCommits));
            return Build(changeSets, path => tracked.Contains(path) && !IsIgnored(fileIgnoreFilter, path));
        }, cancellationToken);

        graph.HasClone = true;
        graph.CommitSha = commitSha;
        return graph;
    }

    /// <summary>
    /// Parses <see cref="GitClient.ChangedFilesLog"/>: a record separator opens each commit, then
    /// one path per line. Each commit's paths come back distinct.
    /// </summary>
    internal static List<string[]> ParseChangeSets(string output) =>
        output.Split('\x1e')
            .Skip(1) // whatever precedes the first separator is not a commit
            .Select(record => record.Split('\n')
                .Select(line => line.TrimEnd('\r'))
                .Where(line => line.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray())
            .ToList();

    /// <summary>The file rules plus every ancestor directory, as the line counter's tree walk applies them.</summary>
    internal static bool IsIgnored(FileIgnoreFilter filter, string path)
    {
        if (filter.ShouldIgnoreFile(path[(path.LastIndexOf('/') + 1)..], path)) return true;
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            if (filter.ShouldIgnoreDirectory(path[..slash])) return true;
        }
        return false;
    }

    /// <summary>
    /// The graph from per-commit path lists. Change counts come from every commit (a mass commit
    /// still changed the file); edges only from commits within <paramref name="maxFilesPerCommit"/>.
    /// Edges below <paramref name="minWeight"/> are dropped, the heaviest <paramref name="maxEdges"/>
    /// kept, and nodes left with no edge removed, so every node drawn is coupled to something.
    /// </summary>
    internal static CoChangeGraphDto Build(
        IEnumerable<IReadOnlyCollection<string>> commits,
        Func<string, bool> include,
        int maxNodes = MaxNodes,
        int maxFilesPerCommit = MaxFilesPerCommit,
        int minWeight = MinWeight,
        int maxEdges = MaxEdges)
    {
        var verdicts = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool Included(string path) =>
            verdicts.TryGetValue(path, out var keep) ? keep : verdicts[path] = include(path);

        var result = new CoChangeGraphDto();
        var changes = new Dictionary<string, int>(StringComparer.Ordinal);
        var coupled = new List<string[]>();
        foreach (var commit in commits)
        {
            result.CommitsScanned++;
            var files = commit.Where(Included).ToArray();
            foreach (var file in files) changes[file] = changes.GetValueOrDefault(file) + 1;

            if (files.Length > maxFilesPerCommit) result.CommitsSkipped++;
            else if (files.Length > 1) coupled.Add(files);
        }

        var top = changes
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(maxNodes)
            .Select(kv => kv.Key)
            .ToList();
        var index = top.Select((path, i) => (path, i)).ToDictionary(t => t.path, t => t.i, StringComparer.Ordinal);

        var weights = new Dictionary<(int, int), int>();
        foreach (var files in coupled)
        {
            var ids = files.Where(index.ContainsKey).Select(f => index[f]).Order().ToArray();
            for (var a = 0; a < ids.Length; a++)
                for (var b = a + 1; b < ids.Length; b++)
                    weights[(ids[a], ids[b])] = weights.GetValueOrDefault((ids[a], ids[b])) + 1;
        }

        var edges = weights
            .Where(kv => kv.Value >= minWeight)
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key.Item1)
            .ThenBy(kv => kv.Key.Item2)
            .Take(maxEdges)
            .ToList();

        // Renumber the nodes that kept an edge, in rank order.
        var kept = edges.SelectMany(e => new[] { e.Key.Item1, e.Key.Item2 }).Distinct().Order().ToList();
        var renumber = kept.Select((old, i) => (old, i)).ToDictionary(t => t.old, t => t.i);

        result.Nodes = kept.Select(old => new CoChangeNodeDto
        {
            Path = top[old],
            Directory = top[old].Contains('/') ? top[old][..top[old].IndexOf('/')] : string.Empty,
            Changes = changes[top[old]]
        }).ToList();
        result.Edges = edges.Select(e => new CoChangeEdgeDto
        {
            Source = renumber[e.Key.Item1],
            Target = renumber[e.Key.Item2],
            Weight = e.Value
        }).ToList();
        return result;
    }
}
