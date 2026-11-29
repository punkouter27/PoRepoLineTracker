using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PoRepoLineTracker.Api.Features.Repositories;

namespace PoRepoLineTracker.Unit.Features.Repositories;

public class CoChangeGraphTests
{
    private static string Log(params string[][] commits) =>
        string.Concat(commits.Select(files => "\u001e\n\n" + string.Join('\n', files) + "\n"));

    private static CoChangeGraphDto BuildFrom(string log, Func<string, bool>? include = null, int maxNodes = 300,
        int maxFilesPerCommit = 50, int minWeight = 2, int maxEdges = 2000) =>
        GetCoChangeGraphQueryHandler.Build(GetCoChangeGraphQueryHandler.ParseChangeSets(log), include ?? (_ => true),
            maxNodes, maxFilesPerCommit, minWeight, maxEdges);

    private static IEnumerable<(string, string, int)> Edges(CoChangeGraphDto g) =>
        g.Edges.Select(e => (g.Nodes[e.Source].Path, g.Nodes[e.Target].Path, e.Weight));

    [Fact]
    public void ParseChangeSets_reads_one_distinct_path_list_per_commit()
    {
        var sets = GetCoChangeGraphQueryHandler.ParseChangeSets("\u001e\n\nsrc/A.cs\r\nsrc/B.cs\nsrc/A.cs\n\u001e\n\n\u001e\n\nREADME.md\n");

        sets.Should().HaveCount(3);
        sets[0].Should().Equal("src/A.cs", "src/B.cs");
        sets[1].Should().BeEmpty();
        sets[2].Should().Equal("README.md");
    }

    [Fact]
    public void Edges_weigh_shared_commits_and_drop_pairs_below_the_minimum()
    {
        var graph = BuildFrom(Log(
            ["src/A.cs", "src/B.cs"],
            ["src/A.cs", "src/B.cs", "lib/C.cs"],
            ["src/A.cs", "src/B.cs"],
            ["lib/C.cs", "lib/D.cs"]));

        Edges(graph).Should().Equal(("src/A.cs", "src/B.cs", 3));
        graph.Nodes.Should().HaveCount(2, "files with no edge left are not drawn");
        graph.Nodes[0].Should().BeEquivalentTo(new CoChangeNodeDto { Path = "src/A.cs", Directory = "src", Changes = 3 });
        graph.CommitsScanned.Should().Be(4);
    }

    [Fact]
    public void Mass_commits_count_as_changes_but_add_no_edges()
    {
        var mass = Enumerable.Range(0, 6).Select(i => $"f{i}.cs").ToArray();
        var graph = BuildFrom(Log(mass, mass, ["f0.cs", "f1.cs"], ["f0.cs", "f1.cs"]), maxFilesPerCommit: 5);

        graph.CommitsSkipped.Should().Be(2);
        Edges(graph).Should().Equal(("f0.cs", "f1.cs", 2));
        graph.Nodes.Single(n => n.Path == "f0.cs").Changes.Should().Be(4);
        graph.Nodes.Single(n => n.Path == "f0.cs").Directory.Should().BeEmpty();
    }

    [Fact]
    public void Nodes_are_capped_to_the_most_changed_and_edges_to_the_heaviest()
    {
        // a,b,c,d all pairwise twice; a-b twice more. Top 3 nodes by changes: a, b, then c (tie broken by path).
        var all = new[] { "a", "b", "c", "d" };
        var graph = BuildFrom(Log(all, all, ["a", "b"], ["a", "b"]), maxNodes: 3, maxEdges: 2);

        graph.Nodes.Select(n => n.Path).Should().Equal("a", "b", "c");
        Edges(graph).Should().Equal(("a", "b", 4), ("a", "c", 2));
    }

    [Fact]
    public void Excluded_paths_neither_become_nodes_nor_count_toward_the_mass_commit_limit()
    {
        string[] withVendor = ["src/A.cs", "src/B.cs", .. Enumerable.Range(0, 10).Select(i => $"vendor/x{i}.js")];
        var graph = BuildFrom(Log(withVendor, withVendor), include: p => !p.StartsWith("vendor/", StringComparison.Ordinal), maxFilesPerCommit: 5);

        graph.CommitsSkipped.Should().Be(0);
        Edges(graph).Should().Equal(("src/A.cs", "src/B.cs", 2));
    }

    [Fact]
    public void IsIgnored_applies_the_line_counters_file_and_ancestor_directory_rules()
    {
        var filter = new FileIgnoreFilter(Substitute.For<ILogger<FileIgnoreFilter>>());

        GetCoChangeGraphQueryHandler.IsIgnored(filter, "src/App.cs").Should().BeFalse();
        GetCoChangeGraphQueryHandler.IsIgnored(filter, "package-lock.json").Should().BeTrue();
        GetCoChangeGraphQueryHandler.IsIgnored(filter, "src/node_modules/x/index.js").Should().BeTrue();
        GetCoChangeGraphQueryHandler.IsIgnored(filter, "build/out/app.js").Should().BeTrue("root-only directories are checked at the top segment");
    }

    [Fact]
    public void An_empty_history_is_an_empty_graph()
    {
        var graph = BuildFrom(string.Empty);

        graph.Nodes.Should().BeEmpty();
        graph.Edges.Should().BeEmpty();
        graph.CommitsScanned.Should().Be(0);
    }
}
