using FluentValidation;

namespace PoRepoLineTracker.Api.Features.Insights;

/// <summary>
/// Settings → Weekly digest. Under <c>/api/settings</c> because that is where the page reads its
/// settings from, but owned by this slice: the digest is the portfolio insights delivered weekly,
/// and slices may not reach into each other for the query it is built from.
/// </summary>
internal static class DigestEndpoints
{
    internal static void MapDigestEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var digest = endpoints.MapGroup("/api/settings/digest")
            .WithTags("Settings")
            .RequireAuthorization();

        digest.MapGet("", async (HttpContext ctx, DigestSettingsStore store) =>
        {
            if (!ctx.User.TryGetUserId(out var userId))
                return Results.Unauthorized();

            return Results.Ok(ToDto(await store.GetAsync(userId)));
        })
        .WithName("GetDigestSettings");

        digest.MapPut("", async (HttpContext ctx, DigestSettingsStore store, IValidator<DigestSettingsDto> validator,
            DigestSettingsDto settings, CancellationToken cancellationToken) =>
        {
            if (!ctx.User.TryGetUserId(out var userId))
                return Results.Unauthorized();

            if (validator.Validate(settings) is { IsValid: false } result)
                return Results.ValidationProblem(result.ToDictionary());

            var url = settings.WebhookUrl?.Trim();
            if (!string.IsNullOrEmpty(url) && await WebhookUrlGuard.CheckAsync(url, cancellationToken) is { } refused)
                return UrlProblem(refused);

            var row = await store.GetAsync(userId) ?? new DigestSettingsEntity { RowKey = userId.ToString() };
            if (!string.IsNullOrEmpty(url)) store.SetWebhookUrl(row, url);

            if (settings.Enabled && store.ReadWebhookUrl(row) is null)
                return UrlProblem("Add a webhook URL to switch the digest on.");

            row.Enabled = settings.Enabled;
            row.Day = (int)settings.Day;
            await store.SaveAsync(row);
            return Results.Ok(ToDto(row));
        })
        .WithName("SaveDigestSettings");

        // Sends this week's digest now, to the URL in the body if one was typed, else the saved one.
        // Does not count as the scheduled send. Rate-limited like the other expensive writes: each
        // call runs the portfolio query and an outbound POST.
        digest.MapPost("/test", async (HttpContext ctx, DigestSettingsStore store, WeeklyDigestSender sender,
            DigestSettingsDto settings, CancellationToken cancellationToken) =>
        {
            if (!ctx.User.TryGetUserId(out var userId))
                return Results.Unauthorized();

            var url = !string.IsNullOrWhiteSpace(settings.WebhookUrl)
                ? settings.WebhookUrl.Trim()
                : await store.GetAsync(userId) is { } row ? store.ReadWebhookUrl(row) : null;
            if (url is null)
                return UrlProblem("Add a webhook URL first.");
            // A refused address is the caller's input (400), not an upstream failure (502).
            if (await WebhookUrlGuard.CheckAsync(url, cancellationToken) is { } refused)
                return UrlProblem(refused);

            var error = await sender.SendAsync(userId, url, cancellationToken);
            return error is null
                ? Results.NoContent()
                : Results.Problem(detail: error, statusCode: StatusCodes.Status502BadGateway, title: "The digest was not delivered");
        })
        .RequireRateLimiting(RateLimitPolicies.Analysis)
        .WithName("SendTestDigest");
    }

    private static IResult UrlProblem(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(DigestSettingsDto.WebhookUrl)] = [message] });

    private static DigestSettingsDto ToDto(DigestSettingsEntity? row) => row is null
        ? new DigestSettingsDto()
        : new DigestSettingsDto
        {
            Enabled = row.Enabled,
            Day = (DayOfWeek)row.Day,
            MaskedWebhookUrl = string.IsNullOrEmpty(row.ProtectedWebhookUrl) ? null : row.MaskedWebhookUrl,
            LastSentUtc = row.LastSentUtc,
            LastError = string.IsNullOrEmpty(row.LastError) ? null : row.LastError
        };
}
