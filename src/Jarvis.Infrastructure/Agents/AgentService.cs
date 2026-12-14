using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tasks;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Knowledge;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Memory;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Jarvis.Infrastructure.Agents;

/// <summary>Bound from "Jarvis:Agents".</summary>
public sealed class AgentOptions
{
    /// <summary>Time zone for schedules (Windows or IANA id). Default: this computer's.</summary>
    public string? TimeZone { get; set; }
    /// <summary>Minimum seconds between two webhook runs of the same trigger.</summary>
    public int WebhookMinSeconds { get; set; } = 5;
    public int WebhookMaxBytes { get; set; } = 64_000;
}

public sealed record TriggerInfo(Guid Id, string Type, string? Cron, string? Path, string? Pattern, string? Input, bool Enabled,
    DateTime? NextRunAt, DateTime? LastRunAt, string? LastError, bool HasWebhookToken);
public sealed record AgentSummary(Guid Id, string Name, string Description, bool IsEnabled, int Version, string? TemplateId,
    IReadOnlyList<string> Triggers, DateTime UpdatedAt, string? LastRunStatus, DateTime? LastRunAt);
public sealed record AgentDetail(Guid Id, AgentSpec Spec, int Version, bool IsEnabled, IReadOnlyList<TriggerInfo> Triggers, DateTime CreatedAt, DateTime UpdatedAt);
public sealed record AgentVersionInfo(int Version, string? Note, DateTime CreatedAt);
/// <summary>New webhook tokens are returned once, here, and never again.</summary>
public sealed record SaveResult(Guid? AgentId, int Version, IReadOnlyList<string> Errors, IReadOnlyDictionary<Guid, string> NewWebhookTokens)
{
    public bool Ok => Errors.Count == 0;
}
public sealed record Improvement(string Summary, IReadOnlyList<string> Changes, AgentSpec Proposed);

/// <summary>Section 8 Agent Factory: definitions, versions, templates, drafting, runs and triggers.</summary>
public sealed class AgentService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    TaskService tasks,
    IAgentProfiles profiles,
    IToolRegistry tools,
    IProviderCatalog providers,
    KnowledgeService knowledge,
    MemoryService memory,
    IModelRouter router,
    UserSettingsService userSettings,
    WorkspaceGuard guard,
    IAuditLogger audit,
    IOptionsMonitor<AgentOptions> options,
    TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastWebhook = new();

    /// <summary>Raised when agents or triggers change, so the scheduler refreshes.</summary>
    public event Action? Changed;

    public TimeZoneInfo TimeZone
    {
        get
        {
            var id = options.CurrentValue.TimeZone;
            if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { return TimeZoneInfo.Local; }
        }
    }

    // ---- read ----

    public async Task<IReadOnlyList<AgentSummary>> ListAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var agents = await db.Agents.AsNoTracking().Include(a => a.Triggers).Where(a => a.UserId == userId).OrderBy(a => a.Name).ToListAsync(ct);
        var ids = agents.Select(a => (Guid?)a.Id).ToList();
        var last = await db.Tasks.AsNoTracking().Where(t => ids.Contains(t.AgentId))
            .GroupBy(t => t.AgentId).Select(g => g.OrderByDescending(t => t.CreatedAt).Select(t => new { t.AgentId, t.Status, t.CreatedAt }).First())
            .ToListAsync(ct);
        return agents.Select(a =>
        {
            var l = last.FirstOrDefault(x => x.AgentId == a.Id);
            return new AgentSummary(a.Id, a.Name, a.Description, a.IsEnabled, a.Version, a.TemplateId,
                a.Triggers.Where(t => t.Enabled).Select(t => AgentSpecValidator.TriggerName(t.Type) + (t.Cron is null ? "" : $" ({t.Cron})")).ToList(),
                a.UpdatedAt, l?.Status.ToString(), l?.CreatedAt);
        }).ToList();
    }

    public async Task<AgentDetail?> GetAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var a = await db.Agents.AsNoTracking().Include(x => x.Triggers).FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (a is null) return null;
        return new AgentDetail(a.Id, await ToSpecAsync(a, ct), a.Version, a.IsEnabled, a.Triggers.Select(ToInfo).ToList(), a.CreatedAt, a.UpdatedAt);
    }

    public async Task<AgentDetail?> FindByNameAsync(string userId, string name, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var id = await db.Agents.Where(a => a.UserId == userId && a.Name.ToLower() == name.ToLower().Trim()).Select(a => (Guid?)a.Id).FirstOrDefaultAsync(ct);
        return id is null ? null : await GetAsync(userId, id.Value, ct);
    }

    // ---- save (FR-A1 form, FR-A3 versions) ----

    public Task<SaveResult> CreateAsync(string userId, AgentSpec spec, string? note = null, CancellationToken ct = default) => SaveAsync(userId, null, spec, note ?? "Created", ct);

    public Task<SaveResult> UpdateAsync(string userId, Guid id, AgentSpec spec, string? note = null, CancellationToken ct = default) => SaveAsync(userId, id, spec, note, ct);

    private async Task<SaveResult> SaveAsync(string userId, Guid? id, AgentSpec spec, string? note, CancellationToken ct)
    {
        Normalize(spec);
        var known = (await providers.GetAsync(ct)).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var errors = AgentSpecValidator.Validate(spec, tools, known);

        // Resolve collection names (FR-M3) and file-change folders (SEC-5) for this user.
        var collectionIds = new List<Guid>();
        foreach (var name in spec.Memory.Collections)
        {
            if (await knowledge.FindCollectionAsync(userId, name, ct) is { } cid) collectionIds.Add(cid);
            else errors.Add($"No knowledge collection named '{name}'.");
        }
        foreach (var t in spec.Triggers.Where(t => t.Type == "fileChange" && !string.IsNullOrWhiteSpace(t.Path)))
        {
            try
            {
                t.Path = guard.Resolve(t.Path);
                if (!Directory.Exists(t.Path)) errors.Add($"Folder not found: {t.Path}");
            }
            catch (ToolException ex) { errors.Add(ex.Message); }
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Agents.AnyAsync(a => a.UserId == userId && a.Name == spec.Name && a.Id != id, ct))
            errors.Add($"Another agent is already called '{spec.Name}'.");
        if (errors.Count > 0) return new SaveResult(id, 0, errors, new Dictionary<Guid, string>());

        AgentDefinition agent;
        if (id is { } existingId)
        {
            agent = await db.Agents.Include(a => a.Triggers).FirstOrDefaultAsync(a => a.Id == existingId && a.UserId == userId, ct)
                    ?? throw new ToolException("Agent not found.");
            agent.Version++;
        }
        else
        {
            agent = new AgentDefinition { UserId = userId };
            db.Agents.Add(agent);
        }

        agent.Name = spec.Name;
        agent.Description = spec.Description;
        agent.Role = spec.Role;
        agent.Instructions = spec.Instructions;
        agent.ModelPrefsJson = JsonSerializer.Serialize(spec.Models);
        agent.ToolsJson = JsonSerializer.Serialize(spec.Tools);
        agent.RiskCeiling = Enum.Parse<RiskLevel>(spec.RiskCeiling, true);
        agent.MemoryScope = spec.Memory.Scope switch { "none" => MemoryScope.None, "shared" => MemoryScope.Shared, _ => MemoryScope.Private };
        agent.UseUserMemory = spec.Memory.UseUserMemory;
        agent.CollectionsJson = JsonSerializer.Serialize(collectionIds);
        agent.InputsDescription = spec.Inputs;
        agent.OutputFormat = spec.OutputFormat;
        agent.MaxSteps = spec.Limits.MaxSteps;
        agent.MaxTokens = spec.Limits.MaxTokens;
        agent.TimeoutMinutes = spec.Limits.TimeoutMinutes;
        agent.AutoApprovePlan = spec.AutoApprovePlan;
        agent.TemplateId ??= spec.Template;
        agent.UpdatedAt = DateTime.UtcNow;

        var tokens = SyncTriggers(db, agent, spec.Triggers);
        db.AgentVersions.Add(new AgentVersion { AgentId = agent.Id, Version = agent.Version, Json = JsonSerializer.Serialize(spec, Json), Note = note });
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, id is null ? "agent.create" : "agent.update", new { agent.Id, agent.Version, tools = spec.Tools.Count }, ct);
        Changed?.Invoke();
        return new SaveResult(agent.Id, agent.Version, [], tokens);
    }

    /// <summary>Replaces triggers, keeping ids, schedules and webhook secrets of triggers that did not change.</summary>
    private Dictionary<Guid, string> SyncTriggers(JarvisDbContext db, AgentDefinition agent, List<AgentTriggerSpec> specs)
    {
        var tokens = new Dictionary<Guid, string>();
        var remaining = agent.Triggers.ToList();
        var keep = new List<AgentTrigger>();
        foreach (var s in specs)
        {
            var type = AgentSpecValidator.ParseTriggerType(s.Type);
            var match = remaining.FirstOrDefault(t => t.Type == type && t.Cron == s.Cron && t.Path == s.Path && (t.Pattern ?? "") == (s.Pattern ?? "") && (t.Account ?? "") == (s.Account ?? ""))
                        ?? (type == AgentTriggerType.Webhook ? remaining.FirstOrDefault(t => t.Type == type) : null);
            if (match is null)
            {
                match = new AgentTrigger { AgentId = agent.Id, Type = type, Cron = s.Cron, Path = s.Path, Pattern = s.Pattern, Account = s.Account?.Trim().ToLowerInvariant() };
                db.AgentTriggers.Add(match);
                agent.Triggers.Add(match);
            }
            else remaining.Remove(match);
            match.Input = s.Input;
            match.Enabled = s.Enabled;
            match.NextRunAt = type == AgentTriggerType.Schedule && s.Enabled ? NextOccurrence(match.Cron!) : null;
            if (type == AgentTriggerType.Webhook && match.WebhookSecretHash is null)
            {
                var token = NewToken();
                match.WebhookSecretHash = HashToken(token);
                tokens[match.Id] = token;
            }
            keep.Add(match);
        }
        foreach (var gone in remaining)
        {
            agent.Triggers.Remove(gone);
            db.AgentTriggers.Remove(gone);
        }
        return tokens;
    }

    public async Task<bool> SetEnabledAsync(string userId, Guid id, bool enabled, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.Agents.Where(a => a.Id == id && a.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, enabled), ct);
        if (n > 0) { await audit.LogAsync(userId, "agent.enabled", new { id, enabled }, ct); Changed?.Invoke(); }
        return n > 0;
    }

    public async Task<bool> DeleteAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var a = await db.Agents.FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (a is null) return false;
        db.Agents.Remove(a);
        db.AgentVersions.RemoveRange(db.AgentVersions.Where(v => v.AgentId == id));
        db.MemoryFacts.RemoveRange(db.MemoryFacts.Where(f => f.AgentId == id));
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "agent.delete", new { id }, ct);
        Changed?.Invoke();
        return true;
    }

    public async Task<IReadOnlyList<AgentVersionInfo>> VersionsAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Agents.AnyAsync(a => a.Id == id && a.UserId == userId, ct)) return [];
        return await db.AgentVersions.AsNoTracking().Where(v => v.AgentId == id).OrderByDescending(v => v.Version)
            .Select(v => new AgentVersionInfo(v.Version, v.Note, v.CreatedAt)).ToListAsync(ct);
    }

    public async Task<AgentSpec?> VersionSpecAsync(string userId, Guid id, int version, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Agents.AnyAsync(a => a.Id == id && a.UserId == userId, ct)) return null;
        var json = await db.AgentVersions.Where(v => v.AgentId == id && v.Version == version).Select(v => v.Json).FirstOrDefaultAsync(ct);
        return json is null ? null : JsonSerializer.Deserialize<AgentSpec>(json, Json);
    }

    public async Task<SaveResult> RestoreAsync(string userId, Guid id, int version, CancellationToken ct = default)
    {
        var spec = await VersionSpecAsync(userId, id, version, ct) ?? throw new ToolException($"Version {version} not found.");
        return await UpdateAsync(userId, id, spec, $"Restored version {version}", ct);
    }

    // ---- export / import (FR-A3) ----

    public async Task<string> ExportAsync(string userId, Guid id, string format, CancellationToken ct = default)
    {
        var detail = await GetAsync(userId, id, ct) ?? throw new ToolException("Agent not found.");
        return format.Equals("yaml", StringComparison.OrdinalIgnoreCase) ? ToYaml(detail.Spec) : JsonSerializer.Serialize(detail.Spec, Json);
    }

    public static string ToYaml(AgentSpec spec) =>
        new SerializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull).Build().Serialize(spec);

    public static AgentSpec Parse(string text)
    {
        var t = text.Trim().TrimStart('﻿');
        if (t.Length == 0) throw new ToolException("The file is empty.");
        try
        {
            return t.StartsWith('{')
                ? JsonSerializer.Deserialize<AgentSpec>(t, Json) ?? throw new ToolException("Empty definition.")
                : new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).IgnoreUnmatchedProperties().Build().Deserialize<AgentSpec>(t)
                  ?? throw new ToolException("Empty definition.");
        }
        catch (Exception ex) when (ex is JsonException or YamlDotNet.Core.YamlException)
        {
            throw new ToolException("Not a valid agent definition (JSON or YAML): " + ex.Message.Split('\n')[0]);
        }
    }

    /// <summary>Imports as a new agent; a clashing name gets " (2)", and unknown collections are dropped with a note.</summary>
    public async Task<SaveResult> ImportAsync(string userId, string text, CancellationToken ct = default)
    {
        var spec = Parse(text);
        var notes = new List<string>();
        var known = (await knowledge.ListCollectionsAsync(userId, false, ct)).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var missing in spec.Memory.Collections.Where(c => !known.Contains(c)).ToList())
        {
            spec.Memory.Collections.Remove(missing);
            notes.Add($"collection '{missing}' not found here");
        }
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var baseName = spec.Name.Trim();
            for (var i = 2; await db.Agents.AnyAsync(a => a.UserId == userId && a.Name == spec.Name, ct); i++) spec.Name = $"{baseName} ({i})";
        }
        return await CreateAsync(userId, spec, "Imported" + (notes.Count > 0 ? ": " + string.Join("; ", notes) : ""), ct);
    }

    // ---- drafting (FR-A1) and self-improvement (FR-A6) ----

    /// <summary>Drafts a definition from a plain-language description. Nothing is saved: the user edits it in the form first.</summary>
    public async Task<(AgentSpec Spec, IReadOnlyList<string> Notes)> DraftAsync(string userId, string description, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(description)) throw new ToolException("Describe what the agent should do.");
        var settings = await userSettings.GetAsync(userId, ct);
        var collections = (await knowledge.ListCollectionsAsync(userId, false, ct)).Select(c => c.Name).ToList();
        var reply = await router.CompleteAsync(new LlmRequest
        {
            TaskType = LlmTaskType.Plan,
            PrivateMode = settings.PrivateMode,
            Temperature = 0.2,
            Messages =
            [
                LlmMessage.System(
                    "You design agents for JARVIS. Turn the user's description into an agent definition. Reply with JSON only, in this shape:\n" +
                    JsonSerializer.Serialize(Example(), Json) + "\n\n" +
                    "Rules: choose the FEWEST tools that do the job (always include compose); riskCeiling is the highest risk among chosen tools; " +
                    "triggers: \"manual\" always, plus \"schedule\" with a 5-field cron if the description mentions a time or frequency, " +
                    "\"fileChange\" with a folder path if it reacts to files; keep models empty unless the user names a model; " +
                    $"memory.collections only from: [{string.Join(", ", collections)}]; write instructions as direct, specific guidance (5-12 sentences).\n\n" +
                    "Tools:\n" + string.Join("\n", tools.All.Select(t => $"- {t.Name} [{t.Risk}]: {t.Description}"))),
                LlmMessage.User(description.Trim()),
            ],
        }, ct);

        var json = LlmExtensions.ExtractJsonObject(reply.Text) ?? throw new ToolException("The model did not return an agent definition. Try rephrasing, or start from a template.");
        AgentSpec spec;
        try { spec = json.Deserialize<AgentSpec>(Json) ?? new AgentSpec(); }
        catch (JsonException ex) { throw new ToolException("The drafted definition was malformed: " + ex.Message); }

        // Repair what can be repaired, and say so.
        var notes = new List<string>();
        spec.Schema = "jarvis.agent/v1";
        foreach (var unknown in spec.Tools.Where(t => tools.Get(t) is null).ToList()) { spec.Tools.Remove(unknown); notes.Add($"dropped unknown tool '{unknown}'"); }
        if (!spec.Tools.Contains("compose")) spec.Tools.Add("compose");
        var maxRisk = spec.Tools.Select(t => tools.Get(t)!.Risk).DefaultIfEmpty(RiskLevel.Low).Max();
        if (!Enum.TryParse<RiskLevel>(spec.RiskCeiling, true, out var ceiling) || ceiling < maxRisk) spec.RiskCeiling = maxRisk.ToString();
        spec.Memory.Collections = spec.Memory.Collections.Where(collections.Contains).ToList();
        if (spec.Triggers.All(t => t.Type != "manual")) spec.Triggers.Insert(0, new AgentTriggerSpec { Type = "manual" });
        foreach (var t in spec.Triggers.Where(t => t.Type == "email" && string.IsNullOrWhiteSpace(t.Account)).ToList())
        {
            spec.Triggers.Remove(t);
            notes.Add("dropped an email trigger without an account name; add one with the account to watch");
        }
        Normalize(spec);
        return (spec, notes);
    }

    /// <summary>Looks at one run and proposes changes. The user decides whether to save them as a new version.</summary>
    public async Task<Improvement> SuggestImprovementsAsync(string userId, Guid agentId, Guid taskId, CancellationToken ct = default)
    {
        var detail = await GetAsync(userId, agentId, ct) ?? throw new ToolException("Agent not found.");
        var run = await tasks.GetAsync(userId, taskId, ct) ?? throw new ToolException("Run not found.");
        var settings = await userSettings.GetAsync(userId, ct);
        var steps = string.Join("\n", run.Steps.Select(s => $"{s.StepNo}. [{s.Tool}] {s.Title} — {s.Status}{(s.Error is null ? "" : ": " + s.Error)} (attempts {s.Attempts})"));
        var reply = await router.CompleteAsync(new LlmRequest
        {
            TaskType = LlmTaskType.Plan,
            PrivateMode = settings.PrivateMode,
            Temperature = 0.2,
            Messages =
            [
                LlmMessage.System("You improve JARVIS agents. Given the agent definition and one run, propose small, specific changes that would make " +
                                  "future runs succeed faster or better: clearer instructions, a missing or unnecessary tool, a better output format, " +
                                  "step limit. Never raise the risk ceiling unless a needed tool requires it. Reply with JSON only: " +
                                  "{\"summary\": \"…\", \"changes\": [\"…\"], \"instructions\": \"full new instructions or null\", " +
                                  "\"tools\": [\"full new tool list\"] or null, \"outputFormat\": \"…\" or null, \"maxSteps\": n or null}"),
                LlmMessage.User($"Agent:\n{JsonSerializer.Serialize(detail.Spec, Json)}\n\nRun goal: {run.Goal}\nStatus: {run.Status}\n" +
                                $"Error: {run.Error ?? "none"}\nSteps:\n{steps}\n\nResult (start):\n{Clip(run.ResultText ?? "", 2000)}"),
            ],
        }, ct);

        var json = LlmExtensions.ExtractJsonObject(reply.Text) ?? throw new ToolException("No suggestion could be made.");
        var proposed = JsonSerializer.Deserialize<AgentSpec>(JsonSerializer.Serialize(detail.Spec, Json), Json)!;
        if (json["instructions"]?.ToString() is { Length: > 0 } instr) proposed.Instructions = instr;
        if (json["outputFormat"]?.ToString() is { Length: > 0 } fmt) proposed.OutputFormat = fmt;
        if (json["tools"] is JsonArray toolArr)
        {
            var list = toolArr.Select(t => t?.ToString() ?? "").Where(t => tools.Get(t) is not null).Distinct().ToList();
            if (list.Count > 0) proposed.Tools = list;
        }
        if (json["maxSteps"] is JsonValue ms && ms.TryGetValue<int>(out var maxSteps)) proposed.Limits.MaxSteps = Math.Clamp(maxSteps, 1, AgentSpecValidator.MaxStepsLimit);
        var ceiling = Enum.Parse<RiskLevel>(proposed.RiskCeiling, true);
        proposed.Tools = proposed.Tools.Where(t => tools.Get(t)!.Risk <= ceiling).ToList(); // the suggestion cannot widen what the agent may do
        var changes = (json["changes"] as JsonArray ?? []).Select(c => c?.ToString() ?? "").Where(c => c.Length > 0).ToList();
        return new Improvement(json["summary"]?.ToString() ?? "", changes, proposed);
    }

    // ---- runs and triggers (FR-A2, FR-A5) ----

    /// <summary>Starts a run. Outside input (webhook, file change) is marked untrusted so it can never trigger a high-risk step.</summary>
    public async Task<TaskDto> RunAsync(string userId, Guid agentId, string input, string triggeredBy, bool inputUntrusted = false,
        Guid? conversationId = null, CancellationToken ct = default, Guid? parentTaskId = null, RiskLevel? riskCap = null, Guid? teamRunId = null)
    {
        var profile = await profiles.GetAsync(agentId, ct);
        if (profile is null || profile.UserId != userId) throw new ToolException("Agent not found.");
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            if (!await db.Agents.AnyAsync(a => a.Id == agentId && a.IsEnabled, ct)) throw new ToolException($"The agent \"{profile.Name}\" is turned off.");
        }
        var goal = string.IsNullOrWhiteSpace(input) ? "Do your job as described in your instructions." : input.Trim();
        var settings = await userSettings.GetAsync(userId, ct);
        return await tasks.CreateFromGoalAsync(userId, conversationId, goal, Intent.Task, settings, [], ct,
            new AgentRun(profile, triggeredBy, inputUntrusted) { ParentTaskId = parentTaskId, RiskCap = riskCap, TeamRunId = teamRunId });
    }

    public async Task<IReadOnlyList<TaskSummary>> RunsAsync(string userId, Guid agentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Tasks.AsNoTracking().Where(t => t.UserId == userId && t.AgentId == agentId).OrderByDescending(t => t.CreatedAt).Take(50)
            .Select(t => new TaskSummary(t.Id, t.Title, t.Status.ToString(), t.CreatedAt, t.Steps.Count, t.Steps.Count(s => s.Status == JarvisTaskStatus.Done), t.Status == JarvisTaskStatus.WaitingForApproval))
            .ToListAsync(ct);
    }

    public async Task<bool> HasActiveRunAsync(Guid agentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Tasks.AnyAsync(t => t.AgentId == agentId &&
            (t.Status == JarvisTaskStatus.Queued || t.Status == JarvisTaskStatus.Running || t.Status == JarvisTaskStatus.WaitingForApproval), ct);
    }

    public async Task<string?> RegenerateWebhookTokenAsync(string userId, Guid triggerId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.AgentTriggers.Join(db.Agents.Where(a => a.UserId == userId), x => x.AgentId, a => a.Id, (x, a) => x)
            .FirstOrDefaultAsync(x => x.Id == triggerId && x.Type == AgentTriggerType.Webhook, ct);
        if (t is null) return null;
        var token = NewToken();
        t.WebhookSecretHash = HashToken(token);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "agent.webhook.token", new { triggerId }, ct);
        return token;
    }

    /// <summary>Called by the anonymous webhook endpoint. The token is compared in constant time; the body becomes untrusted input.</summary>
    public async Task<(int Status, string Message, Guid? TaskId)> FireWebhookAsync(Guid triggerId, string? token, string body, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.AgentTriggers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == triggerId && x.Type == AgentTriggerType.Webhook, ct);
        if (t?.WebhookSecretHash is null || string.IsNullOrEmpty(token) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(HashToken(token)), Encoding.ASCII.GetBytes(t.WebhookSecretHash)))
            return (404, "Not found.", null); // same answer for unknown trigger and bad token
        if (!t.Enabled) return (409, "This webhook is disabled.", null);
        var now = time.GetUtcNow();
        if (_lastWebhook.TryGetValue(triggerId, out var last) && now - last < TimeSpan.FromSeconds(options.CurrentValue.WebhookMinSeconds))
            return (429, "Too many requests; slow down.", null);
        _lastWebhook[triggerId] = now;

        var agent = await db.Agents.AsNoTracking().FirstAsync(a => a.Id == t.AgentId, ct);
        var input = $"{t.Input ?? "Handle this webhook event."}\n\nWebhook payload:\n{Clip(body, options.CurrentValue.WebhookMaxBytes)}";
        try
        {
            var task = await RunAsync(agent.UserId, agent.Id, input, "webhook", inputUntrusted: true, ct: ct);
            await MarkTriggerAsync(triggerId, null, ct);
            return (202, "Accepted.", task.Id);
        }
        catch (Exception ex) when (ex is ToolException or PlanningException)
        {
            await MarkTriggerAsync(triggerId, ex.Message, ct);
            return (422, ex.Message, null);
        }
    }

    internal async Task MarkTriggerAsync(Guid triggerId, string? error, CancellationToken ct, bool advanceSchedule = false)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.AgentTriggers.FirstOrDefaultAsync(x => x.Id == triggerId, ct);
        if (t is null) return;
        t.LastRunAt = DateTime.UtcNow;
        t.LastError = error;
        if (advanceSchedule && t.Cron is not null) t.NextRunAt = NextOccurrence(t.Cron);
        await db.SaveChangesAsync(ct);
    }

    public DateTime? NextOccurrence(string cron, DateTime? fromUtc = null)
    {
        try { return Cronos.CronExpression.Parse(cron.Trim()).GetNextOccurrence(fromUtc ?? time.GetUtcNow().UtcDateTime, TimeZone); }
        catch (Cronos.CronFormatException) { return null; }
    }

    // ---- memory (section 8 "memory scope") ----

    public Task<IReadOnlyList<FactDto>> MemoryAsync(string userId, Guid agentId, CancellationToken ct = default) => memory.ListAgentAsync(userId, agentId, ct);
    public Task<int> ForgetMemoryAsync(string userId, Guid agentId, CancellationToken ct = default) => memory.ForgetAgentAsync(userId, agentId, ct);

    // ---- helpers ----

    internal async Task<AgentSpec> ToSpecAsync(AgentDefinition a, CancellationToken ct)
    {
        var collectionIds = AgentProfileStore.ReadGuids(a.CollectionsJson);
        var names = (await knowledge.ListCollectionsAsync(a.UserId, true, ct)).Where(c => collectionIds.Contains(c.Id)).Select(c => c.Name).ToList();
        return new AgentSpec
        {
            Name = a.Name, Description = a.Description, Role = a.Role, Instructions = a.Instructions,
            Models = AgentProfileStore.ReadList(a.ModelPrefsJson), Tools = AgentProfileStore.ReadList(a.ToolsJson),
            RiskCeiling = a.RiskCeiling.ToString(),
            Memory = new AgentMemorySpec { Scope = a.MemoryScope.ToString().ToLowerInvariant(), UseUserMemory = a.UseUserMemory, Collections = names },
            Inputs = a.InputsDescription, OutputFormat = a.OutputFormat,
            Triggers = a.Triggers.Select(t => new AgentTriggerSpec { Type = AgentSpecValidator.TriggerName(t.Type), Cron = t.Cron, Path = t.Path, Pattern = t.Pattern, Account = t.Account, Input = t.Input, Enabled = t.Enabled }).ToList(),
            Limits = new AgentLimitsSpec { MaxSteps = a.MaxSteps, MaxTokens = a.MaxTokens, TimeoutMinutes = a.TimeoutMinutes },
            AutoApprovePlan = a.AutoApprovePlan, Template = a.TemplateId,
        };
    }

    private static void Normalize(AgentSpec s)
    {
        s.Name = (s.Name ?? "").Trim();
        s.Description = (s.Description ?? "").Trim();
        s.Role = (s.Role ?? "").Trim();
        s.Instructions = (s.Instructions ?? "").Trim();
        s.Inputs = (s.Inputs ?? "").Trim();
        s.OutputFormat = (s.OutputFormat ?? "").Trim();
        s.Models = (s.Models ?? []).Select(m => m.Trim()).Where(m => m.Length > 0).Distinct().ToList();
        s.Tools = (s.Tools ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        s.Memory ??= new AgentMemorySpec();
        s.Memory.Scope = (s.Memory.Scope ?? "private").Trim().ToLowerInvariant();
        s.Memory.Collections = (s.Memory.Collections ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToList();
        s.Limits ??= new AgentLimitsSpec();
        s.Triggers = (s.Triggers ?? []).Where(t => t is not null).ToList();
        foreach (var t in s.Triggers)
        {
            t.Type = (t.Type ?? "manual").Trim();
            t.Cron = string.IsNullOrWhiteSpace(t.Cron) ? null : t.Cron.Trim();
            t.Path = string.IsNullOrWhiteSpace(t.Path) ? null : t.Path.Trim();
            t.Pattern = string.IsNullOrWhiteSpace(t.Pattern) ? null : t.Pattern.Trim();
        }
        // One trigger of each identical kind.
        s.Triggers = s.Triggers.DistinctBy(t => (t.Type, t.Cron, t.Path, t.Pattern)).ToList();
    }

    private static AgentSpec Example() => new()
    {
        Name = "SQL night check", Description = "Checks stored procedures for slow patterns every night.", Role = "Database reviewer",
        Instructions = "Read every .sql file in the folder. Flag table scans, non-sargable predicates, cursors and missing indexes…",
        Tools = ["fs_list", "fs_read", "compose"], RiskCeiling = "Low", Inputs = "Folder of .sql files", OutputFormat = "Markdown table of findings",
        Triggers = [new() { Type = "manual" }, new() { Type = "schedule", Cron = "0 2 * * *", Input = "Review the stored procedures in projects/db" }],
    };

    private static TriggerInfo ToInfo(AgentTrigger t) =>
        new(t.Id, AgentSpecValidator.TriggerName(t.Type), t.Cron, t.Path, t.Pattern, t.Input, t.Enabled, t.NextRunAt, t.LastRunAt, t.LastError, t.WebhookSecretHash is not null);

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    internal static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
