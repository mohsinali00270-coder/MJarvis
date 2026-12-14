using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Agents;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Infrastructure.Teams;

/// <summary>
/// FR-O4 (A2A style): another agent exposed as a tool. The called agent runs as its own task, with its own tools and
/// approvals, but never above the caller's risk ceiling; untrusted input stays untrusted; calls nest at most 3 deep;
/// inside a team only team members can be called.
/// </summary>
public sealed class AskAgentTool(IServiceProvider services, IDbContextFactory<JarvisDbContext> dbFactory, TimeProvider time) : ITool
{
    public const int MaxDepth = 3;

    public string Name => "ask_agent";
    public string Description => "Ask another of your saved agents to do something and wait for its answer (it runs with its own tools and approvals).";
    public JsonObject InputSchema => S.Obj(["agent", "input"], ("agent", S.Str("The agent's exact name.")), ("input", S.Str("What to ask it to do.")));
    public RiskLevel Risk => RiskLevel.Low; // the called agent's own steps carry their own risk and approvals
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Ask the agent \"{input.Required("agent")}\": {input.Required("input")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var agents = services.GetRequiredService<AgentService>(); // resolved late: AgentService depends on the tool registry
        var taskService = services.GetRequiredService<TaskService>();
        var callee = await agents.FindByNameAsync(ctx.UserId, input.Required("agent"), ct) ?? throw new ToolException($"No agent named '{input.Str("agent")}'.");
        if (callee.Id == ctx.AgentId) throw new ToolException("An agent cannot call itself.");

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            if (ctx.TeamRunId is { } runId)
            {
                var members = TeamService.ReadMembers(await db.TeamRuns.Where(r => r.Id == runId).Select(r => r.MembersJson).FirstAsync(ct));
                if (members.All(m => m.AgentId != callee.Id)) throw new ToolException($"\"{callee.Spec.Name}\" is not a member of this team.");
            }
            var depth = 0;
            for (var id = ctx.TaskId; id is not null && depth <= MaxDepth; depth++)
                id = await db.Tasks.Where(t => t.Id == id).Select(t => t.ParentTaskId).FirstOrDefaultAsync(ct);
            if (depth >= MaxDepth) throw new ToolException($"Agents may call each other at most {MaxDepth} levels deep.");
        }

        var task = await agents.RunAsync(ctx.UserId, callee.Id, input.Required("input"), "agent", inputUntrusted: ctx.InputUntrusted,
            ct: ct, parentTaskId: ctx.TaskId, riskCap: ctx.RiskCeiling, teamRunId: ctx.TeamRunId);

        var deadline = time.GetUtcNow() + TimeSpan.FromMinutes(callee.Spec.Limits.TimeoutMinutes + 10);
        while (!task.IsFinished && time.GetUtcNow() < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), time, ct);
            task = await taskService.GetAsync(ctx.UserId, task.Id, ct) ?? throw new ToolException("The called agent's task disappeared.");
        }
        if (!task.IsFinished) return ToolResult.Fail($"\"{callee.Spec.Name}\" did not finish in time (task /tasks/{task.Id}; it may be waiting for your approval).");
        if (task.Status != nameof(JarvisTaskStatus.Done)) return ToolResult.Fail($"\"{callee.Spec.Name}\" did not finish: {task.Error}");
        await using var db2 = await dbFactory.CreateDbContextAsync(ct);
        var t = await db2.Tasks.AsNoTracking().Include(x => x.Steps).FirstAsync(x => x.Id == task.Id, ct);
        return ToolResult.Ok($"Answer from {callee.Spec.Name}:\n\n{task.ResultText}", untrusted: t.InputUntrusted || t.Steps.Any(s => s.Untrusted)) with { Tokens = t.TokensUsed };
    }
}
