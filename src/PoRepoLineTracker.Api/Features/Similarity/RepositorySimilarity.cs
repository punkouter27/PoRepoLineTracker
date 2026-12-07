using System.Text;
using System.Text.RegularExpressions;

namespace PoRepoLineTracker.Api.Features.Similarity;

/// <summary>
/// "Similar repositories", all on the server: the text a repository is described by, its TF-IDF
/// vector over the caller's portfolio, and the cosine ranking. Words shared by every repository
/// (IDF ~ 0) count for little; rare words two repositories share count for a lot. No model, no
/// download, microseconds for a personal portfolio.
/// </summary>
public static partial class RepositorySimilarity
{
    /// <summary>README characters that go into the text.</summary>
    public const int ReadmeChars = 2048;

    /// <summary>How many neighbours the card lists.</summary>
    public const int TopCount = 5;

    /// <summary>Words too common in READMEs to say anything about what a repository is.</summary>
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "can", "for", "from", "has", "have", "how", "in", "is",
        "it", "its", "of", "on", "or", "that", "the", "this", "to", "use", "using", "was", "will", "with", "you",
        "your", "file", "types", "md", "http", "https", "www", "com", "github", "readme",
    };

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

    /// <summary>Lower-cased words of two or more letters/digits, camelCase split, stop words dropped.</summary>
    public static IEnumerable<string> Tokenize(string text) =>
        Words().Matches(CamelBoundary().Replace(text, " "))
            .Select(m => m.Value.ToLowerInvariant())
            .Where(w => w.Length >= 2 && !StopWords.Contains(w));

    /// <summary>One TF-IDF vector per text over their shared vocabulary (sublinear TF, smoothed IDF).</summary>
    public static List<float[]> Vectorize(IReadOnlyList<string> texts)
    {
        var counts = texts.Select(t => Tokenize(t).CountBy(w => w).ToDictionary()).ToList();
        var vocabulary = new Dictionary<string, int>();
        var documentFrequency = new List<int>();
        foreach (var doc in counts)
        {
            foreach (var word in doc.Keys)
            {
                if (!vocabulary.TryGetValue(word, out var idx))
                {
                    idx = vocabulary.Count;
                    vocabulary[word] = idx;
                    documentFrequency.Add(1);
                }
                else
                {
                    documentFrequency[idx]++;
                }
            }
        }

        var idf = new double[vocabulary.Count];
        var docCountPlusOne = 1.0 + texts.Count;
        for (var i = 0; i < idf.Length; i++)
            idf[i] = Math.Log(docCountPlusOne / (1.0 + documentFrequency[i]));

        return counts.Select(c =>
        {
            var vector = new float[vocabulary.Count];
            foreach (var (word, n) in c)
            {
                var i = vocabulary[word];
                vector[i] = (float)((1 + Math.Log(n)) * idf[i]);
            }
            return vector;
        }).ToList();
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
    /// never the target itself.
    /// </summary>
    public static IReadOnlyList<(int Index, double Score)> TopMatches(IReadOnlyList<float[]> vectors, int targetIndex, int count = TopCount) =>
        Enumerable.Range(0, vectors.Count)
            .Where(i => i != targetIndex)
            .Select(i => (Index: i, Score: Cosine(vectors[targetIndex], vectors[i])))
            .OrderByDescending(m => m.Score)
            .ThenBy(m => m.Index)
            .Take(count)
            .ToList();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();

    [GeneratedRegex(@"(?<=\p{Ll})(?=\p{Lu})")]
    private static partial Regex CamelBoundary();
}
