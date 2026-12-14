using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Tools;
using Microsoft.Playwright;

namespace Jarvis.Infrastructure.Automation;

/// <summary>HTTP for QA tools: public internet, plus private hosts explicitly allow-listed for testing your own apps.</summary>
public static class QaHttp
{
    public const string ClientName = "qa";

    public static SocketsHttpHandler CreateHandler(UrlGuard guard) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false, // redirects are reported, not followed blindly
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = async (ctx, ct) =>
        {
            var host = ctx.DnsEndPoint.Host;
            var allowListed = guard.IsAllowListed(new UriBuilder("http", host, ctx.DnsEndPoint.Port).Uri);
            var addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, ct);
            var usable = addresses.Where(a => allowListed || !SafeWeb.IsPrivate(a)).ToArray();
            if (usable.Length == 0) throw new HttpRequestException($"Blocked: {host}:{ctx.DnsEndPoint.Port} is private; add it to Jarvis:Automation:AllowedPrivateHosts to test it.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(usable, ctx.DnsEndPoint.Port, ct); return new NetworkStream(socket, true); }
            catch { socket.Dispose(); throw; }
        },
    };
}

/// <summary>FR-Q5: clicks through a site's pages (same origin) and reports broken links, HTTP errors, console errors and accessibility gaps.</summary>
public sealed partial class WebExploreTool(BrowserHost host, UrlGuard guard, WorkspaceGuard workspace, MediaStore media) : ITool
{
    public string Name => "web_explore";
    public string Description => "Explore a web app: visit its pages (same site), and report broken links, HTTP errors, JavaScript console errors and missing labels. Skips logout/delete links. Saves a report.";
    public JsonObject InputSchema => S.Obj(["url"], ("url", S.Str("Start page.")), ("maxPages", S.Int("Pages to visit (default 20, max 100).")));
    public RiskLevel Risk => RiskLevel.Medium; // GET links can still change state in badly designed apps
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => true;

    [GeneratedRegex(@"log-?out|sign-?out|delete|remove|destroy|unsubscribe|reset", RegexOptions.IgnoreCase)]
    private static partial Regex Dangerous();

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Explore up to {input.Int("maxPages", 20, 1, 100)} pages of {input.Required("url")} (GET only; logout/delete links are skipped)");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var start = SafeWeb.ParseUrl(input.Required("url"));
        var (ok, reason) = await guard.CheckAsync(start.ToString(), ct);
        if (!ok) throw new ToolException($"Cannot open {start}: {reason}");
        var max = input.Int("maxPages", 20, 1, 100);
        var runId = Guid.NewGuid();
        var folder = media.Folder(ctx.UserId, runId);
        await using var session = await host.NewSessionAsync(ct);

        var queue = new Queue<Uri>([start]);
        var seen = new HashSet<string> { Key(start) };
        var pages = new List<(string Url, int Status, string Title, List<string> Issues)>();
        var skipped = new List<string>();
        while (queue.Count > 0 && pages.Count < max)
        {
            ct.ThrowIfCancellationRequested();
            var url = queue.Dequeue();
            var before = (session.ConsoleErrors.Count, session.FailedRequests.Count);
            var issues = new List<string>();
            int status;
            try
            {
                var resp = await session.Page.GotoAsync(url.ToString(), new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 15_000 });
                status = resp?.Status ?? 0;
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { status = 0; issues.Add("Did not load: " + ex.Message.Split('\n')[0]); }
            if (status >= 400) issues.Add($"HTTP {status}");
            issues.AddRange(session.ConsoleErrors.Skip(before.Item1).Select(e => "Console: " + e));
            issues.AddRange(session.FailedRequests.Skip(before.Item2).Select(e => "Request: " + e));

            var title = "";
            if (status is > 0 and < 400)
            {
                title = await session.Page.TitleAsync();
                var a11y = await session.Page.EvaluateAsync<string[]>("""
                    () => {
                      const out = [];
                      document.querySelectorAll('img:not([alt])').forEach(i => out.push('Image without alt text: ' + (i.src || '').slice(0, 80)));
                      document.querySelectorAll('input:not([type=hidden]):not([type=submit]):not([type=button]), select, textarea').forEach(e => {
                        const id = e.id; const labelled = e.getAttribute('aria-label') || e.getAttribute('aria-labelledby') || (id && document.querySelector('label[for="' + id + '"]')) || e.closest('label') || e.placeholder;
                        if (!labelled) out.push('Form field without a label: ' + (e.name || e.tagName.toLowerCase()));
                      });
                      document.querySelectorAll('button').forEach(b => { if (!b.innerText.trim() && !b.getAttribute('aria-label')) out.push('Button without text'); });
                      return out.slice(0, 20);
                    }
                    """);
                issues.AddRange(a11y.Select(x => "A11y: " + x));
                var links = await session.Page.EvaluateAsync<string[]>("() => [...document.querySelectorAll('a[href]')].map(a => a.href)");
                foreach (var href in links.Distinct())
                {
                    if (!Uri.TryCreate(href, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https")) continue;
                    if (link.Host != start.Host || link.Port != start.Port) continue;
                    if (Dangerous().IsMatch(link.AbsolutePath + link.Query)) { skipped.Add(link.ToString()); continue; }
                    if (seen.Add(Key(link))) queue.Enqueue(link);
                }
            }
            if (pages.Count == 0) await session.Page.ScreenshotAsync(new() { Path = Path.Combine(folder, "start.png") });
            pages.Add((url.ToString(), status, title, issues));
        }

        var withIssues = pages.Where(p => p.Issues.Count > 0).ToList();
        var sb = new StringBuilder($"# Exploratory test of {start}\n\n- Pages visited: {pages.Count}\n- Pages with issues: {withIssues.Count}\n- Not yet visited: {queue.Count}\n\n");
        sb.AppendLine("| Page | Status | Title | Issues |\n|---|---|---|---|");
        foreach (var p in pages) sb.AppendLine($"| {Clip(p.Url, 70)} | {p.Status} | {Clip(p.Title, 40)} | {p.Issues.Count} |");
        foreach (var p in withIssues)
        {
            sb.AppendLine($"\n## {p.Url}");
            foreach (var i in p.Issues.Distinct().Take(30)) sb.AppendLine("- " + i);
        }
        if (skipped.Count > 0) sb.AppendLine($"\nSkipped (could change state): {string.Join(", ", skipped.Distinct().Take(10))}");
        var report = QaReports.Save(workspace, "explore", start.Host, sb.ToString(), folder);
        return ToolResult.Ok(sb + $"\nReport saved: {workspace.Display(report)}", untrusted: true);
    }

    private static string Key(Uri u) => $"{u.Scheme}://{u.Authority}{u.AbsolutePath}{u.Query}".TrimEnd('/');
    private static string Clip(string s, int n) => (s.Length <= n ? s : s[..n] + "…").Replace("|", "\\|");
}

/// <summary>
/// FR-Q2: reads an OpenAPI/Swagger document, calls each endpoint (GET/HEAD unless writes are allowed), checks status codes and
/// response shapes, and exports a Postman collection. Private hosts must be allow-listed.
/// </summary>
public sealed class ApiTestTool(IHttpClientFactory httpFactory, UrlGuard guard, WorkspaceGuard workspace) : ITool
{
    public string Name => "api_test";
    public string Description => "Test a REST API from its OpenAPI/Swagger spec: call each endpoint, check status codes and response schemas, report results and export a Postman collection. GET only unless includeWrites.";
    public JsonObject InputSchema => S.Obj([],
        ("specUrl", S.Str("URL of the OpenAPI/Swagger JSON or YAML.")),
        ("specPath", S.Str("Or a spec file inside an allowed folder.")),
        ("baseUrl", S.Str("API base URL (default: from the spec).")),
        ("headers", new JsonObject { ["type"] = "object", ["description"] = "Extra headers, e.g. Authorization." }),
        ("includeWrites", S.Bool("Also send POST/PUT/PATCH/DELETE with example bodies (use only on test data).")),
        ("maxRequests", S.Int("Limit (default 50).")));
    public RiskLevel Risk => RiskLevel.Medium;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => true;

    public RiskLevel AssessRisk(JsonObject input) => input.Bool("includeWrites") ? RiskLevel.High : RiskLevel.Medium;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Test the API described by {input.Str("specUrl") ?? input.Str("specPath")}" +
                        (input.Bool("includeWrites") ? "\nIt WILL send POST/PUT/PATCH/DELETE requests with example data." : "\nGET and HEAD requests only."));

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var http = httpFactory.CreateClient(QaHttp.ClientName);
        var (spec, specUri) = await LoadSpecAsync(http, input, ct);
        var baseUrl = input.Str("baseUrl") is { Length: > 0 } b ? new Uri(b.TrimEnd('/') + "/") : BaseUrl(spec, specUri);
        var (ok, reason) = await guard.CheckAsync(baseUrl.ToString(), ct);
        if (!ok) throw new ToolException($"Cannot test {baseUrl}: {reason}");

        var headers = input["headers"] is JsonObject h ? h.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "") : [];
        var writes = input.Bool("includeWrites");
        var cases = BuildCases(spec, writes).Take(input.Int("maxRequests", 50, 1, 500)).ToList();
        var results = new List<(ApiCase Case, int Status, long Ms, bool Pass, string Note)>();
        foreach (var c in cases)
        {
            ct.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(new HttpMethod(c.Method), new Uri(baseUrl, c.Path.TrimStart('/')));
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            if (c.Body is not null) req.Content = new StringContent(c.Body.ToJsonString(), Encoding.UTF8, "application/json");
            var sw = Stopwatch.StartNew();
            try
            {
                using var resp = await http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var status = (int)resp.StatusCode;
                var (pass, note) = Evaluate(spec, c, status, resp.Content.Headers.ContentType?.MediaType, body);
                results.Add((c, status, sw.ElapsedMilliseconds, pass, note));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                results.Add((c, 0, sw.ElapsedMilliseconds, false, ex.Message.Split('\n')[0]));
            }
        }

        var passed = results.Count(r => r.Pass);
        var sb = new StringBuilder($"# API test: {passed}/{results.Count} passed\n\n- Spec: {specUri?.ToString() ?? input.Str("specPath")}\n- Base URL: {baseUrl}\n- Writes: {(writes ? "included" : "not sent")}\n\n");
        sb.AppendLine("| Result | Method | Path | Status | ms | Note |\n|---|---|---|---|---|---|");
        foreach (var r in results) sb.AppendLine($"| {(r.Pass ? "PASS" : "FAIL")} | {r.Case.Method} | {r.Case.Path} | {r.Status} | {r.Ms} | {r.Note.Replace("|", "\\|")} |");
        var postman = Postman(spec, baseUrl, cases, headers.Keys);
        var report = QaReports.Save(workspace, "api", baseUrl.Host, sb.ToString(), extraFiles: new Dictionary<string, string> { ["postman.json"] = postman });
        sb.AppendLine($"\nReport: {workspace.Display(report)} (Postman collection saved next to it)");
        return passed == results.Count ? ToolResult.Ok(sb.ToString(), untrusted: true) : new ToolResult(false, sb.ToString(), true, $"{results.Count - passed} of {results.Count} API checks failed.");
    }

    public sealed record ApiCase(string Method, string Path, string OperationPath, JsonObject Operation, JsonNode? Body);

    private async Task<(JsonObject Spec, Uri? Uri)> LoadSpecAsync(HttpClient http, JsonObject input, CancellationToken ct)
    {
        string text;
        Uri? uri = null;
        if (input.Str("specUrl") is { Length: > 0 } url)
        {
            uri = SafeWeb.ParseUrl(url);
            var (ok, reason) = await guard.CheckAsync(uri.ToString(), ct);
            if (!ok) throw new ToolException($"Cannot read {uri}: {reason}");
            try { text = await http.GetStringAsync(uri, ct); }
            catch (HttpRequestException ex) { throw new ToolException($"Could not download the spec: {ex.Message}"); }
        }
        else if (input.Str("specPath") is { Length: > 0 } path)
        {
            var full = workspace.Resolve(path);
            text = File.Exists(full) ? await File.ReadAllTextAsync(full, ct) : throw new ToolException($"Spec not found: {path}");
        }
        else throw new ToolException("Give specUrl or specPath.");
        return (ParseSpec(text), uri);
    }

    internal static JsonObject ParseSpec(string text)
    {
        var t = text.TrimStart();
        if (!t.StartsWith('{'))
        {
            var yaml = new YamlDotNet.Serialization.DeserializerBuilder().Build().Deserialize<object>(t);
            t = JsonSerializer.Serialize(yaml);
        }
        return JsonNode.Parse(t) as JsonObject ?? throw new ToolException("The spec is not a JSON/YAML object.");
    }

    internal static Uri BaseUrl(JsonObject spec, Uri? specUri)
    {
        if (spec["servers"] is JsonArray { Count: > 0 } servers && servers[0]?["url"]?.ToString() is { Length: > 0 } s)
            return Uri.TryCreate(s, UriKind.Absolute, out var abs) ? new Uri(abs.ToString().TrimEnd('/') + "/")
                : specUri is not null ? new Uri(new Uri(specUri, s).ToString().TrimEnd('/') + "/") : throw new ToolException("Give baseUrl: the spec's server URL is relative.");
        if (spec["host"]?.ToString() is { Length: > 0 } host) // Swagger 2
        {
            var scheme = (spec["schemes"] as JsonArray)?.FirstOrDefault()?.ToString() ?? specUri?.Scheme ?? "https";
            return new Uri($"{scheme}://{host}{spec["basePath"]?.ToString() ?? ""}".TrimEnd('/') + "/");
        }
        return specUri is not null ? new Uri(specUri.GetLeftPart(UriPartial.Authority) + "/") : throw new ToolException("Give baseUrl.");
    }

    internal static IEnumerable<ApiCase> BuildCases(JsonObject spec, bool writes)
    {
        if (spec["paths"] is not JsonObject paths) yield break;
        foreach (var (path, item) in paths)
        {
            if (item is not JsonObject ops) continue;
            foreach (var (method, opNode) in ops)
            {
                var m = method.ToUpperInvariant();
                if (m is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE") || opNode is not JsonObject op) continue;
                if (!writes && m is not ("GET" or "HEAD")) continue;
                var concrete = Regex.Replace(path, @"\{([^}]+)\}", match => Uri.EscapeDataString(ParamExample(spec, op, ops, match.Groups[1].Value)));
                var query = RequiredQuery(spec, op, ops);
                var body = m is "POST" or "PUT" or "PATCH" ? ExampleBody(spec, op) : null;
                yield return new ApiCase(m, concrete + query, path, op, body);
            }
        }
    }

    private static IEnumerable<JsonObject> Params(JsonObject spec, JsonObject op, JsonObject pathItem) =>
        ((op["parameters"] as JsonArray ?? []).Concat(pathItem["parameters"] as JsonArray ?? [])).OfType<JsonObject>().Select(p => Deref(spec, p) as JsonObject ?? p);

    private static string ParamExample(JsonObject spec, JsonObject op, JsonObject pathItem, string name)
    {
        var p = Params(spec, op, pathItem).FirstOrDefault(x => x["name"]?.ToString() == name && x["in"]?.ToString() == "path");
        var example = p?["example"] ?? (p?["schema"] is JsonObject s ? (Deref(spec, s) as JsonObject)?["example"] ?? (Deref(spec, s) as JsonObject)?["default"] : null);
        if (example is not null) return example.ToString();
        var type = (p?["schema"] as JsonObject)?["type"]?.ToString() ?? p?["type"]?.ToString();
        return type is "string" ? "test" : "1";
    }

    private static string RequiredQuery(JsonObject spec, JsonObject op, JsonObject pathItem)
    {
        var q = Params(spec, op, pathItem).Where(p => p["in"]?.ToString() == "query" && p["required"]?.GetValue<bool>() == true)
            .Select(p => $"{Uri.EscapeDataString(p["name"]!.ToString())}={Uri.EscapeDataString(p["example"]?.ToString() ?? ((p["schema"] as JsonObject)?["type"]?.ToString() == "string" ? "test" : "1"))}").ToList();
        return q.Count == 0 ? "" : "?" + string.Join('&', q);
    }

    private static JsonNode? ExampleBody(JsonObject spec, JsonObject op)
    {
        var schema = op["requestBody"]?["content"]?["application/json"]?["schema"] as JsonObject
                     ?? ((op["parameters"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(p => p["in"]?.ToString() == "body")?["schema"] as JsonObject);
        return schema is null ? null : Example(spec, schema, 0);
    }

    internal static JsonNode? Example(JsonObject spec, JsonObject schema, int depth)
    {
        if (depth > 5) return null;
        schema = Deref(spec, schema) as JsonObject ?? schema;
        if (schema["example"] is { } ex) return ex.DeepClone();
        switch (schema["type"]?.ToString())
        {
            case "object" or null when schema["properties"] is JsonObject props:
                var o = new JsonObject();
                foreach (var (k, v) in props) if (v is JsonObject ps) o[k] = Example(spec, ps, depth + 1);
                return o;
            case "array":
                return schema["items"] is JsonObject items ? new JsonArray(Example(spec, items, depth + 1)) : new JsonArray();
            case "integer" or "number": return JsonValue.Create(1);
            case "boolean": return JsonValue.Create(true);
            case "string": return JsonValue.Create(schema["enum"] is JsonArray e && e.Count > 0 ? e[0]!.ToString() : schema["format"]?.ToString() switch { "date-time" => "2026-01-01T00:00:00Z", "email" => "test@example.com", _ => "test" });
            default: return new JsonObject();
        }
    }

    /// <summary>Resolves local "$ref": "#/components/schemas/X" (or Swagger 2 "#/definitions/X").</summary>
    internal static JsonNode? Deref(JsonObject spec, JsonObject node)
    {
        for (var i = 0; i < 10 && node["$ref"]?.ToString() is { } r && r.StartsWith("#/"); i++)
        {
            JsonNode? cur = spec;
            foreach (var part in r[2..].Split('/')) cur = cur?[part.Replace("~1", "/").Replace("~0", "~")];
            if (cur is not JsonObject next) return node;
            node = next;
        }
        return node;
    }

    internal static (bool Pass, string Note) Evaluate(JsonObject spec, ApiCase c, int status, string? contentType, string body)
    {
        var responses = c.Operation["responses"] as JsonObject;
        var documented = responses?.Select(kv => kv.Key).ToList() ?? [];
        if (status >= 500) return (false, "Server error");
        if (status is 401 or 403) return (false, "Needs authentication (add headers)");
        if (status >= 400 && !documented.Contains(status.ToString())) return (false, $"Unexpected {status}");
        if (status is >= 200 and < 300)
        {
            var schema = (responses?[status.ToString()] ?? responses?["default"])?["content"]?["application/json"]?["schema"] as JsonObject
                         ?? (responses?[status.ToString()]?["schema"] as JsonObject);
            if (schema is not null && contentType?.Contains("json") == true)
            {
                JsonNode? json;
                try { json = JsonNode.Parse(body); }
                catch (JsonException) { return (false, "Response is not valid JSON"); }
                var problems = Shape(spec, schema, json, "$", 0);
                if (problems.Count > 0) return (false, "Schema: " + string.Join("; ", problems.Take(3)));
            }
            return (true, documented.Count > 0 && !documented.Contains(status.ToString()) && !documented.Contains("default") ? $"{status} not documented" : "OK");
        }
        return (true, $"{status} as documented");
    }

    private static List<string> Shape(JsonObject spec, JsonObject schema, JsonNode? value, string path, int depth)
    {
        var errors = new List<string>();
        if (depth > 6) return errors;
        schema = Deref(spec, schema) as JsonObject ?? schema;
        var type = schema["type"]?.ToString();
        if (value is null) { if (schema["nullable"]?.GetValue<bool>() != true && type is not null) errors.Add($"{path} is null"); return errors; }
        switch (type)
        {
            case "object" or null when schema["properties"] is not null:
                if (value is not JsonObject o) { errors.Add($"{path} should be an object"); break; }
                foreach (var req in (schema["required"] as JsonArray ?? []).Select(r => r?.ToString()).Where(r => r is not null))
                    if (!o.ContainsKey(req!)) errors.Add($"{path}.{req} missing");
                foreach (var (k, v) in (schema["properties"] as JsonObject)!)
                    if (o.TryGetPropertyValue(k, out var child) && v is JsonObject ps) errors.AddRange(Shape(spec, ps, child, $"{path}.{k}", depth + 1));
                break;
            case "array":
                if (value is not JsonArray a) { errors.Add($"{path} should be an array"); break; }
                if (schema["items"] is JsonObject items && a.Count > 0) errors.AddRange(Shape(spec, items, a[0], $"{path}[0]", depth + 1));
                break;
            case "string" when value is JsonValue sv && sv.GetValueKind() != JsonValueKind.String: errors.Add($"{path} should be a string"); break;
            case "integer" or "number" when value is JsonValue nv && nv.GetValueKind() != JsonValueKind.Number: errors.Add($"{path} should be a number"); break;
            case "boolean" when value is JsonValue bv && bv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False): errors.Add($"{path} should be a boolean"); break;
        }
        return errors;
    }

    internal static string Postman(JsonObject spec, Uri baseUrl, IEnumerable<ApiCase> cases, IEnumerable<string> headerNames)
    {
        var items = new JsonArray();
        foreach (var c in cases)
        {
            var request = new JsonObject
            {
                ["method"] = c.Method,
                ["header"] = new JsonArray(headerNames.Select(h => (JsonNode)new JsonObject { ["key"] = h, ["value"] = $"{{{{{h}}}}}" }).ToArray()),
                ["url"] = new JsonObject { ["raw"] = "{{baseUrl}}" + c.Path },
            };
            if (c.Body is not null) request["body"] = new JsonObject { ["mode"] = "raw", ["raw"] = c.Body.ToJsonString(), ["options"] = new JsonObject { ["raw"] = new JsonObject { ["language"] = "json" } } };
            items.Add(new JsonObject
            {
                ["name"] = $"{c.Method} {c.OperationPath}",
                ["request"] = request,
                ["event"] = new JsonArray(new JsonObject
                {
                    ["listen"] = "test",
                    ["script"] = new JsonObject { ["exec"] = new JsonArray("pm.test('status is not 5xx', () => pm.expect(pm.response.code).to.be.below(500));") },
                }),
            });
        }
        return new JsonObject
        {
            ["info"] = new JsonObject { ["name"] = spec["info"]?["title"]?.ToString() ?? "API tests", ["schema"] = "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
            ["variable"] = new JsonArray(new JsonObject { ["key"] = "baseUrl", ["value"] = baseUrl.ToString().TrimEnd('/') }),
            ["item"] = items,
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

/// <summary>FR-Q8: vulnerable-package check (dotnet list package --vulnerable / npm audit) in the sandbox.</summary>
public sealed class DependencyAuditTool(CodeJobService code, CodeIndexer indexer, ISandbox sandbox, JarvisPaths paths) : ITool
{
    public string Name => "dependency_audit";
    public string Description => "Check a project's packages for known vulnerabilities (.NET: dotnet list package --vulnerable; Node: npm audit). Runs in the sandbox.";
    public JsonObject InputSchema => S.Obj(["project"], ("project", S.Str("Project folder.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult($"Audit the packages of {input.Required("project")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var root = code.ResolveProject(input.Required("project"));
        var status = await sandbox.CheckAsync(ct);
        if (!status.Available) throw new ToolException("The sandbox is not available: " + status.Detail);
        var index = indexer.Index(root);
        List<List<string>> commands = index.Kind switch
        {
            "dotnet" => BuildProfile.DotnetTargets(index).SelectMany(t => new List<List<string>>
            {
                new() { "dotnet", "restore", t },
                new() { "dotnet", "list", t, "package", "--vulnerable", "--include-transitive" },
            }).ToList(),
            "node" => [["npm", "audit", "--package-lock-only", "--omit=dev"]],
            _ => throw new ToolException($"Dependency audit supports .NET and Node projects, not '{index.Kind}'."),
        };
        // Work on a copy so restore output never lands in the user's project.
        var tmp = Path.Combine(paths.DataDirectory, "audit", Guid.NewGuid().ToString("N")[..12]); // under data/ so the Docker sandbox can mount it
        ProjectFiles.CopyProject(root, tmp, 300_000_000);
        var sb = new StringBuilder();
        try
        {
            foreach (var argv in commands)
            {
                var r = await sandbox.RunAsync(new SandboxRequest(tmp, index.Kind == "node" ? "node" : "dotnet", argv, Network: true, BuildProfile.Env(index.Kind == "node" ? "node" : "dotnet")), ct);
                sb.AppendLine($"$ {string.Join(' ', argv)}").AppendLine(r.Output.Trim()).AppendLine();
            }
        }
        finally { try { Directory.Delete(tmp, true); } catch (IOException) { } }

        var log = sb.ToString();
        var vulnerable = Regex.Matches(log, @"^\s*>\s+(\S+)\s+\S+\s+\S+\s+(Low|Moderate|High|Critical)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
            .Select(m => $"{m.Groups[1].Value} ({m.Groups[2].Value})").Distinct().ToList();
        var npmFound = Regex.Match(log, @"""total""\s*:\s*(\d+)");
        var summary = index.Kind == "node"
            ? (npmFound.Success && npmFound.Groups[1].Value != "0" ? $"npm audit found {npmFound.Groups[1].Value} vulnerabilities." : "npm audit found no vulnerabilities.")
            : vulnerable.Count == 0 ? (log.Contains("has no vulnerable packages") ? "No vulnerable packages." : "No vulnerable packages reported (check the log).") : $"Vulnerable packages: {string.Join(", ", vulnerable)}";
        return ToolResult.Ok($"{summary}\n\n```\n{ToolInput.Truncate(log, 12_000)}\n```", untrusted: true);
    }
}
