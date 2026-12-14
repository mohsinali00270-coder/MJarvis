using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Tools;

/// <summary>
/// HTTP client for model-driven web access. The address check runs at connect time,
/// so redirects and DNS rebinding cannot reach localhost, the LAN or cloud metadata endpoints.
/// </summary>
public static class SafeWeb
{
    public const string HttpClientName = "web";
    public const string UserAgent = "Mozilla/5.0 (compatible; JarvisAssistant/1.0)";

    public static SocketsHttpHandler CreateHandler(bool allowPrivate) => new()
    {
        UseProxy = false, // a proxy would bypass the address check below
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = async (ctx, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
            var allowed = addresses.Where(a => allowPrivate || !IsPrivate(a)).ToArray();
            if (allowed.Length == 0)
                throw new HttpRequestException($"Blocked: {ctx.DnsEndPoint.Host} resolves to a private or local network address.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                   || b[0] == 0
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254)          // link-local, cloud metadata
                   || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) // carrier-grade NAT
                   || b[0] >= 224;                          // multicast / reserved
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal;
    }

    public static Uri ParseUrl(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            throw new ToolException($"'{url}' is not an http(s) URL.");
        return u;
    }

    public static async Task<(string Body, string? ContentType, Uri FinalUrl)> GetStringAsync(HttpClient http, Uri url, int maxBytes, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/json,text/plain;q=0.9,*/*;q=0.5");
        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException ex) { throw new ToolException($"Could not fetch {url.Host}: {ex.Message}"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new ToolException($"Timed out fetching {url}"); }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode) throw new ToolException($"{url} returned HTTP {(int)resp.StatusCode}.");
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = await stream.ReadAsync(buf, ct)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > maxBytes) break; // keep what we have; pages are truncated anyway
            }
            var charset = resp.Content.Headers.ContentType?.CharSet;
            Encoding enc;
            try { enc = string.IsNullOrEmpty(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset.Trim('"')); }
            catch (ArgumentException) { enc = Encoding.UTF8; }
            return (enc.GetString(ms.GetBuffer(), 0, (int)ms.Length), resp.Content.Headers.ContentType?.MediaType, resp.RequestMessage?.RequestUri ?? url);
        }
    }
}

public sealed class WebSearchTool(IHttpClientFactory httpFactory, IOptionsMonitor<ToolsOptions> options, ILogger<WebSearchTool> logger) : ITool
{
    public string Name => "web_search";
    public string Description => "Search the web. Returns titles, URLs and snippets. Use web_fetch to read a result.";
    public JsonObject InputSchema => S.Obj(["query"],
        ("query", S.Str("Search query.")),
        ("maxResults", S.Int("Number of results (default 8, max 20).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Search the web for \"{input.Required("query")}\"");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var query = input.Required("query");
        var max = input.Int("maxResults", 8, 1, 20);
        var http = httpFactory.CreateClient(SafeWeb.HttpClientName);
        List<(string Title, string Url, string Snippet)> results = [];
        string source = "";

        if (options.CurrentValue.SearxngUrl is { Length: > 0 } searx)
        {
            try
            {
                // SearXNG is self-hosted (often on localhost), so it uses the plain client, not the SSRF-guarded one.
                var plain = httpFactory.CreateClient(SearxngClientName);
                var json = await plain.GetStringAsync($"{searx.TrimEnd('/')}/search?format=json&q={Uri.EscapeDataString(query)}", ct);
                if (JsonNode.Parse(json)?["results"] is JsonArray arr)
                    results = arr.Take(max).Select(r => (r?["title"]?.ToString() ?? "", r?["url"]?.ToString() ?? "", r?["content"]?.ToString() ?? "")).ToList();
                source = "SearXNG";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                logger.LogWarning("SearXNG search failed ({Message}); falling back to DuckDuckGo", ex.Message);
            }
        }

        if (results.Count == 0)
        {
            var (html, _, _) = await SafeWeb.GetStringAsync(http, new Uri($"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(query)}"), 2_000_000, ct);
            results = ParseDuckDuckGo(html).Take(max).ToList();
            source = "DuckDuckGo";
            if (results.Count == 0 && html.Contains("anomaly", StringComparison.OrdinalIgnoreCase))
                throw new ToolException("DuckDuckGo refused the automated search. Set Jarvis:Tools:SearxngUrl to a self-hosted SearXNG instance.");
        }

        if (results.Count == 0) return ToolResult.Ok($"No results for \"{query}\".", untrusted: true);
        var sb = new StringBuilder($"Results from {source} for \"{query}\":\n");
        for (var i = 0; i < results.Count; i++)
        {
            var (title, url, snippet) = results[i];
            sb.AppendLine($"{i + 1}. {title.Trim()}\n   {url}\n   {snippet.Trim()}");
        }
        return ToolResult.Ok(sb.ToString().TrimEnd(), untrusted: true);
    }

    public const string SearxngClientName = "searxng";

    internal static IEnumerable<(string Title, string Url, string Snippet)> ParseDuckDuckGo(string html)
    {
        var doc = new HtmlParser().ParseDocument(html);
        foreach (var r in doc.QuerySelectorAll(".result"))
        {
            if (r.ClassList.Contains("result--ad")) continue;
            var a = r.QuerySelector("a.result__a");
            if (a is null) continue;
            var url = UnwrapDuckDuckGoUrl(a.GetAttribute("href") ?? "");
            if (url is null) continue;
            yield return (a.TextContent, url, r.QuerySelector(".result__snippet")?.TextContent ?? "");
        }
    }

    internal static string? UnwrapDuckDuckGoUrl(string href)
    {
        if (href.StartsWith("//")) href = "https:" + href;
        if (!Uri.TryCreate(href, UriKind.Absolute, out var u)) return null;
        if (u.Host.EndsWith("duckduckgo.com") && u.AbsolutePath.StartsWith("/l/"))
        {
            var q = System.Web.HttpUtility.ParseQueryString(u.Query)["uddg"];
            return q is { Length: > 0 } && Uri.TryCreate(q, UriKind.Absolute, out var real) ? real.ToString() : null;
        }
        return u.Scheme is "http" or "https" ? u.ToString() : null;
    }
}

public sealed class WebFetchTool(IHttpClientFactory httpFactory, IOptionsMonitor<ToolsOptions> options) : ITool
{
    public string Name => "web_fetch";
    public string Description => "Fetch a web page and return its title, readable text and tables (as Markdown). Public internet only.";
    public JsonObject InputSchema => S.Obj(["url"],
        ("url", S.Str("http(s) URL.")),
        ("maxChars", S.Int("Maximum characters of text to return (default 20000).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Fetch {SafeWeb.ParseUrl(input.Required("url"))}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var url = SafeWeb.ParseUrl(input.Required("url"));
        var http = httpFactory.CreateClient(SafeWeb.HttpClientName);
        var (body, type, final) = await SafeWeb.GetStringAsync(http, url, options.CurrentValue.FetchMaxBytes, ct);
        var max = input.Int("maxChars", 20_000, 500, 200_000);

        if (type is "text/html" or "application/xhtml+xml" || (type is null && body.TrimStart().StartsWith('<')))
        {
            var (title, text) = HtmlToText(body);
            return ToolResult.Ok($"# {title}\nSource: {final}\n\n{ToolInput.Truncate(text, max)}", untrusted: true);
        }
        if (type is not null && !type.StartsWith("text/") && !type.Contains("json") && !type.Contains("xml"))
            throw new ToolException($"{final} is {type}, not a web page. Download support for files comes with the document tools.");
        return ToolResult.Ok($"Source: {final}\n\n{ToolInput.Truncate(body, max)}", untrusted: true);
    }

    /// <summary>Readable text with headings, list items and tables kept; scripts, styles and navigation removed.</summary>
    internal static (string Title, string Text) HtmlToText(string html)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var title = doc.Title?.Trim() ?? "";
        foreach (var junk in doc.QuerySelectorAll("script,style,noscript,svg,iframe,template,nav,footer,form,[aria-hidden=true]").ToList())
            junk.Remove();
        var root = doc.QuerySelector("main") ?? doc.QuerySelector("article") ?? doc.Body ?? (IElement?)doc.DocumentElement;
        var sb = new StringBuilder();
        if (root is not null) Walk(root, sb);
        var text = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\n{3,}", "\n\n").Trim();
        return (title, text);
    }

    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
        { "p", "div", "section", "article", "main", "header", "br", "li", "h1", "h2", "h3", "h4", "h5", "h6", "pre", "blockquote", "tr", "dd", "dt" };

    private static void Walk(INode node, StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child is IText t)
            {
                var s = System.Text.RegularExpressions.Regex.Replace(t.Data, @"\s+", " ");
                if (s.Trim().Length > 0) sb.Append(s);
                continue;
            }
            if (child is not IElement el) continue;
            var tag = el.LocalName;
            if (tag == "table") { AppendTable(el, sb); continue; }
            if (tag.Length == 2 && tag[0] == 'h' && char.IsDigit(tag[1])) sb.Append("\n\n").Append('#', tag[1] - '0').Append(' ');
            else if (tag == "li") sb.Append("\n- ");
            else if (tag == "pre") { sb.Append("\n```\n").Append(el.TextContent).Append("\n```\n"); continue; }
            else if (Blocks.Contains(tag)) sb.Append('\n');
            Walk(el, sb);
            if (Blocks.Contains(tag)) sb.Append('\n');
        }
    }

    private static void AppendTable(IElement table, StringBuilder sb)
    {
        var rows = table.QuerySelectorAll("tr").Take(200)
            .Select(r => r.Children.Where(c => c.LocalName is "td" or "th")
                .Select(c => System.Text.RegularExpressions.Regex.Replace(c.TextContent, @"\s+", " ").Trim().Replace("|", "\\|")).ToList())
            .Where(r => r.Count > 0).ToList();
        if (rows.Count == 0) return;
        var width = rows.Max(r => r.Count);
        sb.Append("\n\n");
        for (var i = 0; i < rows.Count; i++)
        {
            var cells = rows[i].Concat(Enumerable.Repeat("", width - rows[i].Count));
            sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
            if (i == 0) sb.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", width))).Append('\n');
        }
        sb.Append('\n');
    }
}
