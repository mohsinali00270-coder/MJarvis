using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>Code model stand-in: replies are taken in order; every request is recorded.</summary>
internal sealed class ScriptedCoder : IModelRouter
{
    public ConcurrentQueue<string> Replies { get; } = new();
    public ConcurrentQueue<LlmRequest> Requests { get; } = new();

    public IAsyncEnumerable<RoutedChunk> StreamAsync(LlmRequest request, CancellationToken ct = default)
    {
        Requests.Enqueue(request);
        return Text(Replies.TryDequeue(out var r) ? r : "{}");
    }

    private static async IAsyncEnumerable<RoutedChunk> Text(string text)
    {
        await Task.Yield();
        yield return new RoutedChunk("fake", "coder", new LlmChunk(text));
        yield return new RoutedChunk("fake", "coder", new LlmChunk("", true, 1, 1));
    }
}

/// <summary>Scripted sandbox: build results come from a queue; every command is recorded.</summary>
internal sealed class FakeSandbox : ISandbox
{
    public bool Available { get; set; } = true;
    public ConcurrentQueue<SandboxResult> BuildResults { get; } = new();
    public ConcurrentQueue<SandboxRequest> Calls { get; } = new();

    public Task<SandboxStatus> CheckAsync(CancellationToken ct = default) =>
        Task.FromResult(new SandboxStatus(Available, "fake", Available ? "fake sandbox" : "Docker is not installed."));

    public Task<SandboxResult> RunAsync(SandboxRequest request, CancellationToken ct = default)
    {
        Calls.Enqueue(request);
        if (request.Argv.Count > 1 && request.Argv[1] is "restore" or "new" or "sln" or "add")
        {
            if (request.Argv[1] == "new") File.WriteAllText(Path.Combine(request.WorkDir, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            return Task.FromResult(new SandboxResult(0, "ok", false, TimeSpan.FromMilliseconds(5)));
        }
        return Task.FromResult(BuildResults.TryDequeue(out var r) ? r : new SandboxResult(0, "Build succeeded.", false, TimeSpan.FromMilliseconds(5)));
    }
}

internal sealed class RecordingCodeQueue : ICodeJobQueue
{
    public ConcurrentQueue<Guid> Items { get; } = new();
    public void Enqueue(Guid jobId) => Items.Enqueue(jobId);
    public bool Cancel(Guid jobId) => false;
}

internal sealed class CodeHarness : IAsyncDisposable
{
    public const string User = "u1";
    private readonly TempDir _tmp = new();
    public ServiceProvider Services { get; }
    public ScriptedCoder Coder { get; } = new();
    public FakeSandbox Sandbox { get; } = new();
    public RecordingCodeQueue Queue { get; } = new();
    public CodeJobService Code => Services.GetRequiredService<CodeJobService>();
    public CodeJobRunner Runner => Services.GetRequiredService<CodeJobRunner>();
    public string Project { get; }

    private CodeHarness()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Sqlite",
            ["ConnectionStrings:Jarvis"] = $"Data Source={Path.Combine(_tmp.Path, "test.db")}",
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddJarvisInfrastructure(config, Path.Combine(_tmp.Path, "data"));
        services.AddSingleton<IModelRouter>(Coder);
        services.AddSingleton<ISandbox>(Sandbox);
        services.AddSingleton<ICodeJobQueue>(Queue);
        Services = services.BuildServiceProvider();
        Project = Path.Combine(Services.GetRequiredService<WorkspaceGuard>().Workspace, "projects", "calc");
    }

    public static async Task<CodeHarness> CreateAsync()
    {
        var h = new CodeHarness();
        await h.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
        await using var db = await h.Services.GetRequiredService<IDbContextFactory<JarvisDbContext>>().CreateDbContextAsync();
        db.Users.Add(new AppUser { Id = User, UserName = "owner@x" });
        await db.SaveChangesAsync();
        h.Write("Calc.slnx", "<Solution />");
        h.Write("src/Calc/Calc.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        h.Write("src/Calc/Calculator.cs", "namespace Calc;\npublic static class Calculator\n{\n    public static int Add(int a, int b) => a + b;\n}\n");
        h.Write("README.md", "# Calc\n");
        return h;
    }

    public void Write(string rel, string text)
    {
        var p = Path.Combine(Project, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    public string Read(string rel) => File.ReadAllText(Path.Combine(Project, rel));

    public async Task<CodeJobDto> RunAsync(Guid jobId)
    {
        while (Queue.Items.TryDequeue(out var id)) await Runner.RunAsync(id, default);
        return (await Code.GetAsync(User, jobId))!;
    }

    public const string Plan = """{"title":"Add Subtract","summary":"Add Subtract to Calculator.","files":[{"path":"src/Calc/Calculator.cs","action":"modify","why":"new method"}],"read":[]}""";

    public const string Broken = """
        Added Subtract.
        === FILE: src/Calc/Calculator.cs ===
        namespace Calc;
        public static class Calculator
        {
            public static int Add(int a, int b) => a + b;
            public static int Subtract(int a, int b) => a - b
        }
        === END FILE ===
        """;

    public const string Fixed = """
        Fixed the missing semicolon.
        === FILE: src/Calc/Calculator.cs ===
        namespace Calc;
        public static class Calculator
        {
            public static int Add(int a, int b) => a + b;
            public static int Subtract(int a, int b) => a - b;
        }
        === END FILE ===
        === FILE: tests/CalcTests/CalculatorTests.cs ===
        public class CalculatorTests { }
        === END FILE ===
        """;

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _tmp.Dispose();
    }
}

public class CodeJobTests
{
    [Fact]
    public async Task Agent_loop_plans_generates_fixes_build_errors_and_stops_for_review()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        h.Coder.Replies.Enqueue(CodeHarness.Broken);
        h.Coder.Replies.Enqueue(CodeHarness.Fixed);
        h.Sandbox.BuildResults.Enqueue(new SandboxResult(1, "/work/src/Calc/Calculator.cs(5,57): error CS1002: ; expected", false, TimeSpan.FromSeconds(1)));

        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("Add a Subtract method", ProjectPath: h.Project), privateMode: false);
        var done = await h.RunAsync(job.Id);

        Assert.Equal("Review", done.Status);
        Assert.True(done.BuildPassed);
        Assert.Equal(2, done.Iteration);
        Assert.Equal("Add Subtract", done.Title);
        Assert.Contains(done.Files, f => f is { Path: "src/Calc/Calculator.cs", Change: "Modified", LinesAdded: 1 });
        Assert.Contains(done.Files, f => f is { Path: "tests/CalcTests/CalculatorTests.cs", Change: "Added" });
        Assert.Equal(2, done.Files.Count);
        Assert.Contains(await h.Code.LogsAsync(CodeHarness.User, job.Id), l => l.Text.StartsWith("Ready for review: 2 changed file(s)"));

        // The fix prompt carried the compiler error and the current file.
        var fix = h.Coder.Requests.ElementAt(2).Messages[^1].Content;
        Assert.Contains("error CS1002", fix);
        Assert.Contains("=> a - b\n", fix);
        Assert.Equal(LlmTaskType.Code, h.Coder.Requests.First().TaskType);

        // Restore ran once (with network), builds without.
        var calls = h.Sandbox.Calls.ToList();
        Assert.Single(calls, c => c.Argv[1] == "restore");
        Assert.True(calls.Single(c => c.Argv[1] == "restore").Network);
        Assert.All(calls.Where(c => c.Argv[1] != "restore"), c => Assert.False(c.Network));

        // Nothing touched the real project yet.
        Assert.DoesNotContain("Subtract", h.Read("src/Calc/Calculator.cs"));
        var diff = await h.Code.DiffAsync(CodeHarness.User, job.Id, done.Files.First(f => f.Path.EndsWith("Calculator.cs")).Id);
        Assert.Contains("+    public static int Subtract(int a, int b) => a - b;", diff!.Unified);
    }

    [Fact]
    public async Task Stops_after_max_iterations_and_still_offers_the_diff()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        for (var i = 0; i < 6; i++) h.Coder.Replies.Enqueue(CodeHarness.Broken);
        for (var i = 0; i < 6; i++) h.Sandbox.BuildResults.Enqueue(new SandboxResult(1, "error CS1002", false, TimeSpan.Zero));

        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("Add Subtract", ProjectPath: h.Project), false);
        var done = await h.RunAsync(job.Id);

        Assert.Equal("Review", done.Status);
        Assert.False(done.BuildPassed);
        Assert.Equal(5, done.Iteration); // FR-G5: at most 5 tries
        Assert.Equal(1 + 1 + 4, h.Coder.Requests.Count); // plan + generate + 4 fixes
    }

    [Fact]
    public async Task Apply_writes_only_accepted_files_backs_up_and_detects_conflicts()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        h.Coder.Replies.Enqueue(CodeHarness.Fixed);
        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("Add Subtract", ProjectPath: h.Project), false);
        var done = await h.RunAsync(job.Id);
        var calc = done.Files.Single(f => f.Path == "src/Calc/Calculator.cs");
        var test = done.Files.Single(f => f.Path.EndsWith("CalculatorTests.cs"));

        await Assert.ThrowsAsync<ToolException>(() => h.Code.ApplyAsync(CodeHarness.User, job.Id)); // nothing accepted yet
        Assert.True(await h.Code.DecideAsync(CodeHarness.User, job.Id, calc.Id, FileDecision.Accepted));
        Assert.True(await h.Code.DecideAsync(CodeHarness.User, job.Id, test.Id, FileDecision.Rejected));

        // Someone edits the project meanwhile → conflict.
        h.Write("src/Calc/Calculator.cs", "// changed by hand\n");
        var conflict = await h.Code.ApplyAsync(CodeHarness.User, job.Id);
        Assert.False(conflict.Applied);
        Assert.Equal(["src/Calc/Calculator.cs"], conflict.Conflicts);
        Assert.Equal("// changed by hand\n", h.Read("src/Calc/Calculator.cs"));

        var forced = await h.Code.ApplyAsync(CodeHarness.User, job.Id, force: true);
        Assert.True(forced.Applied);
        Assert.Contains("Subtract", h.Read("src/Calc/Calculator.cs"));
        Assert.False(File.Exists(Path.Combine(h.Project, "tests/CalcTests/CalculatorTests.cs"))); // rejected
        Assert.Equal("// changed by hand\n", File.ReadAllText(Path.Combine(forced.BackupFolder!, "src/Calc/Calculator.cs")));
        Assert.Equal("Applied", (await h.Code.GetAsync(CodeHarness.User, job.Id))!.Status);
    }

    [Fact]
    public async Task User_edit_revise_and_rebuild()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        h.Coder.Replies.Enqueue(CodeHarness.Fixed);
        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("Add Subtract", ProjectPath: h.Project), false);
        var done = await h.RunAsync(job.Id);
        var calc = done.Files.Single(f => f.Path == "src/Calc/Calculator.cs");

        Assert.True(await h.Code.EditFileAsync(CodeHarness.User, job.Id, calc.Id, "namespace Calc;\npublic static class Calculator { }\n"));
        var edited = (await h.Code.GetAsync(CodeHarness.User, job.Id))!;
        Assert.Null(edited.BuildPassed);
        Assert.True(edited.Files.Single(f => f.Id == calc.Id) is { EditedByUser: true, Decision: "Accepted" });

        Assert.True(await h.Code.RebuildAsync(CodeHarness.User, job.Id));
        var rebuilt = await h.RunAsync(job.Id);
        Assert.True(rebuilt.BuildPassed);
        Assert.Equal(2, h.Coder.Requests.Count); // rebuild makes no model calls (only plan + generate before)
        Assert.True(rebuilt.Files.Single(f => f.Path == calc.Path).EditedByUser); // decision kept

        h.Coder.Replies.Enqueue("""
            Renamed.
            === FILE: src/Calc/Calculator.cs ===
            namespace Calc;
            public static class Calculator { public static int Minus(int a, int b) => a - b; }
            === END FILE ===
            """);
        Assert.True(await h.Code.ReviseAsync(CodeHarness.User, job.Id, "Call it Minus"));
        var revised = await h.RunAsync(job.Id);
        Assert.Equal("Review", revised.Status);
        Assert.Contains("Call it Minus", h.Coder.Requests.Last().Messages[^1].Content);
        var diff = await h.Code.DiffAsync(CodeHarness.User, job.Id, revised.Files.Single(f => f.Path == calc.Path).Id);
        Assert.Contains("Minus", diff!.Unified);
    }

    [Fact]
    public async Task Incomplete_files_are_requested_again()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        h.Coder.Replies.Enqueue("=== FILE: src/Calc/Calculator.cs ===\nnamespace Calc;\n// ... existing code ...\n=== END FILE ===\n");
        h.Coder.Replies.Enqueue(CodeHarness.Fixed);
        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("Add Subtract", ProjectPath: h.Project), false);
        var done = await h.RunAsync(job.Id);

        Assert.Contains("placeholder", h.Coder.Requests.ElementAt(2).Messages[^1].Content);
        Assert.Contains("Subtract(int a, int b) => a - b;", (await h.Code.DiffAsync(CodeHarness.User, job.Id, done.Files.Single(f => f.Path.EndsWith("Calculator.cs")).Id))!.NewText);
    }

    [Fact]
    public async Task Without_a_sandbox_the_diff_is_offered_unbuilt()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Sandbox.Available = false;
        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        h.Coder.Replies.Enqueue(CodeHarness.Fixed);
        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("Add Subtract", ProjectPath: h.Project), false);
        var done = await h.RunAsync(job.Id);

        Assert.Equal("Review", done.Status);
        Assert.Null(done.BuildPassed);
        Assert.Contains("Docker is not installed", done.SandboxNote);
        Assert.Empty(h.Sandbox.Calls);
    }

    [Fact]
    public async Task New_projects_from_templates()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Coder.Replies.Enqueue("""{"title":"Django health","summary":"Template only","files":[],"read":[]}""");
        h.Coder.Replies.Enqueue("=== FILE: README.md ===\n# Shop\n=== END FILE ===\n");
        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("", NewProjectName: "my shop", Template: "django"), false);
        Assert.True(job.IsNewProject);
        var done = await h.RunAsync(job.Id);

        Assert.Equal("Review", done.Status);
        Assert.Equal("django", done.ProjectKind);
        Assert.Contains(done.Files, f => f is { Path: "manage.py", Change: "Added" });
        Assert.Contains(done.Files, f => f.Path == "my_shop/settings.py");
        Assert.Contains(h.Sandbox.Calls, c => c.Argv.SequenceEqual(new[] { "python", "manage.py", "test", "--noinput" }));

        await h.Code.DecideAsync(CodeHarness.User, job.Id, null, FileDecision.Accepted);
        var applied = await h.Code.ApplyAsync(CodeHarness.User, job.Id);
        Assert.True(applied.Applied);
        Assert.True(File.Exists(Path.Combine(done.ProjectPath, "manage.py")));

        // .NET templates run "dotnet new" in the sandbox.
        h.Coder.Replies.Enqueue("{}");
        h.Coder.Replies.Enqueue("=== FILE: Program.cs ===\nSystem.Console.WriteLine(1);\n=== END FILE ===\n");
        var api = await h.RunAsync((await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("", NewProjectName: "inventory", Template: "console"), false)).Id);
        Assert.Contains(h.Sandbox.Calls, c => c.Argv.Take(3).SequenceEqual(new[] { "dotnet", "new", "console" }) && !c.Network);
        Assert.Equal("Review", api.Status);

        await Assert.ThrowsAsync<ToolException>(() => h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("", NewProjectName: "my shop", Template: "django"), false));
    }

    [Fact]
    public async Task Projects_must_be_inside_allowed_folders_and_jobs_are_private()
    {
        await using var h = await CodeHarness.CreateAsync();
        await Assert.ThrowsAsync<ToolException>(() => h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("x", ProjectPath: Path.GetTempPath()), false));
        Assert.Throws<ToolException>(() => h.Code.ReadFile(h.Project, "../../../secrets.txt"));

        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        h.Coder.Replies.Enqueue(CodeHarness.Fixed);
        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("x", ProjectPath: h.Project), false);
        await h.RunAsync(job.Id);
        Assert.Null(await h.Code.GetAsync("intruder", job.Id));
        Assert.False(await h.Code.DecideAsync("intruder", job.Id, null, FileDecision.Accepted));
        await Assert.ThrowsAsync<ToolException>(() => h.Code.ApplyAsync("intruder", job.Id));
        Assert.Null(await h.Code.ZipAsync("intruder", job.Id));
    }

    [Fact]
    public async Task Zip_export_and_safe_zip_import()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        h.Coder.Replies.Enqueue(CodeHarness.Fixed);
        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("x", ProjectPath: h.Project), false);
        await h.RunAsync(job.Id);

        var zip = (await h.Code.ZipAsync(CodeHarness.User, job.Id))!.Value;
        using (var archive = ZipFile.OpenRead(zip.Path))
        {
            Assert.Contains(archive.Entries, e => e.FullName == "src/Calc/Calculator.cs");
            Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains(".jarvis"));
        }

        // Import strips the top folder, keeps files, refuses zip slip.
        var good = new MemoryStream();
        using (var a = new ZipArchive(good, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(a.CreateEntry("repo-main/app.py").Open())) w.Write("print(1)");
            using (var w = new StreamWriter(a.CreateEntry("repo-main/node_modules/x.js").Open())) w.Write("x");
        }
        good.Position = 0;
        var imported = await h.Code.ImportZipAsync(CodeHarness.User, "repo", good);
        Assert.True(File.Exists(Path.Combine(imported.Path, "app.py")));
        Assert.False(Directory.Exists(Path.Combine(imported.Path, "node_modules")));

        var evil = new MemoryStream();
        using (var a = new ZipArchive(evil, ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(a.CreateEntry("../../outside.txt").Open())) w.Write("pwned");
        evil.Position = 0;
        await Assert.ThrowsAsync<ToolException>(() => h.Code.ImportZipAsync(CodeHarness.User, "evil", evil));
        Assert.False(Directory.Exists(Path.Combine(h.Code.ProjectsFolder, "evil")));
    }

    [Fact]
    public async Task Discard_and_kill_switch()
    {
        await using var h = await CodeHarness.CreateAsync();
        var queued = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("x", ProjectPath: h.Project), false);
        var (tasks, codeJobs) = await h.Services.GetRequiredService<KillSwitch>().StopAllAsync(CodeHarness.User);
        Assert.Equal((0, 1), (tasks, codeJobs));
        Assert.Equal("Cancelled", (await h.Code.GetAsync(CodeHarness.User, queued.Id))!.Status);

        h.Queue.Items.Clear();
        h.Coder.Replies.Enqueue(CodeHarness.Plan);
        h.Coder.Replies.Enqueue(CodeHarness.Fixed);
        var job = await h.Code.CreateJobAsync(CodeHarness.User, new NewCodeJob("x", ProjectPath: h.Project), false);
        await h.RunAsync(job.Id);
        var stagingRoot = h.Services.GetRequiredService<CodeStaging>().Root(job.Id);
        Assert.True(Directory.Exists(stagingRoot));
        Assert.True(await h.Code.DiscardAsync(CodeHarness.User, job.Id));
        Assert.False(Directory.Exists(stagingRoot));
        Assert.False(await h.Code.RebuildAsync(CodeHarness.User, job.Id));
    }

    [Fact]
    public async Task Ask_sends_line_numbered_code_for_citations_and_code_map_tool_works()
    {
        await using var h = await CodeHarness.CreateAsync();
        h.Coder.Replies.Enqueue("`src/Calc/Calculator.cs:4` adds the numbers.");
        var r = await h.Code.AskAsync(h.Project, "Where is addition done?", false);
        Assert.Contains("Calculator.cs:4", r.Text);
        var prompt = h.Coder.Requests.Single().Messages[^1].Content;
        Assert.Contains("4|     public static int Add(int a, int b) => a + b;", prompt);
        Assert.Contains("path:line", h.Coder.Requests.Single().Messages[0].Content);

        var tool = h.Services.GetServices<ITool>().Single(t => t.Name == "code_map");
        var map = await tool.ExecuteAsync(new System.Text.Json.Nodes.JsonObject { ["path"] = h.Project }, new ToolContext { UserId = CodeHarness.User }, default);
        Assert.Contains("class Calculator (L2)", map.Output);
        Assert.True(map.Untrusted);
    }
}
