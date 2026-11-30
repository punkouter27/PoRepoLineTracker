using System.Text;
using FluentAssertions;
using Xunit;

namespace PoRepoLineTracker.Unit;

/// <summary>
/// Strings that span lines, through the line counter (which uses <see cref="LineScanner"/>): a
/// comment marker inside one must not start a comment, and a Python docstring is documentation.
/// </summary>
public class LineScannerTests
{
    private static async Task<LineBreakdown> Count(string extension, string content) =>
        await SourceLineCounter.DefaultSet().Single(c => c.FileExtension == extension)
            .CountBreakdownAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)));

    [Fact]
    public async Task Python_DocstringsAreComments_OtherTripleQuotedStringsAreCode()
    {
        const string source = "def f():\n    \"\"\"Doc\n    more doc\n    \"\"\"\n    x = \"\"\"a\n# not a comment\nb\"\"\"\n    return x\n";
        (await Count(".py", source)).Should().Be(new LineBreakdown(Code: 5, Comment: 3, Blank: 0));

        (await Count(".py", "def g():\n    '''One line.'''\n    pass\n")).Should().Be(new LineBreakdown(2, 1, 0));
    }

    [Fact]
    public async Task CSharp_VerbatimAndRawStrings_SpanLinesAsCode()
    {
        const string verbatim = "var s = @\"line one\n// not a comment\n\"\"quoted\"\" end\";\nvar t = 1; // real\n";
        (await Count(".cs", verbatim)).Should().Be(new LineBreakdown(4, 0, 0));

        const string raw = "var json = \"\"\"\n    { \"a\": \"/* x\" }\n    \"\"\";\nvar y = 2;\n";
        (await Count(".cs", raw)).Should().Be(new LineBreakdown(4, 0, 0));
    }

    [Fact]
    public async Task JavaScript_TemplateLiteral_SpansLinesAsCode()
    {
        const string source = "const q = `\n  // not a comment\n  /* nor this\n`;\nconst z = 1;\n";
        (await Count(".js", source)).Should().Be(new LineBreakdown(5, 0, 0));
    }

    [Fact]
    public async Task Cpp_RawString_SpansLinesAsCode()
    {
        const string source = "auto s = R\"sql(\n// text\n)sql\";\nint a = 0; // note\n";
        (await Count(".cpp", source)).Should().Be(new LineBreakdown(4, 0, 0));
    }

    [Fact]
    public void Scan_ReducesStringsAndDropsComments_InTheCodeText()
    {
        var scanner = new LineScanner(CommentSyntax.For(".cs"), ".cs");
        var code = new StringBuilder();
        scanner.Scan("if (x) Log(\"if this // or that\"); // if", code).Should().Be(LineKind.Code);
        code.ToString().Should().Be("if (x) Log(\"\"); ");
    }
}
