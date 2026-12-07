using Microsoft.Extensions.Caching.Hybrid;
using Serilog;

namespace PoRepoLineTracker.Api.Features.Similarity;

/// <summary>
/// <c>GET /api/repositories/{repositoryId}/similar</c>: the caller's other repositories most like
/// this one, by TF-IDF cosine over name, GitHub description, the first 2 KB of the README and the
/// newest snapshot's top file extensions (<see cref="RepositorySimilarity"/>).
///
/// <para><b>Per user, by construction.</b> It only ever reads the caller's own rows, with the
/// caller's own GitHub token, and the GitHub answers are cached under the user's id, so a private
/// README read with one user's token can never be served to another user tracking the same name.
/// A repository id that is not among the caller's own answers 404.</para>
/// </summary>
internal static class SimilarityEndpoints
{
    /// <summary>Concurrent GitHub calls while filling an empty cache.</summary>
    private const int MaxParallelGitHubCalls = 4;

    private const int TopExtensions = 5;

    /// <summary>A README rarely changes; six hours keeps a busy portfolio far below GitHub's limits.</summary>
    private static readonly HybridCacheEntryOptions AboutCacheOptions =
        new() { Expiration = TimeSpan.FromHours(6), LocalCacheExpiration = TimeSpan.FromHours(6) };

    internal sealed record RepositoryText(RepositoryId Id, string Owner, string Name, string Text);

    internal static void MapSimilarityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/repositories/{repositoryId}/similar", async (
            RepositoryId repositoryId,
            HttpContext ctx,
            IRepositoryDataService repositoryData,
            IUserService userService,
            IGitHubService gitHub,
            HybridCache cache,
            CancellationToken cancellationToken) =>
        {
            if (!ctx.User.TryGetUserId(out var userId))
                return Results.Unauthorized();

            var texts = await GetTextsAsync(userId, repositoryData, userService, gitHub, cache, cancellationToken, repositoryId);
            var similar = Rank(texts, repositoryId);
            return similar is null ? Results.NotFound($"Repository {repositoryId} not found.") : Results.Ok(similar);
        })
        .WithTags("Repositories")
        .RequireAuthorization()
        .WithName("GetSimilarRepositories");
    }

    /// <summary>The target's nearest neighbours among <paramref name="texts"/>; null when the target is not one of them.</summary>
    internal static List<SimilarRepositoryDto>? Rank(IReadOnlyList<RepositoryText> texts, RepositoryId target)
    {
        var index = -1;
        for (var i = 0; i < texts.Count; i++)
        {
            if (texts[i].Id == target) { index = i; break; }
        }
        if (index < 0) return null;

        var vectors = RepositorySimilarity.Vectorize([.. texts.Select(t => t.Text)]);
        return RepositorySimilarity.TopMatches(vectors, index)
            .Where(m => m.Score > 0)
            .Select(m => new SimilarRepositoryDto
            {
                Id = texts[m.Index].Id,
                Owner = texts[m.Index].Owner,
                Name = texts[m.Index].Name,
                Percent = Math.Round(Math.Clamp(m.Score, 0, 1) * 100, 1),
            })
            .ToList();
    }

    internal static async Task<List<RepositoryText>> GetTextsAsync(
        UserId userId, IRepositoryDataService repositoryData, IUserService userService, IGitHubService gitHub,
        HybridCache cache, CancellationToken cancellationToken, RepositoryId? requiredId = null)
    {
        var rows = await repositoryData.GetAllRepositoriesWithCommitsAsync(userId);
        // Short-circuit before fetching GitHub metadata if the requested repository isn't in the user's portfolio.
        if (requiredId is { } id && !rows.Any(r => r.Repository.Id == id)) return [];
        var token = await userService.ResolveGitHubTokenAsync(userId);
        var texts = new RepositoryText[rows.Count];

        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Count),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelGitHubCalls, CancellationToken = cancellationToken },
            async (i, ct) =>
            {
                var (repository, commits) = rows[i];
                var about = await GetAboutAsync(userId, repository, token, gitHub, cache, ct);
                texts[i] = new RepositoryText(repository.Id, repository.Owner, repository.Name,
                    RepositorySimilarity.BuildText(repository.Name, about.Description, about.Readme, TopExtensionsOf(commits)));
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
        // An upload is not on GitHub: its name and file types are all there is to compare.
        if (repository.IsUpload) return new RepositoryAbout(string.Empty, string.Empty);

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
