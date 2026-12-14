using System.Text;
using System.Text.Json;
using Jarvis.Core.Entities;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Infrastructure.Agents;

/// <summary>
/// FR-A3: the portable agent definition (schema "jarvis.agent/v1"), saved as each version and used for export/import.
/// Secrets (webhook tokens) are never part of it.
/// </summary>
public sealed class AgentSpec
{
    public string Schema { get; set; } = "jarvis.agent/v1";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Role { get; set; } = "";
    public string Instructions { get; set; } = "";
    public List<string> Models { get; set; } = [];
    public List<string> Tools { get; set; } = [];
    public string RiskCeiling { get; set; } = "Medium";
    public AgentMemorySpec Memory { get; set; } = new();
    public string Inputs { get; set; } = "";
    public string OutputFormat { get; set; } = "";
    public List<AgentTriggerSpec> Triggers { get; set; } = [];
    public AgentLimitsSpec Limits { get; set; } = new();
    public bool AutoApprovePlan { get; set; } = true;
    public string? Template { get; set; }
}

public sealed class AgentMemorySpec
{
    /// <summary>none, private or shared.</summary>
    public string Scope { get; set; } = "private";
    public bool UseUserMemory { get; set; }
    /// <summary>Knowledge collection names.</summary>
    public List<string> Collections { get; set; } = [];
}

public sealed class AgentTriggerSpec
{
    /// <summary>manual, schedule, fileChange, webhook or email.</summary>
    public string Type { get; set; } = "manual";
    public string? Cron { get; set; }
    public string? Path { get; set; }
    /// <summary>fileChange: file pattern. email: only messages whose sender or subject contains this.</summary>
    public string? Pattern { get; set; }
    /// <summary>email: the email account name to watch (Settings → Email).</summary>
    public string? Account { get; set; }
    public string? Input { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class AgentLimitsSpec
{
    public int MaxSteps { get; set; } = 8;
    public int MaxTokens { get; set; } = 4000;
    public int TimeoutMinutes { get; set; } = 15;
}

/// <summary>What the planner and executor need to know about the agent running a task.</summary>
public sealed record AgentProfile(
    Guid Id, string UserId, string Name, string Role, string Instructions, IReadOnlyList<string> Models,
    IReadOnlySet<string> Tools, RiskLevel RiskCeiling, MemoryScope MemoryScope, IReadOnlyCollection<Guid> CollectionIds,
    string OutputFormat, int MaxSteps, int MaxTokens, TimeSpan Timeout, bool AutoApprovePlan, string MemoryText)
{
    /// <summary>The agent's brief for model-backed steps: role, instructions, output format and its memory.</summary>
    public string Brief()
    {
        var sb = new StringBuilder($"You are the agent \"{Name}\".");
        if (Role.Length > 0) sb.Append($" Role: {Role}.");
        if (Instructions.Length > 0) sb.Append("\nInstructions:\n").Append(Instructions);
        if (OutputFormat.Length > 0) sb.Append("\nExpected output format: ").Append(OutputFormat);
        if (MemoryText.Length > 0) sb.Append("\nWhat you remember:\n").Append(MemoryText);
        return sb.ToString();
    }
}

public interface IAgentProfiles
{
    /// <summary>With <paramref name="teamRunId"/>, agents with shared memory also get the team's shared notes.</summary>
    Task<AgentProfile?> GetAsync(Guid agentId, CancellationToken ct = default, Guid? teamRunId = null);
}

/// <summary>Loads agent profiles for the task engine (kept separate from AgentService to avoid a dependency cycle).</summary>
public sealed class AgentProfileStore(IDbContextFactory<JarvisDbContext> dbFactory) : IAgentProfiles
{
    public async Task<AgentProfile?> GetAsync(Guid agentId, CancellationToken ct = default, Guid? teamRunId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var a = await db.Agents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == agentId, ct);
        if (a is null) return null;

        var memory = new StringBuilder();
        if (a.MemoryScope != MemoryScope.None)
        {
            foreach (var f in await db.MemoryFacts.AsNoTracking().Where(f => f.AgentId == a.Id).OrderByDescending(f => f.UpdatedAt).Take(40).Select(f => f.Fact).ToListAsync(ct))
                memory.Append("- ").Append(f).Append('\n');
        }
        if (a.MemoryScope == MemoryScope.Shared && teamRunId is { } runId &&
            await db.TeamRuns.Where(r => r.Id == runId).Select(r => (Guid?)r.TeamId).FirstOrDefaultAsync(ct) is { } teamId)
        {
            foreach (var f in await db.MemoryFacts.AsNoTracking().Where(f => f.TeamId == teamId).OrderByDescending(f => f.UpdatedAt).Take(40).Select(f => f.Fact).ToListAsync(ct))
                memory.Append("- (team) ").Append(f).Append('\n');
        }
        if (a.UseUserMemory)
        {
            foreach (var f in await db.MemoryFacts.AsNoTracking().Where(f => f.UserId == a.UserId && f.AgentId == null).OrderBy(f => f.Category).Take(30).Select(f => f.Fact).ToListAsync(ct))
                memory.Append("- (about the user) ").Append(f).Append('\n');
        }
        return new AgentProfile(a.Id, a.UserId, a.Name, a.Role, a.Instructions, ReadList(a.ModelPrefsJson),
            ReadList(a.ToolsJson).ToHashSet(StringComparer.OrdinalIgnoreCase), a.RiskCeiling, a.MemoryScope,
            a.MemoryScope == MemoryScope.None ? [] : ReadGuids(a.CollectionsJson),
            a.OutputFormat, a.MaxSteps, a.MaxTokens, TimeSpan.FromMinutes(a.TimeoutMinutes), a.AutoApprovePlan, memory.ToString().TrimEnd());
    }

    internal static List<string> ReadList(string json)
    {
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    internal static List<Guid> ReadGuids(string json)
    {
        try { return JsonSerializer.Deserialize<List<Guid>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}

/// <summary>A view of the tool registry limited to one agent's tools (used for planning and validation).</summary>
public sealed class AgentToolView(IToolRegistry inner, IReadOnlySet<string> allowed) : IToolRegistry
{
    public IReadOnlyList<Core.Tools.ITool> All => inner.All.Where(t => allowed.Contains(t.Name)).ToList();
    public Core.Tools.ITool? Get(string name) => allowed.Contains(name) ? inner.Get(name) : null;
}

public static class AgentSpecValidator
{
    public const int MaxStepsLimit = 20;

    /// <summary>Returns problems that block saving. Unknown collections are reported too (they cannot be resolved).</summary>
    public static List<string> Validate(AgentSpec s, IToolRegistry tools, IReadOnlySet<string> knownProviders)
    {
        var errors = new List<string>();
        if (s.Schema != "jarvis.agent/v1") errors.Add($"Unsupported schema '{s.Schema}' (expected jarvis.agent/v1).");
        if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Trim().Length > 80) errors.Add("Name is required (up to 80 characters).");
        if (s.Instructions.Length > 20_000) errors.Add("Instructions are longer than 20,000 characters.");
        if (s.Tools.Count == 0) errors.Add("Choose at least one tool (compose lets the agent write answers).");
        foreach (var t in s.Tools.Where(t => tools.Get(t) is null)) errors.Add($"Unknown tool '{t}'.");
        if (!Enum.TryParse<RiskLevel>(s.RiskCeiling, true, out var ceiling)) errors.Add($"Risk ceiling must be Low, Medium or High, not '{s.RiskCeiling}'.");
        else
        {
            foreach (var t in s.Tools.Select(tools.Get).Where(t => t is not null && t.Risk > ceiling))
                errors.Add($"Tool '{t!.Name}' is {t.Risk} risk, above the agent's ceiling ({ceiling}). Raise the ceiling or remove the tool.");
        }
        foreach (var m in s.Models)
        {
            if (!ModelRouter.TryParseEntry(m, out var provider, out _)) errors.Add($"Model '{m}' must look like provider:model.");
            else if (!knownProviders.Contains(provider)) errors.Add($"Model '{m}' uses an unknown provider '{provider}'.");
        }
        if (s.Memory.Scope is not ("none" or "private" or "shared")) errors.Add("Memory scope must be none, private or shared.");
        if (s.Limits.MaxSteps is < 1 or > MaxStepsLimit) errors.Add($"Max steps must be 1–{MaxStepsLimit}.");
        if (s.Limits.MaxTokens is < 256 or > 200_000) errors.Add("Max tokens must be 256–200,000.");
        if (s.Limits.TimeoutMinutes is < 1 or > 240) errors.Add("Timeout must be 1–240 minutes.");
        foreach (var t in s.Triggers)
        {
            switch (t.Type)
            {
                case "manual" or "webhook": break;
                case "schedule":
                    if (!TryParseCron(t.Cron, out var why)) errors.Add($"Schedule '{t.Cron}': {why}");
                    break;
                case "fileChange":
                    if (string.IsNullOrWhiteSpace(t.Path)) errors.Add("A file-change trigger needs a folder path.");
                    break;
                case "email":
                    if (string.IsNullOrWhiteSpace(t.Account)) errors.Add("An email trigger needs the name of an email account (Settings → Email).");
                    break;
                default:
                    errors.Add($"Unknown trigger type '{t.Type}'.");
                    break;
            }
        }
        return errors;
    }

    public static bool TryParseCron(string? expr, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(expr)) { error = "a cron expression is required, e.g. \"0 9 * * 1\" (Mondays 09:00)."; return false; }
        try
        {
            Cronos.CronExpression.Parse(expr.Trim());
            return true;
        }
        catch (Cronos.CronFormatException ex)
        {
            error = "not a valid 5-field cron expression (" + ex.Message + ")";
            return false;
        }
    }

    public static AgentTriggerType ParseTriggerType(string t) => t switch
    {
        "schedule" => AgentTriggerType.Schedule,
        "fileChange" => AgentTriggerType.FileChange,
        "webhook" => AgentTriggerType.Webhook,
        "email" => AgentTriggerType.Email,
        _ => AgentTriggerType.Manual,
    };

    public static string TriggerName(AgentTriggerType t) => t switch
    {
        AgentTriggerType.Schedule => "schedule",
        AgentTriggerType.FileChange => "fileChange",
        AgentTriggerType.Webhook => "webhook",
        AgentTriggerType.Email => "email",
        _ => "manual",
    };
}
