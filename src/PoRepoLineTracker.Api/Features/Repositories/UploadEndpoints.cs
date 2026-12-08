using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http.Features;
using Serilog;

namespace PoRepoLineTracker.Api.Features.Repositories;

/// <summary>
/// <c>POST /api/repositories/upload</c>: a repository from a zip instead of from GitHub. The
/// second write path beside <c>/bulk</c>, because nothing of an upload goes through GitHub: no
/// owner to validate, no clone URL, no webhook. See <see cref="ZipRepositoryImporter"/> for what
/// is accepted and how.
///
/// <para>Multipart, one file in the field <c>file</c>; <c>?name=</c> overrides the name taken from
/// the file name. An upload whose name matches one of the caller's earlier uploads updates that
/// repository instead of adding a second: a zip with history replaces it, plain source is added
/// as the next snapshot. Either way the repository is re-analysed in full.</para>
/// </summary>
internal static class UploadEndpoints
{
    /// <summary>Uploads in flight per user and name, so two at once cannot import into one directory.</summary>
    private static readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    internal static void MapUploadEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/repositories/upload", UploadAsync)
            .WithTags("Repositories")
            .RequireAuthorization()
            .RequireRateLimiting(RateLimitPolicies.Analysis)
            .WithName("UploadRepositoryZip");
    }

    private static async Task<IResult> UploadAsync(
        HttpContext ctx,
        ZipRepositoryImporter importer,
        IRepositoryDataService repoDataService,
        IGitHubService gitHubService,
        AnalysisQueue queue,
        CancellationToken cancellationToken)
    {
        if (!ctx.User.TryGetUserId(out var userId))
            return Results.Unauthorized();

        // Kestrel's 30 MB default would refuse most zipped repositories. Raised for this route
        // only, and only to the importer's own cap.
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = ZipRepositoryImporter.MaxZipBytes + 1024 * 1024;

        if (!ctx.Request.HasFormContentType)
            return Rejected("Send the zip as multipart/form-data in a field named 'file'.");

        IFormCollection form;
        try
        {
            form = await ctx.Request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = ZipRepositoryImporter.MaxZipBytes + 1024 * 1024 }, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return Rejected($"The upload could not be read. Zips up to {ZipRepositoryImporter.MaxZipBytes / (1024 * 1024)} MB are accepted.");
        }

        var file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
        if (file is null || file.Length == 0)
            return Rejected("No file was uploaded.");
        if (file.Length > ZipRepositoryImporter.MaxZipBytes)
            return Rejected($"Zips up to {ZipRepositoryImporter.MaxZipBytes / (1024 * 1024)} MB are accepted.");
        if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return Rejected("Only .zip files are accepted.");

        var name = ZipRepositoryImporter.RepositoryNameFrom(ctx.Request.Query["name"].FirstOrDefault(), file.FileName);
        var existing = (await repoDataService.GetAllRepositoriesAsync(userId))
            .FirstOrDefault(r => r.IsUpload && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

        // The importer rewrites the directory a running analysis reads.
        if (existing is not null && queue.IsPending(existing.Id))
            return RepositoryEndpoints.AnalysisInProgress();

        var lockKey = $"{userId}/{name}";
        if (!_inFlight.TryAdd(lockKey, 0))
            return RepositoryEndpoints.AnalysisInProgress();

        try
        {
            var repositoryId = existing?.Id ?? RepositoryId.New();
            var authorName = ctx.User.Identity?.Name is { Length: > 0 } login ? login : "Uploader";

            bool hasHistory;
            try
            {
                await using var stream = file.OpenReadStream();
                hasHistory = await Task.Run(() => importer.Import(stream, repositoryId, file.FileName, authorName), cancellationToken);
            }
            catch (ZipImportException ex)
            {
                Log.Information("Zip upload {FileName} refused for user {UserId}: {Reason}", file.FileName, userId, ex.Message);
                if (existing is null)
                    await gitHubService.DeleteLocalRepositoryAsync(GitHubRepository.CloneDirectoryName(repositoryId));
                return Rejected(ex.Message);
            }
            catch (Exception ex) when (IsDiskFull(ex))
            {
                Log.Error(ex, "Zip upload {FileName} ran out of disk space for user {UserId}", file.FileName, userId);
                if (existing is null)
                    await gitHubService.DeleteLocalRepositoryAsync(GitHubRepository.CloneDirectoryName(repositoryId));
                return Results.Json(new ErrorResponse
                {
                    Title = "Not enough storage",
                    Detail = "The server does not have enough free disk space to store this zip. Delete unused repositories or upload a smaller archive.",
                    Code = "insufficient_storage",
                    Status = StatusCodes.Status507InsufficientStorage
                }, AppJsonSerializerContext.Default.ErrorResponse, statusCode: StatusCodes.Status507InsufficientStorage);
            }
            catch
            {
                if (existing is null)
                    await gitHubService.DeleteLocalRepositoryAsync(GitHubRepository.CloneDirectoryName(repositoryId));
                throw;
            }

            GitHubRepository repository;
            if (existing is null)
            {
                repository = new GitHubRepository
                {
                    Id = repositoryId,
                    UserId = userId,
                    Owner = GitHubRepository.UploadOwner,
                    Name = name,
                    LocalPath = GitHubRepository.CloneDirectoryName(repositoryId),
                };
                try
                {
                    await repoDataService.AddRepositoryAsync(repository);
                }
                catch
                {
                    await gitHubService.DeleteLocalRepositoryAsync(repository.LocalPath);
                    throw;
                }

                // No queued stamp needed: a row never attempted is what the startup sweep resumes.
                queue.Enqueue(repository.Id);
            }
            else
            {
                repository = existing;
                await queue.EnqueueReanalysisAsync(repository, repoDataService, full: true);
            }

            Log.Information("Zip upload {FileName} imported as {RepositoryId} ({Kind}, {Action}) for user {UserId}",
                file.FileName, repository.Id, hasHistory ? "history" : "snapshot", existing is null ? "new" : "update", userId);

            var result = new UploadRepositoryResult { Repository = repository, HasHistory = hasHistory, Updated = existing is not null };
            return existing is null
                ? Results.Created($"/api/repositories/{repository.Id}", result)
                : Results.Ok(result);
        }
        finally
        {
            _inFlight.TryRemove(lockKey, out _);
        }
    }

    private static IResult Rejected(string detail) => Results.BadRequest(new ErrorResponse
    {
        Title = "Upload refused",
        Detail = detail,
        Code = "upload_refused",
        Status = StatusCodes.Status400BadRequest
    });

    /// <summary>
    /// Recognises disk-full / quota-exceeded errors from both the OS (<see cref="IOException"/>
    /// with Linux ENOSPC/EDQUOT or Windows ERROR_DISK_FULL) and git's stderr (wrapped in
    /// <see cref="InvalidOperationException"/>).
    /// </summary>
    internal static bool IsDiskFull(Exception ex)
    {
        const int WinErrorDiskFull = 0x70;
        const int WinErrorHandleDiskFull = 0x27;
        const int LinuxNoSpace = 28;
        const int LinuxDiskQuota = 122;

        if (ex is IOException io)
        {
            var code = io.HResult & 0xFFFF;
            if (io.HResult is LinuxNoSpace or LinuxDiskQuota || code is WinErrorDiskFull or WinErrorHandleDiskFull)
                return true;
        }

        return ex.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("Disk quota exceeded", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("not enough space", StringComparison.OrdinalIgnoreCase);
    }
}
