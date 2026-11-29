using System.Text;
using FluentValidation;
using Microsoft.Extensions.Http.Resilience;
using OpenTelemetry;

namespace PoRepoLineTracker.Api.Features.Insights;

/// <summary>
/// Builds one user's digest and POSTs it. Shared by the hourly sweep and "Send test now", so a
/// test exercises exactly the path the scheduled send takes, guard included.
///
/// <para><b>The URL is a secret.</b> It never reaches a log line or a trace: logs get
/// <see cref="DigestSettingsStore.Mask"/>, the named client has its request loggers removed (they
/// print the full URI), and the send runs under <see cref="SuppressInstrumentationScope"/> so the
/// HttpClient span, which records <c>url.full</c>, is never created and never exported to App
/// Insights. Exceptions are logged by type only, since a handler's message can quote the
/// address.</para>
/// </summary>
internal sealed class WeeklyDigestSender(
    IHttpClientFactory httpClientFactory,
    WeeklyDigestBuilder builder,
    ILogger<WeeklyDigestSender> logger)
{
    /// <returns>Null when the webhook accepted the digest; otherwise why not, in words for the user.</returns>
    public async Task<string?> SendAsync(UserId userId, string webhookUrl, CancellationToken cancellationToken)
    {
        if (await WebhookUrlGuard.CheckAsync(webhookUrl, cancellationToken) is { } refused) return refused;

        var webhook = new Uri(webhookUrl);
        var masked = DigestSettingsStore.Mask(webhookUrl);
        var body = DigestPayload.Build(await builder.BuildAsync(userId, cancellationToken), webhook);

        try
        {
            using var noTrace = SuppressInstrumentationScope.Begin();
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await httpClientFactory.CreateClient(WebhookUrlGuard.ClientName)
                .PostAsync(webhook, content, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Weekly digest for {UserId} delivered to {Webhook}", userId, masked);
                return null;
            }

            logger.LogWarning("Weekly digest webhook {Webhook} answered {Status}", masked, (int)response.StatusCode);
            return $"The webhook answered {(int)response.StatusCode} {response.ReasonPhrase}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Timeouts (Polly's or HttpClient's), refused connections, the guard's own refusal,
            // an open circuit. By type only: see the class remarks.
            logger.LogWarning("Weekly digest webhook {Webhook} failed: {Error}", masked, ex.GetType().Name);
            return "The webhook could not be reached.";
        }
    }
}

/// <summary>
/// Wakes hourly and sends every digest that is due (<see cref="DigestSchedule"/>).
///
/// <para>ponytail: one process, no lease. App Service F1 runs a single instance, so two sweeps
/// can never race for the same row; scaling out would need a blob lease or an ETag-conditional
/// claim on the row before sending.</para>
/// </summary>
internal sealed class WeeklyDigestService(IServiceScopeFactory scopes, ILogger<WeeklyDigestService> logger) : BackgroundService
{
    /// <summary>
    /// The first sweep soon after start rather than an hour in: the F1 host sleeps after twenty
    /// idle minutes, so for a lightly used app "an hour after start" may never come.
    /// </summary>
    private static readonly TimeSpan FirstSweepDelay = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstSweepDelay, stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                await SweepAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown.
        }
    }

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<DigestSettingsStore>();
        var sender = scope.ServiceProvider.GetRequiredService<WeeklyDigestSender>();

        List<DigestSettingsEntity> rows;
        try
        {
            rows = await store.GetEnabledAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Weekly digest sweep could not read settings; trying again next hour");
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var row in rows.Where(r => DigestSchedule.IsDue(r.Enabled, (DayOfWeek)r.Day, r.LastAttemptUtc, now)))
        {
            var userId = row.GetUserId();
            try
            {
                var url = store.ReadWebhookUrl(row);
                var error = url is null
                    ? "The saved webhook URL can no longer be read. Paste it again in Settings."
                    : await sender.SendAsync(userId, url, cancellationToken);
                await store.RecordAttemptAsync(userId, now, error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not recorded as an attempt, so the next sweep tries again: this is our failure
                // (storage, the summary query), not the webhook's.
                logger.LogWarning(ex, "Weekly digest for {UserId} could not be built", userId);
            }
        }
    }
}

/// <summary>The digest's registrations, kept in its slice so the composition root gains one line.</summary>
internal static class WeeklyDigestRegistration
{
    internal static IServiceCollection AddWeeklyDigest(this IServiceCollection services)
    {
        services.AddScoped<IValidator<DigestSettingsDto>, DigestSettingsValidator>();
        services.AddScoped<DigestSettingsStore>();
        services.AddScoped<WeeklyDigestBuilder>();
        services.AddScoped<WeeklyDigestSender>();
        services.AddHostedService<WeeklyDigestService>();

        services.AddHttpClient(WebhookUrlGuard.ClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
            // Every connection goes through the guard, and nothing is followed elsewhere: see WebhookUrlGuard.
            // No proxy, because a proxy would make the guard check the proxy's address, not the target's.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = WebhookUrlGuard.ConnectAsync,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            })
            // The default request loggers print the full URI, which here is the secret.
            .RemoveAllLoggers()
            // The same standard pipeline the GitHub client uses, tightened: a digest is not worth
            // holding a request for a minute. A retried POST after an attempt timeout can post
            // twice; a duplicate digest is the better failure than a lost one. Per authority, so
            // one user's dead webhook cannot open the circuit for everyone else's.
            .AddStandardResilienceHandler(options =>
            {
                options.Retry.MaxRetryAttempts = 2;
                options.Retry.UseJitter = true;
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(5);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(20);
            })
            .SelectPipelineByAuthority();

        return services;
    }
}
