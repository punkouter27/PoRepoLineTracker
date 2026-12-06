using System.Net;
using PoRepoLineTracker.Shared.Domain;
using PoRepoLineTracker.Shared.Models;
using PoRepoLineTracker.Shared.Models.Dtos;
using PoRepoLineTracker.Shared.Serialization;

namespace PoRepoLineTracker.Client.Services;

/// <summary>
/// Typed API client replacing raw HttpClient calls across .razor components (Rule 14).
/// </summary>
public sealed class RepoApiClient(HttpClient http)
{
    public Task<List<GitHubRepository>?> GetRepositoriesAsync(CancellationToken ct = default) =>
        http.GetAppJsonAsync("/api/repositories", AppJsonSerializerContext.Default.ListGitHubRepository, ct);

    public Task<AnalysisProgressDto?> GetAnalysisProgressAsync(RepositoryId repositoryId, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/analysis-progress", AppJsonSerializerContext.Default.AnalysisProgressDto, ct);

    public Task<List<RepositoryLineCountHistoryDto>?> GetAllChartsAsync(int days, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/allcharts/{days}", AppJsonSerializerContext.Default.ListRepositoryLineCountHistoryDto, ct);

    public Task<List<DailyLineCountDto>?> GetLineHistoryAsync(RepositoryId repositoryId, int days, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/linehistory/{days}", AppJsonSerializerContext.Default.ListDailyLineCountDto, ct);

    public Task<List<FileExtensionPercentageDto>?> GetFileExtensionPercentagesAsync(RepositoryId repositoryId, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/file-extension-percentages", AppJsonSerializerContext.Default.ListFileExtensionPercentageDto, ct);

    /// <summary>The caller's other repositories most like this one, best first (Similar repositories card).</summary>
    public Task<List<SimilarRepositoryDto>?> GetSimilarRepositoriesAsync(RepositoryId repositoryId, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/similar", AppJsonSerializerContext.Default.ListSimilarRepositoryDto, ct);

    public Task<List<PunchcardItemDto>?> GetPunchcardAsync(RepositoryId repositoryId, int days, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/punchcard/{days}", AppJsonSerializerContext.Default.ListPunchcardItemDto, ct);

    public Task<List<ContributorStatsDto>?> GetContributorsAsync(RepositoryId repositoryId, int days, int topN = 10, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/contributors/{days}?topN={topN}", AppJsonSerializerContext.Default.ListContributorStatsDto, ct);

    public Task<HotspotsDto?> GetHotspotsAsync(RepositoryId repositoryId, int days, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/hotspots/{days}", AppJsonSerializerContext.Default.HotspotsDto, ct);

    /// <summary>The metrics, or the server's <see cref="ErrorResponse"/> (its Code says which GitHub failure) — never throws on a status.</summary>
    public async Task<(PullRequestMetricsDto? Metrics, ErrorResponse? Error)> GetPullRequestMetricsAsync(RepositoryId repositoryId, int days, CancellationToken ct = default)
    {
        using var response = await http.GetAsync($"/api/repositories/{repositoryId}/pull-requests?days={days}", ct);
        if (response.IsSuccessStatusCode)
            return (await response.Content.ReadAppJsonAsync(AppJsonSerializerContext.Default.PullRequestMetricsDto, ct), null);

        ErrorResponse? error = null;
        try { error = await response.Content.ReadAppJsonAsync(AppJsonSerializerContext.Default.ErrorResponse, ct); }
        catch (System.Text.Json.JsonException) { }
        return (null, error is { Detail.Length: > 0 } ? error : new ErrorResponse { Status = (int)response.StatusCode, Detail = $"The server answered {(int)response.StatusCode}." });
    }

    public Task<CoChangeGraphDto?> GetCoChangeGraphAsync(RepositoryId repositoryId, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/cochange", AppJsonSerializerContext.Default.CoChangeGraphDto, ct);

    /// <summary>Every counted file (up to 1500, largest first) with its commits in the range: the file city.</summary>
    public Task<HotspotsDto?> GetFileCityAsync(RepositoryId repositoryId, int days, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/repositories/{repositoryId}/hotspots/{days}?all=true", AppJsonSerializerContext.Default.HotspotsDto, ct);

    public Task<PortfolioInsightsDto?> GetPortfolioInsightsAsync(CancellationToken ct = default) =>
        http.GetAppJsonAsync("/api/insights/portfolio", AppJsonSerializerContext.Default.PortfolioInsightsDto, ct);

    /// <summary>Marks a commit as an import (left out of activity figures) or clears the mark.</summary>
    public async Task SetCommitImportAsync(RepositoryId repositoryId, string fullSha, bool isImport, CancellationToken ct = default)
    {
        using var response = await http.PutAppJsonAsync($"/api/repositories/{repositoryId}/commits/{fullSha}/import",
            new CommitImportMarkDto { IsImport = isImport }, AppJsonSerializerContext.Default.CommitImportMarkDto, ct);
        response.EnsureSuccessStatusCode();
    }

    public Task<YearInReviewDto?> GetYearInReviewAsync(int year, int offsetMinutes, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/insights/year/{year}?offset={offsetMinutes}", AppJsonSerializerContext.Default.YearInReviewDto, ct);

    public Task<DiagReportDto?> GetDiagAsync(CancellationToken ct = default) =>
        http.GetAppJsonAsync("/api/diag", AppJsonSerializerContext.Default.DiagReportDto, ct);

    public Task<List<CodeHealthSummaryDto>?> GetCodeHealthSummaryAsync(CancellationToken ct = default) =>
        http.GetAppJsonAsync("/api/code-health", AppJsonSerializerContext.Default.ListCodeHealthSummaryDto, ct);

    public Task<CodeHealthTrendDto?> GetCodeHealthTrendAsync(RepositoryId repositoryId, CancellationToken ct = default) =>
        http.GetAppJsonAsync($"/api/code-health/{repositoryId}/trend", AppJsonSerializerContext.Default.CodeHealthTrendDto, ct);

    public async Task<(CodeHealthDto? Report, HttpStatusCode Status)> GetCodeHealthAsync(RepositoryId repositoryId, CancellationToken ct = default)
    {
        using var response = await http.GetAsync($"/api/code-health/{repositoryId}", ct);
        if (!response.IsSuccessStatusCode)
        {
            return (null, response.StatusCode);
        }

        return (await response.Content.ReadAppJsonAsync(AppJsonSerializerContext.Default.CodeHealthDto, ct), response.StatusCode);
    }

    public async Task<(List<GitHubUserRepositoryDto>? Repos, HttpStatusCode Status, string? ErrorDetail)> GetGitHubUserRepositoriesAsync(CancellationToken ct = default)
    {
        using var response = await http.GetAsync("/api/github/user-repositories", ct);
        if (response.IsSuccessStatusCode)
        {
            return (await response.Content.ReadAppJsonAsync(AppJsonSerializerContext.Default.ListGitHubUserRepositoryDto, ct), response.StatusCode, null);
        }

        return (null, response.StatusCode, await ProblemDetailsParser.TryExtractDetailAsync(response, ct));
    }

    public async Task<(BulkAddResult? Result, HttpStatusCode Status, string? ErrorDetail)> BulkAddRepositoriesAsync(
        IReadOnlyList<BulkRepositoryDto> repositories,
        CancellationToken ct = default)
    {
        var aggregate = new BulkAddResult();
        HttpStatusCode lastStatus = HttpStatusCode.OK;
        foreach (var chunk in repositories.Chunk(200))
        {
            using var response = await http.PostAppJsonAsync("/api/repositories/bulk", chunk.ToList(),
                AppJsonSerializerContext.Default.ListBulkRepositoryDto, ct);
            lastStatus = response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return (null, lastStatus, await ProblemDetailsParser.TryExtractDetailAsync(response, ct));
            }

            var part = await response.Content.ReadAppJsonAsync(AppJsonSerializerContext.Default.BulkAddResult, ct);
            aggregate.Added.AddRange(part?.Added ?? []);
            aggregate.AlreadyTracked.AddRange(part?.AlreadyTracked ?? []);
        }

        return (aggregate, lastStatus, null);
    }

    public async Task<(AccountDeletedDto? Result, HttpStatusCode Status)> DeleteAccountAsync(CancellationToken ct = default)
    {
        using var response = await http.DeleteAsync("/api/account", ct);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests)
        {
            return (null, response.StatusCode);
        }

        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAppJsonAsync(AppJsonSerializerContext.Default.AccountDeletedDto, ct), response.StatusCode);
    }

    public Task<DigestSettingsDto?> GetDigestSettingsAsync(CancellationToken ct = default) =>
        http.GetAppJsonAsync("/api/settings/digest", AppJsonSerializerContext.Default.DigestSettingsDto, ct);

    public async Task<(DigestSettingsDto? Saved, HttpStatusCode Status, string? Error)> SaveDigestSettingsAsync(
        DigestSettingsDto settings, CancellationToken ct = default)
    {
        using var response = await http.PutAppJsonAsync("/api/settings/digest", settings, AppJsonSerializerContext.Default.DigestSettingsDto, ct);
        if (response.IsSuccessStatusCode)
            return (await response.Content.ReadAppJsonAsync(AppJsonSerializerContext.Default.DigestSettingsDto, ct), response.StatusCode, null);

        return (null, response.StatusCode, await FormatDigestErrorAsync(response, ct));
    }

    public async Task<(HttpStatusCode Status, string? Error)> SendTestDigestAsync(string? webhookUrl, CancellationToken ct = default)
    {
        using var response = await http.PostAppJsonAsync("/api/settings/digest/test",
            new DigestSettingsDto { WebhookUrl = webhookUrl }, AppJsonSerializerContext.Default.DigestSettingsDto, ct);
        return response.IsSuccessStatusCode
            ? (response.StatusCode, null)
            : (response.StatusCode, await FormatDigestErrorAsync(response, ct));
    }

    private static async Task<string> FormatDigestErrorAsync(HttpResponseMessage response, CancellationToken ct) =>
        response.StatusCode == HttpStatusCode.TooManyRequests
            ? "Too many requests. Try again in a minute."
            : await ProblemDetailsParser.TryExtractDetailAsync(response, ct) ?? $"The server answered {(int)response.StatusCode}.";
}
