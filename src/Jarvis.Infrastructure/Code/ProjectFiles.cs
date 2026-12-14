using System.Security.Cryptography;
using Jarvis.Core.Tools;

namespace Jarvis.Infrastructure.Code;

/// <summary>File-system helpers shared by indexing, staging and diffing.</summary>
public static class ProjectFiles
{
    /// <summary>Build output, dependencies, VCS and JARVIS's own sandbox folders: never copied, indexed, diffed or applied.</summary>
    public static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", ".git", ".vs", ".vscode", ".idea", "__pycache__", ".pytest_cache", ".mypy_cache",
        ".venv", "venv", "env", "dist", "build", "out", "coverage", "TestResults", "packages", ".next", ".nuxt",
        ".jarvis-deps", ".jarvis-cache", ".gradle", "target",
    };

    private static readonly HashSet<string> IgnoredFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", "Thumbs.db", "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "packages.lock.json",
    };

    public static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp", [".csproj"] = "xml", [".sln"] = "text", [".slnx"] = "xml", [".props"] = "xml", [".targets"] = "xml",
        [".razor"] = "razor", [".cshtml"] = "razor", [".xaml"] = "xml", [".json"] = "json", [".xml"] = "xml", [".config"] = "xml",
        [".py"] = "python", [".js"] = "javascript", [".jsx"] = "javascript", [".mjs"] = "javascript", [".ts"] = "typescript", [".tsx"] = "typescript",
        [".html"] = "html", [".css"] = "css", [".scss"] = "scss", [".sql"] = "sql", [".md"] = "markdown", [".txt"] = "text",
        [".yml"] = "yaml", [".yaml"] = "yaml", [".toml"] = "toml", [".ini"] = "ini", [".sh"] = "shell", [".ps1"] = "powershell",
        [".dockerfile"] = "dockerfile", [".cpp"] = "cpp", [".c"] = "c", [".h"] = "c", [".hpp"] = "cpp", [".ino"] = "cpp",
        [".java"] = "java", [".kt"] = "kotlin", [".go"] = "go", [".rs"] = "rust", [".php"] = "php", [".rb"] = "ruby",
        [".vue"] = "vue", [".svelte"] = "svelte", [".env.example"] = "text", [".gitignore"] = "text", [".editorconfig"] = "ini",
    };

    public static string? LanguageOf(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)) return "dockerfile";
        if (name.Equals("Makefile", StringComparison.OrdinalIgnoreCase)) return "make";
        return Languages.GetValueOrDefault(Path.GetExtension(path));
    }

    public static bool IsIgnored(string relativePath)
    {
        var parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return true;
        if (IgnoredFiles.Contains(parts[^1])) return true;
        return parts[..^1].Any(IgnoredDirs.Contains) || parts[^1].StartsWith(".jarvis", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Relative paths (forward slashes) of all project files, skipping ignored folders and links.</summary>
    public static IEnumerable<string> Enumerate(string root, int max = 20_000)
    {
        if (!Directory.Exists(root)) yield break;
        var stack = new Stack<string>();
        stack.Push(root);
        var count = 0;
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir).OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }
            foreach (var entry in entries)
            {
                var info = new FileInfo(entry);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var rel = Rel(root, entry);
                if (info.Attributes.HasFlag(FileAttributes.Directory))
                {
                    if (!IgnoredDirs.Contains(info.Name) && !info.Name.StartsWith(".jarvis", StringComparison.OrdinalIgnoreCase)) stack.Push(entry);
                    continue;
                }
                if (IsIgnored(rel)) continue;
                if (++count > max) yield break;
                yield return rel;
            }
        }
    }

    public static string Rel(string root, string full) => Path.GetRelativePath(root, full).Replace('\\', '/');

    /// <summary>Resolves a model- or user-supplied relative path inside <paramref name="root"/>; refuses anything that escapes it.</summary>
    public static string SafeJoin(string root, string relative)
    {
        var rel = relative.Trim().Trim('"', '\'', '`').Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0 || rel.Contains('\0') || Path.IsPathRooted(rel) || rel.Contains(':'))
            throw new ToolException($"'{relative}' is not a valid project-relative path.");
        var full = Path.GetFullPath(Path.Combine(root, rel));
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp))
            throw new ToolException($"'{relative}' points outside the project.");
        if (IsIgnored(Rel(rootFull, full)))
            throw new ToolException($"'{relative}' is in an ignored folder (build output, dependencies or VCS).");
        return full;
    }

    /// <summary>Copies the project (minus ignored folders) into a staging folder. Returns bytes copied.</summary>
    public static long CopyProject(string from, string to, long maxBytes)
    {
        Directory.CreateDirectory(to);
        long total = 0;
        foreach (var rel in Enumerate(from))
        {
            var src = Path.Combine(from, rel);
            var len = new FileInfo(src).Length;
            total += len;
            if (total > maxBytes)
                throw new ToolException($"The project is larger than {maxBytes / 1_000_000} MB (without build output and dependencies). Pick a sub-folder.");
            var dest = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(src, dest, overwrite: true);
        }
        return total;
    }

    public static bool IsBinary(byte[] bytes) => bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).IndexOf((byte)0) >= 0;

    public static string Hash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    public sealed record Change(string Path, Core.Entities.FileChangeKind Kind);

    /// <summary>Files added, modified or deleted in <paramref name="work"/> compared with <paramref name="baseline"/>.</summary>
    public static List<Change> Compare(string baseline, string work)
    {
        var before = Enumerate(baseline).ToHashSet(StringComparer.Ordinal);
        var after = Enumerate(work).ToHashSet(StringComparer.Ordinal);
        var changes = new List<Change>();
        foreach (var p in after.OrderBy(p => p, StringComparer.Ordinal))
        {
            if (!before.Contains(p)) changes.Add(new Change(p, Core.Entities.FileChangeKind.Added));
            else if (!SameContent(Path.Combine(baseline, p), Path.Combine(work, p))) changes.Add(new Change(p, Core.Entities.FileChangeKind.Modified));
        }
        foreach (var p in before.Where(p => !after.Contains(p)).OrderBy(p => p, StringComparer.Ordinal))
            changes.Add(new Change(p, Core.Entities.FileChangeKind.Deleted));
        return changes;
    }

    public static bool SameContent(string a, string b)
    {
        var fa = new FileInfo(a);
        var fb = new FileInfo(b);
        if (!fa.Exists || !fb.Exists) return fa.Exists == fb.Exists;
        if (fa.Length != fb.Length) return false;
        return Hash(a) == Hash(b);
    }

    /// <summary>Reads a text file; null when missing or binary.</summary>
    public static string? ReadText(string path)
    {
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        return IsBinary(bytes) ? null : System.Text.Encoding.UTF8.GetString(bytes).TrimStart('﻿');
    }
}
