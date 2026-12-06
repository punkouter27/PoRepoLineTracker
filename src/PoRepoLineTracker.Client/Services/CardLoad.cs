using System.Net;

namespace PoRepoLineTracker.Client.Services;

/// <summary>
/// The loading flag and error line a data card hands to <c>ChartCard</c> (IsLoading, ErrorMessage),
/// and the one copy of the fetch / catch / log sequence each card used to write out by hand.
/// </summary>
public sealed class CardLoad
{
    public bool IsLoading { get; private set; }

    /// <summary>The user-facing failure, or null.</summary>
    public string? Error { get; private set; }

    /// <param name="load">The fetch (and whatever the card derives from it).</param>
    /// <param name="failure">The card's words for a failure, e.g. "Could not load hotspots"; the exception's message follows it.</param>
    /// <param name="logger">Where the exception is logged.</param>
    /// <param name="onNotFound">
    /// Run on a 404 (the repository has never been analysed) instead of showing an error with a Retry
    /// that cannot help. Null: a 404 is an error like any other.
    /// </param>
    public async Task RunAsync(Func<Task> load, string failure, ILogger logger, Action? onNotFound = null)
    {
        IsLoading = true;
        Error = null;
        try
        {
            await load();
        }
        catch (HttpRequestException ex) when (onNotFound is not null && ex.StatusCode == HttpStatusCode.NotFound)
        {
            onNotFound();
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            logger.LogWarning(ex, "{Failure}", failure);
            Error = $"{failure}. Could not reach the server — check that it is running and try again.";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Failure}", failure);
            Error = $"{failure}: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
