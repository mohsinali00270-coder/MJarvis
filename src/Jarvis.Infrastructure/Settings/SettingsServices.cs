using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Settings;

public sealed class UserSettingsService(IDbContextFactory<JarvisDbContext> dbFactory, IAuditLogger audit)
{
    public async Task<UserSettings> GetAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var json = await db.Users.Where(u => u.Id == userId).Select(u => u.SettingsJson).FirstOrDefaultAsync(ct);
        return UserSettings.Parse(json);
    }

    public async Task SaveAsync(string userId, UserSettings settings, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.SettingsJson, settings.ToJson()), ct);
        await audit.LogAsync(userId, "settings.update", new { settings.PrivateMode, settings.ToolsReadOnly, settings.Theme, hasPersona = settings.Persona is { Length: > 0 } }, ct);
    }
}

public sealed record ProviderStatus(
    string Name, string BaseUrl, bool Enabled, bool IsLocal, bool TrainsOnData, bool HasKey, string KeySource,
    ProviderLimits Limits, UsageSnapshot Usage, string? Notes);

/// <summary>Backs the Settings screen: provider keys (encrypted), enable/disable, routing table and usage dashboard.</summary>
public sealed class ProviderAdminService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    IProviderCatalog catalog,
    IUsageTracker usage,
    ISecretVault vault,
    IAuditLogger audit,
    IOptionsMonitor<JarvisOptions> options)
{
    public async Task<IReadOnlyList<ProviderStatus>> GetStatusAsync(CancellationToken ct = default)
    {
        var providers = await catalog.GetAsync(ct);
        return providers.Values
            .OrderBy(p => p.IsLocal ? 0 : 1).ThenBy(p => p.Name)
            .Select(p => new ProviderStatus(p.Name, p.Endpoint.BaseUrl, p.Enabled, p.IsLocal, p.TrainsOnData,
                p.HasKey, p.KeySource, p.Limits, usage.Snapshot(p.Name), p.Notes))
            .ToList();
    }

    public IReadOnlyDictionary<string, List<string>> Routes => options.CurrentValue.Routing.Routes;

    /// <summary>Saves a key encrypted; an empty value removes the saved key. The key is never returned or logged.</summary>
    public async Task SetKeyAsync(string actor, string provider, string? apiKey, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Providers.FirstOrDefaultAsync(p => p.Name == provider, ct)
                  ?? throw new InvalidOperationException($"Unknown provider {provider}");
        row.EncryptedKey = string.IsNullOrWhiteSpace(apiKey) ? null : vault.Protect(apiKey.Trim());
        await db.SaveChangesAsync(ct);
        catalog.Invalidate();
        await audit.LogAsync(actor, row.EncryptedKey is null ? "provider.key.remove" : "provider.key.set", new { provider }, ct);
    }

    public async Task SetEnabledAsync(string actor, string provider, bool enabled, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.Providers.Where(p => p.Name == provider)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsEnabled, enabled), ct);
        if (n == 0) throw new InvalidOperationException($"Unknown provider {provider}");
        catalog.Invalidate();
        await audit.LogAsync(actor, "provider.enabled", new { provider, enabled }, ct);
    }
}
