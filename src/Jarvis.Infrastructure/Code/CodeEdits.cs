using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.Infrastructure.Code;

public sealed record FileEdit(string Path, string? Content)
{
    public bool IsDelete => Content is null;
}

public sealed record ParsedEdits(IReadOnlyList<FileEdit> Edits, IReadOnlyList<string> Problems, string Notes);

/// <summary>
/// Parses the coder's reply. The format is one block per file with complete contents:
/// <code>
/// === FILE: src/App.cs ===
/// ...full content...
/// === END FILE ===
/// === DELETE: old/File.cs ===
/// </code>
/// Text outside blocks is kept as notes. Partial files ("rest unchanged") are reported as problems.
/// </summary>
public static partial class CodeEdits
{
    public const string FormatInstructions =
        "Return every file you create or change in full, using exactly this format and nothing else for code:\n" +
        "=== FILE: relative/path/from/project/root.ext ===\n<the complete file content>\n=== END FILE ===\n" +
        "To delete a file: === DELETE: relative/path ===\n" +
        "Rules: always send the whole file, never fragments or placeholders such as \"// ... existing code ...\" or \"rest unchanged\"; " +
        "do not wrap file content in ``` fences; only touch files that need to change. " +
        "Before the files, write 1-3 short sentences on what you changed.";

    [GeneratedRegex(@"^\s*={3,}\s*(FILE|DELETE)\s*:\s*(?<path>.+?)\s*={3,}\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex Header();

    [GeneratedRegex(@"^\s*={3,}\s*END(\s+FILE)?\s*={3,}\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex End();

    [GeneratedRegex(@"(\.\.\.|…)\s*(existing|rest of|remaining|unchanged|same as before|previous)|(rest|remainder) of (the )?(file|code|class) (is )?unchanged|//\s*\.\.\.\s*$|#\s*\.\.\.\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex Placeholder();

    public static ParsedEdits Parse(string reply, IReadOnlyDictionary<string, string?>? currentContents = null)
    {
        var text = reply.Replace("\r\n", "\n");
        var edits = new Dictionary<string, FileEdit>(StringComparer.Ordinal);
        var problems = new List<string>();
        var notes = new StringBuilder();
        var pos = 0;

        while (true)
        {
            var h = Header().Match(text, pos);
            if (!h.Success) { notes.Append(text[pos..]); break; }
            notes.Append(text[pos..h.Index]);
            var path = NormalizePath(h.Groups["path"].Value);
            var isDelete = h.Groups[1].Value.Equals("DELETE", StringComparison.OrdinalIgnoreCase);
            var bodyStart = h.Index + h.Length + 1;
            if (isDelete)
            {
                edits[path] = new FileEdit(path, null);
                pos = Math.Min(text.Length, bodyStart);
                continue;
            }

            // The block ends at END FILE, or at the next header if END was forgotten.
            var end = End().Match(text, Math.Min(text.Length, bodyStart));
            var next = Header().Match(text, Math.Min(text.Length, bodyStart));
            int bodyEnd, after;
            if (end.Success && (!next.Success || end.Index < next.Index)) { bodyEnd = end.Index; after = end.Index + end.Length; }
            else if (next.Success) { bodyEnd = next.Index; after = next.Index; problems.Add($"{path}: missing === END FILE ===."); }
            else { bodyEnd = text.Length; after = text.Length; problems.Add($"{path}: missing === END FILE === (reply may be cut off)."); }

            var body = StripFence(bodyStart <= bodyEnd ? text[bodyStart..bodyEnd] : "");
            if (Placeholder().IsMatch(body) && currentContents?.GetValueOrDefault(path) is { } old && !Placeholder().IsMatch(old))
                problems.Add($"{path}: contains a placeholder instead of the full file. Send the complete file.");
            edits[path] = new FileEdit(path, body.EndsWith('\n') ? body : body + "\n");
            pos = after;
        }

        // Fallback: a single fenced block and exactly one expected file.
        if (edits.Count == 0 && currentContents is { Count: 1 })
        {
            var fence = Regex.Match(text, "```[\\w#+.-]*\\n(?<code>.*?)\\n```", RegexOptions.Singleline);
            if (fence.Success)
            {
                var only = currentContents.Keys.First();
                edits[only] = new FileEdit(only, fence.Groups["code"].Value + "\n");
                problems.Clear();
            }
        }

        return new ParsedEdits(edits.Values.ToList(), problems, notes.ToString().Trim());
    }

    internal static string NormalizePath(string p)
    {
        var s = p.Trim().Trim('`', '"', '\'').Replace('\\', '/').Replace("//", "/");
        while (s.StartsWith("./")) s = s[2..];
        return s.TrimStart('/'); // keeps dot-files such as .gitignore
    }

    private static string StripFence(string body)
    {
        var lines = body.Split('\n').ToList();
        while (lines.Count > 0 && lines[0].Trim().Length == 0) lines.RemoveAt(0);
        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count >= 2 && lines[0].TrimStart().StartsWith("```") && lines[^1].Trim() == "```")
        {
            lines.RemoveAt(0);
            lines.RemoveAt(lines.Count - 1);
        }
        return string.Join('\n', lines);
    }

    /// <summary>Writes edits into the staging folder. Returns the paths written, with errors for refused ones.</summary>
    public static (List<string> Applied, List<string> Errors) Apply(string workRoot, IEnumerable<FileEdit> edits, int maxFileChars)
    {
        var applied = new List<string>();
        var errors = new List<string>();
        foreach (var e in edits)
        {
            try
            {
                var full = ProjectFiles.SafeJoin(workRoot, e.Path);
                if (e.IsDelete)
                {
                    if (File.Exists(full)) { File.Delete(full); applied.Add(e.Path); }
                    continue;
                }
                if (e.Content!.Length > maxFileChars) { errors.Add($"{e.Path}: larger than {maxFileChars:N0} characters, not written."); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, e.Content, new UTF8Encoding(false));
                applied.Add(e.Path);
            }
            catch (Jarvis.Core.Tools.ToolException ex) { errors.Add(ex.Message); }
        }
        return (applied, errors);
    }
}

/// <summary>Builds the project context for prompts within a character budget (FR-G3).</summary>
public static partial class CodeContext
{
    [GeneratedRegex("[A-Z]?[a-z]+|[A-Z]+(?![a-z])|\\d+")]
    private static partial Regex Words();

    public static HashSet<string> Terms(string text)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "the", "and", "for", "add", "with", "that", "this", "from", "into", "make", "create", "new", "use", "should", "file", "code", "please", "can", "all", "when", "then", "also", "need", "want" };
        return Words().Matches(text).Select(m => m.Value.ToLowerInvariant()).Where(w => w.Length >= 3 && !stop.Contains(w)).ToHashSet();
    }

    /// <summary>Files ranked by how well their path and symbols match the request.</summary>
    public static List<string> Rank(ProjectIndex index, string request, int take = 20)
    {
        var terms = Terms(request);
        if (terms.Count == 0) return [];
        var bySymbols = index.Symbols.GroupBy(s => s.Path).ToDictionary(g => g.Key, g => g.Select(s => s.Name.ToLowerInvariant()).ToList());
        return index.Files
            .Where(f => f.Language is not null)
            .Select(f =>
            {
                var pathTerms = Terms(f.Path);
                var score = pathTerms.Count(terms.Contains) * 3.0;
                if (bySymbols.TryGetValue(f.Path, out var names))
                    score += terms.Sum(t => names.Count(n => n.Contains(t))) * 1.0;
                return (f.Path, score);
            })
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.Path.Length)
            .Take(take).Select(x => x.Path).ToList();
    }

    /// <summary>
    /// Project summary, file tree, manifests, code map and then file contents (requested first, then ranked) until the budget is used.
    /// With <paramref name="lineNumbers"/> each line is prefixed "N|" so answers can cite file:line.
    /// </summary>
    public static string Build(ProjectIndex index, string request, IEnumerable<string> mustInclude, int budget, int maxFileChars, bool lineNumbers = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Project: {index.Describe()}");
        sb.AppendLine("\n## Files");
        sb.Append(CodeIndexer.Tree(index, 300));
        sb.AppendLine("\n## Code map");
        sb.Append(CodeIndexer.Outline(index, Math.Max(2000, budget / 6)));

        var included = new HashSet<string>(StringComparer.Ordinal);
        // Requested files, manifests, files matching the request, then other source files while the budget lasts.
        var rest = index.Files.Where(f => f.Language is not null and not ("markdown" or "text" or "json" or "xml") && f.Lines > 0)
            .OrderBy(f => f.Path.Count(c => c == '/')).ThenBy(f => f.Path).Select(f => f.Path);
        var order = mustInclude.Concat(index.Manifests.Take(6)).Concat(Rank(index, request)).Concat(rest).ToList();
        sb.AppendLine("\n## File contents");
        foreach (var rel in order)
        {
            if (!included.Add(rel)) continue;
            var full = Path.Combine(index.Root, rel);
            var text = ProjectFiles.ReadText(full);
            if (text is null || text.Length > maxFileChars) continue;
            var block = lineNumbers
                ? string.Join('\n', text.Replace("\r\n", "\n").Split('\n').Select((l, i) => $"{i + 1}| {l}"))
                : text;
            var entry = $"\n### {rel}\n```{ProjectFiles.LanguageOf(rel)}\n{block.TrimEnd()}\n```\n";
            if (sb.Length + entry.Length > budget)
            {
                if (mustInclude.Contains(rel)) sb.AppendLine($"\n### {rel}\n(too large for the context budget; not shown)");
                continue;
            }
            sb.Append(entry);
        }
        return sb.ToString();
    }

    // "file.cs(3,5): error", "file.ts:3:5", and Python's 'File "file.py", line 3'.
    [GeneratedRegex(@"(?<path>[\w./\\-]+\.(cs|razor|cshtml|py|ts|tsx|js|jsx|csproj|json|xaml))(?:[:(]|"", line )(?<line>\d+)")]
    private static partial Regex ErrorLocation();

    /// <summary>Project files mentioned in build/test output (compiler errors, tracebacks).</summary>
    public static List<string> FilesInLog(string log, string workRoot, ProjectIndex index)
    {
        var known = index.Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        foreach (Match m in ErrorLocation().Matches(log))
        {
            var raw = m.Groups["path"].Value.Replace('\\', '/');
            var rel = raw.StartsWith("/work/") ? raw[6..] : raw;
            var root = workRoot.Replace('\\', '/').TrimEnd('/') + "/";
            if (rel.StartsWith(root, StringComparison.OrdinalIgnoreCase)) rel = rel[root.Length..];
            var match = known.FirstOrDefault(k => k.Equals(rel, StringComparison.OrdinalIgnoreCase) || rel.EndsWith("/" + k, StringComparison.OrdinalIgnoreCase) || k.EndsWith("/" + rel, StringComparison.OrdinalIgnoreCase));
            if (match is not null && !found.Contains(match)) found.Add(match);
        }
        return found.Take(12).ToList();
    }

    /// <summary>The useful part of a build log: error lines first, then the tail.</summary>
    public static string Digest(string log, int maxChars = 12_000)
    {
        var lines = log.Replace("\r\n", "\n").Split('\n');
        var errors = lines.Where(l => Regex.IsMatch(l, @"\berror\b|\bERROR\b|FAILED|Failed |Traceback|Exception|AssertionError|✕|×", RegexOptions.IgnoreCase))
            .Distinct().Take(80).ToList();
        var sb = new StringBuilder();
        if (errors.Count > 0) sb.AppendLine("Error lines:").AppendLine(string.Join('\n', errors)).AppendLine();
        var tailBudget = Math.Max(2000, maxChars - sb.Length);
        var tail = log.Length > tailBudget ? log[^tailBudget..] : log;
        sb.AppendLine("End of output:").Append(tail);
        var s = sb.ToString();
        return s.Length > maxChars ? s[^maxChars..] : s;
    }
}
