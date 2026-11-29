namespace PoRepoLineTracker.Api.Features.PullRequests;

internal static class PullRequestEndpoints
{
    internal static void MapPullRequestEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var pullRequests = endpoints.MapGroup("/api/repositories")
            .WithTags("PullRequests")
            .RequireAuthorization();

        // ?days= 90 (default) or 365; anything else is clamped into that range. GitHub failures
        // come back as an ErrorResponse whose Code the card branches on: github_rate_limited (429,
        // with Retry-After), github_unavailable (503), github_missing_scope / github_not_connected /
        // github_token_rejected / github_sso_required / github_forbidden (403), repository_not_visible (404).
        pullRequests.MapGet("/{repositoryId}/pull-requests", async (RepositoryId repositoryId, int? days, HttpContext ctx,
            GetPullRequestMetricsQueryHandler handler, IRepositoryDataService repoDataService, CancellationToken cancellationToken) =>
        {
            if (!ctx.User.TryGetUserId(out var userId))
                return Results.Unauthorized();

            var (repository, error) = await RepositoryOwnership.AuthorizeAsync(repoDataService, repositoryId, userId, "read pull requests for");
            if (error != null) return error;

            try
            {
                return Results.Ok(await handler.Handle(new GetPullRequestMetricsQuery(repository!, userId, Math.Clamp(days ?? 90, 7, 365)), cancellationToken));
            }
            catch (PullRequestMetricsException ex)
            {
                if (ex.RetryAfterSeconds is > 0)
                    ctx.Response.Headers.RetryAfter = ex.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(ex.Error, AppJsonSerializerContext.Default.ErrorResponse, statusCode: ex.Error.Status);
            }
            catch (HttpRequestException ex)
            {
                // Network failure, or the resilience pipeline's circuit is open.
                Serilog.Log.Warning(ex, "GitHub GraphQL unreachable for {RepositoryId}", repositoryId);
                return Results.Json(GetPullRequestMetricsQueryHandler.Error(StatusCodes.Status503ServiceUnavailable, "github_unavailable",
                    "GitHub is unavailable", "Could not reach GitHub. Try again in a few minutes."),
                    AppJsonSerializerContext.Default.ErrorResponse, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
        .WithName("GetPullRequestMetrics");
    }
}
