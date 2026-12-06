using FluentAssertions;
using PoRepoLineTracker.Client.Features.Charts;

namespace PoRepoLineTracker.Unit.Features.Repositories;

public class HotspotsTests
{
    private static SourceFile Lines(string path, int count) =>
        new(path, ".cs", string.Join('\n', Enumerable.Range(0, count).Select(i => $"var x{i} = {i};")));

    [Fact]
    public void ParseNumstat_Rank_and_City_compute_churn_and_ordering()
    {
        const string output = "\u001e\n\n12\t3\tsrc/A.cs\n-\t-\tassets/logo.png\n\u001e\n\n1\t1\tsrc/A.cs\n4\t0\tsrc/B.cs\n\u001e\n";
        var parsed = GitClient.ParseNumstat(output);
        parsed["src/A.cs"].Should().Be(new FileChurn(2, 17));
        parsed["src/B.cs"].Should().Be(new FileChurn(1, 4));
        parsed["assets/logo.png"].Should().Be(new FileChurn(1, 0));
        parsed.Should().HaveCount(3);

        var rankFiles = new[] { Lines("Big.cs", 100), Lines("Busy.cs", 10), Lines("Hot.cs", 60), Lines("Untouched.cs", 500) };
        var rankChurn = new Dictionary<string, FileChurn>
        {
            ["Big.cs"] = new(1, 5),
            ["Busy.cs"] = new(20, 40),
            ["Hot.cs"] = new(8, 90),
            ["Deleted.cs"] = new(9, 9)
        };
        var ranked = GetRepositoryHotspotsQueryHandler.Rank(rankFiles, rankChurn);
        ranked.Select(f => f.Path).Should().Equal("Hot.cs", "Busy.cs", "Big.cs");
        ranked[0].CodeLines.Should().Be(60);
        ranked[0].Commits.Should().Be(8);

        var cityFiles = new[] { Lines("src/Small.cs", 5), Lines("Untouched.cs", 500), Lines("src/Mid.cs", 60), new SourceFile("Empty.cs", ".cs", "") };
        var cityChurn = new Dictionary<string, FileChurn> { ["src/Small.cs"] = new(7, 30), ["Deleted.cs"] = new(9, 9) };
        var city = GetRepositoryHotspotsQueryHandler.City(cityFiles, cityChurn);
        city.Select(f => f.Path).Should().Equal("Untouched.cs", "src/Mid.cs", "src/Small.cs");
        city[0].Commits.Should().Be(0);
        city[2].Commits.Should().Be(7);
        city[2].LinesChanged.Should().Be(30);
    }

    [Fact]
    public void Treemap_tiles_every_value_inside_the_box_with_areas_proportional_to_value()
    {
        double[] values = [500, 300, 120, 50, 20, 8, 2];
        const double width = 1000, height = 560;

        var tiles = HotspotTreemap.Layout(values, width, height);

        tiles.Select(t => t.Index).Should().BeEquivalentTo(Enumerable.Range(0, values.Length));
        var total = values.Sum();
        foreach (var tile in tiles)
        {
            tile.X.Should().BeGreaterThanOrEqualTo(-0.001);
            tile.Y.Should().BeGreaterThanOrEqualTo(-0.001);
            (tile.X + tile.W).Should().BeLessThanOrEqualTo(width + 0.001);
            (tile.Y + tile.H).Should().BeLessThanOrEqualTo(height + 0.001);
            (tile.W * tile.H).Should().BeApproximately(width * height * values[tile.Index] / total, 0.01);
        }

        var biggest = tiles.Single(t => t.Index == 0);
        (Math.Max(biggest.W, biggest.H) / Math.Min(biggest.W, biggest.H)).Should().BeLessThan(3);

        HotspotTreemap.Layout([], width, height).Should().BeEmpty();
    }
}
