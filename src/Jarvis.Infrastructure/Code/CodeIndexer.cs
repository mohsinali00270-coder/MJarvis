using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Jarvis.Infrastructure.Code;

public sealed record IndexedFile(string Path, long Size, string? Language, int Lines);

/// <summary>A declaration in the code map: class, method, route, function...</summary>
public sealed record CodeSymbol(string Path, int Line, string Kind, string Name, string? Container);

public sealed record ProjectIndex(
    string Root, string Kind, IReadOnlyList<IndexedFile> Files, IReadOnlyList<CodeSymbol> Symbols,
    IReadOnlyList<string> Manifests, IReadOnlyList<string> TestProjects, DateTime IndexedAt, bool Truncated)
{
    public string Describe()
    {
        var langs = Files.Where(f => f.Language is not null).GroupBy(f => f.Language).OrderByDescending(g => g.Count()).Take(5)
            .Select(g => $"{g.Key} {g.Count()}");
        return $"{Kind} project, {Files.Count} files ({string.Join(", ", langs)}), {Symbols.Count} symbols" + (Truncated ? " (truncated)" : "");
    }
}

/// <summary>
/// FR-G3 / FR-E1: builds a map of a project (files, classes, methods, routes, functions) so generated code follows its
/// structure. Roslyn parses C# (syntax only, no build needed); Python, JS/TS use lightweight patterns.
/// Results are cached per folder and rebuilt when files change.
/// </summary>
public sealed partial class CodeIndexer
{
    private const int MaxFiles = 8000;
    private const long MaxParseBytes = 1_000_000;
    private readonly ConcurrentDictionary<string, (string Stamp, ProjectIndex Index)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ProjectIndex Index(string root)
    {
        var files = ProjectFiles.Enumerate(root, MaxFiles + 1).ToList();
        var truncated = files.Count > MaxFiles;
        if (truncated) files = files.Take(MaxFiles).ToList();

        var infos = files.Select(f => new FileInfo(Path.Combine(root, f))).ToList();
        var stamp = $"{files.Count}:{infos.Sum(i => i.Length)}:{(infos.Count == 0 ? 0 : infos.Max(i => i.LastWriteTimeUtc.Ticks))}";
        if (_cache.TryGetValue(root, out var cached) && cached.Stamp == stamp) return cached.Index;

        var indexed = new List<IndexedFile>();
        var symbols = new List<CodeSymbol>();
        for (var i = 0; i < files.Count; i++)
        {
            var rel = files[i];
            var info = infos[i];
            var lang = ProjectFiles.LanguageOf(rel);
            var lines = 0;
            if (lang is not null && info.Length <= MaxParseBytes)
            {
                var text = ProjectFiles.ReadText(info.FullName);
                if (text is not null)
                {
                    lines = text.Count(c => c == '\n') + 1;
                    try { symbols.AddRange(Extract(rel, lang, text)); }
                    catch (Exception) { /* a file that cannot be parsed still appears in the tree */ }
                }
            }
            indexed.Add(new IndexedFile(rel, info.Length, lang, lines));
        }

        var manifests = files.Where(IsManifest).ToList();
        var index = new ProjectIndex(root, DetectKind(root, files), indexed, symbols, manifests, FindTestProjects(root, files), DateTime.UtcNow, truncated);
        _cache[root] = (stamp, index);
        return index;
    }

    public void Invalidate(string root) => _cache.TryRemove(root, out _);

    internal static bool IsManifest(string rel)
    {
        var name = Path.GetFileName(rel);
        return rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
               || rel.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
               || name is "package.json" or "requirements.txt" or "pyproject.toml" or "setup.py" or "manage.py" or "Directory.Build.props"
                   or "tsconfig.json" or "vite.config.ts" or "vite.config.js" or "platformio.ini" or "Dockerfile";
    }

    internal static string DetectKind(string root, IReadOnlyList<string> files)
    {
        bool Has(Func<string, bool> p) => files.Any(p);
        if (Has(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
            return "dotnet";
        if (files.Contains("manage.py")) return "django";
        if (Has(f => Path.GetFileName(f) == "package.json" && !f.Contains('/'))) return "node";
        if (Has(f => Path.GetFileName(f) is "requirements.txt" or "pyproject.toml" or "setup.py") || Has(f => f.EndsWith(".py"))) return "python";
        if (Has(f => Path.GetFileName(f) == "package.json")) return "node";
        return "unknown";
    }

    private static List<string> FindTestProjects(string root, IReadOnlyList<string> files) =>
        files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Where(f =>
            {
                var text = ProjectFiles.ReadText(Path.Combine(root, f)) ?? "";
                return text.Contains("Microsoft.NET.Test.Sdk") || text.Contains("xunit", StringComparison.OrdinalIgnoreCase)
                       || text.Contains("NUnit", StringComparison.OrdinalIgnoreCase) || text.Contains("MSTest", StringComparison.OrdinalIgnoreCase)
                       || text.Contains("<IsTestProject>true", StringComparison.OrdinalIgnoreCase);
            }).ToList();

    internal static IEnumerable<CodeSymbol> Extract(string path, string lang, string text) => lang switch
    {
        "csharp" => CSharp(path, text),
        "python" => ByPattern(path, text, PythonDef()),
        "javascript" or "typescript" => ByPattern(path, text, JsDef()),
        _ => [],
    };

    /// <summary>Roslyn syntax walk: types, methods, properties, and ASP.NET routes from attributes and Map* calls.</summary>
    private static IEnumerable<CodeSymbol> CSharp(string path, string text)
    {
        var tree = CSharpSyntaxTree.ParseText(text);
        var root = tree.GetCompilationUnitRoot();
        // Identifier line, not the node start: attributes above a declaration would shift it.
        int Line(SyntaxNode n) => n switch
        {
            BaseTypeDeclarationSyntax t => t.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
            MethodDeclarationSyntax m => m.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
            ConstructorDeclarationSyntax c => c.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
            _ => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
        };

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax t:
                    var kind = t switch { InterfaceDeclarationSyntax => "interface", RecordDeclarationSyntax => "record", StructDeclarationSyntax => "struct", EnumDeclarationSyntax => "enum", _ => "class" };
                    var ns = t.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
                    yield return new CodeSymbol(path, Line(t), kind, t.Identifier.Text, ns);
                    var route = RouteOf(t.AttributeLists);
                    if (route is not null) yield return new CodeSymbol(path, Line(t), "route", route, t.Identifier.Text);
                    break;
                case MethodDeclarationSyntax m:
                    var owner = (m.Parent as BaseTypeDeclarationSyntax)?.Identifier.Text;
                    var sig = $"{m.Identifier.Text}({string.Join(", ", m.ParameterList.Parameters.Select(p => p.Type?.ToString()))})";
                    yield return new CodeSymbol(path, Line(m), "method", sig, owner);
                    var verb = HttpVerb(m.AttributeLists);
                    if (verb is not null) yield return new CodeSymbol(path, Line(m), "route", verb, owner);
                    break;
                case ConstructorDeclarationSyntax c:
                    yield return new CodeSymbol(path, Line(c), "constructor", c.Identifier.Text, (c.Parent as BaseTypeDeclarationSyntax)?.Identifier.Text);
                    break;
                case InvocationExpressionSyntax inv when inv.Expression is MemberAccessExpressionSyntax ma
                                                         && ma.Name.Identifier.Text is "MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch" or "MapGroup" or "MapHub"
                                                         && inv.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax lit:
                    yield return new CodeSymbol(path, Line(inv), "route", $"{ma.Name.Identifier.Text[3..].ToUpperInvariant()} {lit.Token.ValueText}", null);
                    break;
            }
        }
    }

    private static string? RouteOf(SyntaxList<AttributeListSyntax> lists) =>
        lists.SelectMany(l => l.Attributes).Where(a => a.Name.ToString() is "Route" or "RouteAttribute")
            .Select(a => a.ArgumentList?.Arguments.FirstOrDefault()?.ToString().Trim('"')).FirstOrDefault(r => r is not null);

    private static string? HttpVerb(SyntaxList<AttributeListSyntax> lists)
    {
        foreach (var a in lists.SelectMany(l => l.Attributes))
        {
            var name = a.Name.ToString();
            if (!name.StartsWith("Http") || name.Length < 7) continue;
            var verb = name[4..].Replace("Attribute", "").ToUpperInvariant();
            var template = a.ArgumentList?.Arguments.FirstOrDefault()?.ToString().Trim('"') ?? "";
            return $"{verb} {template}".Trim();
        }
        return null;
    }

    private static IEnumerable<CodeSymbol> ByPattern(string path, string text, Regex rx)
    {
        var lines = text.Split('\n');
        string? currentClass = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var m = rx.Match(lines[i]);
            if (!m.Success) continue;
            var kind = m.Groups["kind"].Value switch
            {
                "class" => "class",
                "def" or "async def" => lines[i].StartsWith(' ') || lines[i].StartsWith('\t') ? "method" : "function",
                "interface" => "interface",
                "type" => "type",
                _ => "function",
            };
            var name = m.Groups["name"].Value;
            if (kind == "class") currentClass = name;
            else if (kind == "function") currentClass = null;
            yield return new CodeSymbol(path, i + 1, kind, name, kind == "method" ? currentClass : null);
        }
    }

    [GeneratedRegex(@"^\s*(?<kind>class|async def|def)\s+(?<name>[A-Za-z_]\w*)")]
    private static partial Regex PythonDef();

    [GeneratedRegex(@"^\s*(?:export\s+)?(?:default\s+)?(?:(?<kind>class|interface|type|function|async function)\s+(?<name>[A-Za-z_$][\w$]*)|(?:const|let)\s+(?<name>[A-Za-z_$][\w$]*)\s*=\s*(?:async\s*)?\(?[^=]*\)?\s*=>)")]
    private static partial Regex JsDef();

    /// <summary>A compact outline for prompts and the UI: files grouped with their symbols.</summary>
    public static string Outline(ProjectIndex index, int maxChars)
    {
        var sb = new StringBuilder();
        foreach (var group in index.Symbols.Where(s => s.Kind is not "constructor").GroupBy(s => s.Path))
        {
            var line = $"{group.Key}: " + string.Join("; ", group.Take(25).Select(s =>
                s.Kind == "route" ? $"route {s.Name} (L{s.Line})" : $"{s.Kind} {(s.Container is not null && s.Kind == "method" ? s.Container + "." : "")}{s.Name} (L{s.Line})"));
            if (sb.Length + line.Length > maxChars) { sb.AppendLine("…"); break; }
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    public static string Tree(ProjectIndex index, int maxEntries = 400)
    {
        var sb = new StringBuilder();
        foreach (var f in index.Files.Take(maxEntries)) sb.AppendLine($"{f.Path}{(f.Lines > 0 ? $" ({f.Lines} lines)" : "")}");
        if (index.Files.Count > maxEntries) sb.AppendLine($"… and {index.Files.Count - maxEntries} more files");
        return sb.ToString();
    }
}
