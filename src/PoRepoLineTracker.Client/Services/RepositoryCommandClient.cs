using System.Net;
using Microsoft.Extensions.Logging;
using PoRepoLineTracker.Shared.Domain;
using Radzen;

namespace PoRepoLineTracker.Client.Services;

/// <summary>
/// The destructive repository commands — delete one, delete all, queue a re-analysis — with their
/// confirmation prompt, their toast and their logging in one place.
///
/// <para><b>What this replaces.</b> Repositories.razor carried three near-identical blocks: call the
/// API, branch on the status code, raise a success toast or an error toast, log the outcome. Around
/// forty lines each, differing only in the URL and the wording. Three copies of an error path is
/// three chances for one of them to quietly stop notifying — and a delete that silently fails looks
/// exactly like a delete that worked until the page is reloaded.</para>
///
/// <para><b>What it deliberately does NOT own.</b> Page state. Removing the row from the grid,
/// tracking which repository is mid-reanalysis, and restarting the poll all stay on the page,
/// because they are about what the user is looking at rather than about the command. This returns a
/// plain bool and lets the caller decide what to redraw.</para>
/// </summary>
public sealed class RepositoryCommandClient(
    HttpClient http,
    DialogService dialogService,
    NotificationService notificationService,
    ILogger<RepositoryCommandClient> logger)
{
    /// <summary>Radzen's Confirm returns bool? — null when dismissed, which is not consent.</summary>
    public async Task<bool> ConfirmAsync(string message, string title, string okButtonText) =>
        await dialogService.Confirm(message, title,
            new ConfirmOptions { OkButtonText = okButtonText, CancelButtonText = "Cancel" }) == true;

    public Task<bool> ConfirmDeleteAsync(GitHubRepository repo) => ConfirmAsync(
        $"Are you sure you want to delete '{repo.Owner}/{repo.Name}'? This will remove all associated data.",
        "Delete Repository", "Delete");

    public Task<bool> ConfirmRemoveAllAsync() => ConfirmAsync(
        "Remove all tracked repositories and start clean?\n\nThis deletes all commit history, code-health snapshots, local clones, and webhooks for your repositories. Your account and settings stay. This cannot be undone.",
        "Remove All Repositories", "Remove All");

    public Task<bool> ConfirmReanalyzeAsync(GitHubRepository repo) => ConfirmAsync(
        $"Re-analyze '{repo.Owner}/{repo.Name}' from scratch?\n\nThis will delete all existing commit data "
        + "and re-analyze the entire repository using your current file extension settings. This may take "
        + "some time for repositories with many commits.",
        "Re-analyze Repository", "Re-analyze");

    public Task<bool> DeleteAsync(RepositoryId repositoryId, string label) =>
        SendAsync(() => http.DeleteAsync($"/api/repositories/{repositoryId}"),
            successSummary: "Deleted",
            successDetail: $"Repository '{label}' deleted successfully!",
            failureVerb: "delete repository",
            context: repositoryId.ToString());

    public Task<bool> RemoveAllAsync() =>
        SendAsync(() => http.DeleteAsync("/api/repositories/all"),
            successSummary: "Success",
            successDetail: "All repositories and data have been successfully removed!",
            failureVerb: "remove all repositories",
            context: "all");

    /// <param name="announce">False where the live activity feed is on screen and streaming: it
    /// shows the job starting, so a toast saying the same thing is noise.</param>
    public Task<bool> QueueReanalysisAsync(RepositoryId repositoryId, string label, bool announce = true) =>
        SendAsync(() => http.PostAsync($"/api/repositories/{repositoryId}/reanalyze", content: null),
            successSummary: announce ? "Re-analysis started" : null,
            successDetail: $"'{label}' is being re-analyzed with your current file extension settings. This page updates when it finishes.",
            failureVerb: "start re-analysis",
            context: repositoryId.ToString());

    /// <summary>Every tracked repository, after Settings changed what counts as a line.</summary>
    public Task<bool> QueueReanalysisOfAllAsync() =>
        SendAsync(() => http.PostAsync("/api/repositories/reanalyze-all", content: null),
            successSummary: "Saved and re-analyzing",
            successDetail: "Your repositories are being re-analyzed with the new counting rules. The Repositories page shows the progress.",
            failureVerb: "start re-analysis",
            context: "all");

    /// <summary>
    /// The one copy of call-branch-notify-log.
    ///
    /// <para>A thrown exception and a non-success status are reported identically to the user on
    /// purpose: both mean the command did not happen, and the distinction between "the server said
    /// no" and "the request never arrived" is not one the person clicking Delete can act on. The
    /// log keeps the difference.</para>
    /// </summary>
    private async Task<bool> SendAsync(
        Func<Task<HttpResponseMessage>> send,
        string? successSummary,
        string successDetail,
        string failureVerb,
        string context)
    {
        try
        {
            using var response = await send();

            if (response.IsSuccessStatusCode)
            {
                if (successSummary is not null) Notify(NotificationSeverity.Success, successSummary, successDetail, 4000);
                logger.LogInformation("{Verb} succeeded for {Context}", failureVerb, context);
                return true;
            }

            // Not a failure of the command, so not the red "Failed to ...: Conflict" toast. The
            // server refuses re-analyse and delete while an analysis holds the repository (409)
            // and rate-limits re-analyse (429); both clear by waiting.
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests)
            {
                var busy = response.StatusCode is HttpStatusCode.Conflict;
                Notify(NotificationSeverity.Warning,
                    busy ? "Analysis is still running" : "Too many requests",
                    busy ? $"Could not {failureVerb} yet — try again when the analysis finishes." : "Try again in a minute.",
                    6000);
                logger.LogWarning("{Verb} refused for {Context}. Status: {StatusCode}", failureVerb, context, response.StatusCode);
                return false;
            }

            Notify(NotificationSeverity.Error, "Error", $"Failed to {failureVerb}: {response.StatusCode}", 6000);
            logger.LogError("Failed to {Verb} for {Context}. Status: {StatusCode}",
                failureVerb, context, response.StatusCode);
            return false;
        }
        catch (Exception ex)
        {
            Notify(NotificationSeverity.Error, "Error", $"Error trying to {failureVerb}: {ex.Message}", 6000);
            logger.LogError(ex, "Error during {Verb} for {Context}", failureVerb, context);
            return false;
        }
    }

    private void Notify(NotificationSeverity severity, string summary, string detail, double duration) =>
        notificationService.Notify(new NotificationMessage
        {
            Severity = severity,
            Summary = summary,
            Detail = detail,
            Duration = duration
        });
}
