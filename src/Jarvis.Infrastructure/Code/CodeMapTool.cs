using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;

namespace Jarvis.Infrastructure.Code;

/// <summary>FR-E1 for the planner: the map of a code project (files, classes, methods, routes).</summary>
public sealed class CodeMapTool(WorkspaceGuard guard, CodeIndexer indexer) : ITool
{
    public string Name => "code_map";
    public string Description => "Map a code project: project type, file tree, and its classes, methods, functions and HTTP routes with line numbers.";
    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Project folder." },
            ["maxChars"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum characters (default 15000)." },
        },
        ["required"] = new JsonArray("path"),
        ["additionalProperties"] = false,
    };
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Map the code in {guard.Display(guard.Resolve(input.Required("path")))}");

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var root = guard.Resolve(input.Required("path"));
        if (!Directory.Exists(root)) throw new ToolException($"Folder not found: {guard.Display(root)}");
        var max = input.Int("maxChars", 15_000, 1000, 100_000);
        var index = indexer.Index(root);
        var text = $"{index.Describe()}\n\nFiles:\n{CodeIndexer.Tree(index, 200)}\nCode map:\n{CodeIndexer.Outline(index, max)}";
        return Task.FromResult(ToolResult.Ok(ToolInput.Truncate(text, max), untrusted: true));
    }
}

/// <summary>SEC-8: one switch that stops every running task and code job.</summary>
public sealed class KillSwitch(TaskService tasks, CodeJobService code, Teams.TeamService? teams = null)
{
    /// <summary>Team runs are cancelled first so they do not start new items while their tasks are being stopped.</summary>
    public async Task<(int Tasks, int CodeJobs)> StopAllAsync(string userId, CancellationToken ct = default)
    {
        var teamRuns = teams is null ? 0 : await teams.StopAllAsync(userId, ct);
        return (await tasks.StopAllAsync(userId, ct) + teamRuns, await code.StopAllAsync(userId, ct));
    }
}
