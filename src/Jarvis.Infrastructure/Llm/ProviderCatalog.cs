using System.Text.Json;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Llm;

public sealed record ResolvedProvider(
    string Name, bool Enabled, bool IsLocal, bool TrainsOnData, bool HasKey,
    string KeySource, ProviderLimits Limits, ProviderEndpoint Endpoint, string? Notes);

public interface IProviderCatalog
{
    Task<IReadOnlyDictionary<string, ResolvedProvider>> GetAsync(CancellationToken ct = default);
    void Invalidate();
}

/// <summary>
/// Merges provider config (base URL, limits, flags) with the Providers table (enabled flag, encrypted key).
/// Key precedence: key saved in Settings (encrypted) → environment variable → none.
/// </summary>
public sealed class ProviderCatalog(
    IDbContextFactory<JarvisDbContext> dbFactory,
    IOptionsMonitor<JarvisOptions> options,
    ISecretVault vault,
    TimeProvider time) : IProviderCatalog
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyDictionary<string, ResolvedProvider>? _cache;
    private DateTimeOffset _cachedAt;

    public void Invalidate() => _cache = null;

    public async Task<IReadOnlyDictionary<string, ResolvedProvider>> GetAsync(CancellationToken ct = default)
    {
        if (_cache is { } c && time.GetUtcNow() - _cachedAt < CacheFor) return c;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache is { } c2 && time.GetUtcNow() - _cachedAt < CacheFor) return c2;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var rows = await db.Providers.AsNoTracking().ToDictionaryAsync(p => p.Name, StringComparer.OrdinalIgnoreCase, ct);
            var result = new Dictionary<string, ResolvedProvider>(StringComparer.OrdinalIgnoreCase);

            foreach (var (name, cfg) in options.CurrentValue.Providers)
            {
                rows.TryGetValue(name, out var row);
                var (key, source) = ResolveKey(row?.EncryptedKey, cfg.ApiKeyEnv);
                var limits = row is not null ? ParseLimits(row.LimitsJson) ?? cfg.Limits : cfg.Limits;
                result[name] = new ResolvedProvider(
                    name,
                    Enabled: (row?.IsEnabled ?? true) && cfg.Enabled,
                    cfg.IsLocal, cfg.TrainsOnData,
                    HasKey: key is not null, source, limits,
                    new ProviderEndpoint(name, row?.BaseUrl is { Length: > 0 } u ? u : cfg.BaseUrl, key,
                        TimeSpan.FromSeconds(Math.Max(1, cfg.TimeoutSeconds)), cfg.StreamUsage),
                    cfg.Notes);
            }

            _cache = result;
            _cachedAt = time.GetUtcNow();
            return result;
        }
        finally { _gate.Release(); }
    }

    private (string? Key, string Source) ResolveKey(string? encrypted, string? env)
    {
        if (vault.Unprotect(encrypted) is { Length: > 0 } saved) return (saved, "vault");
        if (!string.IsNullOrEmpty(env) && Environment.GetEnvironmentVariable(env) is { Length: > 0 } fromEnv) return (fromEnv, $"env:{env}");
        return (null, "none");
    }

    private static ProviderLimits? ParseLimits(string json)
    {
        try { return JsonSerializer.Deserialize<ProviderLimits>(json); }
        catch (JsonException) { return null; }
    }
}
