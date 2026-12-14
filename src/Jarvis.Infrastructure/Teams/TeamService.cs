using System.Text.Json;
using Jarvis.Core.Entities;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Agents;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Infrastructure.Teams;

public sealed record TeamMember(Guid AgentId, string Role);

/// <summary>Editable team definition (API and UI).</summary>
public sealed class TeamSpec
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Pipeline, Supervisor, GroupChat or FanOut.</summary>
    public string Pattern { get; set; } = "Pipeline";
    public List<TeamMember> Members { get; set; } = [];
    public int Rounds { get; set; } = 2;
    public int MaxParallel { get; set; } = 3;
    public int StepBudget { get; set; } = 40;
    public int TokenBudget { get; set; } = 60_000;
}

public sealed record TeamInfo(Guid Id, string Name, string Description, string Pattern, IReadOnlyList<TeamMemberInfo> Members,
    int Rounds, int MaxParallel, int StepBudget, int TokenBudget, DateTime UpdatedAt);
public sealed record TeamMemberInfo(Guid AgentId, string Name, string Role, bool Exists);
public sealed record BoardItemDto(Guid Id, int Seq, string Title, Guid OwnerAgentId, string OwnerName, string Role, string Kind, string Status,
    string Input, string? Output, IReadOnlyList<int> DependsOn, int Round, Guid? TaskId, bool Untrusted, int StepsUsed, int TokensUsed,
    bool EditedByUser, string? Error);
public sealed record TeamRunDto(Guid Id, Guid TeamId, string TeamName, string Goal, string Pattern, string Status, string? PauseReason,
    int StepBudget, int TokenBudget, int StepsUsed, int TokensUsed, string? ResultText, string? Error, DateTime CreatedAt, DateTime? EndedAt,
    IReadOnlyList<BoardItemDto> Items);
public sealed record TeamRunSummary(Guid Id, string TeamName, string Goal, string Status, DateTime CreatedAt, int Items, int Done);
public sealed record TeamPreset(string Id, string Name, string Pattern, string Summary, IReadOnlyList<(string Template, string Role)> Members);

/// <summary>Section 8 multi-agent orchestration: team definitions and run controls (FR-O1–O5).</summary>
public sealed class TeamService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    AgentService agents,
    TaskService tasks,
    TaskEvents events,
    IAuditLogger audit)
{
    /// <summary>Raised to wake the engine when a run starts or resumes.</summary>
    public event Action<Guid>? Nudge;

    public static readonly IReadOnlyList<TeamPreset> Presets =
    [
        new("research-write", "Research and write", "Pipeline", "The Researcher gathers cited facts, then the Docs writer turns them into a document.",
            [("researcher", "stage"), ("docs-writer", "stage")]),
        new("parallel-research", "Parallel research", "FanOut", "Researcher and Data/SQL work on the goal at the same time; the Docs writer merges their results.",
            [("researcher", "worker"), ("data-sql", "worker"), ("docs-writer", "merger")]),
        new("supervised", "Supervised team", "Supervisor", "The Planner splits the goal into board items for the Researcher, Data/SQL and Docs writer, reviews their work and writes the answer.",
            [("planner", "supervisor"), ("researcher", "worker"), ("data-sql", "worker"), ("docs-writer", "worker")]),
        new("test-fix", "Test and fix", "Pipeline", "The QA tester tests the app and reports bugs; the Coder fixes them in a staged code job for your review (FR-Q10).",
            [("qa", "stage"), ("coder", "stage")]),
        new("hardware-design", "Hardware design", "Pipeline", "The Circuit designer designs the electronics, the Design reviewer checks it, and the Firmware coder generates and builds the firmware (section 9.9).",
            [("circuit-designer", "stage"), ("design-reviewer", "stage"), ("firmware-coder", "stage")]),
        new("debate", "Debate and judge", "GroupChat", "An Optimist and a Skeptic debate for two rounds; the Planner judges.",
            [("optimist", "debater"), ("skeptic", "debater"), ("planner", "judge")]),
    ];

    // ---- definitions ----

    public async Task<IReadOnlyList<TeamInfo>> ListAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var teams = await db.AgentTeams.AsNoTracking().Where(t => t.UserId == userId).OrderBy(t => t.Name).ToListAsync(ct);
        var names = await db.Agents.AsNoTracking().Where(a => a.UserId == userId).ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        return teams.Select(t => ToInfo(t, names)).ToList();
    }

    public async Task<TeamInfo?> GetAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.AgentTeams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (t is null) return null;
        var names = await db.Agents.AsNoTracking().Where(a => a.UserId == userId).ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        return ToInfo(t, names);
    }

    public async Task<(Guid? Id, IReadOnlyList<string> Errors)> SaveAsync(string userId, Guid? id, TeamSpec spec, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var owned = await db.Agents.AsNoTracking().Where(a => a.UserId == userId).ToDictionaryAsync(a => a.Id, a => a.IsEnabled, ct);
        var errors = Validate(spec, owned);
        if (await db.AgentTeams.AnyAsync(t => t.UserId == userId && t.Name == spec.Name.Trim() && t.Id != id, ct)) errors.Add($"Another team is called '{spec.Name.Trim()}'.");
        if (errors.Count > 0) return (id, errors);

        AgentTeam team;
        if (id is { } existing)
            team = await db.AgentTeams.FirstOrDefaultAsync(t => t.Id == existing && t.UserId == userId, ct) ?? throw new ToolException("Team not found.");
        else
        {
            team = new AgentTeam { UserId = userId };
            db.AgentTeams.Add(team);
        }
        team.Name = spec.Name.Trim();
        team.Description = spec.Description.Trim();
        team.Pattern = Enum.Parse<TeamPattern>(spec.Pattern, true);
        team.MembersJson = JsonSerializer.Serialize(spec.Members);
        team.Rounds = spec.Rounds;
        team.MaxParallel = spec.MaxParallel;
        team.StepBudget = spec.StepBudget;
        team.TokenBudget = spec.TokenBudget;
        team.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, id is null ? "team.create" : "team.update", new { team.Id, pattern = team.Pattern.ToString(), members = spec.Members.Count }, ct);
        return (team.Id, []);
    }

    public static List<string> Validate(TeamSpec spec, IReadOnlyDictionary<Guid, bool> ownedAgents)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(spec.Name) || spec.Name.Trim().Length > 80) errors.Add("Name is required (up to 80 characters).");
        if (!Enum.TryParse<TeamPattern>(spec.Pattern, true, out var pattern)) { errors.Add("Pattern must be Pipeline, Supervisor, GroupChat or FanOut."); return errors; }
        foreach (var m in spec.Members)
        {
            if (!ownedAgents.TryGetValue(m.AgentId, out var enabled)) errors.Add("A member is not one of your agents.");
            else if (!enabled) errors.Add("A member agent is turned off.");
        }
        int Count(string role) => spec.Members.Count(m => m.Role == role);
        switch (pattern)
        {
            case TeamPattern.Pipeline:
                if (Count("stage") < 2 || Count("stage") != spec.Members.Count) errors.Add("A pipeline needs two or more members, all with the role 'stage' (they run in order).");
                break;
            case TeamPattern.FanOut:
                if (Count("worker") < 2) errors.Add("Fan-out needs two or more 'worker' members.");
                if (Count("merger") > 1) errors.Add("Fan-out can have at most one 'merger'.");
                if (spec.Members.Any(m => m.Role is not ("worker" or "merger"))) errors.Add("Fan-out roles are 'worker' and 'merger'.");
                break;
            case TeamPattern.Supervisor:
                if (Count("supervisor") != 1) errors.Add("A supervisor team needs exactly one 'supervisor'.");
                if (Count("worker") < 1) errors.Add("A supervisor team needs at least one 'worker'.");
                if (spec.Members.Any(m => m.Role is not ("worker" or "supervisor"))) errors.Add("Supervisor team roles are 'supervisor' and 'worker'.");
                if (spec.Rounds is < 1 or > 3) errors.Add("Review rounds must be 1–3.");
                break;
            case TeamPattern.GroupChat:
                if (Count("debater") < 2) errors.Add("A group chat needs two or more 'debater' members.");
                if (Count("judge") != 1) errors.Add("A group chat needs exactly one 'judge'.");
                if (spec.Members.Any(m => m.Role is not ("debater" or "judge"))) errors.Add("Group chat roles are 'debater' and 'judge'.");
                if (spec.Rounds is < 1 or > 5) errors.Add("Debate rounds must be 1–5.");
                break;
        }
        if (spec.MaxParallel is < 1 or > 8) errors.Add("Parallel items must be 1–8.");
        if (spec.StepBudget is < 1 or > 500) errors.Add("Step budget must be 1–500.");
        if (spec.TokenBudget is < 1000 or > 5_000_000) errors.Add("Token budget must be 1,000–5,000,000.");
        return errors;
    }

    public async Task<bool> DeleteAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.AgentTeams.Where(t => t.Id == id && t.UserId == userId).ExecuteDeleteAsync(ct);
        if (n > 0) await audit.LogAsync(userId, "team.delete", new { id }, ct);
        return n > 0;
    }

    /// <summary>Creates a preset team, creating any template agents it needs that do not exist yet.</summary>
    public async Task<Guid> CreatePresetAsync(string userId, string presetId, CancellationToken ct = default)
    {
        var preset = Presets.FirstOrDefault(p => p.Id == presetId) ?? throw new ToolException($"Unknown preset '{presetId}'.");
        var members = new List<TeamMember>();
        foreach (var (template, role) in preset.Members)
        {
            var spec = template switch
            {
                "optimist" => Debater("Optimist", "Argue for the strongest case in favour: benefits, opportunities and how to make it work."),
                "skeptic" => Debater("Skeptic", "Argue the strongest case against: risks, costs, hidden assumptions and what could fail."),
                _ => AgentTemplates.FromTemplate(template),
            };
            var existing = await agents.FindByNameAsync(userId, spec.Name, ct);
            Guid agentId;
            if (existing is not null) agentId = existing.Id;
            else
            {
                var r = await agents.CreateAsync(userId, spec, $"Created for the {preset.Name} team", ct);
                if (!r.Ok) throw new ToolException(string.Join(" ", r.Errors));
                agentId = r.AgentId!.Value;
            }
            members.Add(new TeamMember(agentId, role));
        }
        var name = preset.Name;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            for (var i = 2; await db.AgentTeams.AnyAsync(t => t.UserId == userId && t.Name == name, ct); i++) name = $"{preset.Name} ({i})";
        var (id, errors) = await SaveAsync(userId, null, new TeamSpec
        {
            Name = name, Description = preset.Summary, Pattern = preset.Pattern, Members = members, Rounds = 2,
        }, ct);
        if (errors.Count > 0) throw new ToolException(string.Join(" ", errors));
        return id!.Value;
    }

    private static AgentSpec Debater(string name, string stance) => new()
    {
        Name = name, Description = $"Debater: {stance}", Role = $"{name} in a structured debate", Instructions = stance + " Be concrete, use numbers when you can, and respond to the other side's points.",
        Tools = ["compose"], RiskCeiling = "Low", Triggers = [new AgentTriggerSpec { Type = "manual" }],
        Memory = new AgentMemorySpec { Scope = "none" },
    };

    // ---- runs ----

    public async Task<TeamRunDto> StartAsync(string userId, Guid teamId, string goal, Guid? conversationId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(goal)) throw new ToolException("Give the team a goal.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var team = await db.AgentTeams.AsNoTracking().FirstOrDefaultAsync(t => t.Id == teamId && t.UserId == userId, ct) ?? throw new ToolException("Team not found.");
        var owned = await db.Agents.AsNoTracking().Where(a => a.UserId == userId).ToDictionaryAsync(a => a.Id, a => a.IsEnabled, ct);
        var spec = new TeamSpec
        {
            Name = team.Name, Pattern = team.Pattern.ToString(), Members = ReadMembers(team.MembersJson), Rounds = team.Rounds,
            MaxParallel = team.MaxParallel, StepBudget = team.StepBudget, TokenBudget = team.TokenBudget,
        };
        var errors = Validate(spec, owned);
        if (errors.Count > 0) throw new ToolException("The team cannot run: " + string.Join(" ", errors));

        var run = new TeamRun
        {
            TeamId = team.Id, UserId = userId, TeamName = team.Name, Goal = goal.Trim(), Pattern = team.Pattern, MembersJson = team.MembersJson,
            Rounds = team.Rounds, MaxParallel = team.MaxParallel, StepBudget = team.StepBudget, TokenBudget = team.TokenBudget, ConversationId = conversationId,
        };
        db.TeamRuns.Add(run);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "team.run.start", new { runId = run.Id, team.Id, pattern = team.Pattern.ToString() }, ct);
        Nudge?.Invoke(run.Id);
        return (await GetRunAsync(userId, run.Id, ct))!;
    }

    public async Task<TeamRunDto?> GetRunAsync(string userId, Guid runId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var r = await db.TeamRuns.AsNoTracking().Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == runId && x.UserId == userId, ct);
        return r is null ? null : ToDto(r);
    }

    public async Task<IReadOnlyList<TeamRunSummary>> ListRunsAsync(string userId, Guid? teamId = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.TeamRuns.AsNoTracking().Where(r => r.UserId == userId);
        if (teamId is { } t) q = q.Where(r => r.TeamId == t);
        return await q.OrderByDescending(r => r.CreatedAt).Take(50)
            .Select(r => new TeamRunSummary(r.Id, r.TeamName, r.Goal, r.Status.ToString(), r.CreatedAt, r.Items.Count, r.Items.Count(i => i.Status == BoardItemStatus.Done)))
            .ToListAsync(ct);
    }

    /// <summary>FR-O3: pause stops new board items from starting; items already running finish.</summary>
    public Task<bool> PauseAsync(string userId, Guid runId, CancellationToken ct = default) =>
        UpdateRunAsync(userId, runId, r =>
        {
            if (r.Status != TeamRunStatus.Running) return false;
            r.Status = TeamRunStatus.Paused;
            r.PauseReason = "Paused by you.";
            return true;
        }, "team.run.pause", ct);

    /// <summary>Resumes a paused run, optionally raising its budgets (FR-O5 "asks before it exceeds").</summary>
    public Task<bool> ResumeAsync(string userId, Guid runId, int addSteps = 0, int addTokens = 0, CancellationToken ct = default) =>
        UpdateRunAsync(userId, runId, r =>
        {
            if (r.Status != TeamRunStatus.Paused) return false;
            r.StepBudget += Math.Max(0, addSteps);
            r.TokenBudget += Math.Max(0, addTokens);
            r.Status = TeamRunStatus.Running;
            r.PauseReason = null;
            return true;
        }, "team.run.resume", ct);

    public async Task<bool> CancelAsync(string userId, Guid runId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var r = await db.TeamRuns.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == runId && x.UserId == userId, ct);
        if (r is null || r.Status is TeamRunStatus.Done or TeamRunStatus.Cancelled or TeamRunStatus.Failed) return false;
        foreach (var item in r.Items.Where(i => i.Status is BoardItemStatus.Running or BoardItemStatus.WaitingForApproval or BoardItemStatus.Queued))
        {
            if (item.TaskId is { } taskId) await tasks.CancelAsync(userId, taskId, ct);
            item.Status = BoardItemStatus.Skipped;
        }
        r.Status = TeamRunStatus.Cancelled;
        r.EndedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "team.run.cancel", new { runId }, ct);
        events.Publish(runId, userId);
        return true;
    }

    /// <summary>FR-O3 "edit a step": change a queued item's input, or a finished item's output before others use it.</summary>
    public async Task<bool> EditItemAsync(string userId, Guid runId, Guid itemId, string? input, string? output, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var r = await db.TeamRuns.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == runId && x.UserId == userId, ct);
        var item = r?.Items.FirstOrDefault(i => i.Id == itemId);
        if (r is null || item is null || r.Status is TeamRunStatus.Done or TeamRunStatus.Cancelled) return false;
        if (input is not null)
        {
            if (item.Status != BoardItemStatus.Queued) throw new ToolException("Only items that have not started can get a new input. Use Retry for others.");
            item.Input = input.Trim();
        }
        if (output is not null)
        {
            if (item.Status != BoardItemStatus.Done) throw new ToolException("Only finished items have an output to edit.");
            item.Output = output.Trim();
            item.Untrusted = false; // the user wrote it
        }
        item.EditedByUser = true;
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "team.item.edit", new { runId, item.Seq }, ct);
        events.Publish(runId, userId);
        return true;
    }

    /// <summary>Runs an item again (optionally with a new input); items that depend on it are reset too.</summary>
    public async Task<bool> RetryItemAsync(string userId, Guid runId, Guid itemId, string? newInput = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var r = await db.TeamRuns.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == runId && x.UserId == userId, ct);
        var item = r?.Items.FirstOrDefault(i => i.Id == itemId);
        if (r is null || item is null || item.Status is BoardItemStatus.Running or BoardItemStatus.WaitingForApproval || r.Status is TeamRunStatus.Done or TeamRunStatus.Cancelled) return false;
        var reset = new HashSet<int> { item.Seq };
        bool grew;
        do
        {
            grew = false;
            foreach (var i in r.Items.Where(i => !reset.Contains(i.Seq) && ReadDeps(i.DependsOnJson).Any(reset.Contains)))
                grew |= reset.Add(i.Seq);
        } while (grew);
        foreach (var i in r.Items.Where(i => reset.Contains(i.Seq)))
        {
            i.Status = BoardItemStatus.Queued;
            i.Output = null;
            i.TaskId = null;
            i.Error = null;
        }
        if (newInput is not null) { item.Input = newInput.Trim(); item.EditedByUser = true; }
        if (r.Status == TeamRunStatus.Failed) r.Status = TeamRunStatus.Paused;
        await db.SaveChangesAsync(ct);
        events.Publish(runId, userId);
        Nudge?.Invoke(runId);
        return true;
    }

    /// <summary>SEC-8: cancels every active team run of the user.</summary>
    public async Task<int> StopAllAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.TeamRuns.Where(r => r.UserId == userId && (r.Status == TeamRunStatus.Running || r.Status == TeamRunStatus.Paused)).Select(r => r.Id).ToListAsync(ct);
        foreach (var id in ids) await CancelAsync(userId, id, ct);
        return ids.Count;
    }

    private async Task<bool> UpdateRunAsync(string userId, Guid runId, Func<TeamRun, bool> change, string action, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var r = await db.TeamRuns.FirstOrDefaultAsync(x => x.Id == runId && x.UserId == userId, ct);
        if (r is null || !change(r)) return false;
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, action, new { runId }, ct);
        events.Publish(runId, userId);
        if (r.Status == TeamRunStatus.Running) Nudge?.Invoke(runId);
        return true;
    }

    internal static List<TeamMember> ReadMembers(string json)
    {
        try { return JsonSerializer.Deserialize<List<TeamMember>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? []; }
        catch (JsonException) { return []; }
    }

    internal static List<int> ReadDeps(string json)
    {
        try { return JsonSerializer.Deserialize<List<int>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static TeamInfo ToInfo(AgentTeam t, IReadOnlyDictionary<Guid, string> names) =>
        new(t.Id, t.Name, t.Description, t.Pattern.ToString(),
            ReadMembers(t.MembersJson).Select(m => new TeamMemberInfo(m.AgentId, names.GetValueOrDefault(m.AgentId, "(deleted agent)"), m.Role, names.ContainsKey(m.AgentId))).ToList(),
            t.Rounds, t.MaxParallel, t.StepBudget, t.TokenBudget, t.UpdatedAt);

    internal static TeamRunDto ToDto(TeamRun r) => new(r.Id, r.TeamId, r.TeamName, r.Goal, r.Pattern.ToString(), r.Status.ToString(), r.PauseReason,
        r.StepBudget, r.TokenBudget, r.StepsUsed, r.TokensUsed, r.ResultText, r.Error, r.CreatedAt, r.EndedAt,
        r.Items.OrderBy(i => i.Seq).Select(i => new BoardItemDto(i.Id, i.Seq, i.Title, i.OwnerAgentId, i.OwnerName, i.Role, i.Kind.ToString(), i.Status.ToString(),
            i.Input, i.Output, ReadDeps(i.DependsOnJson), i.Round, i.TaskId, i.Untrusted, i.StepsUsed, i.TokensUsed, i.EditedByUser, i.Error)).ToList());
}
