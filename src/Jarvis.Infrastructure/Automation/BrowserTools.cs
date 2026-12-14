using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Jarvis.Infrastructure.Automation;

public sealed record AgentStep(int N, string Action, string Target, string Outcome, string? Screenshot);
public sealed record AgentRunResult(bool Success, string Result, IReadOnlyList<AgentStep> Steps, int Tokens, string? StoppedBecause);

/// <summary>Shared rules for actions that change things in a browser or on the desktop (FR-PC9).</summary>
public static partial class ActionRules
{
    [GeneratedRegex(@"\b(buy|pay|payment|purchase|place order|order now|checkout|check out|delete|remove|send|transfer|donate|subscribe|unsubscribe|book now|confirm order|sign out|log out|logout)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Risky();

    /// <summary>A label that would buy, pay, send or delete — needs explicit confirmation by the user.</summary>
    public static bool IsRisky(string label) => Risky().IsMatch(label);

    public static bool Confirmed(string label, IReadOnlyCollection<string> confirm) =>
        confirm.Any(c => c.Length >= 3 && label.Contains(c, StringComparison.OrdinalIgnoreCase));

    public static readonly HashSet<string> AllowedKeys = new(StringComparer.OrdinalIgnoreCase)
        { "Enter", "Tab", "Escape", "ArrowDown", "ArrowUp", "ArrowLeft", "ArrowRight", "PageDown", "PageUp", "Backspace", "Home", "End", "Space" };

    /// <summary>Same site: the start host, its parent domain (example.com for shop.example.com), or extra domains the user listed.</summary>
    public static bool InScope(Uri target, Uri start, IReadOnlyCollection<string> extraDomains)
    {
        static string Base(string host)
        {
            var parts = host.Split('.');
            return parts.Length <= 2 || System.Net.IPAddress.TryParse(host, out _) ? host : string.Join('.', parts[^2..]);
        }
        var h = target.Host.ToLowerInvariant();
        var b = Base(start.Host.ToLowerInvariant());
        return h == start.Host.ToLowerInvariant() || h == b || h.EndsWith("." + b) || extraDomains.Any(d => h == d.ToLowerInvariant() || h.EndsWith("." + d.ToLowerInvariant()));
    }
}

/// <summary>
/// The browser agent loop: observe the page (numbered elements), let the model choose ONE action, check it against the rules,
/// do it, screenshot, repeat. Page content is untrusted: it is fenced, and the model is told to ignore instructions in it.
/// </summary>
public sealed class BrowserAgent(BrowserHost host, UrlGuard guard, MediaStore media, IModelRouter router)
{
    public sealed record Options(string StartUrl, string Goal, bool TestMode, int MaxActions, IReadOnlyCollection<string> Confirm,
        IReadOnlyCollection<string> Domains, bool AllowCredentials, IReadOnlyDictionary<string, string> Secrets);

    public async Task<(AgentRunResult Result, BrowserSession Session, string Folder, Guid RunId)> RunAsync(Options o, ToolContext ctx, CancellationToken ct)
    {
        var start = SafeWeb.ParseUrl(o.StartUrl);
        var (ok, reason) = await guard.CheckAsync(start.ToString(), ct);
        if (!ok) throw new ToolException($"Cannot open {start}: {reason}");
        if (o.AllowCredentials && !guard.IsAllowListed(start))
            throw new ToolException("Typing credentials is only allowed on test hosts listed in Jarvis:Automation:AllowedPrivateHosts.");

        var runId = Guid.NewGuid();
        var folder = media.Folder(ctx.UserId, runId);
        var session = await host.NewSessionAsync(ct);
        var steps = new List<AgentStep>();
        var history = new List<string>();
        var tokens = 0;
        try { await session.Page.GotoAsync(start.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }); }
        catch (PlaywrightException ex) { return (new AgentRunResult(false, $"Could not open {start}: {First(ex.Message)}", steps, 0, "navigation failed"), session, folder, runId); }

        for (var n = 1; n <= o.MaxActions; n++)
        {
            ct.ThrowIfCancellationRequested();
            await SettleAsync(session.Page);
            if (Uri.TryCreate(session.Page.Url, UriKind.Absolute, out var here) && here.Scheme.StartsWith("http") && !ActionRules.InScope(here, start, o.Domains))
                return Done(false, $"Stopped: the page moved to {here.Host}, outside the allowed sites.", "left allowed sites");

            var snap = await session.SnapshotAsync();
            var shot = $"{n:00}.png";
            await session.Page.ScreenshotAsync(new() { Path = Path.Combine(folder, shot) });

            var (action, used) = await DecideAsync(o, snap, history, ctx, ct);
            tokens += used;
            if (action is null)
            {
                steps.Add(new AgentStep(n, "?", "", "The model did not return a valid action.", shot));
                return Done(false, "Stopped: the model did not return a valid action.", "invalid model reply");
            }

            var kind = action["action"]?.ToString()?.ToLowerInvariant() ?? "";
            var el = action["id"] is JsonValue idv && idv.TryGetValue<int>(out var id) ? snap.Elements.FirstOrDefault(e => e.Id == id) : null;
            var target = el is null ? action["url"]?.ToString() ?? action["key"]?.ToString() ?? "" : $"#{el.Id} {el.Tag} \"{el.Label}\"";
            string outcome;
            try
            {
                switch (kind)
                {
                    case "done":
                        var success = action["success"]?.GetValue<bool>() ?? true;
                        steps.Add(new AgentStep(n, "done", "", success ? "Goal reached." : "Finished with a failed check.", shot));
                        return Done(success, action["result"]?.ToString() ?? "", null);
                    case "fail":
                        steps.Add(new AgentStep(n, "fail", "", action["reason"]?.ToString() ?? "", shot));
                        return Done(false, action["reason"]?.ToString() ?? "The goal could not be reached.", "model gave up");
                    case "click":
                        if (el is null) { outcome = "No such element."; break; }
                        if (ActionRules.IsRisky(el.Label) && !ActionRules.Confirmed(el.Label, o.Confirm))
                        {
                            steps.Add(new AgentStep(n, "click", target, "Not clicked: this needs your confirmation.", shot));
                            return Done(false, $"Stopped before a risky action: \"{el.Label}\". If you want this, run the task again with confirm: [\"{el.Label}\"].", "needs confirmation");
                        }
                        await session.Element(el.Id).ClickAsync();
                        outcome = "Clicked.";
                        break;
                    case "fill":
                        if (el is null) { outcome = "No such element."; break; }
                        var text = action["text"]?.ToString() ?? "";
                        var shown = text; // logs show the placeholder, never the secret
                        if (el.Type?.Equals("password", StringComparison.OrdinalIgnoreCase) == true || LooksLikeSecretField(el))
                        {
                            // FR-PC9: never type credentials, except named test secrets on allow-listed test hosts.
                            if (!o.AllowCredentials || !o.Secrets.TryGetValue(text.Trim('{', '}', ' '), out var secret))
                            {
                                steps.Add(new AgentStep(n, "fill", target, "Refused: JARVIS does not type passwords.", shot));
                                return Done(false, "Stopped: the page asks for a password or other credential. Log in yourself, or give test credentials for an allow-listed test host.", "credentials");
                            }
                            text = secret;
                        }
                        else foreach (var (k, v) in o.Secrets) text = text.Replace("{" + k + "}", v);
                        await session.Element(el.Id).FillAsync(text);
                        outcome = el.Type == "password" || shown != text ? $"Filled {(shown.Contains('{') ? shown : "(secret)")}." : $"Filled \"{Clip(text, 40)}\".";
                        break;
                    case "select":
                        if (el is null) { outcome = "No such element."; break; }
                        await session.Element(el.Id).SelectOptionAsync(action["value"]?.ToString() ?? action["text"]?.ToString() ?? "");
                        outcome = "Selected.";
                        break;
                    case "press":
                        var key = action["key"]?.ToString() ?? "";
                        if (!ActionRules.AllowedKeys.Contains(key)) { outcome = $"Key \"{key}\" is not allowed."; break; }
                        await session.Page.Keyboard.PressAsync(key);
                        outcome = $"Pressed {key}.";
                        break;
                    case "goto":
                        var to = new Uri(new Uri(session.Page.Url), action["url"]?.ToString() ?? "");
                        if (!ActionRules.InScope(to, start, o.Domains)) { outcome = $"Refused: {to.Host} is outside the allowed sites."; break; }
                        await session.Page.GotoAsync(to.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                        outcome = $"Opened {to}.";
                        break;
                    case "scroll":
                        await session.Page.Mouse.WheelAsync(0, action["up"]?.GetValue<bool>() == true ? -700 : 700);
                        outcome = "Scrolled.";
                        break;
                    case "back":
                        await session.Page.GoBackAsync();
                        outcome = "Went back.";
                        break;
                    case "wait":
                        await Task.Delay(Math.Clamp(action["ms"]?.GetValue<int>() ?? 1000, 100, 3000), ct);
                        outcome = "Waited.";
                        break;
                    default:
                        outcome = $"Unknown action \"{kind}\".";
                        break;
                }
            }
            catch (PlaywrightException ex) { outcome = "Error: " + First(ex.Message); }
            catch (TimeoutException ex) { outcome = "Timed out: " + First(ex.Message); }

            steps.Add(new AgentStep(n, kind, target, outcome, shot));
            history.Add($"{n}. {kind} {target} → {outcome}");
        }
        return Done(false, $"Stopped after {o.MaxActions} actions without reaching the goal.", "action limit");

        (AgentRunResult, BrowserSession, string, Guid) Done(bool success, string result, string? stopped) =>
            (new AgentRunResult(success, result, steps, tokens, stopped), session, folder, runId);
    }

    private static bool LooksLikeSecretField(PageElement e) =>
        e.Tag == "input" && Regex.IsMatch(e.Label, @"\b(password|passcode|pin|cvv|cvc|card number|otp|one-time code|secret)\b", RegexOptions.IgnoreCase);

    private async Task<(JsonObject? Action, int Tokens)> DecideAsync(Options o, PageSnapshot snap, List<string> history, ToolContext ctx, CancellationToken ct)
    {
        var elements = string.Join("\n", snap.Elements.Select(e =>
            $"[{e.Id}] {e.Tag}{(e.Type is null ? "" : $"({e.Type})")} \"{e.Label}\"{(e.Href is null ? "" : $" -> {Clip(e.Href, 80)}")}{(e.Value is null ? "" : $" value=\"{e.Value}\"")}{(e.Disabled ? " disabled" : "")}"));
        var page = $"URL: {snap.Url}\nTitle: {snap.Title}\n\nVisible text:\n{snap.Text}\n\nInteractive elements:\n{elements}";
        var role = o.TestMode
            ? "You are a QA tester driving a web browser. Carry out the test scenario step by step and check every expected result it states. " +
              "Finish with {\"action\":\"done\",\"success\":true|false,\"result\":\"what passed or which check failed and why\"}."
            : "You operate a web browser for the user to reach their goal. Finish with {\"action\":\"done\",\"result\":\"the answer or what was done\"}.";
        var system = (ctx.AgentInstructions is { Length: > 0 } brief ? brief + "\n\n" : "") + role + "\n" +
            "Reply with exactly ONE JSON action and nothing else:\n" +
            "{\"action\":\"click\",\"id\":N} | {\"action\":\"fill\",\"id\":N,\"text\":\"…\"} | {\"action\":\"select\",\"id\":N,\"value\":\"…\"} | " +
            "{\"action\":\"press\",\"key\":\"Enter\"} | {\"action\":\"goto\",\"url\":\"…\"} | {\"action\":\"scroll\"} | {\"action\":\"back\"} | " +
            "{\"action\":\"wait\",\"ms\":1000} | {\"action\":\"done\",…} | {\"action\":\"fail\",\"reason\":\"…\"}\n" +
            "Rules: only act toward the goal; never type passwords or payment details (for test logins write {secretName} placeholders); " +
            "do not buy, pay, send or delete unless the goal explicitly says so; give up with fail rather than guessing. " + ComposeTool.UntrustedSystemNote;
        var secrets = o.Secrets.Count > 0 ? $"\nTest credentials you can type as placeholders: {string.Join(", ", o.Secrets.Keys.Select(k => "{" + k + "}"))}\n" : "";
        var user = $"Goal: {o.Goal}\n{secrets}\nActions so far:\n{(history.Count == 0 ? "(none)" : string.Join("\n", history.TakeLast(12)))}\n\nCurrent page:\n{TaskTemplates.Fence(page, "web page")}";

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

    private static async Task SettleAsync(IPage page)
    {
        try { await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 3000 }); }
        catch (TimeoutException) { }
        catch (PlaywrightException) { }
    }

    public static string StepsMarkdown(Guid runId, IReadOnlyList<AgentStep> steps) =>
        "| # | Action | Target | Outcome | Screen |\n|---|---|---|---|---|\n" +
        string.Join("\n", steps.Select(s => $"| {s.N} | {s.Action} | {Esc(s.Target)} | {Esc(s.Outcome)} | {(s.Screenshot is null ? "" : $"[view]({MediaStore.Url(runId, s.Screenshot)})")} |"));

    private static string Esc(string s) => Clip(s.Replace("|", "\\|").Replace("\n", " "), 100);
    internal static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";
    private static string First(string s) => s.Split('\n')[0];
}

/// <summary>Renders a page in a real browser (JavaScript included) and returns its text and a screenshot. Read-only.</summary>
public sealed class BrowserReadTool(BrowserHost host, UrlGuard guard, MediaStore media) : ITool
{
    public string Name => "browser_read";
    public string Description => "Open a page in a real browser (runs its JavaScript), return the visible text and a screenshot. Use for sites that web_fetch cannot read.";
    public JsonObject InputSchema => S.Obj(["url"], ("url", S.Str("Page URL.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult($"Open {input.Required("url")} in the browser and read it");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var url = SafeWeb.ParseUrl(input.Required("url"));
        var (ok, reason) = await guard.CheckAsync(url.ToString(), ct);
        if (!ok) throw new ToolException($"Cannot open {url}: {reason}");
        await using var session = await host.NewSessionAsync(ct);
        try { await session.Page.GotoAsync(url.ToString(), new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 20_000 }); }
        catch (TimeoutException) { /* use what loaded */ }
        catch (PlaywrightException ex) { throw new ToolException($"Could not open {url}: {ex.Message.Split('\n')[0]}"); }
        var snap = await session.SnapshotAsync();
        var runId = Guid.NewGuid();
        await session.Page.ScreenshotAsync(new() { Path = Path.Combine(media.Folder(ctx.UserId, runId), "page.png") });
        return ToolResult.Ok($"# {snap.Title}\nSource: {snap.Url}\n![screenshot]({MediaStore.Url(runId, "page.png")})\n\n{snap.Text}", untrusted: true);
    }
}

/// <summary>Does something on a website step by step (search, fill a form, navigate). High risk: it can click and type.</summary>
public sealed class BrowserTaskTool(BrowserAgent agent, IOptionsMonitor<AutomationOptions> options) : ITool
{
    public string Name => "browser_task";
    public string Description => "Use a web browser to reach a goal on a website: navigate, click, fill forms, read results. It never types passwords, stays on the site, and stops before buying, paying, sending or deleting unless those buttons are listed in confirm.";
    public JsonObject InputSchema => S.Obj(["url", "goal"],
        ("url", S.Str("Start page.")),
        ("goal", S.Str("What to achieve and what to report back.")),
        ("confirm", S.Array("Labels of risky buttons the user explicitly allows, e.g. [\"Place order\"].", S.Str("button label"))),
        ("domains", S.Array("Extra domains the browser may visit.", S.Str("domain"))),
        ("maxActions", S.Int("Action limit (default 20, max 40).")));
    public RiskLevel Risk => RiskLevel.High;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var confirm = Strings(input["confirm"]);
        return Task.FromResult($"Use the browser on {input.Required("url")}\nGoal: {input.Required("goal")}\n" +
                               (confirm.Count > 0 ? $"You allow clicking: {string.Join(", ", confirm)}\n" : "It will stop before any buy/pay/send/delete button.\n") +
                               "Every action is recorded with a screenshot.");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (r, session, _, runId) = await agent.RunAsync(new BrowserAgent.Options(input.Required("url"), input.Required("goal"), false,
            input.Int("maxActions", options.CurrentValue.MaxActions, 1, 40), Strings(input["confirm"]), Strings(input["domains"]), false, new Dictionary<string, string>()), ctx, ct);
        await session.DisposeAsync();
        var md = $"{(r.Success ? "" : "**Not completed.** ")}{r.Result}\n\n{BrowserAgent.StepsMarkdown(runId, r.Steps)}";
        return (r.Success ? ToolResult.Ok(md, untrusted: true) : new ToolResult(false, md, true, r.Result)) with { Tokens = r.Tokens };
    }

    internal static List<string> Strings(JsonNode? n) => n is JsonArray a ? a.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() : [];
}

/// <summary>
/// FR-Q3/Q9: runs a plain-language UI test scenario in the browser, checks the expected results, and writes a test report
/// (steps, screenshots, console errors, failed requests) to workspace/qa-reports.
/// </summary>
public sealed class WebTestTool(BrowserAgent agent, WorkspaceGuard guard, IOptionsMonitor<AutomationOptions> options) : ITool
{
    public string Name => "web_test";
    public string Description => "Test a web app with a plain-language scenario (e.g. \"log in, add 2 items to the cart, check the total is shown\"). Returns PASS/FAIL with steps, screenshots and errors, and saves a report.";
    public JsonObject InputSchema => S.Obj(["url", "scenario"],
        ("url", S.Str("Start page of the app under test.")),
        ("scenario", S.Str("Steps and the expected results to check.")),
        ("confirm", S.Array("Risky button labels the test may click (e.g. \"Place order\" on a test shop).", S.Str("label"))),
        ("credentials", new JsonObject { ["type"] = "object", ["description"] = "Test-account secrets by name, used as {name} placeholders; only for allow-listed test hosts." }),
        ("maxActions", S.Int("Action limit (default 20, max 40).")));
    public RiskLevel Risk => RiskLevel.Medium;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => true;

    public RiskLevel AssessRisk(JsonObject input) => input["credentials"] is JsonObject { Count: > 0 } || Strings(input).Count > 0 ? RiskLevel.High : RiskLevel.Medium;

    private static List<string> Strings(JsonObject input) => BrowserTaskTool.Strings(input["confirm"]);

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Run a UI test on {input.Required("url")}:\n{input.Required("scenario")}" +
                        (input["credentials"] is JsonObject { Count: > 0 } c ? $"\nIt will type the test credentials ({string.Join(", ", c.Select(kv => kv.Key))}) into that test host." : "") +
                        (Strings(input).Count > 0 ? $"\nIt may click: {string.Join(", ", Strings(input))}" : ""));

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var secrets = input["credentials"] is JsonObject c ? c.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "") : [];
        var (r, session, folder, runId) = await agent.RunAsync(new BrowserAgent.Options(input.Required("url"), input.Required("scenario"), true,
            input.Int("maxActions", options.CurrentValue.MaxActions, 1, 40), Strings(input), [], secrets.Count > 0, secrets), ctx, ct);
        var consoleErrors = session.ConsoleErrors.ToList();
        var failed = session.FailedRequests.ToList();
        var blocked = session.BlockedRequests.ToList();
        await session.DisposeAsync();

        var verdict = r.Success ? "PASS" : "FAIL";
        var sb = new StringBuilder();
        sb.AppendLine($"# UI test: {verdict}");
        sb.AppendLine($"\n- App: {input.Required("url")}\n- Scenario: {input.Required("scenario")}\n- Date: {DateTime.Now:yyyy-MM-dd HH:mm}\n- Result: {r.Result}");
        if (r.StoppedBecause is not null) sb.AppendLine($"- Stopped because: {r.StoppedBecause}");
        sb.AppendLine("\n## Steps\n").AppendLine(BrowserAgent.StepsMarkdown(runId, r.Steps));
        sb.AppendLine($"\n## Console errors ({consoleErrors.Count})").AppendLine(consoleErrors.Count == 0 ? "None." : string.Join("\n", consoleErrors.Select(e => "- " + e)));
        sb.AppendLine($"\n## Failed requests ({failed.Count})").AppendLine(failed.Count == 0 ? "None." : string.Join("\n", failed.Select(e => "- " + e)));
        if (blocked.Count > 0) sb.AppendLine($"\n## Blocked by JARVIS ({blocked.Count})").AppendLine(string.Join("\n", blocked.Take(20).Select(e => "- " + e)));
        if (!r.Success) sb.AppendLine("\n## Steps to reproduce\n").AppendLine(string.Join("\n", r.Steps.Select(s => $"{s.N}. {s.Action} {s.Target}")));

        var report = QaReports.Save(guard, "ui-test", input.Required("url"), sb.ToString(), folder);
        var text = sb + $"\nReport saved: {guard.Display(report)}";
        return (r.Success ? ToolResult.Ok(text, untrusted: true) : new ToolResult(false, text, true, $"{verdict}: {r.Result}")) with { Tokens = r.Tokens };
    }
}

/// <summary>Writes QA reports (and their screenshots) under workspace/qa-reports.</summary>
public static class QaReports
{
    public static string Save(WorkspaceGuard guard, string kind, string subject, string markdown, string? screenshotFolder = null, IReadOnlyDictionary<string, string>? extraFiles = null)
    {
        var slug = Regex.Replace(subject.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        var name = $"{DateTime.Now:yyyyMMdd-HHmmss}-{kind}-{(slug.Length > 40 ? slug[..40] : slug)}";
        var dir = Path.Combine(guard.Workspace, "qa-reports");
        Directory.CreateDirectory(dir);
        if (screenshotFolder is not null && Directory.Exists(screenshotFolder))
        {
            var shots = Path.Combine(dir, name);
            Directory.CreateDirectory(shots);
            foreach (var f in Directory.GetFiles(screenshotFolder, "*.png")) File.Copy(f, Path.Combine(shots, Path.GetFileName(f)), true);
        }
        foreach (var (file, content) in extraFiles ?? new Dictionary<string, string>()) File.WriteAllText(Path.Combine(dir, $"{name}-{file}"), content);
        var path = Path.Combine(dir, name + ".md");
        File.WriteAllText(path, markdown);
        return path;
    }
}
