using System.Net;
using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Options;
using Jarvis.Infrastructure.Tools;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Jarvis.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jarvis-t-" + Guid.NewGuid().ToString("N")[..10]);
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch { /* best effort */ }
    }
}

public sealed class WorkspaceGuardTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly WorkspaceGuard _guard;
    private readonly string _extra;

    public WorkspaceGuardTests()
    {
        _extra = Path.Combine(_tmp.Path, "projects");
        Directory.CreateDirectory(_extra);
        _guard = new WorkspaceGuard(Options.Create(new ToolsOptions { AllowedFolders = [_extra] }), new JarvisPaths(Path.Combine(_tmp.Path, "data")));
    }

    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void Relative_paths_resolve_inside_the_workspace()
    {
        Assert.Equal(Path.Combine(_guard.Workspace, "notes", "a.md"), _guard.Resolve("notes/a.md"));
        Assert.Equal(_guard.Workspace, _guard.Resolve(null));
        Assert.Equal("notes/a.md", _guard.Display(_guard.Resolve("notes/a.md")));
    }

    [Fact]
    public void Extra_allowed_folder_is_accepted() =>
        Assert.Equal(Path.Combine(_extra, "x.txt"), _guard.Resolve(Path.Combine(_extra, "x.txt")));

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..")]
    [InlineData("~/secrets")]
    public void Escapes_are_refused(string path) => Assert.Throws<ToolException>(() => _guard.Resolve(path));

    [Fact]
    public void Absolute_paths_outside_are_refused()
    {
        var ex = Assert.Throws<ToolException>(() => _guard.Resolve(Path.Combine(Path.GetTempPath(), "elsewhere.txt")));
        Assert.Contains("outside the allowed folders", ex.Message);
    }

    [Fact]
    public void Prefix_lookalike_folder_is_refused() =>
        Assert.Throws<ToolException>(() => _guard.Resolve(_extra + "-evil/file.txt"));

    [Fact]
    public void Data_folder_is_refused_even_when_a_parent_is_allowed()
    {
        var guard = new WorkspaceGuard(Options.Create(new ToolsOptions { AllowedFolders = [_tmp.Path] }), new JarvisPaths(Path.Combine(_tmp.Path, "data")));
        var ex = Assert.Throws<ToolException>(() => guard.Resolve(Path.Combine(_tmp.Path, "data", "keys", "key.xml")));
        Assert.Contains("data folder", ex.Message);
        Assert.Throws<ToolException>(() => guard.Resolve(Path.Combine(_tmp.Path, "data", "jarvis.db")));
        Assert.NotNull(guard.Resolve(Path.Combine(_tmp.Path, "data", "workspace", "ok.txt"))); // workspace stays usable
    }
}

public sealed class FileToolTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly WorkspaceGuard _guard;
    private readonly ToolContext _ctx = new() { UserId = "u1" };

    public FileToolTests() =>
        _guard = new WorkspaceGuard(Options.Create(new ToolsOptions()), new JarvisPaths(Path.Combine(_tmp.Path, "data")));

    public void Dispose() => _tmp.Dispose();

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public async Task Write_creates_then_refuses_to_clobber_and_risk_rises_for_overwrite()
    {
        var write = new FsWriteTool(_guard);
        var r = await write.ExecuteAsync(J("""{"path":"docs/a.txt","content":"hello"}"""), _ctx, default);
        Assert.True(r.Success);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(_guard.Workspace, "docs", "a.txt")));

        await Assert.ThrowsAsync<ToolException>(() => write.ExecuteAsync(J("""{"path":"docs/a.txt","content":"x"}"""), _ctx, default));
        Assert.Equal(RiskLevel.Medium, write.AssessRisk(J("""{"path":"docs/new.txt","content":"x"}""")));
        Assert.Equal(RiskLevel.High, write.AssessRisk(J("""{"path":"docs/a.txt","content":"x","mode":"overwrite"}""")));

        var preview = await write.PreviewAsync(J("""{"path":"docs/a.txt","content":"x","mode":"overwrite"}"""), _ctx, default);
        Assert.Contains("OVERWRITE", preview);
    }

    [Fact]
    public async Task Read_list_and_search()
    {
        Directory.CreateDirectory(Path.Combine(_guard.Workspace, "src"));
        File.WriteAllText(Path.Combine(_guard.Workspace, "src", "Order.cs"), "class Order {\n  decimal Discount() => 0.1m;\n}");
        File.WriteAllText(Path.Combine(_guard.Workspace, "readme.md"), "# Shop");

        var list = await new FsListTool(_guard).ExecuteAsync(J("""{"recursive":true}"""), _ctx, default);
        Assert.Contains("src/Order.cs", list.Output);
        Assert.Contains("readme.md", list.Output);
        Assert.False(list.Untrusted);

        var read = await new FsReadTool(_guard).ExecuteAsync(J("""{"path":"readme.md"}"""), _ctx, default);
        Assert.Equal("# Shop", read.Output);
        Assert.True(read.Untrusted);

        var search = await new FsSearchTool(_guard).ExecuteAsync(J("""{"query":"discount"}"""), _ctx, default);
        Assert.Contains("src/Order.cs:2:", search.Output);
    }

    [Fact]
    public async Task Delete_moves_to_trash_and_needs_recursive_for_folders()
    {
        var dir = Path.Combine(_guard.Workspace, "old");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "f.txt"), "bye");
        var del = new FsDeleteTool(_guard, new FakeTimeProvider());

        await Assert.ThrowsAsync<ToolException>(() => del.ExecuteAsync(J("""{"path":"old"}"""), _ctx, default));
        var preview = await del.PreviewAsync(J("""{"path":"old","recursive":true}"""), _ctx, default);
        Assert.Contains("old/f.txt", preview);

        var r = await del.ExecuteAsync(J("""{"path":"old","recursive":true}"""), _ctx, default);
        Assert.True(r.Success);
        Assert.False(Directory.Exists(dir));
        Assert.Single(Directory.GetFiles(_guard.Trash, "f.txt", SearchOption.AllDirectories));
        await Assert.ThrowsAsync<ToolException>(() => del.ExecuteAsync(J("""{"path":"."}"""), _ctx, default));
    }

    [Fact]
    public async Task Move_renames_inside_the_workspace()
    {
        File.WriteAllText(Path.Combine(_guard.Workspace, "a.txt"), "x");
        var r = await new FsMoveTool(_guard).ExecuteAsync(J("""{"from":"a.txt","to":"archive/b.txt"}"""), _ctx, default);
        Assert.True(r.Success);
        Assert.True(File.Exists(Path.Combine(_guard.Workspace, "archive", "b.txt")));
    }

    [Fact]
    public async Task Docx_xlsx_and_csv_round_trip()
    {
        var create = new DocCreateTool(_guard);
        var read = new DocReadTool(_guard);

        var md = "# Report\n\nSales were **up** this month.\n\n- North\n- South\n\n| Region | Total |\n|---|---|\n| North | 120 |\n";
        Assert.True((await create.ExecuteAsync(new JsonObject { ["path"] = "r/report.docx", ["content"] = md }, _ctx, default)).Success);
        var docText = (await read.ExecuteAsync(J("""{"path":"r/report.docx"}"""), _ctx, default)).Output;
        Assert.Contains("# Report", docText);
        Assert.Contains("Sales were up this month.", docText);
        Assert.Contains("• North", docText);
        Assert.Contains("| North | 120 |", docText);

        var rows = new JsonArray(new JsonArray("Part", "Qty", "Code"), new JsonArray("Resistor", "10", "007"), new JsonArray("Cap, ceramic", "0.5", "x"));
        Assert.True((await create.ExecuteAsync(new JsonObject { ["path"] = "r/bom.xlsx", ["rows"] = rows.DeepClone() }, _ctx, default)).Success);
        var xlsx = (await read.ExecuteAsync(J("""{"path":"r/bom.xlsx"}"""), _ctx, default)).Output;
        Assert.Contains("| Resistor | 10 | 007 |", xlsx);

        Assert.True((await create.ExecuteAsync(new JsonObject { ["path"] = "r/bom.csv", ["rows"] = rows.DeepClone() }, _ctx, default)).Success);
        Assert.Contains("\"Cap, ceramic\",0.5,x", File.ReadAllText(Path.Combine(_guard.Workspace, "r", "bom.csv")));

        Assert.Equal(RiskLevel.High, create.AssessRisk(J("""{"path":"r/bom.csv"}""")));
        Assert.Equal(RiskLevel.Low, create.AssessRisk(J("""{"path":"r/new.csv"}""")));
        await Assert.ThrowsAsync<ToolException>(() => create.ExecuteAsync(J("""{"path":"r/x.exe","content":"MZ"}"""), _ctx, default));
    }
}

public class WebToolTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void Private_addresses_are_detected(string ip, bool isPrivate) => Assert.Equal(isPrivate, SafeWeb.IsPrivate(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url")]
    public void Only_http_urls_are_fetched(string url) => Assert.Throws<ToolException>(() => SafeWeb.ParseUrl(url));

    [Fact]
    public async Task Fetch_to_localhost_is_blocked_at_connect_time()
    {
        using var http = new HttpClient(SafeWeb.CreateHandler(allowPrivate: false));
        var ex = await Assert.ThrowsAsync<ToolException>(() => SafeWeb.GetStringAsync(http, new Uri("http://localhost:9/"), 1000, default));
        Assert.Contains("private or local", ex.Message);
    }

    [Fact]
    public void Html_to_text_keeps_content_and_tables_and_drops_scripts()
    {
        var (title, text) = WebFetchTool.HtmlToText("""
            <html><head><title>Motor drivers</title><script>steal()</script><style>p{}</style></head>
            <body><nav>Home | About</nav><main><h1>L298N vs TB6612</h1><p>The TB6612 is more efficient.</p>
            <ul><li>Smaller</li><li>Cooler</li></ul>
            <table><tr><th>Driver</th><th>Current</th></tr><tr><td>L298N</td><td>2 A</td></tr></table></main>
            <footer>© shop</footer></body></html>
            """);
        Assert.Equal("Motor drivers", title);
        Assert.Contains("# L298N vs TB6612", text);
        Assert.Contains("The TB6612 is more efficient.", text);
        Assert.Contains("- Smaller", text);
        Assert.Contains("| Driver | Current |", text);
        Assert.Contains("| L298N | 2 A |", text);
        Assert.DoesNotContain("steal", text);
        Assert.DoesNotContain("Home | About", text);
    }

    [Fact]
    public void Parses_duckduckgo_html_results()
    {
        var html = """
            <div class="result results_links"><a class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fesp32&amp;rut=x">ESP32 guide</a>
            <a class="result__snippet">Pinout and power.</a></div>
            <div class="result result--ad"><a class="result__a" href="https://ads.example">Ad</a></div>
            """;
        var r = Assert.Single(WebSearchTool.ParseDuckDuckGo(html));
        Assert.Equal("ESP32 guide", r.Title);
        Assert.Equal("https://example.com/esp32", r.Url);
        Assert.Equal("Pinout and power.", r.Snippet);
    }
}

public class SchemaValidatorTests
{
    private static readonly JsonObject Schema = (JsonObject)JsonNode.Parse("""
        {"type":"object","properties":{"path":{"type":"string"},"n":{"type":"integer"},"mode":{"type":"string","enum":["a","b"]},
         "rows":{"type":"array","items":{"type":"array"}}},"required":["path"],"additionalProperties":false}
        """)!;

    [Fact]
    public void Valid_input_passes() =>
        Assert.Empty(SchemaValidator.Validate(Schema, JsonNode.Parse("""{"path":"x","n":3,"mode":"a","rows":[[1,2]]}""")));

    [Fact]
    public void Reports_each_problem()
    {
        var errors = SchemaValidator.Validate(Schema, JsonNode.Parse("""{"n":"three","mode":"c","rows":[1],"extra":true}"""));
        Assert.Contains(errors, e => e.Contains("input.path is required"));
        Assert.Contains(errors, e => e.Contains("input.n should be integer"));
        Assert.Contains(errors, e => e.Contains("must be one of"));
        Assert.Contains(errors, e => e.Contains("input.rows[0] should be array"));
        Assert.Contains(errors, e => e.Contains("input.extra is not a known field"));
    }
}
