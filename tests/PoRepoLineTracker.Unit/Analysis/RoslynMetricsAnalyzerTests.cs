using FluentAssertions;

namespace PoRepoLineTracker.Unit;

public class RoslynMetricsAnalyzerTests
{
    private static RoslynMetricsAccumulator Analyze(string source, string path = "Test.cs")
    {
        var accumulator = new RoslynMetricsAccumulator();
        RoslynMetricsAnalyzer.AnalyzeFile(path, source, accumulator);
        return accumulator;
    }

    [Fact]
    public void Calculates_cyclomatic_complexity_member_counts_and_line_types()
    {
        var straight = Analyze("class C { int Add(int a, int b) => a + b; }");
        straight.CyclomaticComplexity.Should().Be(1);
        straight.MemberCount.Should().Be(1);

        var branching = Analyze("""
            class C
            {
                int Classify(int n)
                {
                    if (n < 0) return -1;
                    foreach (var _ in new int[0]) { }
                    while (n > 100) n--;
                    return n switch { 0 => 0, _ => 1 };
                }
            }
            """);
        branching.CyclomaticComplexity.Should().Be(6);

        Analyze("class C { bool Check(string? a, string? b) => a != null && b != null || a == \"x\"; }")
            .CyclomaticComplexity.Should().Be(3);
        Analyze("class C { string Get(string? a) => a ?? \"fallback\"; }")
            .CyclomaticComplexity.Should().Be(2);

        var members = Analyze("""
            class C
            {
                private int _v;
                public int V
                {
                    get { return _v; }
                    set { _v = value; }
                }

                void Outer()
                {
                    int Inner(int x) => x * 2;
                    Inner(1);
                }
            }
            """);
        members.MemberCount.Should().Be(4);

        Analyze("// a comment line\nclass C\n{\n\n    // another comment\n\n    void M() { }\n}\n")
            .SourceLines.Should().Be(4);

        Analyze("class C\n{\n    void M()\n    {\n        var a = 1;\n        var b = 2;\n        System.Console.WriteLine(a + b);\n    }\n}\n")
            .ExecutableLines.Should().Be(3);
    }

    [Fact]
    public void Computes_maintainability_index_handles_unparseable_and_ranks_worst_members()
    {
        var simple = Analyze("class C { int Add(int a, int b) => a + b; }");
        var tangled = Analyze("""
            class C
            {
                int Mess(int a, int b, int c)
                {
                    if (a > 0 && b > 0) { if (c > 0) { for (var i = 0; i < a; i++) { if (i % 2 == 0 || i % 3 == 0) { a += i; } } } }
                    else if (b < 0) { while (b < 0) { b++; if (b == -1 && a > 2) break; } }
                    return a > b ? a : b < c ? b : c;
                }
            }
            """);
        simple.MaintainabilityIndex.Should().NotBeNull();
        tangled.MaintainabilityIndex.Should().NotBeNull();
        tangled.MaintainabilityIndex!.Value.Should().BeLessThan(simple.MaintainabilityIndex!.Value);

        var body200 = string.Join("\n", Enumerable.Range(0, 200)
            .Select(i => $"    int M{i}(int a, int b) => a > b ? a + {i} : b - {i};"));
        var averaged = Analyze($"class C\n{{\n{body200}\n}}");
        averaged.MemberCount.Should().Be(200);
        averaged.CyclomaticComplexity.Should().Be(400);
        averaged.MaintainabilityIndex!.Value.Should().BeGreaterThan(50);

        var noMembers = Analyze("class C { public int Value; }");
        noMembers.MemberCount.Should().Be(0);
        noMembers.MaintainabilityIndex.Should().BeNull();

        RoslynMetricsAnalyzer.MaintainabilityIndex(halsteadVolume: 5_000_000, cyclomaticComplexity: 900, linesOfCode: 4000).Should().Be(0);
        var zeroVal = RoslynMetricsAnalyzer.MaintainabilityIndex(halsteadVolume: 0, cyclomaticComplexity: 0, linesOfCode: 0);
        zeroVal.Should().Be(100);
        double.IsFinite(zeroVal).Should().BeTrue();

        var accumulator = new RoslynMetricsAccumulator();
        var act = () => RoslynMetricsAnalyzer.AnalyzeFile("Broken.cs", "class C { void M( { { {", accumulator);
        act.Should().NotThrow();

        var body60 = string.Join("\n", Enumerable.Range(0, 60)
            .Select(i => $"    int M{i}(int a) {{ {string.Join(" ", Enumerable.Range(0, i).Select(j => $"if (a == {j}) a++;"))} return a; }}"));
        var result = Analyze($"class C\n{{\n{body60}\n}}");
        var worst = result.WorstMembers();
        worst.Should().HaveCount(RoslynMetricsAnalyzer.WorstMemberLimit);
        worst.Should().BeInAscendingOrder(m => m.MaintainabilityIndex);
        worst[0].CyclomaticComplexity.Should().BeGreaterThan(result.CyclomaticComplexity / 60);

        var accessor = Analyze("class C { public int Total { get { if (true) return 1; return 0; } } }");
        accessor.WorstMembers().Should().ContainSingle().Which.Member.Should().Be("Total (get)");
    }
}
