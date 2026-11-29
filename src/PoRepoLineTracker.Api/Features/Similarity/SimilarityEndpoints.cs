using Microsoft.Extensions.Caching.Hybrid;
using Serilog;

namespace PoRepoLineTracker.Api.Features.Similarity;

/// <summary>
/// <c>GET /api/repositories/similarity-text</c>: for every repository the caller tracks, the text
/// the browser embeds for the "Similar repositories" card — name, GitHub description, the first
/// 2 KB of the README and the newest snapshot's top file extensions.
///
/// <para><b>Per user, by construction.</b> It only ever reads the caller's own rows, with the
/// caller's own GitHub token, and the GitHub answers are cached under the user's id, so a private
/// README read with one user's token can never be served to another user tracking the same name.</para>
///
/// <para><b>One call for the whole portfolio</b> rather than one per repository: the card needs
/// every text anyway, and N requests would be N table reads of the same rows.</para>
/// </summary>
internal static class SimilarityEndpoints
{
    /// <summary>Concurrent GitHub calls while filling an empty cache.</summary>
    private const int MaxParallelGitHubCalls = 4;

    private const int TopExtensions = 5;

    /// <summary>A README rarely changes; six hours keeps a busy portfolio far below GitHub's limits.</summary>
    private static readonly HybridCacheEntryOptions AboutCacheOptions =
        new() { Expiration = TimeSpan.FromHours(6), LocalCacheExpiration = TimeSpan.FromHours(6) };

    internal static void MapSimilarityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/repositories/similarity-text", async (
            HttpContext ctx,
            IRepositoryDataService repositoryData,
            IUserService userService,
            IGitHubService gitHub,
            HybridCache cache,
            CancellationToken cancellationToken) =>
        {
            if (!ctx.User.TryGetUserId(out var userId))
                return Results.Unauthorized();

            return Results.Ok(await GetTextsAsync(userId, repositoryData, userService, gitHub, cache, cancellationToken));
        })
        .WithTags("Repositories")
        .RequireAuthorization()
        .WithName("GetRepositorySimilarityText");
    }

    internal static async Task<List<RepositoryTextDto>> GetTextsAsync(
        UserId userId, IRepositoryDataService repositoryData, IUserService userService, IGitHubService gitHub,
        HybridCache cache, CancellationToken cancellationToken)
    {
        // ponytail: reads every commit row to find each newest snapshot, like Insights does; a
        // "latest snapshot" query is the upgrade if portfolios grow large.
        var rows = await repositoryData.GetAllRepositoriesWithCommitsAsync(userId);
        var token = await userService.ResolveGitHubTokenAsync(userId);
        var texts = new RepositoryTextDto[rows.Count];

        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Count),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelGitHubCalls, CancellationToken = cancellationToken },
            async (i, ct) =>
            {
                var (repository, commits) = rows[i];
                var about = await GetAboutAsync(userId, repository, token, gitHub, cache, ct);
                texts[i] = new RepositoryTextDto
                {
                    Id = repository.Id,
                    Owner = repository.Owner,
                    Name = repository.Name,
                    Text = RepositorySimilarity.BuildText(repository.Name, about.Description, about.Readme, TopExtensionsOf(commits)),
                };
            });

        return [.. texts];
    }

    /// <summary>The newest snapshot's extensions by line count; commits arrive oldest first.</summary>
    internal static IEnumerable<string> TopExtensionsOf(IReadOnlyList<CommitLineCount> commits) =>
        commits.Count == 0
            ? []
            : commits[^1].LinesByFileType
                .Where(kv => kv.Value > 0)
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(TopExtensions)
                .Select(kv => kv.Key);

    /// <summary>
    /// Description + README, cached per user and repository. A GitHub failure degrades to the
    /// name and extensions alone (and is not cached, so the next visit retries): the card must
    /// never fail because one README could not be read.
    /// </summary>
    private static async Task<RepositoryAbout> GetAboutAsync(
        UserId userId, GitHubRepository repository, string? token, IGitHubService gitHub, HybridCache cache, CancellationToken cancellationToken)
    {
        try
        {
            return await cache.GetOrCreateAsync(
                $"github:about:{userId}:{repository.Owner}/{repository.Name}",
                (gitHub, repository.Owner, repository.Name, token),
                static async (s, ct) =>
                {
                    var (description, readme) = await s.gitHub.GetRepositoryAboutAsync(s.Owner, s.Name, s.token, RepositorySimilarity.ReadmeChars, ct);
                    return new RepositoryAbout(description, readme);
                },
                AboutCacheOptions,
                cancellationToken: cancellationToken);
        }
        // Any failure (HTTP error, resilience timeout, open circuit), but not the caller leaving.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Warning(ex, "Similarity: could not read description/README of {Owner}/{Name}", repository.Owner, repository.Name);
            return new RepositoryAbout(string.Empty, string.Empty);
        }
    }

    internal sealed record RepositoryAbout(string Description, string Readme);
}
