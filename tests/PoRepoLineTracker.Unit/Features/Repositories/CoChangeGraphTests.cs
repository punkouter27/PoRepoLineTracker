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
    public void ParseChangeSets_and_empty_history_handle_commits_and_empty_input()
    {
        var sets = GetCoChangeGraphQueryHandler.ParseChangeSets("\u001e\n\nsrc/A.cs\r\nsrc/B.cs\nsrc/A.cs\n\u001e\n\n\u001e\n\nREADME.md\n");
        sets.Should().HaveCount(3);
        sets[0].Should().Equal("src/A.cs", "src/B.cs");
        sets[1].Should().BeEmpty();
        sets[2].Should().Equal("README.md");

        var empty = BuildFrom(string.Empty);
        empty.Nodes.Should().BeEmpty();
        empty.Edges.Should().BeEmpty();
        empty.CommitsScanned.Should().Be(0);
    }

    [Fact]
    public void Build_weighs_edges_skips_mass_commits_and_caps_nodes_and_edges()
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

        var mass = Enumerable.Range(0, 6).Select(i => $"f{i}.cs").ToArray();
        var massGraph = BuildFrom(Log(mass, mass, ["f0.cs", "f1.cs"], ["f0.cs", "f1.cs"]), maxFilesPerCommit: 5);
        massGraph.CommitsSkipped.Should().Be(2);
        Edges(massGraph).Should().Equal(("f0.cs", "f1.cs", 2));
        massGraph.Nodes.Single(n => n.Path == "f0.cs").Changes.Should().Be(4);
        massGraph.Nodes.Single(n => n.Path == "f0.cs").Directory.Should().BeEmpty();

        var all = new[] { "a", "b", "c", "d" };
        var capped = BuildFrom(Log(all, all, ["a", "b"], ["a", "b"]), maxNodes: 3, maxEdges: 2);
        capped.Nodes.Select(n => n.Path).Should().Equal("a", "b", "c");
        Edges(capped).Should().Equal(("a", "b", 4), ("a", "c", 2));
    }

    [Fact]
    public void Exclusions_and_ignore_rules_filter_paths_before_graph_building()
    {
        string[] withVendor = ["src/A.cs", "src/B.cs", .. Enumerable.Range(0, 10).Select(i => $"vendor/x{i}.js")];
        var graph = BuildFrom(Log(withVendor, withVendor), include: p => !p.StartsWith("vendor/", StringComparison.Ordinal), maxFilesPerCommit: 5);
        graph.CommitsSkipped.Should().Be(0);
        Edges(graph).Should().Equal(("src/A.cs", "src/B.cs", 2));

        var filter = new FileIgnoreFilter(Substitute.For<ILogger<FileIgnoreFilter>>());
        GetCoChangeGraphQueryHandler.IsIgnored(filter, "src/App.cs").Should().BeFalse();
        GetCoChangeGraphQueryHandler.IsIgnored(filter, "package-lock.json").Should().BeTrue();
        GetCoChangeGraphQueryHandler.IsIgnored(filter, "src/node_modules/x/index.js").Should().BeTrue();
        GetCoChangeGraphQueryHandler.IsIgnored(filter, "build/out/app.js").Should().BeTrue("root-only directories are checked at the top segment");
    }
}
