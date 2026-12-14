using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;

namespace Jarvis.Infrastructure.Tools;

/// <summary>Small helpers to declare input schemas.</summary>
internal static class S
{
    public static JsonObject Obj(string[] required, params (string Name, JsonObject Schema)[] props)
    {
        var p = new JsonObject();
        foreach (var (n, s) in props) p[n] = s;
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = p,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
            ["additionalProperties"] = false,
        };
    }

    public static JsonObject Str(string d) => new() { ["type"] = "string", ["description"] = d };
    public static JsonObject Int(string d) => new() { ["type"] = "integer", ["description"] = d };
    public static JsonObject Bool(string d) => new() { ["type"] = "boolean", ["description"] = d };
    public static JsonObject Enum(string d, params string[] values) =>
        new() { ["type"] = "string", ["description"] = d, ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };
    public static JsonObject Array(string d, JsonObject items) => new() { ["type"] = "array", ["description"] = d, ["items"] = items };
}

internal static class TextFiles
{
    public const int MaxTextBytes = 5_000_000;

    public static bool LooksBinary(string path)
    {
        Span<byte> buf = stackalloc byte[4096];
        using var fs = File.OpenRead(path);
        var n = fs.Read(buf);
        return buf[..n].IndexOf((byte)0) >= 0;
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.#} MB",
    };
}

public sealed class FsListTool(WorkspaceGuard guard) : ITool
{
    public string Name => "fs_list";
    public string Description => "List files and folders in an allowed folder. Paths are relative to the workspace unless absolute.";
    public JsonObject InputSchema => S.Obj([],
        ("path", S.Str("Folder to list. Default: the workspace.")),
        ("pattern", S.Str("File name pattern, e.g. *.pdf. Default: *")),
        ("recursive", S.Bool("Include sub-folders.")),
        ("maxEntries", S.Int("Maximum entries to return (default 200).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"List {guard.Display(guard.Resolve(input.Str("path")))}");

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var dir = guard.Resolve(input.Str("path"));
        if (!Directory.Exists(dir)) throw new ToolException($"Folder not found: {guard.Display(dir)}");
        var max = input.Int("maxEntries", 200, 1, 2000);
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = input.Bool("recursive"),
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var pattern = input.Str("pattern") is { Length: > 0 } p ? p : "*";

        var sb = new StringBuilder();
        int count = 0;
        foreach (var d in Directory.EnumerateDirectories(dir, "*", opts))
        {
            if (count++ >= max) break;
            sb.AppendLine($"{guard.Display(d)}/");
        }
        foreach (var f in Directory.EnumerateFiles(dir, pattern, opts))
        {
            if (count++ >= max) { sb.AppendLine($"… more entries not shown (limit {max})"); break; }
            var fi = new FileInfo(f);
            sb.AppendLine($"{guard.Display(f)}  {TextFiles.Size(fi.Length)}  {fi.LastWriteTime:yyyy-MM-dd HH:mm}");
        }
        return Task.FromResult(ToolResult.Ok(count == 0 ? "(empty)" : sb.ToString().TrimEnd()));
    }
}

public sealed class FsReadTool(WorkspaceGuard guard) : ITool
{
    public string Name => "fs_read";
    public string Description => "Read a text file (code, Markdown, CSV, JSON, logs). For PDF, DOCX, XLSX or PPTX use doc_read.";
    public JsonObject InputSchema => S.Obj(["path"],
        ("path", S.Str("File to read.")),
        ("maxChars", S.Int("Maximum characters to return (default 20000).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Read {guard.Display(guard.Resolve(input.Required("path")))}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        if (!File.Exists(path)) throw new ToolException($"File not found: {guard.Display(path)}");
        var fi = new FileInfo(path);
        if (fi.Length > TextFiles.MaxTextBytes) throw new ToolException($"File is {TextFiles.Size(fi.Length)}; the limit for fs_read is {TextFiles.Size(TextFiles.MaxTextBytes)}.");
        if (TextFiles.LooksBinary(path)) throw new ToolException("This looks like a binary file. Use doc_read for PDF/DOCX/XLSX/PPTX.");
        var text = await File.ReadAllTextAsync(path, ct);
        return ToolResult.Ok(ToolInput.Truncate(text, input.Int("maxChars", 20_000, 100, 200_000)), untrusted: true);
    }
}

public sealed class FsSearchTool(WorkspaceGuard guard) : ITool
{
    public string Name => "fs_search";
    public string Description => "Search text files for a word or phrase (case-insensitive) and return matching lines with file and line number.";
    public JsonObject InputSchema => S.Obj(["query"],
        ("query", S.Str("Text to find.")),
        ("path", S.Str("Folder to search. Default: the workspace.")),
        ("pattern", S.Str("File name pattern, e.g. *.cs. Default: *")),
        ("regex", S.Bool("Treat query as a regular expression.")),
        ("maxResults", S.Int("Maximum matching lines (default 50).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Search for \"{input.Required("query")}\" in {guard.Display(guard.Resolve(input.Str("path")))}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var dir = guard.Resolve(input.Str("path"));
        if (!Directory.Exists(dir)) throw new ToolException($"Folder not found: {guard.Display(dir)}");
        var query = input.Required("query");
        var max = input.Int("maxResults", 50, 1, 500);
        Regex? rx = null;
        if (input.Bool("regex"))
        {
            try { rx = new Regex(query, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
            catch (ArgumentException ex) { throw new ToolException($"Invalid regular expression: {ex.Message}"); }
        }

        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var sb = new StringBuilder();
        int hits = 0, files = 0;
        foreach (var f in Directory.EnumerateFiles(dir, input.Str("pattern") is { Length: > 0 } p ? p : "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            if (++files > 20_000) break;
            var fi = new FileInfo(f);
            if (fi.Length > 2_000_000 || fi.Length == 0 || TextFiles.LooksBinary(f)) continue;
            var lineNo = 0;
            foreach (var line in await File.ReadAllLinesAsync(f, ct))
            {
                lineNo++;
                bool match;
                try { match = rx?.IsMatch(line) ?? line.Contains(query, StringComparison.OrdinalIgnoreCase); }
                catch (RegexMatchTimeoutException) { match = false; }
                if (!match) continue;
                sb.AppendLine($"{guard.Display(f)}:{lineNo}: {ToolInput.Truncate(line.Trim(), 300)}");
                if (++hits >= max) return ToolResult.Ok(sb + $"… stopped at {max} matches", untrusted: true);
            }
        }
        return ToolResult.Ok(hits == 0 ? "No matches." : sb.ToString().TrimEnd(), untrusted: true);
    }
}

public sealed class FsWriteTool(WorkspaceGuard guard) : ITool
{
    public string Name => "fs_write";
    public string Description => "Create a text file, or overwrite/append to one. Creates missing folders.";
    public JsonObject InputSchema => S.Obj(["path", "content"],
        ("path", S.Str("File to write.")),
        ("content", S.Str("Full text to write.")),
        ("mode", S.Enum("create (fail if it exists), overwrite, or append. Default: create.", "create", "overwrite", "append")));
    public RiskLevel Risk => RiskLevel.Medium;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public RiskLevel AssessRisk(JsonObject input)
    {
        try
        {
            var exists = File.Exists(guard.Resolve(input.Str("path")));
            return exists && input.Str("mode") == "overwrite" ? RiskLevel.High : RiskLevel.Medium;
        }
        catch (ToolException) { return RiskLevel.Medium; }
    }

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        var mode = input.Str("mode") ?? "create";
        var content = input.Str("content") ?? "";
        var verb = File.Exists(path) ? mode switch { "overwrite" => "OVERWRITE existing file", "append" => "Append to existing file", _ => "Create (file already exists, will fail)" } : "Create new file";
        return Task.FromResult($"{verb}: {guard.Display(path)}\n{content.Length:N0} characters:\n\n{ToolInput.Truncate(content, 1500)}");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        var content = input.Str("content") ?? "";
        var mode = input.Str("mode") ?? "create";
        if (Directory.Exists(path)) throw new ToolException($"{guard.Display(path)} is a folder.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        switch (mode)
        {
            case "append":
                await File.AppendAllTextAsync(path, content, ct);
                break;
            case "overwrite":
                await File.WriteAllTextAsync(path, content, ct);
                break;
            default:
                if (File.Exists(path)) throw new ToolException($"{guard.Display(path)} already exists. Use mode 'overwrite' or 'append'.");
                await File.WriteAllTextAsync(path, content, ct);
                break;
        }
        return ToolResult.Ok($"Wrote {content.Length:N0} characters to {guard.Display(path)} ({mode}).");
    }
}

public sealed class FsMoveTool(WorkspaceGuard guard) : ITool
{
    public string Name => "fs_move";
    public string Description => "Move or rename a file or folder inside the allowed folders.";
    public JsonObject InputSchema => S.Obj(["from", "to"],
        ("from", S.Str("Existing file or folder.")),
        ("to", S.Str("New path.")),
        ("overwrite", S.Bool("Replace an existing file at the destination.")));
    public RiskLevel Risk => RiskLevel.Medium;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public RiskLevel AssessRisk(JsonObject input)
    {
        try { return input.Bool("overwrite") && File.Exists(guard.Resolve(input.Str("to"))) ? RiskLevel.High : RiskLevel.Medium; }
        catch (ToolException) { return RiskLevel.Medium; }
    }

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var from = guard.Resolve(input.Required("from"));
        var to = guard.Resolve(input.Required("to"));
        var note = File.Exists(to) ? (input.Bool("overwrite") ? "\nThe existing destination file will be REPLACED." : "\nDestination exists; the move will fail.") : "";
        return Task.FromResult($"Move {guard.Display(from)} → {guard.Display(to)}{note}");
    }

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var from = guard.Resolve(input.Required("from"));
        var to = guard.Resolve(input.Required("to"));
        if (from == guard.Workspace) throw new ToolException("The workspace folder itself cannot be moved.");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (File.Exists(from)) File.Move(from, to, input.Bool("overwrite"));
        else if (Directory.Exists(from))
        {
            if (Directory.Exists(to) || File.Exists(to)) throw new ToolException($"{guard.Display(to)} already exists.");
            Directory.Move(from, to);
        }
        else throw new ToolException($"Not found: {guard.Display(from)}");
        return Task.FromResult(ToolResult.Ok($"Moved {guard.Display(from)} → {guard.Display(to)}."));
    }
}

/// <summary>Delete = move to JARVIS's trash folder (data/trash/&lt;timestamp&gt;/…), so it can be undone.</summary>
public sealed class FsDeleteTool(WorkspaceGuard guard, TimeProvider time) : ITool
{
    public string Name => "fs_delete";
    public string Description => "Delete a file, or a folder with recursive=true. Items are moved to the JARVIS trash folder and can be restored.";
    public JsonObject InputSchema => S.Obj(["path"],
        ("path", S.Str("File or folder to delete.")),
        ("recursive", S.Bool("Required to delete a folder and everything in it.")));
    public RiskLevel Risk => RiskLevel.High;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        if (File.Exists(path)) return Task.FromResult($"DELETE file {guard.Display(path)} ({TextFiles.Size(new FileInfo(path).Length)})");
        if (!Directory.Exists(path)) return Task.FromResult($"DELETE {guard.Display(path)} (not found; the step will fail)");
        var files = Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Take(1001).ToList();
        var sb = new StringBuilder($"DELETE folder {guard.Display(path)} with {(files.Count > 1000 ? "1000+" : files.Count.ToString())} files:\n");
        foreach (var f in files.Take(20)) sb.AppendLine("  " + guard.Display(f));
        if (files.Count > 20) sb.AppendLine("  …");
        return Task.FromResult(sb.ToString().TrimEnd());
    }

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        if (path == guard.Workspace || guard.Roots.Contains(path)) throw new ToolException("An allowed root folder cannot be deleted.");
        var dest = Path.Combine(guard.Trash, time.GetUtcNow().ToString("yyyyMMdd-HHmmss-fff"), Path.GetFileName(path));
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (File.Exists(path)) File.Move(path, dest);
        else if (Directory.Exists(path))
        {
            if (!input.Bool("recursive")) throw new ToolException("This is a folder; set recursive=true to delete it.");
            MoveDirectory(path, dest);
        }
        else throw new ToolException($"Not found: {guard.Display(path)}");
        return Task.FromResult(ToolResult.Ok($"Deleted {guard.Display(path)} (moved to trash: {dest})."));
    }

    // Directory.Move fails across volumes; fall back to copy + delete.
    private static void MoveDirectory(string from, string to)
    {
        try { Directory.Move(from, to); return; }
        catch (IOException) when (Path.GetPathRoot(from) != Path.GetPathRoot(to)) { }
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to));
        Directory.Delete(from, true);
    }
}
