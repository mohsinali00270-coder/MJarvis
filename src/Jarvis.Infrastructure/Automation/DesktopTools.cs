using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core.Desktop;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Automation;

/// <summary>Rules for keyboard input and app launches on the desktop (FR-PC9).</summary>
public static partial class DesktopRules
{
    private static readonly HashSet<string> Single = new(StringComparer.OrdinalIgnoreCase)
        { "Enter", "Tab", "Escape", "Esc", "Up", "Down", "Left", "Right", "PageUp", "PageDown", "Home", "End", "Backspace", "Delete", "Space", "F2", "F3", "F5" };
    private static readonly HashSet<string> CtrlWith = new(StringComparer.OrdinalIgnoreCase)
        { "A", "C", "V", "X", "Z", "Y", "S", "F", "N", "O", "T", "W", "P", "B", "I", "U", "Home", "End", "Tab", "Enter" };

    /// <summary>Plain navigation and editing keys, Shift+Tab, Alt+Tab and common Ctrl shortcuts. Never Win, Alt+F4 or Ctrl+Alt chords.</summary>
    public static bool KeysAllowed(string keys)
    {
        var parts = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts switch
        {
            [var k] => Single.Contains(k),
            ["Shift", var k] => k.Equals("Tab", StringComparison.OrdinalIgnoreCase) || Single.Contains(k),
            ["Alt", "Tab"] => true,
            ["Ctrl" or "Control", var k] => CtrlWith.Contains(k),
            ["Ctrl" or "Control", "Shift", var k] => k is "Tab" or "Z" or "S" or "T",
            _ => false,
        };
    }

    [GeneratedRegex(@"^[A-Za-z0-9 _\-]{1,60}(\.exe)?$|^ms-settings:[a-z\-]*$")]
    private static partial Regex AppName();

    /// <summary>An app name (notepad, calc, "Visual Studio Code") or ms-settings: page; never scripts, URLs or arguments.</summary>
    public static bool LaunchAllowed(string app) => AppName().IsMatch(app.Trim());
}

/// <summary>Lists open windows and the controls of one window. Read-only.</summary>
public sealed class DesktopObserveTool(DesktopHost host, MediaStore media) : ITool
{
    public string Name => "desktop_observe";
    public string Description => "See the computer's screen: open windows, and the buttons and fields of one window (or the active one), with a screenshot. Read-only.";
    public JsonObject InputSchema => S.Obj([], ("window", S.Str("Window title or process name; default: the active window.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Look at {(input.Str("window") is { Length: > 0 } w ? $"the \"{w}\" window" : "the active window")} and list open windows");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var desktop = await host.RequireAsync(ctx, ct);
        var window = input.Str("window");
        if (window is { Length: > 0 } && host.IsBlocked(window)) throw new ToolException($"\"{window}\" is a blocked app; JARVIS does not look at it.");
        var snap = await desktop.ObserveAsync(window, screenshot: true, ct);
        var blocked = host.IsBlocked(snap.Window);
        var sb = new StringBuilder("## Open windows\n");
        foreach (var w in snap.Windows)
            sb.AppendLine(host.IsBlocked(w) ? $"- (blocked app: {w.Process})" : $"- {w.Title} — {w.Process}{(w.Foreground ? " (active)" : "")}");
        if (snap.Window is null) sb.AppendLine("\nNo matching window.");
        else if (blocked) sb.AppendLine($"\nThe target window belongs to a blocked app ({snap.Window.Process}); its contents are not read.");
        else
        {
            sb.AppendLine($"\n## {snap.Window.Title}");
            sb.AppendLine(DesktopAgent.Describe(snap.Elements));
            if (snap.Screenshot is { Length: > 0 } png)
            {
                var runId = Guid.NewGuid();
                await File.WriteAllBytesAsync(Path.Combine(media.Folder(ctx.UserId, runId), "screen.png"), png, ct);
                sb.AppendLine($"\n![screenshot]({MediaStore.Url(runId, "screen.png")})");
            }
        }
        return ToolResult.Ok(sb.ToString(), untrusted: true);
    }
}

/// <summary>Model-driven loop over desktop actions with the FR-PC safety rules.</summary>
public sealed class DesktopAgent(DesktopHost host, MediaStore media, IModelRouter router)
{
    public sealed record Options(string Goal, string? Window, int MaxActions, IReadOnlyList<string> Confirm);

    public static string Describe(IReadOnlyList<UiElement> elements) => elements.Count == 0 ? "(no controls found)" :
        string.Join("\n", elements.Select(e => $"[{e.Id}] {e.Role} \"{e.Name}\"{(e.IsPassword ? " (password)" : e.Value is { Length: > 0 } v ? $" value=\"{v}\"" : "")}{(e.Enabled ? "" : " disabled")}"));

    public async Task<(AgentRunResult Result, Guid RunId)> RunAsync(Options o, ToolContext ctx, CancellationToken ct)
    {
        var desktop = await host.RequireAsync(ctx, ct);
        var runId = Guid.NewGuid();
        var folder = media.Folder(ctx.UserId, runId);
        var steps = new List<AgentStep>();
        var history = new List<string>();
        var tokens = 0;
        var window = o.Window;
        desktop.UserTookOver(); // reset the take-over baseline

        for (var n = 1; n <= o.MaxActions; n++)
        {
            ct.ThrowIfCancellationRequested();
            if (n > 1 && desktop.UserTookOver())
                return Done(false, "Stopped: you took over (Esc or mouse movement). Nothing more was done.", "user took over");

            var snap = await desktop.ObserveAsync(window, screenshot: true, ct);
            string? shot = null;
            if (snap.Screenshot is { Length: > 0 } png)
            {
                shot = $"{n:00}.png";
                await File.WriteAllBytesAsync(Path.Combine(folder, shot), png, ct);
            }
            if (host.IsBlocked(snap.Window))
            {
                steps.Add(new AgentStep(n, "observe", snap.Window!.Process, "Blocked app in front; stopped.", null));
                return Done(false, $"Stopped: {snap.Window.Process} is a blocked app, so JARVIS will not read or control it.", "blocked app");
            }

            var (action, used) = await DecideAsync(o, snap, history, ctx, ct);
            tokens += used;
            if (action is null)
            {
                steps.Add(new AgentStep(n, "?", "", "The model did not return a valid action.", shot));
                return Done(false, "Stopped: the model did not return a valid action.", "invalid model reply");
            }
            var kind = action["action"]?.ToString()?.ToLowerInvariant() ?? "";
            var el = action["id"] is JsonValue idv && idv.TryGetValue<int>(out var id) ? snap.Elements.FirstOrDefault(e => e.Id == id) : null;
            var target = el is not null ? $"#{el.Id} {el.Role} \"{el.Name}\"" : action["window"]?.ToString() ?? action["app"]?.ToString() ?? action["keys"]?.ToString() ?? "";
            string outcome;
            try
            {
                switch (kind)
                {
                    case "done":
                        steps.Add(new AgentStep(n, "done", "", "Goal reached.", shot));
                        return Done(true, action["result"]?.ToString() ?? "", null);
                    case "fail":
                        steps.Add(new AgentStep(n, "fail", "", action["reason"]?.ToString() ?? "", shot));
                        return Done(false, action["reason"]?.ToString() ?? "The goal could not be reached.", "model gave up");
                    case "click":
                        if (el is null) { outcome = "No such element."; break; }
                        if (ActionRules.IsRisky(el.Name) && !ActionRules.Confirmed(el.Name, o.Confirm))
                        {
                            steps.Add(new AgentStep(n, "click", target, "Not clicked: this needs your confirmation.", shot));
                            return Done(false, $"Stopped before a risky action: \"{el.Name}\". If you want this, run the task again with confirm: [\"{el.Name}\"].", "needs confirmation");
                        }
                        outcome = await desktop.ClickAsync(el.Id, ct);
                        break;
                    case "type":
                        var text = action["text"]?.ToString() ?? "";
                        if (el?.IsPassword == true || (el is not null && Regex.IsMatch(el.Name, @"\b(password|passcode|pin|cvv|card number|secret)\b", RegexOptions.IgnoreCase)))
                        {
                            steps.Add(new AgentStep(n, "type", target, "Refused: JARVIS does not type passwords.", shot));
                            return Done(false, "Stopped: the window asks for a password or other credential. Enter it yourself, then run the task again.", "credentials");
                        }
                        outcome = await desktop.TypeAsync(el?.Id, text, ct);
                        outcome = $"Typed \"{BrowserAgent.Clip(text, 40)}\".";
                        break;
                    case "keys":
                        var keys = action["keys"]?.ToString() ?? "";
                        outcome = DesktopRules.KeysAllowed(keys) ? await desktop.KeysAsync(keys, ct) : $"Refused: {keys} is not an allowed key combination.";
                        break;
                    case "focus":
                        var w = action["window"]?.ToString() ?? "";
                        if (host.IsBlocked(w)) { outcome = $"Refused: \"{w}\" is a blocked app."; break; }
                        outcome = await desktop.FocusAsync(w, ct);
                        if (outcome.StartsWith("Focused")) window = w;
                        break;
                    case "launch":
                        var app = action["app"]?.ToString() ?? "";
                        if (!DesktopRules.LaunchAllowed(app) || host.IsBlocked(app)) { outcome = $"Refused: JARVIS does not start \"{app}\"."; break; }
                        outcome = await desktop.LaunchAsync(app, ct);
                        window = null; // the new app's window is normally in front
                        break;
                    case "wait":
                        await Task.Delay(Math.Clamp(action["ms"]?.GetValue<int>() ?? 1000, 100, 5000), ct);
                        outcome = "Waited.";
                        break;
                    default:
                        outcome = $"Unknown action \"{kind}\".";
                        break;
                }
            }
            catch (ToolException ex) { outcome = "Error: " + ex.Message; }

            steps.Add(new AgentStep(n, kind, target, outcome, shot));
            history.Add($"{n}. {kind} {target} → {outcome}");
        }
        return Done(false, $"Stopped after {o.MaxActions} actions without reaching the goal.", "action limit");

        (AgentRunResult, Guid) Done(bool success, string result, string? stopped) => (new AgentRunResult(success, result, steps, tokens, stopped), runId);
    }

    private async Task<(JsonObject? Action, int Tokens)> DecideAsync(Options o, DesktopSnapshot snap, List<string> history, ToolContext ctx, CancellationToken ct)
    {
        var windows = string.Join("\n", snap.Windows.Where(w => !host.IsBlocked(w)).Select(w => $"- {w.Title} ({w.Process}){(w.Foreground ? " [active]" : "")}"));
        var screen = $"Open windows:\n{windows}\n\nCurrent window: {snap.Window?.Title ?? "(none)"}\nControls:\n{Describe(snap.Elements)}";
        var system = (ctx.AgentInstructions is { Length: > 0 } brief ? brief + "\n\n" : "") +
            "You operate the user's Windows computer through UI Automation to reach their goal. Reply with exactly ONE JSON action and nothing else:\n" +
            "{\"action\":\"click\",\"id\":N} | {\"action\":\"type\",\"id\":N,\"text\":\"…\"} (omit id to type into the focused control) | " +
            "{\"action\":\"keys\",\"keys\":\"Ctrl+S\"} | {\"action\":\"focus\",\"window\":\"title\"} | {\"action\":\"launch\",\"app\":\"notepad\"} | " +
            "{\"action\":\"wait\",\"ms\":1000} | {\"action\":\"done\",\"result\":\"what was done\"} | {\"action\":\"fail\",\"reason\":\"…\"}\n" +
            "Rules: only act toward the goal; never type passwords; never delete, send, pay or buy unless the goal explicitly says so; " +
            "do not open terminals, settings for security, or other apps the goal does not need; give up with fail rather than guessing. " + ComposeTool.UntrustedSystemNote;
        var user = $"Goal: {o.Goal}\n\nActions so far:\n{(history.Count == 0 ? "(none)" : string.Join("\n", history.TakeLast(12)))}\n\nScreen:\n{TaskTemplates.Fence(screen, "screen")}";
        var tokens = 0;
        var messages = new List<LlmMessage> { LlmMessage.System(system), LlmMessage.User(user) };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var r = await router.CompleteAsync(new LlmRequest
            {
                TaskType = LlmTaskType.Chat, PrivateMode = ctx.PrivateMode, RouteOverride = ctx.ModelRoute, Temperature = 0, MaxTokens = 400, Messages = messages,
            }, ct);
            tokens += r.Tokens;
            if (LlmExtensions.ExtractJsonObject(r.Text) is { } json && json["action"] is not null) return (json, tokens);
            messages.Add(LlmMessage.Assistant(r.Text));
            messages.Add(LlmMessage.User("Reply with exactly one JSON action object."));
        }
        return (null, tokens);
    }
}

/// <summary>Does something in desktop apps step by step (FR-PC2–PC8). High risk; every action is logged with a screenshot.</summary>
public sealed class DesktopTaskTool(DesktopAgent agent, IOptionsMonitor<AutomationOptions> options) : ITool
{
    public string Name => "desktop_task";
    public string Description => "Operate desktop apps on this Windows PC to reach a goal: open apps, click buttons, type text, use keyboard shortcuts. " +
                                 "Never types passwords or touches blocked apps (password managers, banking, terminals); stops before delete/send/pay unless listed in confirm. " +
                                 "The user can take over at any time with Esc or the mouse.";
    public JsonObject InputSchema => S.Obj(["goal"],
        ("goal", S.Str("What to do and what to report back.")),
        ("window", S.Str("Window title or process to work in; default: the active window.")),
        ("confirm", S.Array("Labels of risky buttons the user explicitly allows.", S.Str("button label"))),
        ("maxActions", S.Int("Action limit (default 20, max 40).")));
    public RiskLevel Risk => RiskLevel.High;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var confirm = BrowserTaskTool.Strings(input["confirm"]);
        return Task.FromResult($"Control this computer{(input.Str("window") is { Length: > 0 } w ? $" in \"{w}\"" : "")}\nGoal: {input.Required("goal")}\n" +
            (confirm.Count > 0 ? $"You allow clicking: {string.Join(", ", confirm)}\n" : "It will stop before any delete/send/pay button.\n") +
            "Window contents are sent to the model (turn on private mode to keep them on local models). Press Esc or move the mouse to take over.");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (r, runId) = await agent.RunAsync(new DesktopAgent.Options(input.Required("goal"), input.Str("window"),
            input.Int("maxActions", options.CurrentValue.MaxActions, 1, 40), BrowserTaskTool.Strings(input["confirm"])), ctx, ct);
        var md = $"{(r.Success ? "" : "**Not completed.** ")}{r.Result}\n\n{BrowserAgent.StepsMarkdown(runId, r.Steps)}";
        return (r.Success ? ToolResult.Ok(md, untrusted: true) : new ToolResult(false, md, true, r.Result)) with { Tokens = r.Tokens };
    }
}

/// <summary>Reads or sets clipboard text.</summary>
public sealed class ClipboardTool(DesktopHost host) : ITool
{
    public string Name => "clipboard";
    public string Description => "Read the clipboard text (action get) or put text on the clipboard (action set).";
    public JsonObject InputSchema => S.Obj(["action"], ("action", S.Enum("get or set", "get", "set")), ("text", S.Str("Text to copy (for set).")));
    public RiskLevel Risk => RiskLevel.Low;
    public RiskLevel AssessRisk(JsonObject input) => input.Str("action") == "set" ? RiskLevel.Medium : RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult(input.Str("action") == "set"
        ? $"Copy to the clipboard:\n{ToolInput.Truncate(input.Str("text") ?? "", 500)}" : "Read the clipboard text");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var desktop = await host.RequireAsync(ctx, ct);
        if (input.Str("action") == "set")
        {
            await desktop.SetClipboardAsync(input.Required("text"), ct);
            return ToolResult.Ok("Copied to the clipboard.");
        }
        var text = await desktop.GetClipboardAsync(ct);
        return text is null ? ToolResult.Ok("The clipboard has no text.") : ToolResult.Ok(ToolInput.Truncate(text, 20_000), untrusted: true);
    }
}

/// <summary>Facts about this computer: OS, CPU, memory, disks, uptime and the biggest processes. Read-only; needs no plugin.</summary>
public sealed class SystemInfoTool : ITool
{
    public string Name => "system_info";
    public string Description => "Show this computer's OS, CPU, memory, disk space, uptime and the processes using the most memory.";
    public JsonObject InputSchema => S.Obj([]);
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult("Read system information");

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        static string Gb(long b) => $"{b / 1024d / 1024 / 1024:0.0} GB";
        var sb = new StringBuilder();
        sb.AppendLine($"- OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"- Machine: {Environment.MachineName}, {Environment.ProcessorCount} logical CPUs");
        sb.AppendLine($"- Memory available to processes: {Gb(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)}");
        sb.AppendLine($"- Uptime: {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm} (days.hours:minutes)");
        sb.AppendLine("\n| Drive | Free | Total |\n|---|---|---|");
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
            sb.AppendLine($"| {d.Name} | {Gb(d.AvailableFreeSpace)} | {Gb(d.TotalSize)} |");
        sb.AppendLine("\n| Process | Memory |\n|---|---|");
        var procs = Process.GetProcesses();
        foreach (var p in procs.Select(p => { try { return (p.ProcessName, p.WorkingSet64); } catch (Exception) { return ("?", 0L); } })
                     .GroupBy(p => p.Item1).Select(g => (Name: g.Key, Bytes: g.Sum(x => x.Item2), Count: g.Count()))
                     .OrderByDescending(p => p.Bytes).Take(10))
            sb.AppendLine($"| {p.Name}{(p.Count > 1 ? $" ×{p.Count}" : "")} | {p.Bytes / 1024 / 1024:N0} MB |");
        foreach (var p in procs) p.Dispose();
        return Task.FromResult(ToolResult.Ok(sb.ToString()));
    }
}

/// <summary>Runs operating-system commands; replaced in tests.</summary>
public interface ISystemCommands
{
    Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct);
}

public sealed class ProcessSystemCommands : ISystemCommands
{
    public async Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new ToolException($"Could not start {file}.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { p.Kill(true); throw; }
        return (p.ExitCode, (await stdout + await stderr).Trim());
    }
}

/// <summary>Lock, restart or shut down the PC, and search/install/upgrade apps with winget (FR-PC6).</summary>
public sealed partial class DesktopSystemTool(DesktopHost host, ISystemCommands commands) : ITool
{
    public string Name => "desktop_system";
    public string Description => "System actions on this Windows PC: lock, restart, shutdown (both after a 60-second warning that cancel_shutdown can stop), " +
                                 "and apps via winget: winget_search, winget_install, winget_upgrade (by exact package id).";
    public JsonObject InputSchema => S.Obj(["action"],
        ("action", S.Enum("What to do.", "lock", "restart", "shutdown", "cancel_shutdown", "winget_search", "winget_install", "winget_upgrade")),
        ("id", S.Str("winget package id (install/upgrade), e.g. Microsoft.PowerToys; or search words.")));
    public RiskLevel Risk => RiskLevel.High;
    public RiskLevel AssessRisk(JsonObject input) => input.Str("action") switch
    {
        "winget_search" or "cancel_shutdown" => RiskLevel.Low,
        "lock" => RiskLevel.Medium,
        _ => RiskLevel.High,
    };
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => true;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-_+]{1,100}$")]
    private static partial Regex PackageId();

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult(input.Required("action") switch
    {
        "lock" => "Lock this PC",
        "restart" => "Restart this PC in 60 seconds (save your work; cancel with cancel_shutdown)",
        "shutdown" => "Shut down this PC in 60 seconds (save your work; cancel with cancel_shutdown)",
        "cancel_shutdown" => "Cancel a pending restart or shutdown",
        "winget_search" => $"Search winget for \"{input.Str("id")}\"",
        "winget_install" => $"Install {input.Str("id")} with winget (silent, accepts the package licence)",
        "winget_upgrade" => $"Upgrade {input.Str("id")} with winget",
        var a => $"Unknown action {a}",
    });

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        await host.RequireAsync(ctx, ct);
        var action = input.Required("action");
        string Id()
        {
            var id = input.Required("id").Trim();
            if (!PackageId().IsMatch(id)) throw new ToolException($"\"{id}\" is not a valid winget package id.");
            return id;
        }
        var (file, args) = action switch
        {
            "lock" => ("rundll32.exe", new[] { "user32.dll,LockWorkStation" }),
            "restart" => ("shutdown.exe", ["/r", "/t", "60", "/c", "JARVIS: restarting in 60 seconds."]),
            "shutdown" => ("shutdown.exe", ["/s", "/t", "60", "/c", "JARVIS: shutting down in 60 seconds."]),
            "cancel_shutdown" => ("shutdown.exe", ["/a"]),
            "winget_search" => ("winget", ["search", input.Required("id"), "--accept-source-agreements", "--disable-interactivity"]),
            "winget_install" => ("winget", ["install", "--id", Id(), "-e", "--silent", "--accept-source-agreements", "--accept-package-agreements", "--disable-interactivity"]),
            "winget_upgrade" => ("winget", ["upgrade", "--id", Id(), "-e", "--silent", "--accept-source-agreements", "--accept-package-agreements", "--disable-interactivity"]),
            _ => throw new ToolException($"Unknown action \"{action}\"."),
        };
        var (code, output) = await commands.RunAsync(file, args, ct);
        var text = ToolInput.Truncate(output, 8000);
        return code == 0
            ? ToolResult.Ok(action switch
              {
                  "restart" or "shutdown" => $"Scheduled: {action} in 60 seconds. Run desktop_system with cancel_shutdown to stop it.",
                  "lock" => "Locked.",
                  "cancel_shutdown" => "Cancelled the pending shutdown.",
                  _ => text,
              }, untrusted: action.StartsWith("winget"))
            : new ToolResult(false, text, true, $"{file} exited with code {code}.");
    }
}
