using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Options;

namespace Jarvis.Tests;

public class LineDiffTests
{
    private static string[] Apply(string[] a, List<LineDiff.Edit> edits)
    {
        var result = new List<string>();
        var i = 0;
        foreach (var e in edits)
        {
            switch (e.Op)
            {
                case LineDiff.Op.Equal: Assert.Equal(a[i++], e.Line); result.Add(e.Line); break;
                case LineDiff.Op.Delete: Assert.Equal(a[i++], e.Line); break;
                case LineDiff.Op.Insert: result.Add(e.Line); break;
            }
        }
        Assert.Equal(a.Length, i);
        return result.ToArray();
    }

    [Fact]
    public void Random_edit_scripts_reproduce_the_target()
    {
        var rng = new Random(42);
        for (var round = 0; round < 300; round++)
        {
            var a = Enumerable.Range(0, rng.Next(0, 40)).Select(_ => "l" + rng.Next(0, 6)).ToArray();
            var b = Enumerable.Range(0, rng.Next(0, 40)).Select(_ => "l" + rng.Next(0, 6)).ToArray();
            var edits = LineDiff.Diff(a, b);
            Assert.Equal(b, Apply(a, edits));
        }
    }

    [Fact]
    public void Edit_script_is_minimal_for_a_single_change()
    {
        var edits = LineDiff.Diff(["a", "b", "c", "d"], ["a", "B", "c", "d"]);
        Assert.Equal(1, edits.Count(e => e.Op == LineDiff.Op.Insert));
        Assert.Equal(1, edits.Count(e => e.Op == LineDiff.Op.Delete));
    }

    [Fact]
    public void Unified_diff_has_headers_hunks_and_context()
    {
        var old = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"line {i}")) + "\n";
        var neu = old.Replace("line 10\n", "line ten\n");
        var u = LineDiff.Unified("src/a.txt", old, neu);
        var lines = u.Split('\n');
        Assert.Equal("--- a/src/a.txt", lines[0]);
        Assert.Equal("+++ b/src/a.txt", lines[1]);
        Assert.Equal("@@ -7,7 +7,7 @@", lines[2]);
        Assert.Contains("-line 10", lines);
        Assert.Contains("+line ten", lines);
        Assert.Contains(" line 7", lines);
        Assert.Contains(" line 13", lines);
        Assert.DoesNotContain(" line 14", lines);
    }

    [Fact]
    public void New_and_deleted_files_and_counts()
    {
        Assert.StartsWith("--- /dev/null\n+++ b/n.txt\n@@ -0,0 +1,2 @@\n+x\n+y", LineDiff.Unified("n.txt", null, "x\ny\n"));
        Assert.StartsWith("--- a/o.txt\n+++ /dev/null\n@@ -1,1 +0,0 @@\n-x", LineDiff.Unified("o.txt", "x\n", null));
        Assert.Equal("", LineDiff.Unified("same.txt", "a\r\nb\n", "a\nb\n"));
        Assert.Equal((2, 1), LineDiff.Count("a\nb\n", "a\nc\nd\n"));
    }
}

public sealed class CodeEditsTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void Parses_files_deletes_notes_and_strips_fences()
    {
        var reply = """
            I added a validator and removed the old helper.
            === FILE: src/Validator.cs ===
            ```csharp
            public static class Validator { }
            ```
            === END FILE ===
            === FILE: ./.gitignore ===
            bin/
            === END FILE ===
            === DELETE: src/OldHelper.cs ===
            """;
        var p = CodeEdits.Parse(reply);
        Assert.Empty(p.Problems);
        Assert.Equal("I added a validator and removed the old helper.", p.Notes);
        Assert.Equal("public static class Validator { }\n", p.Edits.Single(e => e.Path == "src/Validator.cs").Content);
        Assert.Equal("bin/\n", p.Edits.Single(e => e.Path == ".gitignore").Content); // dot-file name kept
        Assert.True(p.Edits.Single(e => e.Path == "src/OldHelper.cs").IsDelete);
    }

    [Fact]
    public void Reports_missing_end_and_placeholders()
    {
        var current = new Dictionary<string, string?> { ["a.cs"] = "class A { void X() {} void Y() {} }" };
        var p = CodeEdits.Parse("=== FILE: a.cs ===\nclass A {\n  // ... existing code ...\n}\n=== FILE: b.cs ===\nclass B {}\n", current);
        Assert.Contains(p.Problems, x => x.StartsWith("a.cs:") && x.Contains("placeholder"));
        Assert.Contains(p.Problems, x => x.StartsWith("a.cs:") && x.Contains("END FILE"));
        Assert.Contains(p.Problems, x => x.StartsWith("b.cs:") && x.Contains("cut off"));
    }

    [Fact]
    public void Single_fenced_block_is_accepted_for_a_single_target()
    {
        var p = CodeEdits.Parse("Here:\n```python\nprint('hi')\n```", new Dictionary<string, string?> { ["main.py"] = "print('x')" });
        Assert.Equal("print('hi')\n", Assert.Single(p.Edits).Content);
    }

    [Fact]
    public void Apply_refuses_paths_outside_the_project_and_into_build_output()
    {
        var (applied, errors) = CodeEdits.Apply(_tmp.Path,
        [
            new FileEdit("ok/file.txt", "fine\n"),
            new FileEdit("../escape.txt", "no\n"),
            new FileEdit("C:/Windows/evil.txt", "no\n"),
            new FileEdit("bin/Debug/x.dll", "no\n"),
            new FileEdit("node_modules/pkg/index.js", "no\n"),
        ], 10_000);
        Assert.Equal(["ok/file.txt"], applied);
        Assert.Equal(4, errors.Count);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_tmp.Path)!, "escape.txt")));
    }
}

public sealed class ProjectFilesTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    private void Write(string root, string rel, string text)
    {
        var p = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    [Fact]
    public void Copy_and_compare_skip_build_output_and_find_changes()
    {
        var src = Path.Combine(_tmp.Path, "src");
        Write(src, "App/Program.cs", "class P {}");
        Write(src, "App/bin/Debug/App.dll", "binary");
        Write(src, "web/node_modules/x/index.js", "x");
        Write(src, "README.md", "hi");
        var base1 = Path.Combine(_tmp.Path, "base");
        var work = Path.Combine(_tmp.Path, "work");
        ProjectFiles.CopyProject(src, base1, 1_000_000);
        ProjectFiles.CopyProject(src, work, 1_000_000);
        Assert.Equal(["App/Program.cs", "README.md"], ProjectFiles.Enumerate(base1).OrderBy(x => x).ToArray());

        Write(work, "App/Program.cs", "class P { int x; }");
        Write(work, "App/New.cs", "class N {}");
        File.Delete(Path.Combine(work, "README.md"));
        var changes = ProjectFiles.Compare(base1, work);
        Assert.Contains(changes, c => c.Path == "App/Program.cs" && c.Kind == FileChangeKind.Modified);
        Assert.Contains(changes, c => c.Path == "App/New.cs" && c.Kind == FileChangeKind.Added);
        Assert.Contains(changes, c => c.Path == "README.md" && c.Kind == FileChangeKind.Deleted);
        Assert.Equal(3, changes.Count);
    }

    [Fact]
    public void Copy_refuses_oversized_projects()
    {
        var src = Path.Combine(_tmp.Path, "big");
        Write(src, "a.txt", new string('x', 2000));
        Assert.Throws<ToolException>(() => ProjectFiles.CopyProject(src, Path.Combine(_tmp.Path, "out"), 1000));
    }
}

public sealed class CodeIndexerTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    private void Write(string rel, string text)
    {
        var p = Path.Combine(_tmp.Path, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    [Fact]
    public void Maps_csharp_python_and_typescript()
    {
        Write("Shop.slnx", "<Solution />");
        Write("src/Shop.Api/Shop.Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        Write("src/Shop.Api/OrdersController.cs", """
            namespace Shop.Api;
            [Route("api/orders")]
            public class OrdersController
            {
                public OrdersController(IOrders o) { }
                [HttpGet("{id}")]
                public Order Get(int id) => null!;
                public decimal Discount(Order o, decimal rate) => 0;
            }
            public record Order(int Id);
            """);
        Write("src/Shop.Api/Program.cs", "var app = WebApplication.Create();\napp.MapGet(\"/health\", () => \"ok\");\n");
        Write("tests/Shop.Tests/Shop.Tests.csproj", "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
        Write("tools/report.py", "class Report:\n    def render(self):\n        pass\n\ndef main():\n    pass\n");
        Write("web/src/cart.ts", "export function total(items: Item[]) { return 0; }\nexport const add = (a: number) => a;\nexport interface Item { price: number }\n");

        var index = new CodeIndexer().Index(_tmp.Path);

        Assert.Equal("dotnet", index.Kind);
        Assert.Contains(index.Symbols, s => s is { Kind: "class", Name: "OrdersController", Container: "Shop.Api", Line: 3 });
        Assert.Contains(index.Symbols, s => s is { Kind: "route", Name: "api/orders" });
        Assert.Contains(index.Symbols, s => s is { Kind: "route", Name: "GET {id}", Container: "OrdersController" });
        Assert.Contains(index.Symbols, s => s is { Kind: "method", Name: "Discount(Order, decimal)", Container: "OrdersController" });
        Assert.Contains(index.Symbols, s => s is { Kind: "record", Name: "Order" });
        Assert.Contains(index.Symbols, s => s is { Kind: "route", Name: "GET /health" });
        Assert.Contains(index.Symbols, s => s is { Kind: "method", Name: "render", Container: "Report" });
        Assert.Contains(index.Symbols, s => s is { Kind: "function", Name: "main", Path: "tools/report.py" });
        Assert.Contains(index.Symbols, s => s is { Name: "total", Path: "web/src/cart.ts" });
        Assert.Contains(index.Symbols, s => s is { Name: "add", Path: "web/src/cart.ts" });
        Assert.Equal(["tests/Shop.Tests/Shop.Tests.csproj"], index.TestProjects);

        var ranked = CodeContext.Rank(index, "change the order discount rate");
        Assert.Equal("src/Shop.Api/OrdersController.cs", ranked[0]);

        var plan = BuildProfile.For(index, null);
        Assert.Equal(["dotnet restore Shop.slnx", "dotnet build Shop.slnx --no-restore -nologo -v q -clp:NoSummary;ErrorsOnly", "dotnet test Shop.slnx --no-build -nologo -v q"],
            plan.Commands.Select(c => c.ToString()).ToArray());
        Assert.Equal(BuildPhase.Restore, plan.Commands[0].Phase);
    }

    [Fact]
    public void Build_profiles_for_other_kinds_and_user_commands()
    {
        Write("package.json", "{}");
        var node = BuildProfile.For(new CodeIndexer().Index(_tmp.Path), null);
        Assert.Equal("node", node.ImageKey);
        Assert.Equal(BuildPhase.Restore, node.Commands[0].Phase);

        var custom = BuildProfile.For(new CodeIndexer().Index(_tmp.Path), "npm ci\n# comment\nnpx vitest run \"src/a b.test.ts\"");
        Assert.Equal(2, custom.Commands.Count);
        Assert.Equal(BuildPhase.Restore, custom.Commands[0].Phase);
        Assert.Equal(["npx", "vitest", "run", "src/a b.test.ts"], custom.Commands[1].Argv);
        Assert.Equal(BuildPhase.Test, custom.Commands[1].Phase);
    }

    [Fact]
    public void Error_locations_in_logs_map_to_project_files()
    {
        Write("src/App/Calc.cs", "class C {}");
        Write("tests/test_calc.py", "def test(): pass");
        var index = new CodeIndexer().Index(_tmp.Path);
        var log = "/work/src/App/Calc.cs(3,5): error CS1002: ; expected\n  File \"/work/tests/test_calc.py\", line 4, in test\n";
        Assert.Equal(["src/App/Calc.cs", "tests/test_calc.py"], CodeContext.FilesInLog(log, "/work", index));
    }
}

public class SandboxTests
{
    private static readonly SandboxRequest Req = new("/data/code-jobs/x/work", "dotnet", ["dotnet", "build"], false, new Dictionary<string, string> { ["HOME"] = "/tmp" });

    [Fact]
    public void Docker_run_is_locked_down()
    {
        var args = DockerSandbox.BuildArgs(new SandboxOptions(), "jarvis-sbx-1", "mcr.microsoft.com/dotnet/sdk:10.0", "/data/code-jobs/x/work", Req);
        var joined = string.Join(' ', args);
        Assert.Contains("--network none", joined);
        Assert.Contains("--read-only", args);
        Assert.Contains("--cap-drop ALL", joined);
        Assert.Contains("--security-opt no-new-privileges", joined);
        Assert.Contains("--memory 2048m", joined);
        Assert.Contains("--pids-limit 512", joined);
        Assert.Contains("-v /data/code-jobs/x/work:/work:rw", joined);
        Assert.EndsWith("mcr.microsoft.com/dotnet/sdk:10.0 dotnet build", joined);
        Assert.DoesNotContain("docker.sock", joined);

        var restore = DockerSandbox.BuildArgs(new SandboxOptions(), "n", "img", "/w", Req with { Network = true });
        Assert.Contains("--network bridge", string.Join(' ', restore));
    }

    [Fact]
    public void Host_path_map_translates_bind_mounts() =>
        Assert.Equal("/srv/jarvis/data/code-jobs/x/work", DockerSandbox.MapHostPath("/app/data/code-jobs/x/work", "/app/data=/srv/jarvis/data"));

    [Theory]
    [InlineData(new[] { "dotnet", "build" }, true)]
    [InlineData(new[] { "dotnet", "test", "x.sln" }, true)]
    [InlineData(new[] { "npm", "test" }, true)]
    [InlineData(new[] { "python", "-m", "pytest" }, true)]
    [InlineData(new[] { "python", "-c", "import os" }, false)]
    [InlineData(new[] { "python", "-m", "http.server" }, false)]
    [InlineData(new[] { "C:\\tools\\dotnet.exe", "build" }, false)]
    [InlineData(new[] { "./dotnet", "build" }, false)]
    [InlineData(new[] { "dotnet", "run" }, false)]
    [InlineData(new[] { "bash", "-c", "rm -rf /" }, false)]
    [InlineData(new[] { "npx", "anything" }, false)]
    public void Local_mode_only_allows_build_tools(string[] argv, bool allowed) =>
        Assert.Equal(allowed, LocalSandbox.Refusal(argv) is null);

    [Fact]
    public async Task Local_processes_do_not_inherit_secrets()
    {
        Environment.SetEnvironmentVariable("JARVIS_TEST_API_KEY", "super-secret");
        Environment.SetEnvironmentVariable("JARVIS_TEST_PLAIN", "visible");
        try
        {
            var r = await ProcessRunner.RunAsync("dotnet", ["--version"], null, null, TimeSpan.FromSeconds(60), null, default, scrubSecrets: true);
            Assert.True(r.Success, r.Output);

            var env = await ProcessRunner.RunAsync(OperatingSystem.IsWindows() ? "cmd" : "env", OperatingSystem.IsWindows() ? ["/c", "set"] : [],
                null, null, TimeSpan.FromSeconds(30), null, default, scrubSecrets: true);
            Assert.DoesNotContain("super-secret", env.Output);
            Assert.Contains("visible", env.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("JARVIS_TEST_API_KEY", null);
            Environment.SetEnvironmentVariable("JARVIS_TEST_PLAIN", null);
        }
    }

    [Fact]
    public async Task Timeouts_stop_the_process()
    {
        var r = await ProcessRunner.RunAsync("python", ["-c", "import time; print('start', flush=True); time.sleep(30)"], null, null, TimeSpan.FromMilliseconds(1500), null, default);
        Assert.True(r.TimedOut);
        Assert.False(r.Success);
        Assert.True(r.Duration < TimeSpan.FromSeconds(15), r.Duration.ToString());
        Assert.Contains("time limit", r.Output);
    }
}

public sealed class TemplateTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    [Theory]
    [InlineData("shop api", "dotnet", "ShopApi")]
    [InlineData("shop api", "python", "shop_api")]
    [InlineData("Shop API!", "node", "shop-api")]
    [InlineData("2fast", "dotnet", "App2fast")]
    [InlineData("../../etc", "dotnet", "Etc")]
    public void Project_names_are_sanitised(string raw, string kind, string expected) =>
        Assert.Equal(expected, ProjectTemplates.ProjectName(raw, kind));

    [Theory]
    [InlineData("django", "manage.py", "django")]
    [InlineData("react", "package.json", "node")]
    [InlineData("python", "tests/test_core.py", "python")]
    public void Built_in_templates_write_a_detectable_project(string id, string marker, string kind)
    {
        var t = ProjectTemplates.Get(id)!;
        ProjectTemplates.WriteFiles(_tmp.Path, t.Files!(ProjectTemplates.ProjectName("demo app", t.Kind)));
        Assert.True(File.Exists(Path.Combine(_tmp.Path, marker)));
        Assert.Equal(kind, new CodeIndexer().Index(_tmp.Path).Kind);
        Assert.DoesNotContain(ProjectFiles.Enumerate(_tmp.Path), f => File.ReadAllText(Path.Combine(_tmp.Path, f)).StartsWith("    ")); // indentation stripped
    }

    [Fact]
    public async Task Python_template_compiles_and_its_test_passes()
    {
        var t = ProjectTemplates.Get("python")!;
        ProjectTemplates.WriteFiles(_tmp.Path, t.Files!("demo_app"));
        var compile = await ProcessRunner.RunAsync("python", ["-m", "compileall", "-q", "."], _tmp.Path, null, TimeSpan.FromSeconds(60), null, default);
        Assert.True(compile.Success, compile.Output);
        var test = await ProcessRunner.RunAsync("python", ["-c", "from demo_app.core import add; assert add(2, 3) == 5; print('ok')"], _tmp.Path, null, TimeSpan.FromSeconds(60), null, default);
        Assert.Contains("ok", test.Output);
    }
}
