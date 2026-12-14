using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Jarvis.Infrastructure.Code;

namespace Jarvis.Infrastructure.Knowledge;

public sealed record ChunkDraft(int Ordinal, string Text, string? Location);

/// <summary>
/// FR-M1: splits extracted text into overlapping chunks that keep their place in the source:
/// PDF page markers ("page 3"), Markdown/Word headings ("§ Pricing"), slides and sheets, or line ranges for code.
/// </summary>
public static partial class TextChunker
{
    [GeneratedRegex(@"^--- page (\d+) ---$")]
    private static partial Regex PageMarker();

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?<=[.!?。؟])\s+")]
    private static partial Regex SentenceBreak();

    private static readonly HashSet<string> CodeLanguages =
        ["csharp", "python", "javascript", "typescript", "java", "kotlin", "go", "rust", "cpp", "c", "php", "ruby", "razor", "sql", "shell", "powershell", "css", "scss", "html", "vue", "svelte"];

    public static List<ChunkDraft> Chunk(string text, string? fileName, int target = 1200, int overlap = 150)
    {
        text = text.Replace("\r\n", "\n").Trim();
        if (text.Length == 0) return [];
        var lang = fileName is null ? null : ProjectFiles.LanguageOf(fileName);
        return lang is not null && CodeLanguages.Contains(lang) ? ByLines(text, target) : ByStructure(text, target, overlap);
    }

    /// <summary>Code: windows of whole lines, about <paramref name="target"/> characters, overlapping by a few lines.</summary>
    private static List<ChunkDraft> ByLines(string text, int target)
    {
        var lines = text.Split('\n');
        var chunks = new List<ChunkDraft>();
        var start = 0;
        while (start < lines.Length)
        {
            var end = start;
            var size = 0;
            while (end < lines.Length && (size < target || end == start))
            {
                size += lines[end].Length + 1;
                end++;
            }
            var body = string.Join('\n', lines[start..end]).Trim();
            if (body.Length > 0) chunks.Add(new ChunkDraft(chunks.Count, body, $"lines {start + 1}–{end}"));
            if (end >= lines.Length) break;
            start = Math.Max(start + 1, end - 5); // 5 lines of overlap
        }
        return chunks;
    }

    /// <summary>Prose: sections by page/heading, paragraphs packed up to the target size, with sentence-level overlap.</summary>
    private static List<ChunkDraft> ByStructure(string text, int target, int overlap)
    {
        var sections = new List<(string Location, List<string> Paragraphs)>();
        string? page = null, heading = null;
        var paragraph = new StringBuilder();
        var current = new List<string>();
        string Loc() => string.Join(" · ", new[] { page is null ? null : $"page {page}", heading is null ? null : $"§ {heading}" }.Where(x => x is not null));

        void FlushParagraph()
        {
            if (paragraph.Length > 0) current.Add(paragraph.ToString().Trim());
            paragraph.Clear();
        }
        void FlushSection()
        {
            FlushParagraph();
            if (current.Count > 0) sections.Add((Loc(), current));
            current = [];
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            var pm = PageMarker().Match(line.Trim());
            if (pm.Success) { FlushSection(); page = pm.Groups[1].Value; continue; }
            var hm = Heading().Match(line.Trim());
            if (hm.Success)
            {
                FlushSection();
                heading = Clip(hm.Groups[2].Value.Trim().TrimStart(':').Replace("Sheet: ", "sheet "), 80);
                current.Add(line.Trim()); // keep the heading text searchable
                continue;
            }
            if (line.Trim().Length == 0) { FlushParagraph(); continue; }
            paragraph.Append(line.Trim()).Append(' ');
        }
        FlushSection();

        var chunks = new List<ChunkDraft>();
        foreach (var (location, paragraphs) in sections)
        {
            var buffer = new StringBuilder();
            foreach (var p in paragraphs.SelectMany(p => p.Length > target ? SplitLong(p, target) : [p]))
            {
                if (buffer.Length > 0 && buffer.Length + p.Length + 2 > target)
                {
                    chunks.Add(new ChunkDraft(chunks.Count, buffer.ToString().Trim(), NullIfEmpty(location)));
                    var tail = Tail(buffer.ToString(), overlap);
                    buffer.Clear();
                    if (tail.Length > 0) buffer.Append(tail).Append("\n\n");
                }
                buffer.Append(p).Append("\n\n");
            }
            if (buffer.ToString().Trim().Length > 0) chunks.Add(new ChunkDraft(chunks.Count, buffer.ToString().Trim(), NullIfEmpty(location)));
        }
        return chunks;
    }

    private static IEnumerable<string> SplitLong(string paragraph, int target)
    {
        var sb = new StringBuilder();
        foreach (var sentence in SentenceBreak().Split(paragraph))
        {
            if (sb.Length > 0 && sb.Length + sentence.Length > target) { yield return sb.ToString().Trim(); sb.Clear(); }
            if (sentence.Length > target)
            {
                // A "sentence" longer than the target (tables, minified text): cut at spaces.
                for (var i = 0; i < sentence.Length; i += target) yield return sentence.Substring(i, Math.Min(target, sentence.Length - i));
                continue;
            }
            sb.Append(sentence).Append(' ');
        }
        if (sb.Length > 0) yield return sb.ToString().Trim();
    }

    /// <summary>The last whole sentences of a chunk, up to <paramref name="max"/> characters, repeated at the start of the next.</summary>
    private static string Tail(string text, int max)
    {
        if (max <= 0) return "";
        var sentences = SentenceBreak().Split(text.Trim());
        var sb = new List<string>();
        var size = 0;
        for (var i = sentences.Length - 1; i >= 0 && size + sentences[i].Length <= max; i--)
        {
            sb.Insert(0, sentences[i]);
            size += sentences[i].Length + 1;
        }
        return string.Join(' ', sb);
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

/// <summary>Vector helpers. Vectors are stored unit-length so cosine similarity is a dot product.</summary>
public static class Vectors
{
    public static float[] Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * x;
        var norm = Math.Sqrt(sum);
        if (norm == 0) return v;
        var r = new float[v.Length];
        for (var i = 0; i < v.Length; i++) r[i] = (float)(v[i] / norm);
        return r;
    }

    public static byte[] ToBytes(float[] v) => MemoryMarshal.AsBytes(v.AsSpan()).ToArray();

    public static float[] FromBytes(byte[] b) => MemoryMarshal.Cast<byte, float>(b).ToArray();

    public static float Dot(float[] a, float[] b)
    {
        if (a.Length != b.Length) return 0;
        var sum = 0f;
        var i = 0;
        var width = System.Numerics.Vector<float>.Count;
        if (System.Numerics.Vector.IsHardwareAccelerated)
        {
            var acc = System.Numerics.Vector<float>.Zero;
            for (; i <= a.Length - width; i += width)
                acc += new System.Numerics.Vector<float>(a, i) * new System.Numerics.Vector<float>(b, i);
            sum = System.Numerics.Vector.Dot(acc, System.Numerics.Vector<float>.One);
        }
        for (; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }
}

/// <summary>BM25 keyword index (FR-M2) over a fixed set of documents.</summary>
public sealed partial class Bm25Index
{
    private const double K1 = 1.2, B = 0.75;
    private readonly List<Dictionary<string, int>> _termFreqs = [];
    private readonly List<int> _lengths = [];
    private readonly Dictionary<string, int> _docFreq = new(StringComparer.Ordinal);
    private double _avgLength;

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "is", "are", "was", "were", "be", "it", "this", "that", "with",
        "as", "at", "by", "from", "what", "which", "how", "who", "do", "does", "did", "can", "i", "you", "we", "my", "me", "our",
        "your", "about", "into", "if", "then", "so", "not", "no", "yes", "but", "all", "any", "there", "their", "they", "he", "she",
    };

    [GeneratedRegex(@"\p{L}[\p{L}\p{N}_]*|\p{N}+")]
    private static partial Regex Word();

    public static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        foreach (Match m in Word().Matches(text.ToLowerInvariant()))
        {
            var w = m.Value;
            if (Stop.Contains(w) || (w.Length < 2 && !char.IsDigit(w[0]))) continue;
            tokens.Add(Stem(w));
        }
        return tokens;
    }

    /// <summary>A light English stem ("prices" → "price", "indexing" → "index") so plural and tense differences still match.</summary>
    internal static string Stem(string w)
    {
        if (w.Length <= 4 || !w.All(c => c is >= 'a' and <= 'z')) return w;
        if (w.EndsWith("ies")) return w[..^3] + "y";
        if (w.EndsWith("ing") && w.Length > 6) return w[..^3];
        if (w.EndsWith("ed") && w.Length > 5) return w[..^2];
        if (w.EndsWith("es") && (w.EndsWith("ses") || w.EndsWith("xes") || w.EndsWith("ches") || w.EndsWith("shes"))) return w[..^2];
        if (w.EndsWith('s') && !w.EndsWith("ss")) return w[..^1];
        return w;
    }

    public int Add(string text)
    {
        var tf = new Dictionary<string, int>(StringComparer.Ordinal);
        var tokens = Tokenize(text);
        foreach (var t in tokens) tf[t] = tf.GetValueOrDefault(t) + 1;
        foreach (var t in tf.Keys) _docFreq[t] = _docFreq.GetValueOrDefault(t) + 1;
        _termFreqs.Add(tf);
        _lengths.Add(tokens.Count);
        _avgLength = _lengths.Average();
        return _termFreqs.Count - 1;
    }

    public List<(int Index, double Score)> Search(string query, int take)
    {
        var terms = Tokenize(query).Distinct().ToList();
        if (terms.Count == 0 || _termFreqs.Count == 0) return [];
        var n = _termFreqs.Count;
        var scores = new List<(int, double)>();
        for (var i = 0; i < n; i++)
        {
            double s = 0;
            foreach (var t in terms)
            {
                if (!_termFreqs[i].TryGetValue(t, out var f)) continue;
                var df = _docFreq[t];
                var idf = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
                s += idf * f * (K1 + 1) / (f + K1 * (1 - B + B * _lengths[i] / Math.Max(1, _avgLength)));
            }
            if (s > 0) scores.Add((i, s));
        }
        return scores.OrderByDescending(x => x.Item2).Take(take).ToList();
    }
}
