using Jarvis.Core.Entities;
using Jarvis.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jarvis.Infrastructure.Llm;

/// <summary>Restores today's per-provider counters on start and writes them to ProviderUsage every 30 seconds.</summary>
public sealed class UsagePersistenceService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    UsageTracker tracker,
    TimeProvider time,
    ILogger<UsagePersistenceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RestoreAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await FlushAsync(stoppingToken);
        }
        catch (OperationCanceledException) { }
        finally
        {
            await FlushAsync(CancellationToken.None);
        }
    }

    private async Task RestoreAsync(CancellationToken ct)
    {
        try
        {
            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var rows = await db.ProviderUsage.Where(u => u.Date == today)
                .Join(db.Providers, u => u.ProviderId, p => p.Id, (u, p) => new { p.Name, u.Requests, u.Tokens })
                .ToListAsync(ct);
            foreach (var r in rows) tracker.Seed(r.Name, today, r.Requests, r.Tokens);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not restore provider usage");
        }
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        try
        {
            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var providers = await db.Providers.ToDictionaryAsync(p => p.Name, p => p.Id, StringComparer.OrdinalIgnoreCase, ct);
            foreach (var name in tracker.KnownProviders)
            {
                if (!providers.TryGetValue(name, out var id)) continue;
                var snap = tracker.Snapshot(name);
                var row = await db.ProviderUsage.FindAsync([id, today], ct);
                if (row is null) db.ProviderUsage.Add(new ProviderUsage { ProviderId = id, Date = today, Requests = snap.RequestsToday, Tokens = snap.TokensToday });
                else { row.Requests = snap.RequestsToday; row.Tokens = snap.TokensToday; }
            }
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not persist provider usage");
        }
    }
}
