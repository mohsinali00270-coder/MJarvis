using System.Net;
using System.Text.Json;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Jarvis.Infrastructure.Automation;

/// <summary>Bound from "Jarvis:Automation".</summary>
public sealed class AutomationOptions
{
    /// <summary>
    /// Private-network hosts the browser and QA tools may reach, as "host:port" (e.g. "localhost:5173") for your own dev apps.
    /// Everything else on localhost/LAN stays blocked (SSRF protection).
    /// </summary>
    public List<string> AllowedPrivateHosts { get; set; } = [];
    public bool Headless { get; set; } = true;
    public int MaxActions { get; set; } = 20;
    public int ActionTimeoutSeconds { get; set; } = 15;
    public DesktopOptions Desktop { get; set; } = new();
}

public sealed class DesktopOptions
{
    /// <summary>FR-PC: computer control is off unless turned on here AND in the user's settings.</summary>
    public bool Enabled { get; set; }
    /// <summary>FR-PC9: never interact with windows whose process or title matches (case-insensitive substring).</summary>
    public List<string> BlockedApps { get; set; } =
    [
        "1password", "keepass", "bitwarden", "lastpass", "dashlane", "keeper", "enpass", "credential manager",
        "bank", "paypal", "wallet", "authenticator", "windows security", "regedit", "cmd.exe", "powershell", "pwsh", "terminal", "conhost", "mmc.exe", "gpedit",
    ];
    public string PluginPath { get; set; } = "plugins/desktop/Jarvis.Desktop.exe";
}

/// <summary>Decides which URLs automated browsing and QA tools may reach.</summary>
public sealed class UrlGuard(IOptionsMonitor<AutomationOptions> options)
{
    public bool IsAllowListed(Uri u) =>
        options.CurrentValue.AllowedPrivateHosts.Any(h => h.Equals($"{u.Host}:{u.Port}", StringComparison.OrdinalIgnoreCase)
                                                          || h.Equals(u.Host, StringComparison.OrdinalIgnoreCase) && u.IsDefaultPort);

    /// <summary>http(s) only; private or local addresses only when allow-listed.</summary>
    public async Task<(bool Allowed, string? Reason)> CheckAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return (false, "not a URL");
        if (u.Scheme is "data" or "blob" or "about") return (true, null);
        if (u.Scheme is not ("http" or "https" or "ws" or "wss")) return (false, $"scheme {u.Scheme} is not allowed");
        if (IsAllowListed(u)) return (true, null);
        IPAddress[] addresses;
        try { addresses = IPAddress.TryParse(u.Host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(u.Host, ct); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException) { return (false, $"cannot resolve {u.Host}"); }
        if (addresses.Length == 0) return (false, $"cannot resolve {u.Host}");
        if (addresses.Any(SafeWeb.IsPrivate))
            return (false, $"{u.Host} is a private or local address; add \"{u.Host}:{u.Port}\" to Jarvis:Automation:AllowedPrivateHosts to allow it");
        return (true, null);
    }
}

/// <summary>Where screenshots go: data/media/&lt;user&gt;/&lt;run&gt;/. Served at /api/media/&lt;run&gt;/&lt;file&gt; to their owner only.</summary>
public sealed class MediaStore(JarvisPaths paths)
{
    public string Folder(string userId, Guid runId)
    {
        var dir = Path.Combine(paths.DataDirectory, "media", Safe(userId), runId.ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string Url(Guid runId, string file) => $"/api/media/{runId:N}/{file}";

    /// <summary>Resolves a request for a media file, or null if it is not the user's or not a plain file name.</summary>
    public string? Resolve(string userId, string runId, string file)
    {
        if (!Guid.TryParseExact(runId, "N", out _) || file.Length > 100 || file.IndexOfAny(['/', '\\', ':']) >= 0 || file.Contains("..")) return null;
        var path = Path.Combine(paths.DataDirectory, "media", Safe(userId), runId, file);
        return File.Exists(path) ? path : null;
    }

    private static string Safe(string s) => string.Concat(s.Where(char.IsLetterOrDigit));
}

public sealed record PageElement(int Id, string Tag, string? Type, string Label, string? Href, string? Value, bool Disabled);
public sealed record PageSnapshot(string Url, string Title, string Text, IReadOnlyList<PageElement> Elements);

/// <summary>One browser context (cookies, pages) for one tool run. Every request passes the URL guard.</summary>
public sealed class BrowserSession : IAsyncDisposable
{
    public required IBrowserContext Context { get; init; }
    public required IPage Page { get; init; }
    public List<string> ConsoleErrors { get; } = [];
    public List<string> FailedRequests { get; } = [];
    public List<string> BlockedRequests { get; } = [];

    // Numbers every visible interactive element (data-jarvis-id) and returns them with the page text.
    private const string SnapshotJs = """
        () => {
          document.querySelectorAll('[data-jarvis-id]').forEach(e => e.removeAttribute('data-jarvis-id'));
          const sel = 'a,button,input,select,textarea,summary,[role=button],[role=link],[role=checkbox],[role=tab],[role=menuitem],[onclick]';
          const out = []; let id = 0;
          for (const e of document.querySelectorAll(sel)) {
            const r = e.getBoundingClientRect(); const st = getComputedStyle(e);
            if (r.width < 1 || r.height < 1 || st.visibility === 'hidden' || st.display === 'none') continue;
            if (e.type === 'hidden') continue;
            id++; e.setAttribute('data-jarvis-id', String(id));
            const label = (e.getAttribute('aria-label') || e.innerText || e.value || e.placeholder || e.name || e.title || e.getAttribute('alt') || '').trim().replace(/\s+/g, ' ').slice(0, 80);
            const value = e.type === 'password' ? null : (typeof e.value === 'string' && e.value ? e.value.slice(0, 60) : null);
            out.push({ id, tag: e.tagName.toLowerCase(), type: e.getAttribute('type'), label, href: e.href || null, value, disabled: !!e.disabled });
            if (out.length >= 150) break;
          }
          return { url: location.href, title: document.title, text: (document.body ? document.body.innerText : '').slice(0, 3500), elements: out };
        }
        """;

    public async Task<PageSnapshot> SnapshotAsync()
    {
        var json = await Page.EvaluateAsync<JsonElement>(SnapshotJs);
        var elements = json.GetProperty("elements").EnumerateArray().Select(e => new PageElement(
            e.GetProperty("id").GetInt32(), e.GetProperty("tag").GetString() ?? "", e.GetProperty("type").ValueKind == JsonValueKind.String ? e.GetProperty("type").GetString() : null,
            e.GetProperty("label").GetString() ?? "", e.GetProperty("href").ValueKind == JsonValueKind.String ? e.GetProperty("href").GetString() : null,
            e.GetProperty("value").ValueKind == JsonValueKind.String ? e.GetProperty("value").GetString() : null, e.GetProperty("disabled").GetBoolean())).ToList();
        return new PageSnapshot(json.GetProperty("url").GetString() ?? "", json.GetProperty("title").GetString() ?? "", json.GetProperty("text").GetString() ?? "", elements);
    }

    public ILocator Element(int id) => Page.Locator($"[data-jarvis-id='{id}']");

    public async ValueTask DisposeAsync()
    {
        try { await Context.CloseAsync(); } catch (PlaywrightException) { }
    }
}

/// <summary>Shares one headless Chromium; each tool run gets its own isolated context (no shared cookies).</summary>
public sealed class BrowserHost(UrlGuard guard, IOptionsMonitor<AutomationOptions> options, ILogger<BrowserHost> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    private async Task<IBrowser> BrowserAsync()
    {
        if (_browser is { IsConnected: true } b) return b;
        await _gate.WaitAsync();
        try
        {
            if (_browser is { IsConnected: true } b2) return b2;
            _playwright ??= await Playwright.CreateAsync();
            try { _browser = await _playwright.Chromium.LaunchAsync(new() { Headless = options.CurrentValue.Headless }); }
            catch (PlaywrightException ex) when (ex.Message.Contains("Executable doesn't exist"))
            {
                throw new ToolException("The browser is not installed. Run: pwsh src/Jarvis.Web/bin/<config>/net10.0/playwright.ps1 install chromium");
            }
            return _browser;
        }
        finally { _gate.Release(); }
    }

    public async Task<BrowserSession> NewSessionAsync(CancellationToken ct = default)
    {
        var browser = await BrowserAsync();
        var context = await browser.NewContextAsync(new()
        {
            AcceptDownloads = false, ViewportSize = new() { Width = 1280, Height = 800 }, Locale = "en-US",
            UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36 JarvisAssistant/1.0",
        });
        context.SetDefaultTimeout(options.CurrentValue.ActionTimeoutSeconds * 1000);
        var page = await context.NewPageAsync();
        var session = new BrowserSession { Context = context, Page = page };
        await context.RouteAsync("**/*", async route =>
        {
            var (ok, reason) = await guard.CheckAsync(route.Request.Url, ct);
            if (ok) await route.ContinueAsync();
            else
            {
                session.BlockedRequests.Add($"{route.Request.Url} ({reason})");
                await route.AbortAsync("blockedbyclient");
            }
        });
        page.Console += (_, m) => { if (m.Type == "error") session.ConsoleErrors.Add(Clip(m.Text, 300)); };
        page.PageError += (_, e) => session.ConsoleErrors.Add("Uncaught: " + Clip(e, 300));
        page.Response += (_, r) => { if (r.Status >= 400) session.FailedRequests.Add($"{r.Status} {r.Request.Method} {Clip(r.Url, 200)}"); };
        page.RequestFailed += (_, r) =>
        {
            if (r.Failure is { } f && !f.Contains("BLOCKED_BY_CLIENT")) session.FailedRequests.Add($"failed {r.Method} {Clip(r.Url, 200)}: {f}");
        };
        return session;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_browser is not null) await _browser.CloseAsync();
            _playwright?.Dispose();
        }
        catch (Exception ex) { logger.LogDebug(ex, "Browser shutdown"); }
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
