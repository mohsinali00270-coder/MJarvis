using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Jarvis.Core.Entities;
using Jarvis.Infrastructure.Agents;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Options;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Tasks;

public interface ITaskQueue
{
    void Enqueue(Guid taskId);
    /// <summary>Cancels a running task. Returns false if it is not running in this process.</summary>
    bool Cancel(Guid taskId);
    IReadOnlyCollection<Guid> Running { get; }
}

/// <summary>
/// Channel-based background executor (section 14). Tasks keep running after the browser closes (FR-C9).
/// A run stops, and frees its worker, whenever a step needs approval; approving re-queues the task,
/// which resumes from the first unfinished step. This also makes runs safe across restarts.
/// </summary>
public sealed class TaskRunner(
    IDbContextFactory<JarvisDbContext> dbFactory,
    IToolRegistry tools,
    ToolPermissionService permissions,
    UserSettingsService userSettings,
    Planner planner,
    IModelRouter router,
    TaskEvents events,
    IAuditLogger audit,
    IOptionsMonitor<TaskOptions> options,
    TimeProvider time,
    ILogger<TaskRunner> logger,
    IAgentProfiles? agentProfiles = null) : BackgroundService, ITaskQueue
{
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<Guid, bool> _userCancelled = new();

    public IReadOnlyCollection<Guid> Running => _running.Keys.ToArray();

    public void Enqueue(Guid taskId) => _queue.Writer.TryWrite(taskId);

    public bool Cancel(Guid taskId)
    {
        if (!_running.TryGetValue(taskId, out var cts)) return false;
        _userCancelled[taskId] = true;
        cts.Cancel();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        var workers = Enumerable.Range(0, Math.Max(1, options.CurrentValue.MaxConcurrentTasks))
            .Select(_ => WorkerAsync(stoppingToken));
        await Task.WhenAll(workers);
    }

    private async Task WorkerAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                if (_running.ContainsKey(id))
                {
                    // Approved while the previous run was still finishing; try again shortly.
                    _ = Task.Delay(500, stoppingToken).ContinueWith(_ => Enqueue(id), TaskScheduler.Default);
                    continue;
                }
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                if (!_running.TryAdd(id, cts)) continue;
                try { await RunAsync(id, cts.Token); }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Task {TaskId} crashed", id);
                    await FailAsync(id, "Unexpected error: " + ex.Message);
                }
                finally
                {
                    _running.TryRemove(id, out _);
                    _userCancelled.TryRemove(id, out _);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>On start: runs cut off by a restart are failed (a side effect may have happened); queued ones resume.</summary>
    private async Task RecoverAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var interrupted = await db.Tasks.Include(t => t.Steps).Where(t => t.Status == JarvisTaskStatus.Running).ToListAsync(ct);
        foreach (var t in interrupted)
        {
            foreach (var s in t.Steps.Where(s => s.Status == JarvisTaskStatus.Running))
            {
                s.Status = JarvisTaskStatus.Failed;
                s.Error = "Interrupted by a restart.";
            }
            t.Status = JarvisTaskStatus.Failed;
            t.Error = "Interrupted by a restart. Check the last step, then press Retry to continue.";
            t.EndedAt = time.GetUtcNow().UtcDateTime;
            db.TaskLogs.Add(new TaskLog { TaskId = t.Id, Level = TaskLogLevel.Warning, Text = t.Error });
        }
        await db.SaveChangesAsync(ct);
        foreach (var id in await db.Tasks.Where(t => t.Status == JarvisTaskStatus.Queued).Select(t => t.Id).ToListAsync(ct))
            Enqueue(id);
    }

    internal async Task RunAsync(Guid taskId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var task = await db.Tasks.Include(t => t.Steps).FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null || task.Status != JarvisTaskStatus.Queued) return;

        var settings = await userSettings.GetAsync(task.UserId, ct);
        var privateMode = task.PrivateMode || settings.PrivateMode;
        var opts = options.CurrentValue;
        var agent = task.AgentId is { } agentId && agentProfiles is not null ? await agentProfiles.GetAsync(agentId, ct, task.TeamRunId) : null;
        if (agent is not null && task.RiskCap is { } cap && cap < agent.RiskCeiling) agent = agent with { RiskCeiling = cap };

        // Agent time limit (section 8 "limits"), per run session; time spent waiting for approval is not counted.
        var outer = ct;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (agent is not null) limit.CancelAfter(agent.Timeout);
        ct = limit.Token;

        task.Status = JarvisTaskStatus.Running;
        task.StartedAt ??= Now();
        task.Error = null;
        Log(db, task, null, TaskLogLevel.Info, task.Steps.Any(s => s.Status == JarvisTaskStatus.Done) ? "Resumed." : "Started.");
        await SaveAsync(db, task);

        try
        {
            foreach (var step in task.Steps.OrderBy(s => s.StepNo).ToList())
            {
                if (step.Status == JarvisTaskStatus.Done) continue;
                ct.ThrowIfCancellationRequested();

                var outcome = await RunStepAsync(db, task, step, settings, privateMode, opts, ct, agent);
                if (outcome == StepOutcome.Continue) continue;
                if (outcome == StepOutcome.Paused) return;

                // Step failed for good: re-plan (FR-C4) or fail the task.
                if (outcome == StepOutcome.Failed && task.ReplanCount < opts.MaxReplans && await TryReplanAsync(db, task, step, privateMode, ct, agent))
                    return;
                await FinishFailedAsync(db, task, $"Step {step.StepNo} ({step.Tool}) failed: {step.Error}");
                return;
            }

            // FR-C3/C4 report back: the result and what was done.
            Log(db, task, null, TaskLogLevel.Info, "All steps done; writing the report.");
            await SaveAsync(db, task);
            task.ResultText = await BuildReportAsync(task, privateMode, ct, agent);
            task.Status = JarvisTaskStatus.Done;
            task.EndedAt = Now();
            Log(db, task, null, TaskLogLevel.Info, "Done.");
            await UpdateChatMessageAsync(db, task, task.ResultText);
            await SaveAsync(db, task);
            await audit.LogAsync(task.UserId, "task.done", new { taskId = task.Id, steps = task.Steps.Count }, CancellationToken.None);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !outer.IsCancellationRequested && !_userCancelled.ContainsKey(task.Id))
        {
            foreach (var s in task.Steps.Where(s => s.Status == JarvisTaskStatus.Running))
            {
                s.Status = JarvisTaskStatus.Failed;
                s.Error = "Stopped: time limit.";
            }
            await FinishFailedAsync(db, task, $"The agent exceeded its time limit of {agent!.Timeout.TotalMinutes:0} minutes.");
        }
        catch (OperationCanceledException) when (!_userCancelled.ContainsKey(task.Id))
        {
            // Host shutdown: record it so the user can retry; the step may have been cut off mid-way.
            foreach (var s in task.Steps.Where(s => s.Status == JarvisTaskStatus.Running))
            {
                s.Status = JarvisTaskStatus.Failed;
                s.Error = "Interrupted by shutdown.";
            }
            task.Status = JarvisTaskStatus.Failed;
            task.Error = "Interrupted because JARVIS shut down. Press Retry to continue.";
            task.EndedAt = Now();
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            foreach (var s in task.Steps.Where(s => s.Status is JarvisTaskStatus.Running or JarvisTaskStatus.Queued or JarvisTaskStatus.WaitingForApproval))
                s.Status = JarvisTaskStatus.Cancelled;
            task.Status = JarvisTaskStatus.Cancelled;
            task.Error = "Stopped by the user.";
            task.EndedAt = Now();
            Log(db, task, null, TaskLogLevel.Warning, "Stopped.");
            await UpdateChatMessageAsync(db, task, $"Task stopped: {task.Title}");
            await SaveAsync(db, task, CancellationToken.None);
            await audit.LogAsync(task.UserId, "task.cancelled", new { taskId = task.Id }, CancellationToken.None);
        }
    }

    private enum StepOutcome { Continue, Paused, Failed, Blocked }

    private async Task<StepOutcome> RunStepAsync(JarvisDbContext db, JarvisTask task, TaskStep step, UserSettings settings, bool privateMode, TaskOptions opts, CancellationToken ct, AgentProfile? agent = null)
    {
        var tool = tools.Get(step.Tool);
        if (tool is null) return Fail(step, $"Unknown tool '{step.Tool}'.");
        if (agent is not null && !agent.Tools.Contains(tool.Name)) return Fail(step, $"The agent \"{agent.Name}\" is not allowed to use {tool.Name}.");

        var done = task.Steps.Where(s => s.Status == JarvisTaskStatus.Done).ToDictionary(s => s.StepNo);
        var resolved = TaskTemplates.Resolve(step.InputJson ?? "{}", done, fenceUntrusted: tool.ConsumesTextAsPrompt);
        if (resolved.Missing.Count > 0) return Fail(step, $"Refers to step(s) {string.Join(", ", resolved.Missing)} that have no output.");
        if (task.InputUntrusted) resolved = resolved with { Tainted = true }; // outside input taints every step
        step.Untrusted = resolved.Tainted;

        var schemaErrors = SchemaValidator.Validate(tool.InputSchema, resolved.Input);
        if (schemaErrors.Count > 0) return Fail(step, "Invalid input: " + string.Join("; ", schemaErrors));

        // SEC-3 permissions and read-only mode.
        var permission = await permissions.GetAsync(tool.Name, ct);
        if (permission == ToolPermission.Off) return Fail(step, $"The tool {tool.Name} is turned off in Settings.");
        if (settings.ToolsReadOnly && !tool.IsReadOnly) return Fail(step, $"Read-only mode is on, so {tool.Name} cannot run.");

        var risk = tool.AssessRisk(resolved.Input);
        if (agent is not null && risk > agent.RiskCeiling)
            return Fail(step, $"{tool.Name} would be {risk} risk here, above the agent's ceiling ({agent.RiskCeiling}).");
        // SEC-6: content from web pages, files or emails cannot trigger high-risk actions.
        if (resolved.Tainted && risk == RiskLevel.High)
        {
            step.Status = JarvisTaskStatus.Failed;
            step.Error = "Blocked by the prompt-injection guard: a high-risk action cannot use content from web pages or files as input. Do this step yourself, or rewrite it with fixed values.";
            Log(db, task, step.StepNo, TaskLogLevel.Error, step.Error);
            await SaveAsync(db, task);
            return StepOutcome.Blocked;
        }

        var ctx = new ToolContext
        {
            UserId = task.UserId, TaskId = task.Id, StepId = step.Id, Agent = agent?.Name ?? "jarvis",
            PrivateMode = privateMode, InputUntrusted = resolved.Tainted,
            AgentId = agent?.Id, AgentInstructions = agent?.Brief(),
            ModelRoute = agent?.Models is { Count: > 0 } models ? models : null,
            CollectionIds = agent?.CollectionIds, MaxTokens = agent?.MaxTokens,
            CanWriteMemory = agent is { MemoryScope: not MemoryScope.None },
            TeamRunId = task.TeamRunId, RiskCeiling = agent?.RiskCeiling,
        };

        // FR-T2: approval for anything not Low risk, or when the permission says Ask.
        var needsApproval = permission == ToolPermission.Ask || risk != RiskLevel.Low;
        if (needsApproval)
        {
            var approval = await db.Approvals.Where(a => a.TaskStepId == step.Id && a.Kind == ApprovalKind.Step)
                .OrderByDescending(a => a.CreatedAt).FirstOrDefaultAsync(ct);
            if (approval?.Decision != "approved")
            {
                if (approval is null || approval.Decision == "rejected")
                {
                    string preview;
                    try { preview = await tool.PreviewAsync(resolved.Input, ctx, ct); }
                    catch (ToolException ex) { return Fail(step, ex.Message); }
                    var header = $"Step {step.StepNo} · {tool.Name} · {risk} risk" + (resolved.Tainted ? "\n⚠ Built from untrusted content (web page or file text). Check it carefully." : "");
                    db.Approvals.Add(new Approval { TaskId = task.Id, TaskStepId = step.Id, Kind = ApprovalKind.Step, Preview = header + "\n\n" + preview });
                    Log(db, task, step.StepNo, TaskLogLevel.Info, $"Waiting for your approval to run {tool.Name}.");
                }
                step.Status = JarvisTaskStatus.WaitingForApproval;
                task.Status = JarvisTaskStatus.WaitingForApproval;
                await SaveAsync(db, task);
                return StepOutcome.Paused;
            }
        }

        // FR-C4: run with retries.
        step.Status = JarvisTaskStatus.Running;
        step.StartedAt = Now();
        step.Error = null;
        Log(db, task, step.StepNo, TaskLogLevel.Info, $"Running {tool.Name}: {step.Title}");
        await SaveAsync(db, task);

        var maxAttempts = Math.Max(1, opts.MaxStepAttempts);
        var total = Stopwatch.StartNew();
        ToolResult result = ToolResult.Fail("not run");
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            step.Attempts++;
            var sw = Stopwatch.StartNew();
            try
            {
                result = await tool.ExecuteAsync(resolved.Input, ctx, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ToolException ex) { result = ToolResult.Fail(ex.Message); }
            catch (AllProvidersFailedException ex) { result = ToolResult.Fail("No model available: " + string.Join(" | ", ex.Attempts)); }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Tool {Tool} threw", tool.Name);
                result = ToolResult.Fail($"{ex.GetType().Name}: {ex.Message}");
            }
            sw.Stop();
            task.TokensUsed += result.Tokens;

            db.ToolCalls.Add(new ToolCall
            {
                TaskId = task.Id, StepId = step.Id, Tool = tool.Name, Agent = ctx.Agent,
                InputJson = ToolInput.Truncate(resolved.Input.ToJsonString(), 20_000),
                Output = result.Success ? ToolInput.Truncate(result.Output, 20_000) : null,
                Success = result.Success, Error = result.Error, DurationMs = sw.ElapsedMilliseconds,
            });

            if (result.Success)
            {
                Log(db, task, step.StepNo, TaskLogLevel.Info, $"{tool.Name} finished in {sw.ElapsedMilliseconds} ms ({result.Output.Length:N0} chars).");
                break;
            }
            Log(db, task, step.StepNo, TaskLogLevel.Warning, $"Attempt {attempt}/{maxAttempts} failed: {result.Error}");
            await SaveAsync(db, task);
            if (attempt < maxAttempts && !IsPermanent(result.Error)) await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), time, ct);
            else if (IsPermanent(result.Error)) break;
        }

        step.DurationMs = total.ElapsedMilliseconds;
        step.EndedAt = Now();
        if (!result.Success)
        {
            step.Status = JarvisTaskStatus.Failed;
            step.Error = result.Error;
            await SaveAsync(db, task);
            return StepOutcome.Failed;
        }

        step.Status = JarvisTaskStatus.Done;
        step.OutputJson = ToolInput.Truncate(result.Output, 60_000);
        step.Untrusted = resolved.Tainted || result.Untrusted || tool.ProducesUntrustedOutput;
        await SaveAsync(db, task);
        return StepOutcome.Continue;

        StepOutcome Fail(TaskStep s, string error)
        {
            s.Status = JarvisTaskStatus.Failed;
            s.Error = error;
            Log(db, task, s.StepNo, TaskLogLevel.Error, error);
            return StepOutcome.Failed;
        }
    }

    /// <summary>Errors that retrying the same input cannot fix.</summary>
    private static bool IsPermanent(string? error) => error is not null &&
        (error.Contains("outside the allowed folders") || error.Contains("already exists") || error.Contains("not found", StringComparison.OrdinalIgnoreCase)
         || error.Contains("is required") || error.Contains("Unsupported") || error.Contains("Blocked:") || error.Contains("turned off"));

    private async Task<bool> TryReplanAsync(JarvisDbContext db, JarvisTask task, TaskStep failed, bool privateMode, CancellationToken ct, AgentProfile? agent = null)
    {
        Log(db, task, failed.StepNo, TaskLogLevel.Info, "Re-planning the remaining steps…");
        await SaveAsync(db, task);
        PlanDraft revised;
        try
        {
            revised = await planner.ReviseAsync(task, task.Steps.ToList(), failed, privateMode, ct, agent);
        }
        catch (PlanningException ex)
        {
            Log(db, task, failed.StepNo, TaskLogLevel.Error, "Re-planning failed: " + ex.Message);
            return false;
        }

        // Replace the failed and remaining steps; the user approves the revised plan (FR-C3).
        foreach (var s in task.Steps.Where(s => s.StepNo >= failed.StepNo && s.Status != JarvisTaskStatus.Done).ToList())
        {
            if (s.StepNo == failed.StepNo) continue; // keep the failed step visible in history until approval replaces it
            db.TaskSteps.Remove(s);
            task.Steps.Remove(s);
        }
        task.ReplanCount++;
        task.TokensUsed += revised.Tokens;
        task.PlanJson = JsonSerializer.Serialize(revised);
        task.Status = JarvisTaskStatus.WaitingForApproval;
        var preview = new StringBuilder($"Revised plan (re-plan {task.ReplanCount}) after step {failed.StepNo} failed: {failed.Error}\n\n");
        var n = failed.StepNo;
        foreach (var s in revised.Steps) preview.AppendLine($"{n++}. [{s.Tool}] {s.Title}\n   {s.InputJson}");
        db.Approvals.Add(new Approval { TaskId = task.Id, Kind = ApprovalKind.Plan, Preview = preview.ToString().TrimEnd() });
        Log(db, task, null, TaskLogLevel.Info, $"Revised plan with {revised.Steps.Count} steps is waiting for your approval.");
        await SaveAsync(db, task);
        return true;
    }

    private async Task<string> BuildReportAsync(JarvisTask task, bool privateMode, CancellationToken ct, AgentProfile? agent = null)
    {
        var steps = task.Steps.OrderBy(s => s.StepNo).ToList();
        var actions = string.Join("\n", steps.Select(s => $"{s.StepNo}. {s.Title} ({s.Tool}, {s.DurationMs} ms)"));
        var last = steps.LastOrDefault();

        // If the plan ends with compose, its output is the answer.
        if (last is { Tool: "compose", OutputJson: { Length: > 0 } answer })
            return $"{answer}\n\n---\n**What I did**\n\n{actions}";

        var context = new StringBuilder();
        foreach (var s in steps)
        {
            var output = ToolInput.Truncate(s.OutputJson ?? "", 4000);
            context.AppendLine($"Step {s.StepNo} [{s.Tool}] {s.Title}:\n{(s.Untrusted ? TaskTemplates.Fence(output, $"step {s.StepNo}") : output)}\n");
        }
        try
        {
            var reply = await router.CompleteAsync(new LlmRequest
            {
                TaskType = LlmTaskType.Summarise,
                PrivateMode = privateMode,
                RouteOverride = agent?.Models is { Count: > 0 } models ? models : null,
                MaxTokens = agent?.MaxTokens,
                Messages =
                [
                    LlmMessage.System((agent is null ? "" : agent.Brief() + "\n\n") +
                        "Write a short report for the user: the result of the task first, then anything they should check. Use Markdown. " + ComposeTool.UntrustedSystemNote),
                    LlmMessage.User($"Task: {task.Goal}\n\nStep results:\n{context}"),
                ],
            }, ct);
            task.TokensUsed += reply.Tokens;
            if (!string.IsNullOrWhiteSpace(reply.Text))
                return $"{reply.Text.Trim()}\n\n---\n**What I did**\n\n{actions}";
        }
        catch (Exception ex) when (ex is AllProvidersFailedException or LlmException)
        {
            logger.LogInformation("Report model unavailable ({Message}); using a plain summary", ex.Message);
        }
        return $"Finished **{task.Title}**.\n\n{actions}\n\nLast output:\n\n{ToolInput.Truncate(last?.OutputJson ?? "", 3000)}";
    }

    private async Task FinishFailedAsync(JarvisDbContext db, JarvisTask task, string error)
    {
        task.Status = JarvisTaskStatus.Failed;
        task.Error = error;
        task.EndedAt = Now();
        Log(db, task, null, TaskLogLevel.Error, error);
        await UpdateChatMessageAsync(db, task, $"Task failed: {task.Title}\n\n{error}");
        await SaveAsync(db, task, CancellationToken.None);
        await audit.LogAsync(task.UserId, "task.failed", new { taskId = task.Id }, CancellationToken.None);
    }

    private async Task FailAsync(Guid taskId, string error)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var task = await db.Tasks.Include(t => t.Steps).FirstOrDefaultAsync(t => t.Id == taskId);
        if (task is null) return;
        await FinishFailedAsync(db, task, error);
    }

    internal static async Task UpdateChatMessageAsync(JarvisDbContext db, JarvisTask task, string content)
    {
        var msg = await db.Messages.FirstOrDefaultAsync(m => m.TaskId == task.Id);
        if (msg is not null) msg.Content = content;
    }

    private static void Log(JarvisDbContext db, JarvisTask task, int? stepNo, TaskLogLevel level, string text) =>
        db.TaskLogs.Add(new TaskLog { TaskId = task.Id, StepNo = stepNo, Level = level, Text = ToolInput.Truncate(text, 4000) });

    private async Task SaveAsync(JarvisDbContext db, JarvisTask task, CancellationToken ct = default)
    {
        await db.SaveChangesAsync(ct);
        events.Publish(task.Id, task.UserId);
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
