using System.Text;

namespace PoRepoLineTracker.Api.Analysis;

/// <summary>What survives comment stripping on one line.</summary>
internal enum LineKind
{
    /// <summary>Nothing: a comment, or a line of a Python docstring.</summary>
    Comment,

    /// <summary>Only braces and closing punctuation: <c>}</c>, <c>{</c>, <c>});</c>.</summary>
    Punctuation,

    Code
}

/// <summary>
/// Reads a file one line at a time and says what each line holds, carrying comment and string
/// state from one line to the next. The single place that knows where code stops and commentary
/// starts: <see cref="SourceLineCounter"/> (the line totals) and <see cref="CodeMetricsAnalyzer"/>
/// (Code Health) both use it, so the two cannot disagree. They used to have a scanner each, and
/// the health one did not know about strings at all.
///
/// <para><b>Strings that span lines.</b> A string literal is code, and nothing inside it starts a
/// comment. Most string syntaxes end on their line; these do not, and are tracked across lines:</para>
/// <list type="bullet">
/// <item>Python <c>"""…"""</c> and <c>'''…'''</c>. One that opens a line (nothing before it) is a
/// docstring, and its lines count as comments: documentation, not logic, which is how every other
/// language's doc comments are already counted. One that follows code (<c>x = """</c>) is a value,
/// and its lines are code.</item>
/// <item>C# verbatim (<c>@"…"</c>, <c>""</c> escapes a quote) and raw (<c>"""…"""</c>) strings.</item>
/// <item>JavaScript and TypeScript template literals (<c>`…`</c>).</item>
/// <item>C++ raw strings (<c>R"delim(…)delim"</c>).</item>
/// </list>
/// <para>ponytail: a triple-quoted Python string passed as an argument on a line of its own reads
/// as a docstring, and <c>${…}</c> inside a template literal is not parsed. Both are rare; a real
/// tokenizer per language is the upgrade.</para>
/// </summary>
internal sealed class LineScanner
{
    private enum Flavor { Plain, Python, CSharp, JavaScript, Cpp }

    private readonly CommentSyntax _syntax;
    private readonly Flavor _flavor;

    private bool _inBlockComment;

    /// <summary>The terminator of a string literal opened on an earlier line, or null.</summary>
    private string? _stringEnd;
    private bool _stringEscapes;
    private bool _stringDoubledQuotes;
    private bool _docString;

    public LineScanner(CommentSyntax syntax, string extension)
    {
        _syntax = syntax;
        _flavor = !syntax.QuotedStrings
            ? Flavor.Plain
            : extension.ToLowerInvariant() switch
            {
                ".py" => Flavor.Python,
                ".cs" => Flavor.CSharp,
                ".js" or ".jsx" or ".ts" or ".tsx" or ".mjs" or ".cjs" => Flavor.JavaScript,
                ".cpp" or ".h" or ".hpp" or ".cc" or ".cxx" or ".inl" => Flavor.Cpp,
                _ => Flavor.Plain
            };
    }

    /// <summary>
    /// Classifies one line and moves the cross-line state on. When <paramref name="code"/> is
    /// given, the line's code is appended to it with comments removed and every string literal
    /// reduced to <c>""</c> — so a keyword inside a string or a comment is never matched.
    /// </summary>
    public LineKind Scan(string line, StringBuilder? code = null)
    {
        var hasCode = false;
        var hasPunctuation = false;
        var i = 0;

        while (i < line.Length)
        {
            if (_stringEnd is not null)
            {
                // Still inside a string from an earlier line: its text is code, or documentation.
                if (!_docString) hasCode = true;
                var end = FindEnd(line, i, _stringEnd, _stringEscapes, _stringDoubledQuotes);
                if (end < 0) break;
                if (!_docString) code?.Append("\"\"");
                i = end;
                _stringEnd = null;
                continue;
            }

            if (_inBlockComment)
            {
                if (_syntax.Block is not { } open)
                {
                    _inBlockComment = false;
                    continue;
                }

                var endIdx = line.IndexOf(open.End, i, StringComparison.Ordinal);
                if (endIdx < 0) break;
                i = endIdx + open.End.Length;
                _inBlockComment = false;
                continue;
            }

            if (_syntax.QuotedStrings && TryString(line, i, hasCode || hasPunctuation, code, out var next, out var isCode))
            {
                hasCode |= isCode;
                i = next;
                continue;
            }

            if (_syntax.Block is { } block && line.AsSpan(i).StartsWith(block.Start, StringComparison.Ordinal))
            {
                _inBlockComment = true;
                i += block.Start.Length;
                continue;
            }

            if (_syntax.LinePrefix is { } prefix && line.AsSpan(i).StartsWith(prefix, StringComparison.Ordinal))
                break;

            var c = line[i];
            if (IsStructural(c)) hasPunctuation = true;
            else if (!char.IsWhiteSpace(c)) hasCode = true;
            code?.Append(c);
            i++;
        }

        return hasCode ? LineKind.Code : hasPunctuation ? LineKind.Punctuation : LineKind.Comment;
    }

    /// <summary>Characters that only open or close a block: a line of nothing else is structure, not logic.</summary>
    private static bool IsStructural(char c) => c is '{' or '}' or '(' or ')' or '[' or ']' or ';' or ',';

    /// <summary>
    /// When a string literal starts at <paramref name="i"/>: consumes it (to its end, or to the end
    /// of the line when it carries on), and reports where scanning resumes and whether it was code
    /// (false only for a docstring).
    /// </summary>
    private bool TryString(string line, int i, bool codeBefore, StringBuilder? code, out int next, out bool isCode)
    {
        next = i;
        isCode = true;
        var c = line[i];

        string? multiLineEnd = null;
        var escapes = true;
        var doubledQuotes = false;
        var docString = false;
        var start = i + 1;

        switch (_flavor)
        {
            case Flavor.Python when (c is '"' or '\'') && line.AsSpan(i).StartsWith(c == '"' ? "\"\"\"" : "'''"):
                multiLineEnd = c == '"' ? "\"\"\"" : "'''";
                start = i + 3;
                docString = !codeBefore;
                break;

            case Flavor.CSharp when c == '"' && QuoteRun(line, i) >= 3:
                var run = QuoteRun(line, i);
                multiLineEnd = new string('"', run);
                start = i + run;
                escapes = false;
                break;

            case Flavor.CSharp when c == '"' && IsVerbatimPrefix(line, i):
                multiLineEnd = "\"";
                escapes = false;
                doubledQuotes = true;
                break;

            case Flavor.JavaScript when c == '`':
                multiLineEnd = "`";
                break;

            case Flavor.Cpp when c == '"' && i > 0 && line[i - 1] == 'R':
                var paren = line.IndexOf('(', i + 1);
                if (paren < 0) break;
                multiLineEnd = ")" + line[(i + 1)..paren] + "\"";
                start = paren + 1;
                escapes = false;
                break;
        }

        if (multiLineEnd is null)
        {
            if (c is not ('"' or '\'' or '`')) return false;

            // An ordinary literal ends on its line; an unterminated one runs to the end of it.
            var delimiter = c switch { '"' => "\"", '\'' => "'", _ => "`" };
            var end = FindEnd(line, i + 1, delimiter, escapes: true, doubledQuotes: false);
            next = end < 0 ? line.Length : end;
            code?.Append("\"\"");
            return true;
        }

        isCode = !docString;
        var close = FindEnd(line, start, multiLineEnd, escapes, doubledQuotes);
        if (close >= 0)
        {
            next = close;
        }
        else
        {
            _stringEnd = multiLineEnd;
            _stringEscapes = escapes;
            _stringDoubledQuotes = doubledQuotes;
            _docString = docString;
            next = line.Length;
        }

        if (isCode) code?.Append("\"\"");
        return true;
    }

    private static int QuoteRun(string line, int i)
    {
        var n = 0;
        while (i + n < line.Length && line[i + n] == '"') n++;
        return n;
    }

    /// <summary><c>@"</c>, <c>$@"</c> or <c>@$"</c>: the characters before the quote, already read as code.</summary>
    private static bool IsVerbatimPrefix(string line, int i) =>
        (i >= 1 && line[i - 1] == '@')
        || (i >= 2 && line[i - 1] == '$' && line[i - 2] == '@');

    /// <summary>The index just past <paramref name="end"/> at or after <paramref name="from"/>, or -1.</summary>
    private static int FindEnd(string line, int from, string end, bool escapes, bool doubledQuotes)
    {
        var j = from;
        while (j < line.Length)
        {
            if (escapes && line[j] == '\\')
            {
                j += 2;
                continue;
            }

            if (line.AsSpan(j).StartsWith(end, StringComparison.Ordinal))
            {
                // C# verbatim: "" is a quote inside the string, not its end.
                if (doubledQuotes && j + 1 < line.Length && line[j + 1] == '"')
                {
                    j += 2;
                    continue;
                }

                return j + end.Length;
            }

            j++;
        }

        return -1;
    }
}
