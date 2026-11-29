using System.Globalization;
using System.Text;

namespace PoRepoLineTracker.Shared.Domain;

/// <summary>
/// The C# half of "Similar repositories": the text a repository is embedded from (server) and the
/// cosine ranking of the vectors the browser computes (client). The embedding itself runs in a
/// Web Worker (wwwroot/js/similar.js).
/// </summary>
public static class RepositorySimilarity
{
    /// <summary>README characters that go into the text; the model truncates at 256 tokens anyway.</summary>
    public const int ReadmeChars = 2048;

    /// <summary>How many neighbours the card lists.</summary>
    public const int TopCount = 5;

    /// <summary>
    /// Name (with separators turned into words, so "po-repo_line" reads as "po repo line"),
    /// description, README excerpt and top extensions, one per line, blanks skipped.
    /// </summary>
    public static string BuildText(string name, string? description, string? readme, IEnumerable<string> topExtensions)
    {
        var sb = new StringBuilder(name.Replace('-', ' ').Replace('_', ' ').Replace('.', ' ').Trim());
        if (!string.IsNullOrWhiteSpace(description)) sb.Append('\n').Append(description.Trim());
        var extensions = string.Join(' ', topExtensions.Where(e => !string.IsNullOrWhiteSpace(e)));
        if (extensions.Length > 0) sb.Append("\nFile types: ").Append(extensions);
        if (!string.IsNullOrWhiteSpace(readme))
        {
            var excerpt = readme.Length > ReadmeChars ? readme[..ReadmeChars] : readme;
            sb.Append('\n').Append(excerpt.Trim());
        }
        return sb.ToString();
    }

    /// <summary>Cosine similarity; 0 when either vector is all zeros or the lengths differ.</summary>
    public static double Cosine(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        if (a.Count != b.Count || a.Count == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Count; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    /// <summary>
    /// The <paramref name="count"/> vectors most similar to <c>vectors[targetIndex]</c>, best first,
    /// never the target itself. ponytail: O(n) scan per call; fine for a personal portfolio of
    /// hundreds, an ANN index only if this ever ranks thousands.
    /// </summary>
    public static IReadOnlyList<(int Index, double Score)> TopMatches(IReadOnlyList<float[]> vectors, int targetIndex, int count = TopCount) =>
        Enumerable.Range(0, vectors.Count)
            .Where(i => i != targetIndex)
            .Select(i => (Index: i, Score: Cosine(vectors[targetIndex], vectors[i])))
            .OrderByDescending(m => m.Score)
            .ThenBy(m => m.Index)
            .Take(count)
            .ToList();

    /// <summary>
    /// Parses the worker's wire format: vectors separated by ';', components by ','. (JS interop
    /// carries plain strings in this app so trimming cannot break it.)
    /// </summary>
    public static List<float[]> ParseVectors(string packed) =>
        string.IsNullOrEmpty(packed)
            ? []
            : packed.Split(';').Select(v => v.Length == 0
                ? Array.Empty<float>()
                : v.Split(',').Select(x => float.Parse(x, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray()).ToList();
}
