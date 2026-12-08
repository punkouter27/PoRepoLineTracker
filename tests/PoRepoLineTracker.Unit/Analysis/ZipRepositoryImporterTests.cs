using System.Diagnostics;
using System.IO.Compression;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace PoRepoLineTracker.Unit;

/// <summary>
/// The zip importer against real git: what a snapshot zip and a zipped clone turn into, and what
/// an untrusted zip is not allowed to do on the way in.
/// </summary>
public sealed class ZipRepositoryImporterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "porepo-zip-" + Guid.NewGuid().ToString("N"));
    private readonly GitClient _git = new(Substitute.For<ILogger<GitClient>>());
    private readonly GitHubService _gitHub;
    private readonly ZipRepositoryImporter _sut;

    public ZipRepositoryImporterTests()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new(ConfigKeys.GitHub.LocalReposPath, Path.Combine(_root, "clones"))])
            .Build();
        _gitHub = new GitHubService(new HttpClient(), configuration, Substitute.For<ILogger<GitHubService>>(),
            SourceLineCounter.DefaultSet(), _git, new FileIgnoreFilter(Substitute.For<ILogger<FileIgnoreFilter>>()));
        _sut = new ZipRepositoryImporter(_git, _gitHub, Substitute.For<ILogger<ZipRepositoryImporter>>());
    }

    private string RepoPath(RepositoryId id) => _gitHub.ResolveRepositoryPath(GitHubRepository.CloneDirectoryName(id));

    private static MemoryStream Zip(params (string Name, string? Content, DateTimeOffset? Modified)[] entries)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content, modified) in entries)
            {
                var entry = archive.CreateEntry(name);
                if (modified is { } m) entry.LastWriteTime = m;
                if (content is null) continue;
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private static string Git(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, $"git {string.Join(' ', args)} failed");
        return output;
    }

    [Fact]
    public void Plain_source_becomes_a_snapshot_and_a_reupload_adds_the_next_one()
    {
        var id = RepositoryId.New();
        var firstDate = new DateTimeOffset(2021, 3, 4, 10, 0, 0, TimeSpan.Zero);

        // GitHub's "Download ZIP" shape: one wrapper folder, plus macOS metadata and a vendored
        // clone whose .git must not survive into the snapshot.
        using (var zip = Zip(
            ("app-main/src/a.cs", "class A {}\n", firstDate),
            ("app-main/vendor/lib/.git/config", "[core]\n\tfsmonitor = touch pwned\n", firstDate),
            ("app-main/vendor/lib/b.cs", "class B {}\n", firstDate.AddDays(-1)),
            ("__MACOSX/app-main/._a.cs", "junk", firstDate)))
        {
            _sut.Import(zip, id, "app-main.zip", "tester").Should().BeFalse();
        }

        var path = RepoPath(id);
        _git.TrackedFiles(path).Should().BeEquivalentTo("src/a.cs", "vendor/lib/b.cs");
        Directory.GetFiles(Path.Combine(path, ".git", "objects", "pack"), "*.pack")
            .Should().NotBeEmpty("snapshot imports pack loose objects so the persistent share stays compact");
        var first = _git.Commits(path).Should().ContainSingle().Subject;
        // Dated by its newest file. Zip times are wall-clock with no zone, so only to within a zone.
        first.AuthorDateUtc.Should().BeCloseTo(firstDate.UtcDateTime, TimeSpan.FromHours(14));
        first.AuthorName.Should().Be("tester");

        // The next upload under the same id: a.cs gone, c.cs new, and an older timestamp that must
        // not put the new snapshot behind the first.
        using (var zip = Zip(("app-main/src/c.cs", "class C {}\n", firstDate.AddYears(-1))))
        {
            _sut.Import(zip, id, "app.zip", "tester").Should().BeFalse();
        }

        _git.TrackedFiles(path).Should().BeEquivalentTo("src/c.cs");
        var commits = _git.Commits(path);
        commits.Should().HaveCount(2);
        commits[0].AuthorDateUtc.Should().BeAfter(commits[1].AuthorDateUtc);
        Directory.GetDirectories(_gitHub.ResolveRepositoryPath(""), "upload_*").Should().BeEmpty("staging is always removed");
    }

    [Fact]
    public void A_zipped_clone_keeps_its_history_and_loses_what_would_make_git_run_its_code()
    {
        var source = Path.Combine(_root, "source", "proj");
        Directory.CreateDirectory(source);
        Git(source, "init", "-q");
        foreach (var n in new[] { 1, 2 })
        {
            File.WriteAllText(Path.Combine(source, $"f{n}.cs"), $"class F{n} {{}}\n");
            Git(source, "add", "-A");
            Git(source, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", $"c{n}");
        }

        // What a hostile upload would carry: a config that runs a program, a hook, and an
        // alternates file pointing at another repository's objects.
        var gitDir = Path.Combine(source, ".git");
        File.AppendAllText(Path.Combine(gitDir, "config"), "[core]\n\tfsmonitor = touch pwned\n\tpager = touch pwned\n");
        File.WriteAllText(Path.Combine(gitDir, "hooks", "post-checkout"), "#!/bin/sh\ntouch pwned\n");
        File.WriteAllText(Path.Combine(gitDir, "objects", "info", "alternates"), "/somewhere/else/objects\n");

        var zipPath = Path.Combine(_root, "proj.zip");
        // Pack refs into `packed-refs` so `.git/refs/` is empty, then write file entries only
        // (matching zip tools that omit empty directories): SanitizeGitDirectory must recreate
        // `.git/refs/` so git still recognises the repository.
        Git(source, "gc", "--quiet");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var sourceRoot = Path.Combine(_root, "source");
            foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
                archive.CreateEntryFromFile(file, Path.GetRelativePath(sourceRoot, file).Replace('\\', '/'));
        }

        var id = RepositoryId.New();
        using (var zip = File.OpenRead(zipPath))
        {
            _sut.Import(zip, id, "proj.zip", "tester").Should().BeTrue();
        }

        var path = RepoPath(id);
        _git.Commits(path).Select(c => c.AuthorName).Should().Equal("t", "t");
        var config = File.ReadAllText(Path.Combine(path, ".git", "config"));
        config.Should().NotContain("fsmonitor").And.NotContain("pager");
        Directory.Exists(Path.Combine(path, ".git", "hooks")).Should().BeFalse();
        File.Exists(Path.Combine(path, ".git", "objects", "info", "alternates")).Should().BeFalse();
        File.Exists(Path.Combine(path, "f1.cs")).Should().BeFalse("only the object store is kept, like a no-checkout clone");

        // A .git folder git cannot read is refused, and the repository already there is untouched.
        using (var broken = Zip((".git/HEAD", "ref: refs/heads/main\n", null), (".git/config", "", null), ("a.cs", "x", null)))
        {
            var act = () => _sut.Import(broken, id, "broken.zip", "tester");
            act.Should().Throw<ZipImportException>().WithMessage("*.git folder*");
        }
        _git.Commits(path).Should().HaveCount(2);
    }

    [Fact]
    public void Unsafe_or_unreadable_zips_are_refused()
    {
        using (var slip = Zip(("../escaped.cs", "x", null)))
        {
            var act = () => _sut.Import(slip, RepositoryId.New(), "slip.zip", "tester");
            act.Should().Throw<ZipImportException>().WithMessage("*outside*");
        }
        File.Exists(Path.Combine(_gitHub.ResolveRepositoryPath(""), "escaped.cs")).Should().BeFalse();

        // Zip-slip outside .git must still be caught even when the archive carries a .git/ folder.
        using (var slipWithGit = Zip((".git/HEAD", "ref: refs/heads/main\n", null), ("../escaped.cs", "x", null)))
        {
            var act = () => _sut.Import(slipWithGit, RepositoryId.New(), "slip-git.zip", "tester");
            act.Should().Throw<ZipImportException>().WithMessage("*outside*");
        }

        // Cross-volume fallback copy preserves nested files.
        var copySrc = Path.Combine(_root, "copy-src");
        var copyDst = Path.Combine(_root, "copy-dst");
        Directory.CreateDirectory(Path.Combine(copySrc, "nested"));
        File.WriteAllText(Path.Combine(copySrc, "nested", "obj"), "data");
        ZipRepositoryImporter.CopyDirectory(copySrc, copyDst);
        File.ReadAllText(Path.Combine(copyDst, "nested", "obj")).Should().Be("data");

        // Disk-full detection covers OS IOExceptions (Linux ENOSPC, Windows ERROR_DISK_FULL) and git stderr.
        PoRepoLineTracker.Api.Features.Repositories.UploadEndpoints.IsDiskFull(new IOException("No space left on device", 28)).Should().BeTrue();
        PoRepoLineTracker.Api.Features.Repositories.UploadEndpoints.IsDiskFull(new IOException("Disk full", unchecked((int)0x80070070))).Should().BeTrue();
        PoRepoLineTracker.Api.Features.Repositories.UploadEndpoints.IsDiskFull(new InvalidOperationException("git add failed: No space left on device")).Should().BeTrue();
        PoRepoLineTracker.Api.Features.Repositories.UploadEndpoints.IsDiskFull(new InvalidOperationException("unrelated failure")).Should().BeFalse();

        using (var notAZip = new MemoryStream("not a zip"u8.ToArray()))
        {
            var act = () => _sut.Import(notAZip, RepositoryId.New(), "x.zip", "tester");
            act.Should().Throw<ZipImportException>().WithMessage("*not a readable zip*");
        }

        using (var empty = Zip(("only-a-folder/", null, null)))
        {
            var act = () => _sut.Import(empty, RepositoryId.New(), "empty.zip", "tester");
            act.Should().Throw<ZipImportException>().WithMessage("*no files*");
        }
    }

    [Theory]
    [InlineData(null, "my-app-main.zip", "my-app")]
    [InlineData(null, "Project (final) v2.zip", "Project-final-v2")]
    [InlineData("  ../../etc/passwd ", "x.zip", "etc-passwd")]
    [InlineData("", "....zip", "uploaded-repo")]
    public void Names_are_taken_from_the_file_and_reduced_to_githubs_characters(string? requested, string fileName, string expected) =>
        ZipRepositoryImporter.RepositoryNameFrom(requested, fileName).Should().Be(expected);

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }
}
