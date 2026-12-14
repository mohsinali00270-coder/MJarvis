using System.Text.Json;
using Jarvis.Core.Entities;
using Jarvis.Infrastructure.Agents;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tasks;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Options;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Tasks;

public sealed record StepDto(Guid Id, int StepNo, string Title, string Tool, string InputJson, string? Output, string Status,
    int Attempts, string? Error, bool Untrusted, long DurationMs, RiskLevel? Risk);

public sealed record ApprovalDto(Guid Id, Guid TaskId, string TaskTitle, string Kind, int? StepNo, string Preview, DateTime CreatedAt);

public sealed record TaskDto(Guid Id, string Title, string Goal, string Status, string? Intent, string? ResultText, string? Error,
    Guid? ConversationId, int ReplanCount, DateTime CreatedAt, DateTime? StartedAt, DateTime? EndedAt,
    IReadOnlyList<StepDto> Steps, ApprovalDto? PendingApproval, PlanDraft? PendingPlan = null)
{
    public bool IsFinished => Status is nameof(JarvisTaskStatus.Done) or nameof(JarvisTaskStatus.Failed) or nameof(JarvisTaskStatus.Cancelled);
}

/// <summary>Runs a task as a saved agent (section 8).</summary>
public sealed record AgentRun(AgentProfile Agent, string TriggeredBy, bool InputUntrusted)
{
    public Guid? TeamRunId { get; init; }
    /// <summary>FR-O4: the calling agent's task, when one agent calls another.</summary>
    public Guid? ParentTaskId { get; init; }
    /// <summary>The caller's risk ceiling; the callee may not go above it.</summary>
    public RiskLevel? RiskCap { get; init; }
}

public sealed record TaskSummary(Guid Id, string Title, string Status, DateTime CreatedAt, int StepCount, int DoneCount, bool NeedsApproval);
public sealed record TaskLogDto(long Id, int? StepNo, string Level, string Text, DateTime CreatedAt);
public sealed record ToolCallDto(long Id, string Tool, string Agent, string InputJson, string? Output, bool Success, string? Error, long DurationMs, DateTime CreatedAt);

public sealed class TaskService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    Planner planner,
    IToolRegistry tools,
    ITaskQueue queue,
    TaskEvents events,
    IAuditLogger audit,
    IOptionsMonitor<TaskOptions> options,
    TimeProvider time,
    IAgentProfiles? agentProfiles = null)
{
    /// <summary>FR-C3: plan a goal and wait for the user to approve (or edit) the plan.</summary>
    public async Task<TaskDto> CreateFromGoalAsync(string userId, Guid? conversationId, string goal, Intent intent, UserSettings settings,
        IReadOnlyList<LlmMessage> recentConversation, CancellationToken ct = default, AgentRun? agentRun = null)
    {
        var agent = agentRun?.Agent;
        if (agent is not null && agentRun!.RiskCap is { } cap && cap < agent.RiskCeiling) agent = agent with { RiskCeiling = cap };
        // SEC-6: outside input is fenced as data for the planner.
        var plannerGoal = agentRun?.InputUntrusted == true ? TaskTemplates.Fence(goal, agentRun.TriggeredBy) : goal;
        var plan = await planner.CreateAsync(plannerGoal, intent, recentConversation, settings.PrivateMode, ct, agent);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = new JarvisTask
        {
            UserId = userId, Goal = goal, Title = plan.Title, Intent = intent.ToWire(), ConversationId = conversationId,
            Status = JarvisTaskStatus.WaitingForApproval, PrivateMode = settings.PrivateMode, PlanJson = JsonSerializer.Serialize(plan),
            AgentId = agent?.Id, InputUntrusted = agentRun?.InputUntrusted ?? false, TriggeredBy = agentRun?.TriggeredBy ?? (conversationId is null ? "api" : "chat"),
            TeamRunId = agentRun?.TeamRunId, ParentTaskId = agentRun?.ParentTaskId, RiskCap = agentRun?.RiskCap, TokensUsed = plan.Tokens,
        };
        if (agent is not null) task.Title = $"{agent.Name}: {plan.Title}";
        AddSteps(task, plan.Steps, 1);
        db.Tasks.Add(task);
        db.Approvals.Add(new Approval { TaskId = task.Id, Kind = ApprovalKind.Plan, Preview = $"Plan: {plan.Title} ({plan.Steps.Count} steps)" });
        db.TaskLogs.Add(new TaskLog { TaskId = task.Id, Level = TaskLogLevel.Info, Text = $"Planned {plan.Steps.Count} steps. Waiting for approval." });
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "task.planned", new { taskId = task.Id, steps = plan.Steps.Count, intent = task.Intent, agent = agent?.Name, task.TriggeredBy }, ct);
        events.Publish(task.Id, userId);

        // Agents may skip plan approval when every planned step is low risk; risky steps still stop for approval at run time.
        if (agent is { AutoApprovePlan: true } && plan.Steps.All(s => IsLowRisk(s)))
        {
            var errors = await ApprovePlanAsync(userId, task.Id, plan.Steps, ct, autoApproved: true);
            if (errors.Count > 0) await LogAsync(task.Id, TaskLogLevel.Warning, "Auto-approval refused: " + string.Join(" ", errors), ct);
        }
        return (await GetAsync(userId, task.Id, ct))!;
    }

    private bool IsLowRisk(PlanStepDraft s)
    {
        if (tools.Get(s.Tool) is not { } t) return false;
        var input = TaskTemplates.ParseObject(s.InputJson);
        try { return (input is null ? t.Risk : t.AssessRisk(input)) == RiskLevel.Low; }
        catch { return t.Risk == RiskLevel.Low; }
    }

    private async Task LogAsync(Guid taskId, TaskLogLevel level, string text, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.TaskLogs.Add(new TaskLog { TaskId = taskId, Level = level, Text = text });
        await db.SaveChangesAsync(ct);
    }

    public async Task<TaskDto?> GetAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.Tasks.AsNoTracking().Include(x => x.Steps).FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (t is null) return null;
        var pending = await db.Approvals.AsNoTracking().Where(a => a.TaskId == id && a.Decision == null)
            .OrderByDescending(a => a.CreatedAt).FirstOrDefaultAsync(ct);
        var steps = t.Steps.OrderBy(s => s.StepNo).ToList();
        PlanDraft? pendingPlan = null;
        if (pending?.Kind == ApprovalKind.Plan && t.PlanJson is { } pj)
        {
            try { pendingPlan = JsonSerializer.Deserialize<PlanDraft>(pj); }
            catch (JsonException) { }
        }
        return new TaskDto(t.Id, t.Title, t.Goal, t.Status.ToString(), t.Intent, t.ResultText, t.Error, t.ConversationId, t.ReplanCount,
            t.CreatedAt, t.StartedAt, t.EndedAt,
            steps.Select(ToDto).ToList(),
            pending is null ? null : ToDto(pending, t.Title, steps), pendingPlan);
    }

    public async Task<IReadOnlyList<TaskSummary>> ListAsync(string userId, string? status = null, int take = 100, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.Tasks.AsNoTracking().Where(t => t.UserId == userId);
        if (Enum.TryParse<JarvisTaskStatus>(status, true, out var st)) q = q.Where(t => t.Status == st);
        return await q.OrderByDescending(t => t.CreatedAt).Take(take)
            .Select(t => new TaskSummary(t.Id, t.Title, t.Status.ToString(), t.CreatedAt, t.Steps.Count,
                t.Steps.Count(s => s.Status == JarvisTaskStatus.Done), t.Status == JarvisTaskStatus.WaitingForApproval))
            .ToListAsync(ct);
    }

    /// <summary>The approvals queue (section 11, Tasks screen).</summary>
    public async Task<IReadOnlyList<ApprovalDto>> PendingApprovalsAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Approvals.AsNoTracking().Where(a => a.Decision == null)
            .Join(db.Tasks.Where(t => t.UserId == userId && t.Status == JarvisTaskStatus.WaitingForApproval), a => a.TaskId, t => t.Id, (a, t) => new { a, t.Title })
            .OrderBy(x => x.a.CreatedAt).ToListAsync(ct);
        var stepIds = rows.Where(r => r.a.TaskStepId != null).Select(r => r.a.TaskStepId!.Value).ToList();
        var stepNos = await db.TaskSteps.AsNoTracking().Where(s => stepIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.StepNo, ct);
        return rows.Select(r => new ApprovalDto(r.a.Id, r.a.TaskId, r.Title, r.a.Kind.ToString(),
            r.a.TaskStepId is { } sid && stepNos.TryGetValue(sid, out var no) ? no : null, r.a.Preview, r.a.CreatedAt)).ToList();
    }

    public async Task<IReadOnlyList<TaskLogDto>> GetLogsAsync(string userId, Guid taskId, long afterId = 0, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Tasks.AnyAsync(t => t.Id == taskId && t.UserId == userId, ct)) return [];
        return await db.TaskLogs.AsNoTracking().Where(l => l.TaskId == taskId && l.Id > afterId).OrderBy(l => l.Id).Take(1000)
            .Select(l => new TaskLogDto(l.Id, l.StepNo, l.Level.ToString(), l.Text, l.CreatedAt)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ToolCallDto>> GetToolCallsAsync(string userId, Guid taskId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Tasks.AnyAsync(t => t.Id == taskId && t.UserId == userId, ct)) return [];
        return await db.ToolCalls.AsNoTracking().Where(c => c.TaskId == taskId).OrderBy(c => c.Id)
            .Select(c => new ToolCallDto(c.Id, c.Tool, c.Agent, c.InputJson, c.Output, c.Success, c.Error, c.DurationMs, c.CreatedAt)).ToListAsync(ct);
    }

    /// <summary>
    /// Approves the pending plan, optionally with the user's edits (FR-C3). Replaces every unfinished step.
    /// Returns validation errors; an empty list means the task was queued.
    /// </summary>
    public async Task<IReadOnlyList<string>> ApprovePlanAsync(string userId, Guid taskId, IReadOnlyList<PlanStepDraft> steps, CancellationToken ct = default, bool autoApproved = false)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.Tasks.Include(t => t.Steps).FirstOrDefaultAsync(t => t.Id == taskId && t.UserId == userId, ct);
        if (task is null) return ["Task not found."];
        var approval = await db.Approvals.FirstOrDefaultAsync(a => a.TaskId == taskId && a.Kind == ApprovalKind.Plan && a.Decision == null, ct);
        if (approval is null || task.Status != JarvisTaskStatus.WaitingForApproval) return ["This task has no plan waiting for approval."];

        var doneCount = task.Steps.Count(s => s.Status == JarvisTaskStatus.Done);
        var agent = task.AgentId is { } aid && agentProfiles is not null ? await agentProfiles.GetAsync(aid, ct, task.TeamRunId) : null;
        if (agent is not null && task.RiskCap is { } cap && cap < agent.RiskCeiling) agent = agent with { RiskCeiling = cap };
        var errors = agent is null
            ? PlanValidator.Validate(steps, tools, options.CurrentValue.MaxSteps + doneCount, doneCount + 1)
            : planner.ValidateFor(steps, agent, doneCount + 1, extraSteps: doneCount);
        if (errors.Count > 0) return errors;

        foreach (var s in task.Steps.Where(s => s.Status != JarvisTaskStatus.Done).ToList())
        {
            db.TaskSteps.Remove(s);
            task.Steps.Remove(s);
        }
        // Explicit Add: steps with client-generated keys reached through a tracked parent would otherwise be treated as updates.
        db.TaskSteps.AddRange(AddSteps(task, steps, doneCount + 1));
        approval.Decision = "approved";
        approval.DecidedAt = Now();
        task.Status = JarvisTaskStatus.Queued;
        task.Error = null;
        db.TaskLogs.Add(new TaskLog { TaskId = task.Id, Level = TaskLogLevel.Info, Text = autoApproved ? $"Plan auto-approved ({steps.Count} low-risk steps; agent setting)." : $"Plan approved ({steps.Count} steps)." });
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "task.plan.approved", new { taskId, steps = steps.Count }, ct);
        events.Publish(taskId, userId);
        queue.Enqueue(taskId);
        return [];
    }

    /// <summary>FR-T2: approve or reject one high-risk step. Rejecting stops the task.</summary>
    public async Task<bool> DecideAsync(string userId, Guid approvalId, bool approve, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var approval = await db.Approvals.FirstOrDefaultAsync(a => a.Id == approvalId && a.Decision == null, ct);
        if (approval is null) return false;
        var task = await db.Tasks.Include(t => t.Steps).FirstOrDefaultAsync(t => t.Id == approval.TaskId && t.UserId == userId, ct);
        if (task is null) return false;

        if (approve && approval.Kind == ApprovalKind.Plan)
        {
            // Approve the plan as drafted (the editor in the UI calls ApprovePlanAsync with edits instead).
            var draft = task.PlanJson is { } pj ? JsonSerializer.Deserialize<PlanDraft>(pj) : null;
            var current = draft?.Steps ?? task.Steps.Where(s => s.Status != JarvisTaskStatus.Done).OrderBy(s => s.StepNo)
                .Select(s => new PlanStepDraft(s.Title, s.Tool, s.InputJson ?? "{}")).ToList();
            return (await ApprovePlanAsync(userId, task.Id, current, ct)).Count == 0;
        }

        approval.Decision = approve ? "approved" : "rejected";
        approval.DecidedAt = Now();
        var step = task.Steps.FirstOrDefault(s => s.Id == approval.TaskStepId);

        if (approve && step is not null)
        {
            step.Status = JarvisTaskStatus.Queued;
            task.Status = JarvisTaskStatus.Queued;
            db.TaskLogs.Add(new TaskLog { TaskId = task.Id, StepNo = step.StepNo, Level = TaskLogLevel.Info, Text = "Approved by you." });
        }
        else
        {
            if (step is not null) step.Status = JarvisTaskStatus.Cancelled;
            task.Status = JarvisTaskStatus.Cancelled;
            task.Error = step is null ? "You rejected the plan." : $"You rejected step {step.StepNo}.";
            task.EndedAt = Now();
            db.TaskLogs.Add(new TaskLog { TaskId = task.Id, StepNo = step?.StepNo, Level = TaskLogLevel.Warning, Text = task.Error });
            await TaskRunner.UpdateChatMessageAsync(db, task, $"Task cancelled: {task.Title}. {task.Error}");
        }
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, approve ? "approval.approved" : "approval.rejected",
            new { approvalId, taskId = task.Id, kind = approval.Kind.ToString(), step = step?.StepNo }, ct);
        events.Publish(task.Id, userId);
        if (task.Status == JarvisTaskStatus.Queued) queue.Enqueue(task.Id);
        return true;
    }

    public async Task<bool> CancelAsync(string userId, Guid taskId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.Tasks.Include(t => t.Steps).FirstOrDefaultAsync(t => t.Id == taskId && t.UserId == userId, ct);
        if (task is null) return false;
        if (queue.Cancel(taskId)) return true; // the runner records the cancellation
        if (task.Status is JarvisTaskStatus.Done or JarvisTaskStatus.Failed or JarvisTaskStatus.Cancelled) return false;

        foreach (var a in await db.Approvals.Where(a => a.TaskId == taskId && a.Decision == null).ToListAsync(ct))
        {
            a.Decision = "rejected";
            a.DecidedAt = Now();
        }
        foreach (var s in task.Steps.Where(s => s.Status != JarvisTaskStatus.Done)) s.Status = JarvisTaskStatus.Cancelled;
        task.Status = JarvisTaskStatus.Cancelled;
        task.Error = "Cancelled by you.";
        task.EndedAt = Now();
        db.TaskLogs.Add(new TaskLog { TaskId = taskId, Level = TaskLogLevel.Warning, Text = "Cancelled." });
        await TaskRunner.UpdateChatMessageAsync(db, task, $"Task cancelled: {task.Title}");
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "task.cancelled", new { taskId }, ct);
        events.Publish(taskId, userId);
        return true;
    }

    /// <summary>Section 12: every failure has a retry button. Resumes from the first unfinished step.</summary>
    public async Task<bool> RetryAsync(string userId, Guid taskId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.Tasks.Include(t => t.Steps).FirstOrDefaultAsync(t => t.Id == taskId && t.UserId == userId, ct);
        if (task is null || task.Status is not (JarvisTaskStatus.Failed or JarvisTaskStatus.Cancelled)) return false;
        foreach (var s in task.Steps.Where(s => s.Status != JarvisTaskStatus.Done))
        {
            s.Status = JarvisTaskStatus.Queued;
            s.Attempts = 0;
            s.Error = null;
        }
        task.Status = JarvisTaskStatus.Queued;
        task.Error = null;
        task.EndedAt = null;
        task.ResultText = null;
        db.TaskLogs.Add(new TaskLog { TaskId = taskId, Level = TaskLogLevel.Info, Text = "Retry requested." });
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "task.retry", new { taskId }, ct);
        events.Publish(taskId, userId);
        queue.Enqueue(taskId);
        return true;
    }

    /// <summary>SEC-8 kill switch: stops every running, queued and waiting task of the user.</summary>
    public async Task<int> StopAllAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.Tasks.Where(t => t.UserId == userId &&
                (t.Status == JarvisTaskStatus.Running || t.Status == JarvisTaskStatus.Queued || t.Status == JarvisTaskStatus.WaitingForApproval))
            .Select(t => t.Id).ToListAsync(ct);
        foreach (var id in ids) await CancelAsync(userId, id, ct);
        await audit.LogAsync(userId, "killswitch", new { stopped = ids.Count }, ct);
        return ids.Count;
    }

    private static List<TaskStep> AddSteps(JarvisTask task, IReadOnlyList<PlanStepDraft> steps, int firstNo)
    {
        var added = new List<TaskStep>();
        var no = firstNo;
        foreach (var s in steps)
        {
            var input = TaskTemplates.ParseObject(s.InputJson) ?? new();
            var step = new TaskStep
            {
                TaskId = task.Id, StepNo = no++, Title = string.IsNullOrWhiteSpace(s.Title) ? s.Tool : s.Title.Trim(),
                Tool = s.Tool.Trim(), InputJson = input.ToJsonString(), Status = JarvisTaskStatus.Queued,
            };
            task.Steps.Add(step);
            added.Add(step);
        }
        return added;
    }

    private StepDto ToDto(TaskStep s)
    {
        RiskLevel? risk = null;
        if (tools.Get(s.Tool) is { } tool)
        {
            risk = tool.Risk;
            if (TaskTemplates.ParseObject(s.InputJson) is { } input)
            {
                try { risk = tool.AssessRisk(input); } catch { /* keep declared risk */ }
            }
        }
        return new StepDto(s.Id, s.StepNo, s.Title, s.Tool, s.InputJson ?? "{}", s.OutputJson, s.Status.ToString(), s.Attempts, s.Error, s.Untrusted, s.DurationMs, risk);
    }

    private static ApprovalDto ToDto(Approval a, string title, List<TaskStep> steps) =>
        new(a.Id, a.TaskId, title, a.Kind.ToString(), steps.FirstOrDefault(s => s.Id == a.TaskStepId)?.StepNo, a.Preview, a.CreatedAt);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
