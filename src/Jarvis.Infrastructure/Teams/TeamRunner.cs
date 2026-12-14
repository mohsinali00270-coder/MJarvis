using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tasks;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Agents;
using Jarvis.Infrastructure.Chat;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jarvis.Infrastructure.Teams;

/// <summary>
/// FR-O1/O2: advances team runs over a shared task board. Each "Task" item is a normal agent run (with all its approvals
/// and safety rules); "Reply" items are one model call in the agent's voice (debate turns, supervisor plan/review, judge).
/// All state lives in the database, so runs survive restarts and can be paused, edited and resumed (FR-O3).
/// Before starting an item the projected steps and tokens are checked against the budget (FR-O5).
/// </summary>
public sealed class TeamRunner(
    IDbContextFactory<JarvisDbContext> dbFactory,
    TaskService tasks,
    IAgentProfiles profiles,
    IModelRouter router,
    UserSettingsService userSettings,
    ChatService chat,
    TeamService teams,
    TaskEvents events,
    IAuditLogger audit,
    ILogger<TeamRunner> logger) : BackgroundService
{
    private readonly Channel<Guid?> _wake = Channel.CreateUnbounded<Guid?>();
    private readonly ConcurrentDictionary<Guid, byte> _inflightReplies = new();
    private readonly SemaphoreSlim _advanceGate = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        teams.Nudge += id => _wake.Writer.TryWrite(id);
        events.Changed += _ => _wake.Writer.TryWrite(null); // a member task changed
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(stoppingToken)) _wake.Writer.TryWrite(null);
        }, stoppingToken);

        try
        {
            await foreach (var _ in _wake.Reader.ReadAllAsync(stoppingToken))
            {
                while (_wake.Reader.TryRead(out var _)) { } // coalesce bursts
                try { await AdvanceAllAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Team engine tick failed"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task AdvanceAllAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.TeamRuns.Where(r => r.Status == TeamRunStatus.Running || r.Status == TeamRunStatus.Paused).Select(r => r.Id).ToListAsync(ct);
        foreach (var id in ids) await AdvanceAsync(id, inlineReplies: false, ct);
    }

    /// <summary>One step of the state machine for a run. With <paramref name="inlineReplies"/> reply items run before returning (tests).</summary>
    public async Task AdvanceAsync(Guid runId, bool inlineReplies, CancellationToken ct = default)
    {
        await _advanceGate.WaitAsync(ct);
        try { await AdvanceCoreAsync(runId, inlineReplies, ct); }
        finally { _advanceGate.Release(); }
    }

    private async Task AdvanceCoreAsync(Guid runId, bool inlineReplies, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var run = await db.TeamRuns.Include(r => r.Items).FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null || run.Status is TeamRunStatus.Done or TeamRunStatus.Failed or TeamRunStatus.Cancelled) return;
        var members = TeamService.ReadMembers(run.MembersJson);
        var memberIds = members.Select(m => m.AgentId).ToList();
        var names = await db.Agents.AsNoTracking().Where(a => memberIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a, ct);

        if (run.Items.Count == 0) Seed(db, run, members, names);
        await RefreshTaskItemsAsync(db, run, ct);
        Progress(db, run, members, names);
        run.StepsUsed = run.Items.Sum(i => i.StepsUsed);
        run.TokensUsed = run.Items.Sum(i => i.TokensUsed);

        if (FinalItem(run) is { Status: BoardItemStatus.Done } final && run.Status != TeamRunStatus.Done)
        {
            run.Status = TeamRunStatus.Done;
            run.ResultText = FinalText(run, final);
            run.EndedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            if (run.ConversationId is { } convo) await chat.AddAssistantMessageAsync(convo, $"**Team {run.TeamName}** finished:\n\n{run.ResultText}", "team", CancellationToken.None);
            await audit.LogAsync(run.UserId, "team.run.done", new { runId, run.StepsUsed, run.TokensUsed }, CancellationToken.None);
            events.Publish(run.Id, run.UserId);
            return;
        }

        if (run.Status == TeamRunStatus.Running) await StartReadyItemsAsync(db, run, names, inlineReplies, ct);
        await db.SaveChangesAsync(ct);
        events.Publish(run.Id, run.UserId);
    }

    // ---- seeding and progression per pattern ----

    private static void Seed(JarvisDbContext db, TeamRun run, List<TeamMember> members, Dictionary<Guid, AgentDefinition> agents)
    {
        string Name(Guid id) => agents.TryGetValue(id, out var a) ? a.Name : "(deleted)";
        switch (run.Pattern)
        {
            case TeamPattern.Pipeline:
                var stages = members.Where(m => m.Role == "stage").ToList();
                for (var i = 0; i < stages.Count; i++)
                    Add(db, run, $"Stage {i + 1}: {Name(stages[i].AgentId)}", stages[i].AgentId, Name(stages[i].AgentId), "stage", BoardItemKind.Task,
                        i == 0 ? "Work on the team goal." : "Continue from the previous stage's output.", i == 0 ? [] : [i]);
                break;
            case TeamPattern.FanOut:
                var workers = members.Where(m => m.Role == "worker").ToList();
                foreach (var w in workers) Add(db, run, $"{Name(w.AgentId)}: work on the goal", w.AgentId, Name(w.AgentId), "worker", BoardItemKind.Task, "Work on the team goal independently.", []);
                if (members.FirstOrDefault(m => m.Role == "merger") is { } merger)
                    Add(db, run, $"{Name(merger.AgentId)}: merge the results", merger.AgentId, Name(merger.AgentId), "merge", BoardItemKind.Task,
                        "Combine the workers' outputs into one result: keep what agrees, resolve conflicts, and note gaps.", Enumerable.Range(1, workers.Count).ToList());
                break;
            case TeamPattern.Supervisor:
                var sup = members.Single(m => m.Role == "supervisor");
                Add(db, run, "Plan the work", sup.AgentId, Name(sup.AgentId), "plan", BoardItemKind.Reply, "Split the goal into board items for the workers.", [], round: 1);
                break;
            case TeamPattern.GroupChat:
                AddTurns(db, run, members, agents, 1, []);
                break;
        }
    }

    private static void AddTurns(JarvisDbContext db, TeamRun run, List<TeamMember> members, Dictionary<Guid, AgentDefinition> agents, int round, List<int> deps)
    {
        foreach (var d in members.Where(m => m.Role == "debater"))
        {
            var name = agents.TryGetValue(d.AgentId, out var a) ? a.Name : "(deleted)";
            Add(db, run, $"Round {round}: {name}", d.AgentId, name, "turn", BoardItemKind.Reply,
                round == 1 ? "Give your opening position." : "Respond to the other arguments and refine your position.", deps, round);
        }
    }

    /// <summary>Creates follow-up items once their trigger items are done (supervisor rounds, debate rounds, judge).</summary>
    private void Progress(JarvisDbContext db, TeamRun run, List<TeamMember> members, Dictionary<Guid, AgentDefinition> agents)
    {
        if (run.Status != TeamRunStatus.Running) return;
        string Name(Guid id) => agents.TryGetValue(id, out var a) ? a.Name : "(deleted)";
        switch (run.Pattern)
        {
            case TeamPattern.GroupChat:
            {
                var lastRound = run.Items.Where(i => i.Role == "turn").Max(i => i.Round);
                var turns = run.Items.Where(i => i.Role == "turn" && i.Round == lastRound).ToList();
                if (turns.Any(t => t.Status != BoardItemStatus.Done) || run.Items.Any(i => i.Role == "judge")) return;
                var deps = turns.Select(t => t.Seq).ToList();
                if (lastRound < run.Rounds) AddTurns(db, run, members, agents, lastRound + 1, deps);
                else
                {
                    var judge = members.Single(m => m.Role == "judge");
                    Add(db, run, $"Decision: {Name(judge.AgentId)}", judge.AgentId, Name(judge.AgentId), "judge", BoardItemKind.Reply,
                        "Decide, based on the whole debate.", run.Items.Where(i => i.Role == "turn").Select(i => i.Seq).ToList(), lastRound);
                }
                break;
            }
            case TeamPattern.Supervisor:
            {
                var sup = members.Single(m => m.Role == "supervisor");
                var workers = members.Where(m => m.Role == "worker").ToList();
                var latest = run.Items.OrderByDescending(i => i.Seq).First();
                if (latest.Status != BoardItemStatus.Done) return;
                if (latest.Role is "plan" or "review")
                {
                    var json = LlmExtensions.ExtractJsonObject(latest.Output ?? "");
                    if (latest.Role == "review" && (json?["done"]?.GetValue<bool>() ?? true)) return; // final
                    var round = latest.Round + (latest.Role == "review" ? 1 : 0);
                    var created = CreateSupervisorItems(db, run, json, workers, agents, round, latest.Seq);
                    if (created == 0)
                    {
                        // Nothing usable planned: let the supervisor answer directly.
                        Add(db, run, "Write the answer", sup.AgentId, Name(sup.AgentId), "review", BoardItemKind.Reply, "Write the final answer; no work items were planned.", [latest.Seq], round);
                    }
                    return;
                }
                // All work items of the latest round done → review.
                var roundItems = run.Items.Where(i => i.Role == "worker" && i.Round == latest.Round).ToList();
                if (roundItems.Count > 0 && roundItems.All(i => i.Status == BoardItemStatus.Done))
                    Add(db, run, latest.Round >= run.Rounds ? "Review and write the final answer" : "Review the results", sup.AgentId, Name(sup.AgentId), "review", BoardItemKind.Reply,
                        "Review the workers' results.", roundItems.Select(i => i.Seq).ToList(), latest.Round);
                break;
            }
        }
    }

    private static int CreateSupervisorItems(JarvisDbContext db, TeamRun run, JsonObject? json, List<TeamMember> workers,
        Dictionary<Guid, AgentDefinition> agents, int round, int afterSeq)
    {
        if (json?["items"] is not JsonArray arr) return 0;
        var baseSeq = run.Items.Count == 0 ? 0 : run.Items.Max(i => i.Seq);
        var created = 0;
        foreach (var node in arr.OfType<JsonObject>().Take(8))
        {
            var ownerName = node["owner"]?.ToString() ?? "";
            var owner = workers.FirstOrDefault(w => agents.TryGetValue(w.AgentId, out var a) && a.Name.Equals(ownerName.Trim(), StringComparison.OrdinalIgnoreCase)) ?? workers[0];
            var deps = new List<int> { afterSeq };
            if (node["dependsOn"] is JsonArray d)
                foreach (var x in d)
                    if (x is JsonValue v && v.TryGetValue<int>(out var idx) && idx >= 1 && idx <= created) deps.Add(baseSeq + idx);
            var name = agents.TryGetValue(owner.AgentId, out var ag) ? ag.Name : "(deleted)";
            Add(db, run, Clip(node["title"]?.ToString() ?? "Work item", 200), owner.AgentId, name, "worker", BoardItemKind.Task, Clip(node["input"]?.ToString() ?? "", 4000), deps, round);
            created++;
        }
        return created;
    }

    private static TeamBoardItem? FinalItem(TeamRun run)
    {
        var items = run.Items.OrderBy(i => i.Seq).ToList();
        return run.Pattern switch
        {
            TeamPattern.Pipeline => items.LastOrDefault(),
            TeamPattern.FanOut => items.FirstOrDefault(i => i.Role == "merge") ?? (items.All(i => i.Status == BoardItemStatus.Done) ? items.LastOrDefault() : null),
            TeamPattern.GroupChat => items.FirstOrDefault(i => i.Role == "judge"),
            TeamPattern.Supervisor => items.LastOrDefault(i => i.Role == "review" && i.Status == BoardItemStatus.Done && IsFinalReview(i, run)),
            _ => null,
        };
    }

    private static bool IsFinalReview(TeamBoardItem review, TeamRun run) =>
        review.Title.StartsWith("Write the answer") || review.Round >= run.Rounds ||
        (LlmExtensions.ExtractJsonObject(review.Output ?? "")?["done"]?.GetValue<bool>() ?? true);

    private static string FinalText(TeamRun run, TeamBoardItem final)
    {
        if (run.Pattern == TeamPattern.FanOut && final.Role != "merge")
            return string.Join("\n\n", run.Items.OrderBy(i => i.Seq).Select(i => $"### {i.OwnerName}\n\n{i.Output}"));
        if (final.Role == "review" && LlmExtensions.ExtractJsonObject(final.Output ?? "")?["answer"]?.ToString() is { Length: > 0 } answer) return answer;
        return final.Output ?? "";
    }

    // ---- running items ----

    private async Task RefreshTaskItemsAsync(JarvisDbContext db, TeamRun run, CancellationToken ct)
    {
        foreach (var item in run.Items.Where(i => i.Kind == BoardItemKind.Task && i.TaskId is not null && i.Status is BoardItemStatus.Running or BoardItemStatus.WaitingForApproval))
        {
            var t = await db.Tasks.AsNoTracking().Include(x => x.Steps).FirstOrDefaultAsync(x => x.Id == item.TaskId, ct);
            if (t is null) continue;
            item.StepsUsed = t.Steps.Count(s => s.Status is JarvisTaskStatus.Done or JarvisTaskStatus.Failed) + t.Steps.Sum(s => Math.Max(0, s.Attempts - 1));
            item.TokensUsed = t.TokensUsed;
            switch (t.Status)
            {
                case JarvisTaskStatus.Done:
                    item.Status = BoardItemStatus.Done;
                    item.Output = t.ResultText;
                    item.Untrusted = item.Untrusted || t.InputUntrusted || t.Steps.Any(s => s.Untrusted);
                    item.EndedAt = DateTime.UtcNow;
                    break;
                case JarvisTaskStatus.Failed or JarvisTaskStatus.Cancelled:
                    item.Status = BoardItemStatus.Failed;
                    item.Error = t.Error ?? t.Status.ToString();
                    item.EndedAt = DateTime.UtcNow;
                    if (run.Status == TeamRunStatus.Running)
                    {
                        run.Status = TeamRunStatus.Paused;
                        run.PauseReason = $"Item #{item.Seq} ({item.OwnerName}) did not finish: {item.Error} Retry it, edit it, or cancel the team.";
                    }
                    break;
                case JarvisTaskStatus.WaitingForApproval:
                    item.Status = BoardItemStatus.WaitingForApproval;
                    break;
                default:
                    item.Status = BoardItemStatus.Running;
                    break;
            }
        }
    }

    private async Task StartReadyItemsAsync(JarvisDbContext db, TeamRun run, Dictionary<Guid, AgentDefinition> agents, bool inlineReplies, CancellationToken ct)
    {
        var done = run.Items.Where(i => i.Status == BoardItemStatus.Done).Select(i => i.Seq).ToHashSet();
        var active = run.Items.Count(i => i.Status is BoardItemStatus.Running or BoardItemStatus.WaitingForApproval);
        foreach (var item in run.Items.Where(i => i.Status == BoardItemStatus.Queued).OrderBy(i => i.Seq).ToList())
        {
            if (active >= run.MaxParallel) break;
            if (!TeamService.ReadDeps(item.DependsOnJson).All(done.Contains)) continue;
            if (!agents.TryGetValue(item.OwnerAgentId, out var agent) || !agent.IsEnabled)
            {
                item.Status = BoardItemStatus.Failed;
                item.Error = "The owner agent was deleted or turned off.";
                run.Status = TeamRunStatus.Paused;
                run.PauseReason = $"Item #{item.Seq}: {item.Error}";
                return;
            }

            // FR-O5: stop and ask before a step or token budget would be exceeded.
            var projectedSteps = run.Items.Sum(i => i.StepsUsed) + (item.Kind == BoardItemKind.Task ? agent.MaxSteps : 1);
            var projectedTokens = run.Items.Sum(i => i.TokensUsed) + (item.Kind == BoardItemKind.Task ? agent.MaxTokens * 3 : agent.MaxTokens);
            if (projectedSteps > run.StepBudget || projectedTokens > run.TokenBudget)
            {
                run.Status = TeamRunStatus.Paused;
                run.PauseReason = $"Budget check before item #{item.Seq} ({agent.Name}): it could take the team to {projectedSteps}/{run.StepBudget} steps " +
                                  $"and {projectedTokens:N0}/{run.TokenBudget:N0} tokens. Add budget and resume, or cancel.";
                await audit.LogAsync(run.UserId, "team.run.budget", new { run.Id, item.Seq, projectedSteps, projectedTokens }, CancellationToken.None);
                return;
            }

            item.StartedAt = DateTime.UtcNow;
            item.Status = BoardItemStatus.Running;
            active++;
            if (item.Kind == BoardItemKind.Task) await StartTaskItemAsync(db, run, item, ct);
            else
            {
                await db.SaveChangesAsync(ct);
                if (inlineReplies) await RunReplyAsync(item.Id, ct);
                else if (_inflightReplies.TryAdd(item.Id, 0))
                    _ = Task.Run(async () =>
                    {
                        try { await RunReplyAsync(item.Id, CancellationToken.None); }
                        finally { _inflightReplies.TryRemove(item.Id, out _); _wake.Writer.TryWrite(run.Id); }
                    }, CancellationToken.None);
            }
        }
    }

    private async Task StartTaskItemAsync(JarvisDbContext db, TeamRun run, TeamBoardItem item, CancellationToken ct)
    {
        var profile = await profiles.GetAsync(item.OwnerAgentId, ct, run.Id);
        if (profile is null) { item.Status = BoardItemStatus.Failed; item.Error = "Agent not found."; return; }
        var (context, untrusted) = BuildContext(run, item);
        item.Untrusted = untrusted;
        try
        {
            var settings = await userSettings.GetAsync(run.UserId, ct);
            var task = await tasks.CreateFromGoalAsync(run.UserId, null, context, Intent.Task, settings, [], ct,
                new AgentRun(profile, "team", untrusted) { TeamRunId = run.Id });
            item.TaskId = task.Id;
            item.Status = task.Status == nameof(JarvisTaskStatus.WaitingForApproval) ? BoardItemStatus.WaitingForApproval : BoardItemStatus.Running;
        }
        catch (Exception ex) when (ex is PlanningException or ToolException)
        {
            item.Status = BoardItemStatus.Failed;
            item.Error = ex.Message;
            run.Status = TeamRunStatus.Paused;
            run.PauseReason = $"Item #{item.Seq} ({item.OwnerName}) could not start: {ex.Message}";
        }
    }

    /// <summary>One model call in the agent's voice: supervisor plan/review, debate turn or judgement.</summary>
    internal async Task RunReplyAsync(Guid itemId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.TeamBoardItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return;
        var run = await db.TeamRuns.Include(r => r.Items).FirstAsync(r => r.Id == item.TeamRunId, ct);
        item = run.Items.First(i => i.Id == itemId);
        var profile = await profiles.GetAsync(item.OwnerAgentId, ct, run.Id);
        var settings = await userSettings.GetAsync(run.UserId, ct);
        var (context, untrusted) = BuildContext(run, item);
        var members = TeamService.ReadMembers(run.MembersJson);
        var workerIds = members.Where(m => m.Role == "worker").Select(m => m.AgentId).ToList();
        var workerNames = await db.Agents.AsNoTracking().Where(a => workerIds.Contains(a.Id))
            .Select(a => a.Name + ": " + a.Description).ToListAsync(ct);
        var guidance = item.Role switch
        {
            "plan" => "You lead a team. Workers:\n" + string.Join("\n", workerNames.Select(w => "- " + w)) +
                      "\nSplit the goal into 2-6 board items, each owned by one worker (use the worker's exact name). " +
                      "Reply with JSON only: {\"items\": [{\"title\": \"…\", \"owner\": \"<worker name>\", \"input\": \"what to do and what to deliver\", \"dependsOn\": [1-based index of earlier items]}]}",
            "review" => (item.Title.StartsWith("Review and write") || item.Title.StartsWith("Write the answer")
                         ? "This is the last round: you must finish now. "
                         : "") +
                        "Review the workers' results on the board. If the goal is met, write the final answer for the user. Reply with JSON only: " +
                        "{\"done\": true, \"answer\": \"final answer in Markdown\"} or, if more work is needed and allowed, " +
                        "{\"done\": false, \"items\": [same shape as planning]}",
            "turn" => $"This is a structured debate, round {item.Round} of {run.Rounds}. State or refine your position, answer the other side's strongest points, " +
                      "and end with your current conclusion in one sentence. At most 250 words.",
            "judge" => "You are the judge of this debate. Give the decision, the reasons (citing the strongest arguments from each side), and what remains uncertain.",
            _ => "Do your part.",
        };
        try
        {
            var r = await router.CompleteAsync(new LlmRequest
            {
                TaskType = item.Role is "plan" or "review" ? LlmTaskType.Plan : LlmTaskType.Chat,
                PrivateMode = settings.PrivateMode,
                RouteOverride = profile?.Models is { Count: > 0 } m ? m : null,
                MaxTokens = profile?.MaxTokens,
                Temperature = item.Role == "turn" ? 0.6 : 0.2,
                Messages =
                [
                    LlmMessage.System((profile?.Brief() ?? "") + "\n\n" + guidance + "\n\n" + ComposeTool.UntrustedSystemNote),
                    LlmMessage.User(context),
                ],
            }, ct);
            item.Output = r.Text.Trim();
            item.TokensUsed = r.Tokens;
            item.StepsUsed = 1;
            item.Untrusted = untrusted;
            item.Status = item.Output.Length > 0 ? BoardItemStatus.Done : BoardItemStatus.Failed;
            if (item.Status == BoardItemStatus.Failed) item.Error = "The model returned nothing.";
        }
        catch (Exception ex) when (ex is AllProvidersFailedException or LlmException)
        {
            item.Status = BoardItemStatus.Failed;
            item.Error = "No model available: " + ex.Message.Split('\n')[0];
        }
        item.EndedAt = DateTime.UtcNow;
        if (item.Status == BoardItemStatus.Failed && run.Status == TeamRunStatus.Running)
        {
            run.Status = TeamRunStatus.Paused;
            run.PauseReason = $"Item #{item.Seq} ({item.OwnerName}) failed: {item.Error}";
        }
        await db.SaveChangesAsync(CancellationToken.None);
        events.Publish(run.Id, run.UserId);
    }

    /// <summary>
    /// What a member sees: the goal, its part, the board (owner/status/title), and the outputs it depends on.
    /// Outputs that came from untrusted content stay fenced as data (SEC-6).
    /// </summary>
    internal static (string Text, bool Untrusted) BuildContext(TeamRun run, TeamBoardItem item)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Team: {run.TeamName} ({run.Pattern})");
        sb.AppendLine($"Team goal: {run.Goal}");
        sb.AppendLine($"Your board item #{item.Seq}: {item.Title}");
        if (item.Input.Length > 0) sb.AppendLine($"Instructions for this item: {item.Input}");
        sb.AppendLine("\nShared task board:");
        foreach (var i in run.Items.OrderBy(i => i.Seq))
            sb.AppendLine($"#{i.Seq} [{i.Status}] {i.OwnerName}: {i.Title}");

        var deps = TeamService.ReadDeps(item.DependsOnJson).ToHashSet();
        // Judges and reviewers see every finished turn/work item; debaters see all earlier rounds.
        var visible = run.Items.Where(i => i.Status == BoardItemStatus.Done && (deps.Contains(i.Seq) || (item.Role == "turn" && i.Role == "turn" && i.Round < item.Round))).OrderBy(i => i.Seq).ToList();
        var untrusted = false;
        if (visible.Count > 0)
        {
            sb.AppendLine("\nResults you build on:");
            foreach (var v in visible)
            {
                var output = Clip(v.Output ?? "", 6000);
                sb.AppendLine($"\n## #{v.Seq} {v.OwnerName}: {v.Title}");
                if (v.Untrusted)
                {
                    untrusted = true;
                    sb.AppendLine(TaskTemplates.Fence(output, $"board item {v.Seq}"));
                }
                else sb.AppendLine(output);
            }
        }
        return (sb.ToString(), untrusted);
    }

    private static TeamBoardItem Add(JarvisDbContext db, TeamRun run, string title, Guid owner, string ownerName, string role, BoardItemKind kind,
        string input, List<int> deps, int round = 0)
    {
        var item = new TeamBoardItem
        {
            TeamRunId = run.Id, Seq = (run.Items.Count == 0 ? 0 : run.Items.Max(i => i.Seq)) + 1, Title = title, OwnerAgentId = owner, OwnerName = ownerName,
            Role = role, Kind = kind, Input = input, DependsOnJson = JsonSerializer.Serialize(deps), Round = round,
        };
        db.TeamBoardItems.Add(item);
        // EF fix-up has usually added it to run.Items already; adding it twice would start it twice.
        if (!run.Items.Contains(item)) run.Items.Add(item);
        return item;
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
