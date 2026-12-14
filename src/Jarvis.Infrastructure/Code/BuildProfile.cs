using System.Text;

namespace Jarvis.Infrastructure.Code;

public enum BuildPhase { Restore, Build, Test }

/// <summary>One command in the sandbox. Restore commands may get network access; build and test never do.</summary>
public sealed record BuildCommand(BuildPhase Phase, IReadOnlyList<string> Argv)
{
    public override string ToString() => string.Join(' ', Argv.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
}

public sealed record BuildPlan(string ImageKey, IReadOnlyList<BuildCommand> Commands, IReadOnlyDictionary<string, string> Env);

/// <summary>Chooses restore/build/test commands for a project kind (or parses the user's own commands).</summary>
public static class BuildProfile
{
    public const string DepsDir = ".jarvis-deps";

    public static BuildPlan For(ProjectIndex index, string? overrideCommands)
    {
        var kind = index.Kind;
        var image = kind switch { "dotnet" => "dotnet", "node" => "node", "python" or "django" => "python", _ => "dotnet" };
        var env = Env(image);

        if (!string.IsNullOrWhiteSpace(overrideCommands))
        {
            var cmds = overrideCommands.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => !l.StartsWith('#'))
                .Select(l => Tokenize(l))
                .Where(a => a.Count > 0)
                .Select(a => new BuildCommand(IsRestore(a) ? BuildPhase.Restore : LooksLikeTest(a) ? BuildPhase.Test : BuildPhase.Build, a))
                .ToList();
            return new BuildPlan(image, cmds, env);
        }

        var commands = new List<BuildCommand>();
        switch (kind)
        {
            case "dotnet":
            {
                var targets = DotnetTargets(index);
                foreach (var t in targets) commands.Add(new(BuildPhase.Restore, ["dotnet", "restore", t]));
                foreach (var t in targets) commands.Add(new(BuildPhase.Build, ["dotnet", "build", t, "--no-restore", "-nologo", "-v", "q", "-clp:NoSummary;ErrorsOnly"]));
                var tests = targets.Count == 1 && targets[0].EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? index.TestProjects.Where(targets.Contains).ToList()
                    : targets.Any(t => t.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || t.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)) ? (index.TestProjects.Count > 0 ? [targets[0]] : [])
                    : index.TestProjects.ToList();
                foreach (var t in tests) commands.Add(new(BuildPhase.Test, ["dotnet", "test", t, "--no-build", "-nologo", "-v", "q"]));
                break;
            }
            case "node":
                commands.Add(new(BuildPhase.Restore, ["npm", "install", "--no-audit", "--no-fund", "--loglevel=error"]));
                commands.Add(new(BuildPhase.Build, ["npm", "run", "build", "--if-present"]));
                commands.Add(new(BuildPhase.Test, ["npm", "test", "--if-present"]));
                break;
            case "django":
                commands.Add(new(BuildPhase.Restore, PipInstall(index)));
                commands.Add(new(BuildPhase.Build, ["python", "-m", "compileall", "-q", "."]));
                commands.Add(new(BuildPhase.Test, ["python", "manage.py", "test", "--noinput"]));
                break;
            case "python":
                commands.Add(new(BuildPhase.Restore, PipInstall(index)));
                commands.Add(new(BuildPhase.Build, ["python", "-m", "compileall", "-q", "."]));
                if (index.Files.Any(f => Path.GetFileName(f.Path).StartsWith("test_") || f.Path.Contains("tests/")))
                    commands.Add(new(BuildPhase.Test, ["python", "-m", "pytest", "-q"]));
                break;
        }
        return new BuildPlan(image, commands, env);
    }

    private static List<string> PipInstall(ProjectIndex index)
    {
        var argv = new List<string> { "python", "-m", "pip", "install", "--quiet", "--disable-pip-version-check", "--target", DepsDir, "pytest" };
        if (index.Files.Any(f => f.Path == "requirements.txt")) argv.AddRange(["-r", "requirements.txt"]);
        return argv;
    }

    /// <summary>Solution at the root if there is one, otherwise each project (so builds never fail with "multiple project files").</summary>
    internal static List<string> DotnetTargets(ProjectIndex index)
    {
        var rootSln = index.Files.Select(f => f.Path).Where(p => !p.Contains('/') && (p.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))).ToList();
        if (rootSln.Count >= 1) return [rootSln.OrderBy(s => s.EndsWith(".slnx") ? 1 : 0).First()];
        return index.Files.Select(f => f.Path).Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).OrderBy(p => p).ToList();
    }

    internal static Dictionary<string, string> Env(string image) => image switch
    {
        "dotnet" => new()
        {
            ["DOTNET_CLI_HOME"] = "/tmp", ["HOME"] = "/tmp", ["NUGET_PACKAGES"] = "/cache/nuget",
            ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false", ["MSBUILDDISABLENODEREUSE"] = "1",
        },
        "node" => new() { ["HOME"] = "/tmp", ["npm_config_cache"] = "/cache/npm", ["CI"] = "true" },
        "python" => new() { ["HOME"] = "/tmp", ["PIP_CACHE_DIR"] = "/cache/pip", ["PYTHONPATH"] = "/work/" + DepsDir, ["PYTHONDONTWRITEBYTECODE"] = "1" },
        _ => new() { ["HOME"] = "/tmp" },
    };

    private static bool IsRestore(IReadOnlyList<string> a) =>
        (a[0] == "dotnet" && a.Count > 1 && a[1] == "restore") || (a[0] == "npm" && a.Count > 1 && a[1] is "install" or "ci" or "i")
        || a.Contains("pip") || (a[0] is "pip" or "pip3");

    private static bool LooksLikeTest(IReadOnlyList<string> a) => a.Contains("test") || a.Contains("pytest") || a.Contains("vitest");

    /// <summary>Splits a command line into arguments with "double" or 'single' quotes. No shell features.</summary>
    public static List<string> Tokenize(string line)
    {
        var args = new List<string>();
        var cur = new StringBuilder();
        char? quote = null;
        var any = false;
        foreach (var ch in line)
        {
            if (quote is { } q)
            {
                if (ch == q) quote = null;
                else cur.Append(ch);
            }
            else if (ch is '"' or '\'') { quote = ch; any = true; }
            else if (char.IsWhiteSpace(ch))
            {
                if (cur.Length > 0 || any) { args.Add(cur.ToString()); cur.Clear(); any = false; }
            }
            else cur.Append(ch);
        }
        if (cur.Length > 0 || any) args.Add(cur.ToString());
        return args;
    }
}
