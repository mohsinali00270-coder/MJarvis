using System.Diagnostics;
using System.Text;
using Jarvis.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Code;

public sealed record SandboxRequest(
    string WorkDir, string ImageKey, IReadOnlyList<string> Argv, bool Network,
    IReadOnlyDictionary<string, string> Env, TimeSpan? Timeout = null);

public sealed record SandboxResult(int ExitCode, string Output, bool TimedOut, TimeSpan Duration)
{
    public bool Success => ExitCode == 0 && !TimedOut;
}

public sealed record SandboxStatus(bool Available, string Mode, string Detail);

/// <summary>SEC-4 / FR-G4: where generated code is built, run and tested.</summary>
public interface ISandbox
{
    Task<SandboxStatus> CheckAsync(CancellationToken ct = default);
    Task<SandboxResult> RunAsync(SandboxRequest request, CancellationToken ct = default);
}

/// <summary>Runs a process with a timeout and captures the tail of its combined output.</summary>
internal static partial class ProcessRunner
{
    [System.Text.RegularExpressions.GeneratedRegex("KEY|TOKEN|SECRET|PASSWORD|PASSWD|CONNECTIONSTRING|CREDENTIAL", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SecretName();

    public const int MaxOutputChars = 60_000;

    public static async Task<SandboxResult> RunAsync(string file, IEnumerable<string> args, string? workDir,
        IReadOnlyDictionary<string, string>? env, TimeSpan timeout, Func<Task>? onTimeout, CancellationToken ct, bool scrubSecrets = false)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDir ?? Environment.CurrentDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (scrubSecrets)
        {
            // Never hand JARVIS's own secrets (API keys, connection strings) to code it did not write.
            foreach (var key in psi.Environment.Keys.ToList())
                if (SecretName().IsMatch(key)) psi.Environment.Remove(key);
        }
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;

        var output = new StringBuilder();
        var gate = new object();
        void Append(string? line)
        {
            if (line is null) return;
            lock (gate)
            {
                output.AppendLine(line);
                if (output.Length > MaxOutputChars * 2) output.Remove(0, output.Length - MaxOutputChars);
            }
        }

        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => Append(e.Data);
        proc.ErrorDataReceived += (_, e) => Append(e.Data);
        try { proc.Start(); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new SandboxResult(127, $"Could not start '{file}': {ex.Message}", false, sw.Elapsed);
        }
        proc.StandardInput.Close();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            if (onTimeout is not null) { try { await onTimeout(); } catch { /* best effort */ } }
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            await proc.WaitForExitAsync(CancellationToken.None);
            if (!timedOut) throw;
        }
        proc.WaitForExit(); // flush async output handlers

        string text;
        lock (gate) text = output.Length > MaxOutputChars ? "…\n" + output.ToString(output.Length - MaxOutputChars, MaxOutputChars) : output.ToString();
        if (timedOut) text += $"\n[Stopped: exceeded the {timeout.TotalSeconds:0} s time limit]";
        return new SandboxResult(timedOut ? -1 : proc.ExitCode, text, timedOut, sw.Elapsed);
    }
}

/// <summary>
/// SEC-4: every command runs in a fresh container with no network (except package restore when allowed),
/// a read-only root filesystem, a private /tmp, all capabilities dropped, no privilege escalation,
/// and CPU, memory, process-count and time limits. Only the staging folder is mounted.
/// </summary>
public sealed class DockerSandbox(IOptionsMonitor<CodeOptions> options, ILogger<DockerSandbox> logger) : ISandbox
{
    private SandboxStatus? _status;
    private DateTime _checkedAt;

    public async Task<SandboxStatus> CheckAsync(CancellationToken ct = default)
    {
        if (_status is { } s && DateTime.UtcNow - _checkedAt < TimeSpan.FromSeconds(60)) return s;
        var o = options.CurrentValue.Sandbox;
        var r = await ProcessRunner.RunAsync(o.DockerPath, ["version", "--format", "{{.Server.Version}}"], null, null, TimeSpan.FromSeconds(15), null, ct);
        _status = r.Success
            ? new SandboxStatus(true, "docker", $"Docker {r.Output.Trim()}")
            : new SandboxStatus(false, "docker", r.ExitCode == 127
                ? "Docker is not installed or not on PATH. Install Docker Desktop (Windows: with WSL2) and start it."
                : "Docker is installed but not running: " + Last(r.Output, 300));
        _checkedAt = DateTime.UtcNow;
        return _status;
    }

    public async Task<SandboxResult> RunAsync(SandboxRequest req, CancellationToken ct = default)
    {
        var o = options.CurrentValue.Sandbox;
        if (!o.Images.TryGetValue(req.ImageKey, out var image)) throw new InvalidOperationException($"No sandbox image configured for '{req.ImageKey}'.");
        var name = "jarvis-sbx-" + Guid.NewGuid().ToString("N")[..12];
        var args = BuildArgs(o, name, image, MapHostPath(req.WorkDir, o.HostPathMap), req);
        logger.LogInformation("Sandbox {Name}: {Command} (network {Network})", name, string.Join(' ', req.Argv), req.Network ? "on" : "off");
        return await ProcessRunner.RunAsync(o.DockerPath, args, null, null, req.Timeout ?? TimeSpan.FromSeconds(o.TimeoutSeconds),
            () => ProcessRunner.RunAsync(o.DockerPath, ["kill", name], null, null, TimeSpan.FromSeconds(15), null, CancellationToken.None), ct);
    }

    internal static List<string> BuildArgs(SandboxOptions o, string name, string image, string hostWorkDir, SandboxRequest req)
    {
        var args = new List<string>
        {
            "run", "--rm", "--name", name,
            "--network", req.Network ? "bridge" : "none",
            "--memory", $"{o.MemoryMb}m", "--memory-swap", $"{o.MemoryMb}m",
            "--cpus", o.Cpus.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--pids-limit", o.PidsLimit.ToString(),
            "--read-only", "--tmpfs", "/tmp:rw,exec,size=1g",
            "--security-opt", "no-new-privileges", "--cap-drop", "ALL",
            "-v", $"{hostWorkDir}:/work:rw", "-w", "/work",
            "-v", $"jarvis-sbx-cache-{req.ImageKey}:/cache:rw",
        };
        if (!string.IsNullOrWhiteSpace(o.User)) args.AddRange(["--user", o.User]);
        foreach (var (k, v) in req.Env) args.AddRange(["-e", $"{k}={v}"]);
        args.Add(image);
        args.AddRange(req.Argv);
        return args;
    }

    internal static string MapHostPath(string path, string? map)
    {
        if (string.IsNullOrWhiteSpace(map) || !map.Contains('=')) return path;
        var (from, to) = (map[..map.IndexOf('=')], map[(map.IndexOf('=') + 1)..]);
        return path.StartsWith(from, StringComparison.Ordinal) ? to + path[from.Length..] : path;
    }

    private static string Last(string s, int n) => s.Length <= n ? s.Trim() : s[^n..].Trim();
}

/// <summary>
/// UNSAFE fallback for machines without Docker (Jarvis:Code:Sandbox:Mode = Local). Commands run directly on this
/// computer with the user's rights, so only an allow-list of build tools is accepted and the environment is cleared.
/// </summary>
public sealed class LocalSandbox(IOptionsMonitor<CodeOptions> options) : ISandbox
{
    private static readonly (string Tool, string[] Verbs)[] Allowed =
    [
        ("dotnet", ["restore", "build", "test", "new", "sln", "add", "list"]),
        ("npm", ["install", "ci", "run", "test", "audit"]),
        ("python", ["-m"]),
        ("node", ["--version"]),
    ];

    private static readonly string[] AllowedPythonModules = ["pip", "pytest", "compileall", "unittest"];

    public Task<SandboxStatus> CheckAsync(CancellationToken ct = default) =>
        Task.FromResult(new SandboxStatus(true, "local", "UNSAFE local mode: builds run directly on this computer without isolation."));

    public static string? Refusal(IReadOnlyList<string> argv)
    {
        if (argv.Count < 2) return "Command too short.";
        // The bare tool name only (resolved from PATH): a path to "dotnet.exe" could be any program.
        if (argv[0].IndexOfAny(['/', '\\', ':']) >= 0) return $"'{argv[0]}' must be a plain tool name, not a path.";
        var tool = argv[0].ToLowerInvariant().Replace(".exe", "");
        var rule = Allowed.FirstOrDefault(a => a.Tool == tool);
        if (rule.Tool is null || !rule.Verbs.Contains(argv[1])) return $"'{argv[0]} {argv[1]}' is not on the local-mode allow-list.";
        if (tool == "python" && (argv.Count < 3 || !AllowedPythonModules.Contains(argv[2]))) return "Only python -m pip/pytest/compileall/unittest are allowed in local mode.";
        return null;
    }

    public async Task<SandboxResult> RunAsync(SandboxRequest req, CancellationToken ct = default)
    {
        var argv = req.Argv.ToList();
        // manage.py test is the Django test runner; allow it explicitly.
        var refusal = argv.Count >= 3 && argv[0] == "python" && argv[1] == "manage.py" && argv[2] == "test" ? null : Refusal(argv);
        if (refusal is not null) return new SandboxResult(126, "Refused: " + refusal, false, TimeSpan.Zero);

        var env = new Dictionary<string, string>();
        foreach (var (k, v) in req.Env)
        {
            // Package caches (/cache/...) are container volumes; locally the machine's normal caches are used, like a
            // developer's own build. (A cache inside the staging folder also pushes NuGet paths past Windows' 260-character limit.)
            if (v.StartsWith("/cache/")) continue;
            env[k] = v.Replace("/work/", req.WorkDir + Path.DirectorySeparatorChar).Replace("/tmp", Path.Combine(req.WorkDir, ".jarvis-cache", "tmp"));
        }
        env.Remove("HOME");
        env.Remove("DOTNET_CLI_HOME");
        Directory.CreateDirectory(Path.Combine(req.WorkDir, ".jarvis-cache", "tmp"));
        var timeout = req.Timeout ?? TimeSpan.FromSeconds(options.CurrentValue.Sandbox.TimeoutSeconds);
        return await ProcessRunner.RunAsync(argv[0], argv.Skip(1), req.WorkDir, env, timeout, null, ct, scrubSecrets: true);
    }
}

public sealed class DisabledSandbox : ISandbox
{
    public Task<SandboxStatus> CheckAsync(CancellationToken ct = default) =>
        Task.FromResult(new SandboxStatus(false, "disabled", "Code execution is turned off (Jarvis:Code:Sandbox:Mode = Disabled)."));

    public Task<SandboxResult> RunAsync(SandboxRequest request, CancellationToken ct = default) =>
        Task.FromResult(new SandboxResult(126, "Code execution is turned off.", false, TimeSpan.Zero));
}

/// <summary>Picks the sandbox from configuration at call time, so a mode change applies without restart.</summary>
public sealed class SandboxSelector(IOptionsMonitor<CodeOptions> options, DockerSandbox docker, LocalSandbox local, DisabledSandbox disabled) : ISandbox
{
    private ISandbox Current => options.CurrentValue.Sandbox.Mode switch
    {
        SandboxMode.Docker => docker,
        SandboxMode.Local => local,
        _ => disabled,
    };

    public Task<SandboxStatus> CheckAsync(CancellationToken ct = default) => Current.CheckAsync(ct);
    public Task<SandboxResult> RunAsync(SandboxRequest request, CancellationToken ct = default) => Current.RunAsync(request, ct);
}
