using FluentAssertions;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace PoRepoLineTracker.Unit;

public sealed class GitHubServiceCountingTests : IDisposable
{
    private readonly string _repoPath;
    private readonly GitHubService _sut;

    private static readonly List<string> CountedExtensions = [".cs", ".css"];

    public GitHubServiceCountingTests()
    {
        _repoPath = Path.Combine(Path.GetTempPath(), "porepo-count-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_repoPath);
        Git("init", "-q");

        var configuration = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        _sut = new GitHubService(
            new HttpClient(),
            configuration,
            Substitute.For<ILogger<GitHubService>>(),
            SourceLineCounter.DefaultSet(),
            new GitClient(Substitute.For<ILogger<GitClient>>()),
            new FileIgnoreFilter(Substitute.For<ILogger<FileIgnoreFilter>>()));
    }

    private string Commit(params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(_repoPath, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        Git("add", "-A");
        Git("-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "--allow-empty", "-m", "c");
        return Git("rev-parse", "HEAD").Trim();
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repoPath, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, $"git {string.Join(' ', args)} failed");
        return output;
    }

    private Task<Dictionary<string, LineBreakdown>> CountAsync(string sha) =>
        _sut.CountLinesInCommitAsync(_repoPath, sha, CountedExtensions);

    [Fact]
    public async Task Counts_extensions_code_comment_blank_split_and_filtered_commit_stats()
    {
        var sha1 = Commit(
            ("src/a.cs", "// header\n\nvar x = 1;\n"),
            ("src/notes.txt", "not counted\n"),
            ("package-lock.json", "{\n\"a\": 1,\n\"b\": 2,\n\"c\": 3\n}\n"));

        var counts1 = await CountAsync(sha1);
        counts1.Should().ContainKey(".cs").WhoseValue.Should().Be(new LineBreakdown(Code: 1, Comment: 1, Blank: 1));
        counts1.Should().NotContainKey(".txt");
        (await _sut.CountLinesInCommitAsync(_repoPath, sha1, [".CS"]))[".cs"].Code.Should().Be(1);
        (await CountAsync(new string('a', 40))).Should().BeEmpty();

        var sha2 = Commit(("deep/b.cs", "/* one\n two */\nvar y = 2;\n\n"), ("package-lock.json", "{}\n"));
        (await CountAsync(sha2))[".cs"].Should().Be(new LineBreakdown(Code: 2, Comment: 3, Blank: 2));

        var all = (await _sut.GetCommitStatsAsync(_repoPath)).ToList();
        all.Sum(c => c.LinesAdded).Should().BeGreaterThan(7);

        var reports = new List<(int Done, int Total)>();
        var csOnly = (await _sut.GetCommitStatsAsync(_repoPath, null, [".cs"], (done, total) => reports.Add((done, total)))).ToList();
        csOnly.Should().HaveCount(2);
        csOnly.Sum(c => c.LinesAdded).Should().Be(7);
        csOnly.Sum(c => c.LinesRemoved).Should().Be(0);
        reports.Should().NotBeEmpty();
        reports[0].Should().Be((0, 2));
    }

    [Fact]
    public async Task Memo_reuses_unchanged_trees_isolates_dictionaries_and_reads_blobs_once()
    {
        var first = Commit(
            ("stable/a.cs", "var a = 1;\nvar b = 2;\nvar c = 3;\n"),
            ("moving/b.cs", "var d = 4;\n"),
            ("src/a.css", "body { color: red; }\n"));
        var second = Commit(("moving/b.cs", "var d = 4;\nvar e = 5;\n"));

        var firstCounts = await CountAsync(first);
        var secondCounts = await CountAsync(second);
        firstCounts[".cs"].Code.Should().Be(4);
        secondCounts[".cs"].Code.Should().Be(5);

        var emptyCommit = Commit();
        (await CountAsync(emptyCommit)).Should().BeEquivalentTo(secondCounts);

        // Mutation isolation and extension-list invalidation
        firstCounts[".cs"] = new LineBreakdown(9_999, 0, 0);
        (await CountAsync(first))[".cs"].Code.Should().Be(4);
        var onlyCs = await _sut.CountLinesInCommitAsync(_repoPath, first, [".cs"]);
        onlyCs.Should().NotContainKey(".css");
        onlyCs[".cs"].Code.Should().Be(4);

        // Blob read-once verification across commits
        var counter = new CountingLineCounter(".cs");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        using var countingSut = new GitHubService(
            new HttpClient(),
            configuration,
            Substitute.For<ILogger<GitHubService>>(),
            [counter, new SourceLineCounter("*")],
            new GitClient(Substitute.For<ILogger<GitClient>>()),
            new FileIgnoreFilter(Substitute.For<ILogger<FileIgnoreFilter>>()));

        var shas = new List<string>
        {
            Commit(("stable2/a.cs", "var a2 = 1;\n"), ("stable2/b.cs", "var b2 = 1;\n"), ("moving2/c.cs", "var c2 = 1;\n")),
            Commit(("moving2/c.cs", "var c2 = 2;\n")),
            Commit(("moving2/c.cs", "var c2 = 3;\n"))
        };
        foreach (var s in shas)
            await countingSut.CountLinesInCommitAsync(_repoPath, s, [".cs"]);

        counter.ReadsOf("var a2 = 1;\n").Should().Be(1);
        counter.ReadsOf("var b2 = 1;\n").Should().Be(1);
    }

    private sealed class CountingLineCounter(string extension) : SourceLineCounter(extension)
    {
        private readonly List<string> _read = [];

        public int ReadsOf(string content) => _read.Count(c => c == content);

        public override async Task<LineBreakdown> CountBreakdownAsync(Stream stream, bool countBraceOnlyLines = true)
        {
            using var reader = new StreamReader(stream);
            var content = await reader.ReadToEndAsync();
            _read.Add(content);
            return new LineBreakdown(content.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, 0, 0);
        }
    }

    public void Dispose()
    {
        _sut.Dispose();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_repoPath, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);

            Directory.Delete(_repoPath, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
