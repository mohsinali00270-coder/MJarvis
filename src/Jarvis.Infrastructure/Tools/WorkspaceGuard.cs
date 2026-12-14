using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Tools;

/// <summary>
/// SEC-5: resolves every path a tool receives and refuses anything outside the allow-listed folders,
/// anything inside the JARVIS data folder (except the workspace), and links/junctions that could escape.
/// </summary>
public sealed class WorkspaceGuard
{
    private static readonly StringComparison Cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string Workspace { get; }
    public string Trash { get; }
    public IReadOnlyList<string> Roots { get; }
    private readonly string _dataDir;

    public WorkspaceGuard(IOptions<ToolsOptions> options, JarvisPaths paths)
    {
        _dataDir = Normalize(paths.DataDirectory);
        Workspace = Normalize(options.Value.WorkspaceFolder is { Length: > 0 } w ? w : Path.Combine(_dataDir, "workspace"));
        Trash = Normalize(Path.Combine(_dataDir, "trash"));
        Directory.CreateDirectory(Workspace);
        Roots = new[] { Workspace }
            .Concat(options.Value.AllowedFolders.Where(f => !string.IsNullOrWhiteSpace(f)).Select(Normalize))
            .Distinct(StringComparer.FromComparison(Cmp))
            .ToList();
    }

    /// <summary>Returns the absolute path, or throws <see cref="ToolException"/> if it is not allowed.</summary>
    public string Resolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Workspace;
        var p = path.Trim().Trim('"');
        if (p.StartsWith("~")) throw new ToolException("Use a full path or a path relative to the workspace, not '~'.");

        string full;
        try { full = Normalize(Path.IsPathRooted(p) ? p : Path.Combine(Workspace, p)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ToolException($"Invalid path '{path}'.");
        }

        var root = Roots.FirstOrDefault(r => IsUnder(full, r))
                   ?? throw new ToolException($"'{path}' is outside the allowed folders ({string.Join(", ", Roots)}). Add it under Jarvis:Tools:AllowedFolders to allow it.");

        if (IsUnder(full, _dataDir) && !IsUnder(full, Workspace))
            throw new ToolException("JARVIS's own data folder (database, keys, logs) cannot be accessed by tools.");

        // Refuse symbolic links and junctions anywhere between the root and the target.
        for (var cur = full; cur.Length > root.Length; cur = Path.GetDirectoryName(cur) ?? root)
        {
            FileSystemInfo info = Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur);
            if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ToolException($"'{path}' goes through a link or junction, which tools are not allowed to follow.");
        }
        return full;
    }

    /// <summary>Path shown to the user and model: relative to the workspace when possible.</summary>
    public string Display(string full) =>
        IsUnder(full, Workspace) ? (full.Length == Workspace.Length ? "." : Path.GetRelativePath(Workspace, full).Replace('\\', '/')) : full;

    internal static bool IsUnder(string full, string root) =>
        full.Equals(root, Cmp) || full.StartsWith(root + Path.DirectorySeparatorChar, Cmp);

    private static string Normalize(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
}

/// <summary>Well-known locations, registered once at startup.</summary>
public sealed record JarvisPaths(string DataDirectory);
