using FluentAssertions;

namespace PoRepoLineTracker.Unit;

public class CodeMetricsAnalyzerTests
{
    private readonly CodeMetricsAnalyzer _sut = new();

    private FileMetrics Analyze(string content, string extension = ".cs") =>
        _sut.Analyze("src/Test" + extension, extension, content);

    [Fact]
    public void Analyzes_lines_docstrings_braces_and_cyclomatic_complexity()
    {
        var mixed = Analyze("using System;\n\n// a note\nvar x = 1;");
        mixed.CodeLines.Should().Be(2);
        mixed.CommentLines.Should().Be(1);
        mixed.BlankLines.Should().Be(1);

        var trailing = Analyze("var x = 1; // why\n");
        trailing.CodeLines.Should().Be(1);
        trailing.CommentLines.Should().Be(0);

        var block = Analyze("/* one\n   two\n   three */\nvar x = 1;\n");
        block.CommentLines.Should().Be(3);
        block.CodeLines.Should().Be(1);

        var pythonDoc = Analyze("def f(x):\n    \"\"\"Return 1 if x or 2.\n    if anything\n    \"\"\"\n    return 1\n", ".py");
        pythonDoc.CommentLines.Should().Be(3);
        pythonDoc.CodeLines.Should().Be(2);
        pythonDoc.CyclomaticComplexity.Should().Be(1);

        Analyze("var m = \"if a && b\";\n").CyclomaticComplexity.Should().Be(1);

        const string braces = "class A\n{\n    void M() { }\n}";
        _sut.Analyze("A.ts", ".ts", braces).CodeLines.Should().Be(4);
        var without = _sut.Analyze("A.ts", ".ts", braces, countBraceOnlyLines: false);
        without.CodeLines.Should().Be(2);
        without.BlankLines.Should().Be(2);

        Analyze("var x = 1;\nvar y = 2;\n").CyclomaticComplexity.Should().Be(1);
        Analyze("if (a && b) { return 1; }\nforeach (var x in xs) { }\n").CyclomaticComplexity.Should().Be(4);
        Analyze("// if we ever need to loop for each item, while holding the lock\n/* if (a && b) { foreach (var x in xs) { } } */\nvar x = 1;\n")
            .CyclomaticComplexity.Should().Be(1);
        Analyze("if a and b:\n    pass\nelif c:\n    pass\n", ".py").CyclomaticComplexity.Should().Be(4);
        Analyze("<div class=\"if-for-while\">text</div>\n", ".html").CyclomaticComplexity.Should().Be(1);
    }

    [Fact]
    public void Measures_nesting_debt_long_lines_empty_files_and_css_urls()
    {
        var nested = Analyze("class C {\n    void M() {\n        if (x) {\n            Do();\n        }\n    }\n}\n");
        nested.NestingDepth.Should().Be(3);

        var spaces = Analyze("class C {\n    void M() {\n        Do();\n    }\n}\n");
        var tabs = Analyze("class C {\n\tvoid M() {\n\t\tDo();\n\t}\n}\n");
        tabs.NestingDepth.Should().Be(spaces.NestingDepth);

        Analyze("// TODO: fix\n").DebtMarkers.Should().Be(1);
        Analyze("// FIXME and HACK\n").DebtMarkers.Should().Be(2);
        Analyze("var todoList = 1;\n").DebtMarkers.Should().Be(0);
        Analyze($"var a = 1;\nvar b = \"{new string('x', 121)}\";\n").LongLines.Should().Be(1);

        var empty = Analyze(string.Empty);
        empty.CodeLines.Should().Be(0);
        empty.CommentLines.Should().Be(0);
        empty.CyclomaticComplexity.Should().Be(1);

        var css = Analyze("@import url(https://x.example/a.css);\n", ".css");
        css.CodeLines.Should().Be(1);
        css.CommentLines.Should().Be(0);
    }
}
