using System.Collections.Concurrent;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jarvis.Infrastructure.Agents;

/// <summary>
/// FR-A5 / FR-C8: runs agents on their schedules (cron) and when watched folders change.
/// A trigger is skipped while the agent still has an active run, so runs never pile up behind a pending approval.
/// </summary>
public sealed class AgentScheduler(
    IDbContextFactory<JarvisDbContext> dbFactory,
    AgentService agents,
    WorkspaceGuard guard,
    Jarvis.Infrastructure.Email.EmailService email,
    TimeProvider time,
    ILogger<AgentScheduler> logger) : BackgroundService
{
    private readonly Dictionary<Guid, FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _changed = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastEvent = new();
    private readonly object _gate = new();
    private volatile bool _refresh = true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        agents.Changed += () => _refresh = true;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), time);
        var tick = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (_refresh || tick % 12 == 0) { _refresh = false; await RefreshWatchersAsync(stoppingToken); }
                    if (tick % 6 == 0) await RunDueSchedulesAsync(stoppingToken); // every 30 s
                    await RunFileTriggersAsync(stoppingToken);
                    if (tick % 12 == 6) await RunEmailTriggersAsync(stoppingToken); // every 60 s
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Agent scheduler tick failed");
                }
                tick++;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task<int> RunDueSchedulesAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var due = await db.AgentTriggers.AsNoTracking()
            .Where(t => t.Type == AgentTriggerType.Schedule && t.Enabled && t.NextRunAt != null && t.NextRunAt <= now)
            .Join(db.Agents.Where(a => a.IsEnabled), t => t.AgentId, a => a.Id, (t, a) => new { Trigger = t, a.UserId })
            .ToListAsync(ct);
        var started = 0;
        foreach (var d in due)
        {
            if (await agents.HasActiveRunAsync(d.Trigger.AgentId, ct))
            {
                await agents.MarkTriggerAsync(d.Trigger.Id, "Skipped: the previous run is still active (waiting for approval?).", ct, advanceSchedule: true);
                continue;
            }
            try
            {
                await agents.RunAsync(d.UserId, d.Trigger.AgentId, d.Trigger.Input ?? "", "schedule", inputUntrusted: false, ct: ct);
                await agents.MarkTriggerAsync(d.Trigger.Id, null, ct, advanceSchedule: true);
                started++;
            }
            catch (Exception ex) when (ex is ToolException or PlanningException)
            {
                logger.LogWarning("Scheduled run of agent {Agent} failed to start: {Message}", d.Trigger.AgentId, ex.Message);
                await agents.MarkTriggerAsync(d.Trigger.Id, ex.Message, ct, advanceSchedule: true);
            }
        }
        // Schedules that never got a next time (new, or cron changed) get one now.
        var missing = await db.AgentTriggers.Where(t => t.Type == AgentTriggerType.Schedule && t.Enabled && t.NextRunAt == null && t.Cron != null).ToListAsync(ct);
        foreach (var t in missing) t.NextRunAt = agents.NextOccurrence(t.Cron!);
        if (missing.Count > 0) await db.SaveChangesAsync(ct);
        return started;
    }

    /// <summary>
    /// Email triggers: new inbox messages (after the trigger was saved) that match the filter start the agent,
    /// with the message as untrusted input (SEC-6). At most 5 per poll; the rest wait for the next poll.
    /// </summary>
    internal async Task<int> RunEmailTriggersAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var triggers = await db.AgentTriggers.AsNoTracking()
            .Where(t => t.Type == AgentTriggerType.Email && t.Enabled && t.Account != null)
            .Join(db.Agents.Where(a => a.IsEnabled), t => t.AgentId, a => a.Id, (t, a) => new { Trigger = t, a.UserId }).ToListAsync(ct);
        var started = 0;
        foreach (var d in triggers)
        {
            var t = d.Trigger;
            try
            {
                var (account, password) = await email.GetAsync(d.UserId, t.Account, ct);
                var after = t.LastUid is { } last ? (uint)last : uint.MaxValue;
                var (messages, maxUid) = await email.Transport.NewSinceAsync(account, password, after, t.LastUid is null ? 0 : 5, ct);
                long seen = t.LastUid ?? maxUid; // the first poll only records where the inbox is
                var runs = 0;
                foreach (var m in messages)
                {
                    var filter = t.Pattern ?? "";
                    if (filter.Length > 0 && !m.From.Contains(filter, StringComparison.OrdinalIgnoreCase) && !m.Subject.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        seen = m.Uid;
                        continue;
                    }
                    if (await agents.HasActiveRunAsync(t.AgentId, ct)) break; // try again next poll
                    var input = $"{t.Input ?? "Handle this email."}\n\nNew email (uid {m.Uid}):\n{TaskTemplates.Fence(Jarvis.Infrastructure.Email.EmailReadTool.Format(m), "email")}";
                    await agents.RunAsync(d.UserId, t.AgentId, input, "email", inputUntrusted: true, ct: ct);
                    seen = m.Uid;
                    runs++;
                }
                await db.AgentTriggers.Where(x => x.Id == t.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUid, seen), ct);
                if (runs > 0) await agents.MarkTriggerAsync(t.Id, null, ct);
                started += runs;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Email trigger {Trigger} failed: {Message}", t.Id, ex.Message);
                await agents.MarkTriggerAsync(t.Id, ex.Message, ct);
            }
        }
        return started;
    }

    private async Task RefreshWatchersAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var triggers = await db.AgentTriggers.AsNoTracking()
            .Where(t => t.Type == AgentTriggerType.FileChange && t.Enabled && t.Path != null)
            .Join(db.Agents.Where(a => a.IsEnabled), t => t.AgentId, a => a.Id, (t, a) => t).ToListAsync(ct);
        lock (_gate)
        {
            foreach (var gone in _watchers.Keys.Except(triggers.Select(t => t.Id)).ToList())
            {
                _watchers[gone].Dispose();
                _watchers.Remove(gone);
            }
            foreach (var t in triggers.Where(t => !_watchers.ContainsKey(t.Id)))
            {
                try
                {
                    var path = guard.Resolve(t.Path); // still allowed?
                    var w = new FileSystemWatcher(path) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                    foreach (var p in (t.Pattern ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) w.Filters.Add(p);
                    var id = t.Id;
                    FileSystemEventHandler h = (_, e) => OnFileEvent(id, path, e.FullPath);
                    w.Created += h;
                    w.Changed += h;
                    w.Deleted += h;
                    w.Renamed += (_, e) => OnFileEvent(id, path, e.FullPath);
                    w.EnableRaisingEvents = true;
                    _watchers[t.Id] = w;
                }
                catch (Exception ex) when (ex is ToolException or ArgumentException or IOException)
                {
                    logger.LogWarning("Cannot watch {Path} for agent trigger {Id}: {Message}", t.Path, t.Id, ex.Message);
                }
            }
        }
    }

    private void OnFileEvent(Guid triggerId, string root, string fullPath)
    {
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        if (ProjectFiles.IsIgnored(rel)) return;
        _changed.GetOrAdd(triggerId, _ => new()).TryAdd(rel, 0);
        _lastEvent[triggerId] = time.GetUtcNow();
    }

    /// <summary>Runs file-change triggers 5 seconds after the last change (editors and copies save in bursts).</summary>
    internal async Task<int> RunFileTriggersAsync(CancellationToken ct)
    {
        var started = 0;
        foreach (var (triggerId, files) in _changed)
        {
            if (!_lastEvent.TryGetValue(triggerId, out var last) || time.GetUtcNow() - last < TimeSpan.FromSeconds(5)) continue;
            if (!_changed.TryRemove(triggerId, out var batch) || batch.IsEmpty) continue;
            started += await FireFileTriggerAsync(triggerId, batch.Keys.OrderBy(k => k).ToList(), ct) ? 1 : 0;
        }
        return started;
    }

    internal async Task<bool> FireFileTriggerAsync(Guid triggerId, IReadOnlyList<string> files, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.AgentTriggers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == triggerId, ct);
        if (t is null) return false;
        var userId = await db.Agents.Where(a => a.Id == t.AgentId).Select(a => a.UserId).FirstAsync(ct);
        if (await agents.HasActiveRunAsync(t.AgentId, ct))
        {
            await agents.MarkTriggerAsync(triggerId, "Skipped: the previous run is still active.", ct);
            return false;
        }
        var input = $"{t.Input ?? "Files changed in the watched folder; handle them."}\n\nWatched folder: {t.Path}\nChanged files:\n" +
                    string.Join("\n", files.Take(100).Select(f => "- " + f));
        try
        {
            // File names come from disk, so the run input is untrusted (SEC-6).
            await agents.RunAsync(userId, t.AgentId, input, "fileChange", inputUntrusted: true, ct: ct);
            await agents.MarkTriggerAsync(triggerId, null, ct);
            return true;
        }
        catch (Exception ex) when (ex is ToolException or PlanningException)
        {
            await agents.MarkTriggerAsync(triggerId, ex.Message, ct);
            return false;
        }
    }

    public override void Dispose()
    {
        lock (_gate) foreach (var w in _watchers.Values) w.Dispose();
        base.Dispose();
    }
}
