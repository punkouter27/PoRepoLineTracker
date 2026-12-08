using System.IO.Compression;
using System.Text.RegularExpressions;

namespace PoRepoLineTracker.Api.Analysis;

/// <summary>Why an uploaded zip was refused. The message is shown to the user as-is.</summary>
public sealed class ZipImportException(string message) : Exception(message);

/// <summary>
/// Turns an uploaded zip into a git repository in the clone root, in the same <c>repo_{id}</c>
/// directory a GitHub clone uses, so analysis, delete and every reader find it unchanged.
///
/// <para><b>Two kinds of zip.</b> One that carries a <c>.git</c> folder (a zipped clone) brings
/// its whole history: its object store becomes the repository. One without (GitHub's "Download
/// ZIP", any folder of source) becomes one snapshot commit, dated by its newest file. Uploading the
/// same name again adds the next snapshot on top, so a plain-source project still grows a history
/// one upload at a time.</para>
///
/// <para><b>Untrusted input.</b> Every byte is the uploader's, and git runs on it afterwards, so:
/// entries are extracted by hand with every path checked to stay inside the staging folder (zip
/// slip) and a running byte budget (zip bombs, whose declared sizes can lie); an uploaded
/// <c>.git</c> gets a fresh config and loses its hooks, alternates and links to other git
/// directories, because each of those makes git run a program or read a repository of the
/// uploader's choosing; and a snapshot drops every nested <c>.git</c> before <c>git add</c> sees it.</para>
/// </summary>
public sealed partial class ZipRepositoryImporter(GitClient git, IGitHubService gitHub, ILogger<ZipRepositoryImporter> logger)
{
    /// <summary>Largest zip accepted, compressed.</summary>
    public const long MaxZipBytes = 500L * 1024 * 1024;

    /// <summary>Most bytes one zip may expand to.</summary>
    internal const long MaxExtractedBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Most entries one zip may hold.</summary>
    internal const int MaxEntries = 250_000;

    private const string SnapshotEmail = "upload@porepolinetracker.invalid";

    /// <summary>
    /// Imports <paramref name="zip"/> into the repository directory of <paramref name="repositoryId"/>.
    /// Synchronous: it is disk and process work from end to end; callers run it off the request thread.
    /// </summary>
    /// <returns>True when the zip carried history; false for a snapshot.</returns>
    public bool Import(Stream zip, RepositoryId repositoryId, string sourceName, string authorName)
    {
        // Stage on local temp storage, NOT inside LocalRepos: on App Service F1 Linux `/home`
        // shares a 1 GB SMB quota across wwwroot, logs and every clone, while `/tmp` is local disk
        // with gigabytes free. Unpacking an 86 MB zip onto `/home` hit ENOSPC before git even ran.
        var staging = Path.Combine(Path.GetTempPath(), $"porepo-upload-{Guid.NewGuid():N}");
        var workDir = Path.Combine(staging, "work");
        var target = gitHub.ResolveRepositoryPath(GitHubRepository.CloneDirectoryName(repositoryId));
        Directory.CreateDirectory(workDir);
        try
        {
            var newestFile = Extract(zip, workDir);
            var root = FindContentRoot(workDir);

            if (Directory.Exists(Path.Combine(root, ".git")))
            {
                ImportHistory(root, target);
                return true;
            }

            ImportSnapshot(root, staging, target, sourceName, authorName, newestFile);
            return false;
        }
        finally
        {
            DeleteDirectory(staging);
        }
    }

    private void ImportHistory(string root, string target)
    {
        var uploadedGitDir = Path.Combine(root, ".git");
        SanitizeGitDirectory(uploadedGitDir);

        try
        {
            git.VerifyHead(root);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogInformation(ex, "Uploaded .git folder has no readable HEAD commit");
            throw new ZipImportException("The zip has a .git folder, but git could not read a commit from it. Zip the whole repository folder, including every file under .git.");
        }

        // Pack loose objects on fast local temp storage before copying to the persistent share,
        // shrinking both transfer time and disk footprint. Best-effort: an unreferenced stray
        // object must not fail an upload whose HEAD already verified cleanly.
        try
        {
            git.PackObjects(uploadedGitDir);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Could not repack uploaded .git folder; importing objects as-is");
        }

        // Only now, with the upload proven readable, is the previous copy replaced. The working
        // tree is left behind with the staging folder: analysis reads the object store only,
        // exactly like the no-checkout clones of GitHub repositories.
        DeleteDirectory(target);
        Directory.CreateDirectory(target);
        MoveDirectory(uploadedGitDir, Path.Combine(target, ".git"));
    }

    private void ImportSnapshot(string root, string staging, string target, string sourceName, string authorName, DateTimeOffset? newestFile)
    {
        RemoveNestedGitEntries(root);
        if (!Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any())
            throw new ZipImportException("The zip has no files in it.");

        // A re-upload extends the existing repository: its index holds the previous snapshot, so
        // `add --all` records exactly what was added, changed and removed since.
        var gitDir = Path.Combine(target, ".git");
        if (GitObjectReader.IsRepository(target))
        {
            DateTime? previousCommit = null;
            try
            {
                previousCommit = git.Commits(target).FirstOrDefault()?.AuthorDateUtc;
            }
            catch (InvalidOperationException)
            {
                // No commit yet (an earlier import failed half way): start from the empty tree.
            }

            var date = SnapshotDate(newestFile, previousCommit, DateTimeOffset.UtcNow);
            git.CommitSnapshot(gitDir, root, authorName, SnapshotEmail, date, $"Snapshot uploaded from {sourceName}");
            git.PackObjects(gitDir);
            return;
        }

        // New snapshot: init, commit and pack on local temp storage so thousands of loose objects
        // are never written one by one over a quota-limited network share (App Service /home).
        var tempRepo = Path.Combine(staging, "repo");
        git.Init(tempRepo);
        var tempGitDir = Path.Combine(tempRepo, ".git");
        var initialDate = SnapshotDate(newestFile, previousCommitUtc: null, DateTimeOffset.UtcNow);
        git.CommitSnapshot(tempGitDir, root, authorName, SnapshotEmail, initialDate, $"Snapshot uploaded from {sourceName}");
        git.PackObjects(tempGitDir);

        DeleteDirectory(target);
        Directory.CreateDirectory(target);
        MoveDirectory(tempGitDir, gitDir);
    }

    /// <summary>
    /// When the snapshot is dated. The newest file in the zip says when the code was last worked
    /// on, which is what a history chart should show for an old project brought in today. Never
    /// in the future, never before the previous snapshot (a repository's size is its newest
    /// commit's, so an out-of-order date would make an older snapshot the current one), and the
    /// upload time when the zip carries no usable timestamps (zip's epoch is 1980).
    /// </summary>
    internal static DateTimeOffset SnapshotDate(DateTimeOffset? newestFile, DateTime? previousCommitUtc, DateTimeOffset now)
    {
        var date = newestFile is { } f && f.Year > 1980 && f <= now ? f : now;
        if (previousCommitUtc is { } previous && date.UtcDateTime <= previous)
            date = new DateTimeOffset(DateTime.SpecifyKind(previous, DateTimeKind.Utc)).AddSeconds(1);
        return date;
    }

    /// <summary>
    /// Extracts entries under <paramref name="destination"/>, refusing any entry in the archive
    /// that would land outside it, and stopping once more than <see cref="MaxExtractedBytes"/>
    /// have been written (counted as written, not as declared). When the archive carries a root
    /// <c>.git/</c> folder, only that folder is extracted because <see cref="ImportHistory"/>
    /// discards the working tree. Returns the newest file timestamp outside <c>.git</c>.
    /// </summary>
    internal static DateTimeOffset? Extract(Stream zip, string destination)
    {
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException)
        {
            throw new ZipImportException("That file is not a readable zip archive.");
        }

        using (archive)
        {
            if (archive.Entries.Count > MaxEntries)
                throw new ZipImportException($"The zip holds more than {MaxEntries:N0} entries.");

            var root = Path.GetFullPath(destination);
            var rootWithSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;

            // Validate every entry path up front, even entries skipped below (e.g. a working-tree
            // zip-slip entry hiding beside a valid .git/ directory).
            foreach (var entry in archive.Entries)
            {
                var rawName = entry.FullName.Replace('\\', '/');
                if (rawName.Length == 0) continue;
                var candidate = Path.GetFullPath(Path.Combine(root, rawName));
                if (!candidate.StartsWith(rootWithSeparator, StringComparison.Ordinal))
                    throw new ZipImportException($"The zip has an entry outside its own folder ('{entry.FullName}').");
            }

            var gitPrefix = FindGitDirectoryPrefix(archive);
            var buffer = new byte[81920];
            long written = 0;
            DateTimeOffset? newest = null;

            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (name.Length == 0) continue;
                if (name.Equals("__MACOSX", StringComparison.Ordinal) || name.StartsWith("__MACOSX/", StringComparison.Ordinal))
                    continue;
                if (gitPrefix is not null && !name.StartsWith(gitPrefix, StringComparison.Ordinal))
                    continue;

                var fullPath = Path.GetFullPath(Path.Combine(root, name));

                if (name.EndsWith('/'))
                {
                    Directory.CreateDirectory(fullPath);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                try
                {
                    using var source = entry.Open();
                    using var target = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        written += read;
                        if (written > MaxExtractedBytes)
                            throw new ZipImportException($"The zip expands to more than {MaxExtractedBytes / (1024 * 1024 * 1024)} GB.");
                        target.Write(buffer, 0, read);
                    }
                }
                catch (InvalidDataException)
                {
                    throw new ZipImportException($"The zip is damaged: '{entry.FullName}' could not be read.");
                }

                if (!IsUnderGitDirectory(name) && (newest is null || entry.LastWriteTime > newest))
                    newest = entry.LastWriteTime;
            }

            return newest;
        }
    }

    /// <summary>
    /// Returns the archive prefix of the repository's own <c>.git/</c> folder (e.g. <c>".git/"</c>
    /// or <c>"proj/.git/"</c>) when the archive is a zipped clone, or null for plain source.
    /// Matches <see cref="FindContentRoot"/>'s single-wrapper rule.
    /// </summary>
    internal static string? FindGitDirectoryPrefix(ZipArchive archive)
    {
        var hasRootGit = false;
        var hasRootFile = false;
        string? singleTopDir = null;
        var multipleTopDirs = false;
        var gitUnderTopDirs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (name.Length == 0) continue;

            var slash = name.IndexOf('/');
            if (slash < 0)
            {
                if (!name.Equals("__MACOSX", StringComparison.Ordinal))
                    hasRootFile = true;
                continue;
            }

            var top = name[..slash];
            if (top.Equals("__MACOSX", StringComparison.Ordinal))
                continue;

            if (top.Equals(".git", StringComparison.Ordinal))
            {
                hasRootGit = true;
            }
            else
            {
                if (singleTopDir is null)
                    singleTopDir = top;
                else if (!singleTopDir.Equals(top, StringComparison.Ordinal))
                    multipleTopDirs = true;

                var rest = name.AsSpan(slash + 1);
                if (rest.StartsWith(".git/", StringComparison.Ordinal))
                    gitUnderTopDirs.Add(top);
            }
        }

        if (hasRootGit)
            return ".git/";
        if (!hasRootFile && !multipleTopDirs && singleTopDir is not null && gitUnderTopDirs.Contains(singleTopDir))
            return $"{singleTopDir}/.git/";
        return null;
    }

    private static bool IsUnderGitDirectory(string entryName) =>
        entryName.StartsWith(".git/", StringComparison.Ordinal) || entryName.Contains("/.git/", StringComparison.Ordinal);

    /// <summary>
    /// The folder the repository starts at. A zip often wraps everything in one folder (GitHub's
    /// "Download ZIP" always does, and so does zipping a folder from Explorer or Finder); that
    /// folder is stepped into, ignoring the <c>__MACOSX</c> metadata macOS adds beside it.
    /// </summary>
    internal static string FindContentRoot(string staging)
    {
        var macMetadata = Path.Combine(staging, "__MACOSX");
        if (Directory.Exists(macMetadata)) DeleteDirectory(macMetadata);

        var root = staging;
        if (Directory.Exists(Path.Combine(root, ".git"))) return root;

        var directories = Directory.GetDirectories(root);
        if (directories.Length == 1 && Directory.GetFiles(root).Length == 0)
            root = directories[0];
        return root;
    }

    /// <summary>
    /// Makes an uploaded <c>.git</c> safe to run git on. The config is replaced outright (it can
    /// name programs git runs: <c>core.fsmonitor</c>, <c>core.pager</c>, diff and filter drivers),
    /// keeping only the format extensions git needs to read the objects at all. Hooks go, and so
    /// does every pointer to another directory (alternates, <c>commondir</c>, worktrees, nested
    /// module repositories), which would let the upload read a different repository on this server.
    /// </summary>
    internal static void SanitizeGitDirectory(string gitDir)
    {
        var configPath = Path.Combine(gitDir, "config");
        var oldConfig = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
        var sha256 = ObjectFormatSha256().IsMatch(oldConfig);
        var reftable = RefStorageReftable().IsMatch(oldConfig);

        var config = "[core]\n"
            + $"\trepositoryformatversion = {(sha256 || reftable ? 1 : 0)}\n"
            + "\tbare = false\n";
        if (sha256 || reftable)
        {
            config += "[extensions]\n";
            if (sha256) config += "\tobjectformat = sha256\n";
            if (reftable) config += "\trefstorage = reftable\n";
        }

        foreach (var file in new[] { "config.worktree", "commondir", "gitdir", "index", "objects/info/alternates", "objects/info/http-alternates" })
        {
            var path = Path.Combine(gitDir, file);
            if (File.Exists(path)) File.Delete(path);
        }

        foreach (var directory in new[] { "hooks", "worktrees", "modules" })
            DeleteDirectory(Path.Combine(gitDir, directory));

        // git's is_git_directory() refuses a .git folder unless both objects/ and refs/ exist.
        // After `git gc` packs every ref into `packed-refs`, `refs/` is empty and zip tools that
        // omit empty directory entries leave it out, causing `fatal: not a git repository`.
        Directory.CreateDirectory(Path.Combine(gitDir, "objects"));
        Directory.CreateDirectory(Path.Combine(gitDir, "refs"));

        File.WriteAllText(configPath, config);
    }

    /// <summary>
    /// Deletes every <c>.git</c> folder or file below <paramref name="root"/>. A nested repository
    /// (a vendored clone, a submodule checkout) would become an embedded repository for
    /// <c>git add</c>, which reads that repository's own uploader-written config.
    /// </summary>
    internal static void RemoveNestedGitEntries(string root)
    {
        foreach (var directory in Directory.GetDirectories(root, ".git", SearchOption.AllDirectories))
            DeleteDirectory(directory);
        foreach (var file in Directory.GetFiles(root, ".git", SearchOption.AllDirectories))
            File.Delete(file);
    }

    /// <summary>A repository name from an uploaded file name: "my-app-main.zip" → "my-app".</summary>
    public static string RepositoryNameFrom(string? requestedName, string fileName)
    {
        var raw = string.IsNullOrWhiteSpace(requestedName)
            ? BranchSuffix().Replace(Path.GetFileNameWithoutExtension(fileName), string.Empty)
            : requestedName.Trim();

        // GitHub's own character set: the row key and every place a name is shown already rely on it.
        var name = InvalidNameRun().Replace(raw, "-").Trim('-', '.');
        if (name.Length > 100) name = name[..100].TrimEnd('-', '.');
        return name.Length == 0 ? "uploaded-repo" : name;
    }

    /// <summary>
    /// Moves <paramref name="source"/> to <paramref name="destination"/>, falling back to a
    /// recursive copy when they live on different filesystems (e.g. <c>/tmp</c> staging to the
    /// <c>/home</c> App Service share, where rename fails with EXDEV).
    /// </summary>
    internal static void MoveDirectory(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
            return;
        }
        catch (IOException)
        {
            // Cross-device move (EXDEV on Linux, different drive on Windows): copy and remove.
        }

        CopyDirectory(source, destination);
        DeleteDirectory(source);
    }

    internal static void CopyDirectory(string source, string destination)
    {
        try
        {
            Directory.CreateDirectory(destination);
            foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));

            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
        }
        catch
        {
            DeleteDirectory(destination);
            throw;
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (UnauthorizedAccessException)
        {
            // git marks object files read-only, and Windows refuses to delete those.
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, recursive: true);
        }
    }

    [GeneratedRegex(@"^\s*objectformat\s*=\s*sha256\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ObjectFormatSha256();

    [GeneratedRegex(@"^\s*refstorage\s*=\s*reftable\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex RefStorageReftable();

    [GeneratedRegex(@"-(main|master)$", RegexOptions.IgnoreCase)]
    private static partial Regex BranchSuffix();

    [GeneratedRegex(@"[^A-Za-z0-9._-]+")]
    private static partial Regex InvalidNameRun();
}
