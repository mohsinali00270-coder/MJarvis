using Jarvis.Core.Entities;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Infrastructure.Tools;

public interface IToolRegistry
{
    IReadOnlyList<ITool> All { get; }
    ITool? Get(string name);
}

public sealed class ToolRegistry(IEnumerable<ITool> tools) : IToolRegistry
{
    private readonly Dictionary<string, ITool> _byName = tools.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<ITool> All => _byName.Values.OrderBy(t => t.Name).ToList();
    public ITool? Get(string name) => _byName.GetValueOrDefault(name);
}

public sealed record ToolInfo(string Name, string Description, RiskLevel Risk, bool IsReadOnly, bool UntrustedOutput, ToolPermission Permission, bool Enabled);

/// <summary>
/// SEC-3: permission per tool. Off = never; Ask = approval every time; Auto = run without asking.
/// Auto is honoured only for Low-risk calls: anything Medium or High always asks (FR-T2).
/// </summary>
public sealed class ToolPermissionService(IDbContextFactory<JarvisDbContext> dbFactory, IToolRegistry registry, IAuditLogger audit)
{
    private Dictionary<string, (ToolPermission Permission, bool Enabled)>? _cache;


    public static ToolPermission DefaultFor(ITool t) => t.Risk == RiskLevel.Low ? ToolPermission.Auto : ToolPermission.Ask;

    /// <summary>Registers built-in tools in the Tools table (FR-T1) and keeps their schema and risk in sync.</summary>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Tools.ToDictionaryAsync(t => t.Name, StringComparer.OrdinalIgnoreCase, ct);
        foreach (var tool in registry.All)
        {
            if (!rows.TryGetValue(tool.Name, out var row))
            {
                row = new ToolDefinition { Name = tool.Name, Permission = DefaultFor(tool) };
                db.Tools.Add(row);
            }
            row.Description = tool.Description;
            row.Schema = tool.InputSchema.ToJsonString();
            row.RiskLevel = tool.Risk;
            if (tool.Risk != RiskLevel.Low && row.Permission == ToolPermission.Auto) row.Permission = ToolPermission.Ask;
        }
        await db.SaveChangesAsync(ct);
        _cache = null;
    }

    public async Task<IReadOnlyList<ToolInfo>> ListAsync(CancellationToken ct = default)
    {
        var map = await MapAsync(ct);
        return registry.All.Select(t =>
        {
            var (p, enabled) = map.TryGetValue(t.Name, out var e) ? e : (DefaultFor(t), true);
            return new ToolInfo(t.Name, t.Description, t.Risk, t.IsReadOnly, t.ProducesUntrustedOutput, p, enabled);
        }).ToList();
    }

    public async Task<ToolPermission> GetAsync(string tool, CancellationToken ct = default)
    {
        var map = await MapAsync(ct);
        if (!map.TryGetValue(tool, out var entry)) return registry.Get(tool) is { } t ? DefaultFor(t) : ToolPermission.Off;
        return entry.Enabled ? entry.Permission : ToolPermission.Off;
    }

    public async Task SetAsync(string actor, string tool, ToolPermission permission, CancellationToken ct = default)
    {
        var t = registry.Get(tool) ?? throw new InvalidOperationException($"Unknown tool {tool}");
        if (permission == ToolPermission.Auto && t.Risk != RiskLevel.Low)
            throw new InvalidOperationException("Only low-risk tools can be auto-approved (SEC-3).");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Tools.FirstOrDefaultAsync(x => x.Name == tool, ct)
                  ?? db.Tools.Add(new ToolDefinition { Name = tool, RiskLevel = t.Risk, Schema = t.InputSchema.ToJsonString() }).Entity;
        row.Permission = permission;
        row.IsEnabled = permission != ToolPermission.Off;
        await db.SaveChangesAsync(ct);
        _cache = null;
        await audit.LogAsync(actor, "tool.permission", new { tool, permission = permission.ToString() }, ct);
    }

    private async Task<Dictionary<string, (ToolPermission Permission, bool Enabled)>> MapAsync(CancellationToken ct)
    {
        if (_cache is { } c) return c;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var map = await db.Tools.AsNoTracking().ToDictionaryAsync(t => t.Name, t => (t.Permission, t.IsEnabled), StringComparer.OrdinalIgnoreCase, ct);
        _cache = map;
        return map;
    }
}
