using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core.Desktop;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Automation;

/// <summary>Supplies the operating-system side of computer control, or null where it is not available.</summary>
public interface IDesktopProvider
{
    IDesktop? Get(out string reason);
}

/// <summary>
/// Starts the Windows helper (Jarvis.Desktop.exe, UI Automation) on first use and talks JSON lines to it.
/// A helper that hangs or crashes is killed and restarted on the next call.
/// </summary>
public sealed class ProcessDesktopProvider(IOptionsMonitor<AutomationOptions> options, ILogger<ProcessDesktopProvider> log) : IDesktopProvider, IDisposable
{
    private readonly Lock _lock = new();
    private DesktopProcessClient? _client;

    public string HelperPath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, options.CurrentValue.Desktop.PluginPath));

    public IDesktop? Get(out string reason)
    {
        if (!OperatingSystem.IsWindows()) { reason = "computer control is only available on Windows."; return null; }
        if (!File.Exists(HelperPath)) { reason = $"the desktop helper was not found at {HelperPath} (build src/Jarvis.Desktop)."; return null; }
        reason = "";
        lock (_lock)
        {
            if (_client is { IsAlive: true }) return _client;
            _client?.Dispose();
            _client = new DesktopProcessClient(HelperPath, TimeSpan.FromSeconds(Math.Max(5, options.CurrentValue.ActionTimeoutSeconds) * 2), log);
            return _client;
        }
    }

    public void Dispose() { lock (_lock) _client?.Dispose(); }
}

internal sealed class DesktopProcessClient : IDesktop, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Process _process;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _next;

    public DesktopProcessClient(string path, TimeSpan timeout, ILogger log)
    {
        _timeout = timeout;
        _process = Process.Start(new ProcessStartInfo(path)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        }) ?? throw new ToolException("Could not start the desktop helper.");
        _process.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) log.LogWarning("Desktop helper: {Line}", e.Data); };
        _process.BeginErrorReadLine();
        log.LogInformation("Started desktop helper (pid {Pid}).", _process.Id);
    }

    public bool IsAlive => !_process.HasExited;
    public string Platform => "windows-uia3";

    private async Task<JsonNode?> CallAsync(string op, JsonObject args, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var id = ++_next;
            args["id"] = id;
            args["op"] = op;
            await _process.StandardInput.WriteLineAsync(args.ToJsonString().AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            string? line;
            try { line = await _process.StandardOutput.ReadLineAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Kill();
                throw new ToolException($"The desktop did not respond to {op} within {_timeout.TotalSeconds:0}s.");
            }
            if (line is null) throw new ToolException("The desktop helper stopped.");
            var reply = JsonNode.Parse(line)!.AsObject();
            if (reply["ok"]?.GetValue<bool>() != true) throw new ToolException(reply["error"]?.ToString() ?? "Desktop action failed.");
            return reply["result"];
        }
        catch (IOException) { Kill(); throw new ToolException("The desktop helper stopped."); }
        finally { _gate.Release(); }
    }

    private async Task<string> Text(string op, JsonObject args, CancellationToken ct) => (await CallAsync(op, args, ct))?.ToString() ?? "";

    public async Task<DesktopSnapshot> ObserveAsync(string? window, bool screenshot, CancellationToken ct) =>
        (await CallAsync("observe", new() { ["window"] = window, ["screenshot"] = screenshot }, ct)).Deserialize<DesktopSnapshot>(Json)!;
    public Task<string> FocusAsync(string window, CancellationToken ct) => Text("focus", new() { ["window"] = window }, ct);
    public Task<string> LaunchAsync(string app, CancellationToken ct) => Text("launch", new() { ["app"] = app }, ct);
    public Task<string> ClickAsync(int elementId, CancellationToken ct) => Text("click", new() { ["elementId"] = elementId }, ct);
    public Task<string> TypeAsync(int? elementId, string text, CancellationToken ct) => Text("type", new() { ["elementId"] = elementId, ["text"] = text }, ct);
    public Task<string> KeysAsync(string keys, CancellationToken ct) => Text("keys", new() { ["keys"] = keys }, ct);
    public bool UserTookOver() => CallAsync("tookOver", new(), default).GetAwaiter().GetResult()?.GetValue<bool>() ?? false;
    public async Task<string?> GetClipboardAsync(CancellationToken ct) => (await CallAsync("getClipboard", new(), ct))?.ToString();
    public Task SetClipboardAsync(string text, CancellationToken ct) => CallAsync("setClipboard", new() { ["text"] = text }, ct);

    private void Kill() { try { if (!_process.HasExited) _process.Kill(); } catch (InvalidOperationException) { } }

    public void Dispose()
    {
        try { _process.StandardInput.Close(); } catch (Exception) { }
        if (!_process.WaitForExit(2000)) Kill();
        _process.Dispose();
    }
}

/// <summary>
/// The single gate for computer control (FR-PC1, PC9): off unless enabled in configuration AND in the user's
/// settings, and never touches blocked apps (password managers, banking, shells, registry…).
/// </summary>
public sealed class DesktopHost(IDesktopProvider provider, IOptionsMonitor<AutomationOptions> options, UserSettingsService settings)
{
    public DesktopOptions Options => options.CurrentValue.Desktop;

    /// <summary>For the Settings screen.</summary>
    public string Status
    {
        get
        {
            if (!Options.Enabled) return "off in configuration (Jarvis:Automation:Desktop:Enabled)";
            return provider.Get(out var reason) is null ? "unavailable: " + reason : "available";
        }
    }

    public async Task<IDesktop> RequireAsync(ToolContext ctx, CancellationToken ct)
    {
        if (!Options.Enabled)
            throw new ToolException("Computer control is turned off. An administrator must set Jarvis:Automation:Desktop:Enabled=true, then you can switch it on in Settings.");
        if (!(await settings.GetAsync(ctx.UserId, ct)).DesktopControl)
            throw new ToolException("Computer control is switched off in your Settings (Tools and permissions → Computer control).");
        return provider.Get(out var reason) ?? throw new ToolException("Computer control is unavailable: " + reason);
    }

    public bool IsBlocked(WindowInfo? w) => w is not null && IsBlocked($"{w.Process}.exe {w.Title}");

    public bool IsBlocked(string appOrTitle) =>
        Options.BlockedApps.Any(b => b.Length > 0 && appOrTitle.Contains(b, StringComparison.OrdinalIgnoreCase));
}
