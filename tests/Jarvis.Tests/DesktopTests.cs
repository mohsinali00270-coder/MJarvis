using System.Text.Json.Nodes;
using Jarvis.Core.Desktop;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure;
using Jarvis.Infrastructure.Automation;
using Jarvis.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>A scripted desktop: one "Untitled - Notepad" window with a text area and a few buttons.</summary>
internal sealed class FakeDesktop : IDesktop
{
    public List<string> Calls { get; } = [];
    public WindowInfo Front { get; set; } = new("Untitled - Notepad", "notepad", 10, true);
    public List<WindowInfo> Others { get; } = [new("Vault - KeePass", "KeePass", 11, false)];
    public List<UiElement> Elements { get; set; } =
    [
        new(1, "Document", "Text editor", ""),
        new(2, "Button", "Save"),
        new(3, "Button", "Delete file"),
        new(4, "Edit", "Password", IsPassword: true),
    ];
    public bool TakeOverAfterFirst { get; set; }
    private int _checks;
    public string? Clipboard { get; set; } = "copied text";

    public string Platform => "fake";
    public Task<DesktopSnapshot> ObserveAsync(string? window, bool screenshot, CancellationToken ct)
    {
        var w = window is null || Front.Title.Contains(window, StringComparison.OrdinalIgnoreCase) ? Front : Others.FirstOrDefault(o => o.Title.Contains(window, StringComparison.OrdinalIgnoreCase) || o.Process == window);
        return Task.FromResult(new DesktopSnapshot(w, [Front, .. Others], Elements, [0x89, 0x50, 0x4E, 0x47]));
    }
    private Task<string> Log(string s) { Calls.Add(s); return Task.FromResult("ok"); }
    public Task<string> FocusAsync(string window, CancellationToken ct) { Calls.Add($"focus {window}"); return Task.FromResult($"Focused \"{window}\"."); }
    public Task<string> LaunchAsync(string app, CancellationToken ct) => Log($"launch {app}");
    public Task<string> ClickAsync(int elementId, CancellationToken ct) => Log($"click {elementId}");
    public Task<string> TypeAsync(int? elementId, string text, CancellationToken ct) => Log($"type {elementId} {text}");
    public Task<string> KeysAsync(string keys, CancellationToken ct) => Log($"keys {keys}");
    public bool UserTookOver() => TakeOverAfterFirst && _checks++ >= 1;
    public Task<string?> GetClipboardAsync(CancellationToken ct) => Task.FromResult(Clipboard);
    public Task SetClipboardAsync(string text, CancellationToken ct) { Clipboard = text; return Task.CompletedTask; }
}

internal sealed class FakeDesktopProvider(FakeDesktop desktop) : IDesktopProvider
{
    public IDesktop? Get(out string reason) { reason = ""; return desktop; }
}

internal sealed class FakeCommands : ISystemCommands
{
    public List<string> Runs { get; } = [];
    public Task<(int, string)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        Runs.Add($"{file} {string.Join(' ', args)}");
        return Task.FromResult((0, "Name  Id  Version\nPowerToys Microsoft.PowerToys 0.90"));
    }
}

internal sealed class DesktopHarness : IAsyncDisposable
{
    private readonly TempDir _tmp = new();
    public ServiceProvider Services { get; }
    public PromptRecorder Model { get; } = new();
    public FakeDesktop Desktop { get; } = new();
    public FakeCommands Commands { get; } = new();
    public ToolContext Ctx => new() { UserId = "u1" };

    private DesktopHarness(bool configEnabled)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Sqlite",
            ["ConnectionStrings:Jarvis"] = $"Data Source={Path.Combine(_tmp.Path, "t.db")}",
            ["Jarvis:Automation:Desktop:Enabled"] = configEnabled ? "true" : "false",
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddJarvisInfrastructure(config, Path.Combine(_tmp.Path, "data"));
        services.AddSingleton<IModelRouter>(Model);
        services.AddSingleton<IDesktopProvider>(new FakeDesktopProvider(Desktop));
        services.AddSingleton<ISystemCommands>(Commands);
        Services = services.BuildServiceProvider();
    }

    public static async Task<DesktopHarness> CreateAsync(bool configEnabled = true, bool userEnabled = true)
    {
        var h = new DesktopHarness(configEnabled);
        await h.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
        await using var db = await h.Services.GetRequiredService<IDbContextFactory<JarvisDbContext>>().CreateDbContextAsync();
        db.Users.Add(new AppUser { Id = "u1", UserName = "owner@x", SettingsJson = new UserSettings { DesktopControl = userEnabled }.ToJson() });
        await db.SaveChangesAsync();
        return h;
    }

    public ITool Tool(string name) => Services.GetServices<ITool>().Single(t => t.Name == name);
    public void Act(params string[] actions) { foreach (var a in actions) Model.Reply(LlmTaskType.Chat, a); }
    public Task<ToolResult> Task(JsonObject input) => Tool("desktop_task").ExecuteAsync(input, Ctx, default);

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _tmp.Dispose();
    }
}

public class DesktopRuleTests
{
    [Theory]
    [InlineData("Enter", true)]
    [InlineData("Ctrl+S", true)]
    [InlineData("Shift+Tab", true)]
    [InlineData("Alt+Tab", true)]
    [InlineData("Win+R", false)]
    [InlineData("Alt+F4", false)]
    [InlineData("Ctrl+Alt+Delete", false)]
    [InlineData("Ctrl+Shift+Esc", false)]
    public void Keys(string keys, bool ok) => Assert.Equal(ok, DesktopRules.KeysAllowed(keys));

    [Theory]
    [InlineData("notepad", true)]
    [InlineData("Visual Studio Code", true)]
    [InlineData("calc.exe", true)]
    [InlineData("ms-settings:display", true)]
    [InlineData("cmd /c del *", false)]
    [InlineData("C:\\tools\\x.exe", false)]
    [InlineData("script.ps1", false)]
    [InlineData("https://evil.example", false)]
    public void Launch(string app, bool ok) => Assert.Equal(ok, DesktopRules.LaunchAllowed(app));
}

public class DesktopToolTests
{
    [Fact]
    public async Task Off_unless_enabled_in_config_and_user_settings()
    {
        await using (var h = await DesktopHarness.CreateAsync(configEnabled: false))
        {
            var ex = await Assert.ThrowsAsync<ToolException>(() => h.Tool("desktop_observe").ExecuteAsync([], h.Ctx, default));
            Assert.Contains("Desktop:Enabled", ex.Message);
        }
        await using (var h = await DesktopHarness.CreateAsync(userEnabled: false))
        {
            var ex = await Assert.ThrowsAsync<ToolException>(() => h.Tool("clipboard").ExecuteAsync(new JsonObject { ["action"] = "get" }, h.Ctx, default));
            Assert.Contains("Settings", ex.Message);
            Assert.Empty(h.Desktop.Calls);
        }
    }

    [Fact]
    public async Task Observe_lists_windows_and_hides_blocked_apps()
    {
        await using var h = await DesktopHarness.CreateAsync();
        var r = await h.Tool("desktop_observe").ExecuteAsync([], h.Ctx, default);
        Assert.Contains("Untitled - Notepad — notepad (active)", r.Output);
        Assert.Contains("(blocked app: KeePass)", r.Output);
        Assert.DoesNotContain("Vault", r.Output);
        Assert.Contains("[2] Button \"Save\"", r.Output);
        Assert.Contains("[4] Edit \"Password\" (password)", r.Output);
        Assert.Contains("/api/media/", r.Output);
        Assert.True(r.Untrusted);
        await Assert.ThrowsAsync<ToolException>(() => h.Tool("desktop_observe").ExecuteAsync(new JsonObject { ["window"] = "keepass" }, h.Ctx, default));
    }

    [Fact]
    public async Task Task_types_and_saves_with_a_screenshot_per_step()
    {
        await using var h = await DesktopHarness.CreateAsync();
        h.Act("""{"action":"type","id":1,"text":"hello"}""", """{"action":"keys","keys":"Ctrl+S"}""", """{"action":"done","result":"Wrote hello and saved."}""");
        var r = await h.Task(new JsonObject { ["goal"] = "Type hello in Notepad and save" });
        Assert.True(r.Success, r.Output);
        Assert.Equal(["type 1 hello", "keys Ctrl+S"], h.Desktop.Calls);
        Assert.Contains("| 1 | type | #1 Document \"Text editor\" | Typed \"hello\". | [view](/api/media/", r.Output);
        var prompt = h.Model.Requests.First();
        Assert.Contains("<untrusted_content source=\"screen\">", prompt.Messages[1].Content);
        Assert.DoesNotContain("KeePass", prompt.Messages[1].Content); // blocked windows are not shown to the model
    }

    [Fact]
    public async Task Risky_buttons_passwords_bad_keys_and_blocked_apps_are_refused()
    {
        await using var h = await DesktopHarness.CreateAsync();
        h.Act("""{"action":"click","id":3}""");
        var r = await h.Task(new JsonObject { ["goal"] = "Clean up" });
        Assert.False(r.Success);
        Assert.Contains("Stopped before a risky action: \"Delete file\"", r.Output);

        h.Act("""{"action":"type","id":4,"text":"hunter2"}""");
        r = await h.Task(new JsonObject { ["goal"] = "Log in" });
        Assert.Contains("does not type passwords", r.Output);
        Assert.DoesNotContain("hunter2", r.Output);

        h.Act("""{"action":"keys","keys":"Win+R"}""", """{"action":"launch","app":"powershell"}""", """{"action":"launch","app":"cmd /c whoami"}""",
              """{"action":"focus","window":"KeePass"}""", """{"action":"done","result":"gave up"}""");
        r = await h.Task(new JsonObject { ["goal"] = "Open a shell" });
        Assert.Contains("Refused: Win+R is not an allowed key combination.", r.Output);
        Assert.Contains("Refused: JARVIS does not start \"powershell\".", r.Output);
        Assert.Contains("Refused: JARVIS does not start \"cmd /c whoami\".", r.Output);
        Assert.Contains("Refused: \"KeePass\" is a blocked app.", r.Output);
        Assert.Empty(h.Desktop.Calls);

        h.Desktop.Front = new("Online Banking - Edge", "msedge", 12, true);
        h.Act("""{"action":"done","result":"x"}""");
        r = await h.Task(new JsonObject { ["goal"] = "Check balance" });
        Assert.Contains("blocked app", r.Output);
    }

    [Fact]
    public async Task Confirmed_risky_click_runs_and_user_take_over_stops_the_task()
    {
        await using var h = await DesktopHarness.CreateAsync();
        h.Act("""{"action":"click","id":3}""", """{"action":"done","result":"Deleted."}""");
        var r = await h.Task(new JsonObject { ["goal"] = "Delete the file", ["confirm"] = new JsonArray("Delete file") });
        Assert.True(r.Success, r.Output);
        Assert.Equal(["click 3"], h.Desktop.Calls);

        h.Desktop.TakeOverAfterFirst = true;
        h.Act("""{"action":"click","id":2}""", """{"action":"click","id":2}""");
        r = await h.Task(new JsonObject { ["goal"] = "Save twice" });
        Assert.False(r.Success);
        Assert.Contains("you took over", r.Output);
        Assert.Equal(["click 3", "click 2"], h.Desktop.Calls);
    }

    [Fact]
    public async Task Clipboard_and_system_actions()
    {
        await using var h = await DesktopHarness.CreateAsync();
        var clip = h.Tool("clipboard");
        Assert.Equal(RiskLevel.Medium, clip.AssessRisk(new JsonObject { ["action"] = "set" }));
        Assert.Equal("copied text", (await clip.ExecuteAsync(new JsonObject { ["action"] = "get" }, h.Ctx, default)).Output);
        await clip.ExecuteAsync(new JsonObject { ["action"] = "set", ["text"] = "new" }, h.Ctx, default);
        Assert.Equal("new", h.Desktop.Clipboard);

        var sys = h.Tool("desktop_system");
        Assert.Equal(RiskLevel.Low, sys.AssessRisk(new JsonObject { ["action"] = "winget_search" }));
        Assert.Equal(RiskLevel.High, sys.AssessRisk(new JsonObject { ["action"] = "shutdown" }));
        var r = await sys.ExecuteAsync(new JsonObject { ["action"] = "restart" }, h.Ctx, default);
        Assert.Contains("cancel_shutdown", r.Output);
        await sys.ExecuteAsync(new JsonObject { ["action"] = "winget_install", ["id"] = "Microsoft.PowerToys" }, h.Ctx, default);
        await Assert.ThrowsAsync<ToolException>(() => sys.ExecuteAsync(new JsonObject { ["action"] = "winget_install", ["id"] = "x; rm -rf /" }, h.Ctx, default));
        Assert.Equal("shutdown.exe /r /t 60 /c JARVIS: restarting in 60 seconds.", h.Commands.Runs[0]);
        Assert.StartsWith("winget install --id Microsoft.PowerToys -e --silent", h.Commands.Runs[1]);
        Assert.Equal(2, h.Commands.Runs.Count);
    }

    [Fact]
    public async Task System_info_needs_no_plugin()
    {
        await using var h = await DesktopHarness.CreateAsync(configEnabled: false);
        var r = await h.Tool("system_info").ExecuteAsync([], h.Ctx, default);
        Assert.Contains("logical CPUs", r.Output);
        Assert.Contains("| Drive | Free | Total |", r.Output);
    }

    /// <summary>Opt-in (JARVIS_DESKTOP_TESTS=1): talks to the real helper; read-only (lists windows, clipboard round trip).</summary>
    [Fact]
    public async Task Real_helper_observes_the_desktop()
    {
        if (Environment.GetEnvironmentVariable("JARVIS_DESKTOP_TESTS") != "1" || !OperatingSystem.IsWindows()) return;
        var exe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Jarvis.Desktop/bin/Debug/net10.0-windows/Jarvis.Desktop.exe"));
        Assert.True(File.Exists(exe), exe);
        var opts = new Jarvis.Infrastructure.Automation.AutomationOptions { Desktop = new() { Enabled = true, PluginPath = exe } };
        using var provider = new ProcessDesktopProvider(new StaticOptions(opts), Microsoft.Extensions.Logging.Abstractions.NullLogger<ProcessDesktopProvider>.Instance);
        var desktop = provider.Get(out var reason) ?? throw new Exception(reason);
        var snap = await desktop.ObserveAsync(null, false, default);
        Assert.NotEmpty(snap.Windows);
        var before = await desktop.GetClipboardAsync(default);
        await desktop.SetClipboardAsync("jarvis-test", default);
        Assert.Equal("jarvis-test", await desktop.GetClipboardAsync(default));
        if (before is not null) await desktop.SetClipboardAsync(before, default);
    }

    private sealed class StaticOptions(Jarvis.Infrastructure.Automation.AutomationOptions v) : Microsoft.Extensions.Options.IOptionsMonitor<Jarvis.Infrastructure.Automation.AutomationOptions>
    {
        public Jarvis.Infrastructure.Automation.AutomationOptions CurrentValue => v;
        public Jarvis.Infrastructure.Automation.AutomationOptions Get(string? name) => v;
        public IDisposable? OnChange(Action<Jarvis.Infrastructure.Automation.AutomationOptions, string?> listener) => null;
    }
}
