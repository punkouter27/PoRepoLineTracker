using System.Text;
using FluentAssertions;
using Xunit;

namespace PoRepoLineTracker.Unit;

public class LineScannerTests
{
    private static async Task<LineBreakdown> Count(string extension, string content) =>
        await SourceLineCounter.DefaultSet().Single(c => c.FileExtension == extension)
            .CountBreakdownAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)));

    [Theory]
    [InlineData(".py", "def f():\n    \"\"\"Doc\n    more doc\n    \"\"\"\n    x = \"\"\"a\n# not a comment\nb\"\"\"\n    return x\n", 5, 3, 0)]
    [InlineData(".py", "def g():\n    '''One line.'''\n    pass\n", 2, 1, 0)]
    [InlineData(".cs", "var s = @\"line one\n// not a comment\n\"\"quoted\"\" end\";\nvar t = 1; // real\n", 4, 0, 0)]
    [InlineData(".cs", "var json = \"\"\"\n    { \"a\": \"/* x\" }\n    \"\"\";\nvar y = 2;\n", 4, 0, 0)]
    [InlineData(".js", "const q = `\n  // not a comment\n  /* nor this\n`;\nconst z = 1;\n", 5, 0, 0)]
    [InlineData(".cpp", "auto s = R\"sql(\n// text\n)sql\";\nint a = 0; // note\n", 4, 0, 0)]
    public async Task MultilineStrings_SpanLinesAsCode_ExceptPythonDocstrings(string extension, string source, int code, int comment, int blank) =>
        (await Count(extension, source)).Should().Be(new LineBreakdown(code, comment, blank));

    [Fact]
    public void Scan_ReducesStringsAndDropsComments_InTheCodeText()
    {
        var scanner = new LineScanner(CommentSyntax.For(".cs"), ".cs");
        var code = new StringBuilder();
        scanner.Scan("if (x) Log(\"if this // or that\"); // if", code).Should().Be(LineKind.Code);
        code.ToString().Should().Be("if (x) Log(\"\"); ");
    }
}
