using System.Collections.Concurrent;
using System.Net.Http.Json;
using Jarvis.Core.Entities;
using Jarvis.Core.Security;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Email;
using Jarvis.Infrastructure.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Jarvis.Infrastructure.Notifications;

/// <summary>
/// Section 12 (notifications): in-app toasts for every event, plus Telegram and email for the kinds the user chose
/// (task done, failed, approval needed). Push channels never carry task output, only the title and a link.
/// </summary>
public sealed class NotificationService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    ISecretVault vault,
    IHttpClientFactory http,
    EmailService email,
    ILogger<NotificationService> log)
{
    public const string TelegramClient = "telegram";

    /// <summary>Raised for every new notification (the web layer shows a toast to that user).</summary>
    public event Action<Notification>? Raised;

    public async Task<Notification> NotifyAsync(string userId, NotificationKind kind, string title, string body = "", string? link = null, CancellationToken ct = default)
    {
        var n = new Notification { UserId = userId, Kind = kind, Title = Clip(title, 300), Body = Clip(body, 2000), Link = link };
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.Notifications.Add(n);
            await db.SaveChangesAsync(ct);
        }
        try { Raised?.Invoke(n); }
        catch (Exception ex) { log.LogWarning(ex, "Notification listener failed"); }

        var prefs = await GetPrefsAsync(userId, ct);
        if (!Wants(prefs, kind)) return n;
        var text = $"JARVIS: {n.Title}{(n.Body.Length > 0 ? "\n" + Clip(n.Body, 300) : "")}";
        if (prefs.TelegramChatId is { Length: > 0 } chat && vault.Unprotect(prefs.TelegramTokenCipher) is { Length: > 0 } token)
        {
            try { await SendTelegramAsync(token, chat, text, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Telegram notification failed: {Message}", ex.Message); }
        }
        if (prefs.EmailTo is { Length: > 0 } to)
        {
            try
            {
                var (account, password) = await email.GetAsync(userId, null, ct);
                var m = new MimeMessage { Subject = "JARVIS: " + n.Title, Body = new TextPart("plain") { Text = text } };
                m.From.Add(new MailboxAddress("JARVIS", account.Address));
                m.To.Add(MailboxAddress.Parse(to));
                await email.Transport.SendAsync(account, password, m, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Email notification failed: {Message}", ex.Message); }
        }
        return n;
    }

    public static bool Wants(NotificationPrefs p, NotificationKind kind) => kind switch
    {
        NotificationKind.TaskDone => p.OnDone,
        NotificationKind.TaskFailed => p.OnFailed,
        NotificationKind.ApprovalNeeded => p.OnApproval,
        _ => false, // Info stays in the app
    };

    public async Task SendTelegramAsync(string token, string chatId, string text, CancellationToken ct)
    {
        var res = await http.CreateClient(TelegramClient).PostAsJsonAsync($"https://api.telegram.org/bot{token}/sendMessage",
            new { chat_id = chatId, text, disable_web_page_preview = true }, ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Telegram answered {(int)res.StatusCode}.");
    }

    public async Task<NotificationPrefs> GetPrefsAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.NotificationPrefs.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct) ?? new NotificationPrefs { UserId = userId };
    }

    /// <summary>Saves preferences. <paramref name="telegramToken"/>: null keeps the stored token, "" removes it.</summary>
    public async Task SavePrefsAsync(string userId, NotificationPrefs input, string? telegramToken, CancellationToken ct = default)
    {
        if (input.EmailTo is { Length: > 0 } to && !EmailService.IsAddress(to)) throw new Core.Tools.ToolException($"'{to}' is not a valid email address.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var p = await db.NotificationPrefs.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (p is null) db.NotificationPrefs.Add(p = new NotificationPrefs { UserId = userId });
        p.OnDone = input.OnDone;
        p.OnFailed = input.OnFailed;
        p.OnApproval = input.OnApproval;
        p.TelegramChatId = string.IsNullOrWhiteSpace(input.TelegramChatId) ? null : input.TelegramChatId.Trim();
        p.EmailTo = string.IsNullOrWhiteSpace(input.EmailTo) ? null : input.EmailTo.Trim();
        if (telegramToken is not null) p.TelegramTokenCipher = telegramToken.Length == 0 ? null : vault.Protect(telegramToken.Trim());
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<Notification>> ListAsync(string userId, int limit = 50, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Notifications.AsNoTracking().Where(n => n.UserId == userId).OrderByDescending(n => n.CreatedAt).Take(limit).ToListAsync(ct);
    }

    public async Task<int> UnreadCountAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Notifications.CountAsync(n => n.UserId == userId && n.ReadAt == null, ct);
    }

    public async Task MarkAllReadAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        await db.Notifications.Where(n => n.UserId == userId && n.ReadAt == null).ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), ct);
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}

/// <summary>Turns task status changes into notifications: done, failed, waiting for approval (top-level tasks only).</summary>
public sealed class TaskNotifier(TaskEvents events, IDbContextFactory<JarvisDbContext> dbFactory, NotificationService notifications, ILogger<TaskNotifier> log) : IHostedService
{
    private readonly ConcurrentDictionary<Guid, JarvisTaskStatus> _last = new();

    public Task StartAsync(CancellationToken ct) { events.Changed += OnChanged; return Task.CompletedTask; }
    public Task StopAsync(CancellationToken ct) { events.Changed -= OnChanged; return Task.CompletedTask; }

    private void OnChanged(TaskChanged e) => _ = Task.Run(async () =>
    {
        try { await HandleAsync(e, CancellationToken.None); }
        catch (Exception ex) { log.LogWarning(ex, "Task notification failed for {Task}", e.TaskId); }
    });

    internal async Task<Notification?> HandleAsync(TaskChanged e, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.Tasks.AsNoTracking().Where(x => x.Id == e.TaskId)
            .Select(x => new { x.Id, x.UserId, x.Title, x.Status, x.ParentTaskId, x.Error }).FirstOrDefaultAsync(ct);
        if (t is null || t.ParentTaskId is not null) return null;
        var previous = _last.TryGetValue(t.Id, out var p) ? p : (JarvisTaskStatus?)null;
        if (previous == t.Status || !_last.TryUpdateOrAdd(t.Id, t.Status, previous)) return null;
        if (_last.Count > 5000) _last.Clear();
        NotificationKind kind;
        string title;
        switch (t.Status)
        {
            case JarvisTaskStatus.Done: kind = NotificationKind.TaskDone; title = $"Done: {t.Title}"; break;
            case JarvisTaskStatus.Failed: kind = NotificationKind.TaskFailed; title = $"Failed: {t.Title}"; break;
            case JarvisTaskStatus.WaitingForApproval: kind = NotificationKind.ApprovalNeeded; title = $"Needs your approval: {t.Title}"; break;
            default: return null;
        }
        return await notifications.NotifyAsync(t.UserId, kind, title, t.Status == JarvisTaskStatus.Failed ? t.Error ?? "" : "", $"/tasks/{t.Id}", ct);
    }
}

internal static class ConcurrentExtensions
{
    /// <summary>Sets the value only if it is still <paramref name="expected"/> (null = absent). False when another thread won.</summary>
    public static bool TryUpdateOrAdd<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> d, TKey key, TValue value, TValue? expected)
        where TKey : notnull where TValue : struct =>
        expected is { } old ? d.TryUpdate(key, value, old) : d.TryAdd(key, value);
}
