using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Ical.Net;
using Calendar = Ical.Net.Calendar;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Automation;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Tools;
using Microsoft.Extensions.Options;
using Jarvis.Infrastructure.Options;

namespace Jarvis.Infrastructure.Email;

/// <summary>Searches an email folder. Read-only; results are outside content (SEC-6).</summary>
public sealed class EmailSearchTool(EmailService email) : ITool
{
    public string Name => "email_search";
    public string Description => "Search email: by words, sender, subject, age or unread. Returns uid, date, sender and subject. Use email_read for the body.";
    public JsonObject InputSchema => S.Obj([],
        ("text", S.Str("Words to find in subject, body or sender.")),
        ("from", S.Str("Sender contains.")),
        ("subject", S.Str("Subject contains.")),
        ("sinceDays", S.Int("Only the last N days.")),
        ("unreadOnly", S.Bool("Only unread messages.")),
        ("folder", S.Str("Folder (default INBOX).")),
        ("limit", S.Int("Max results (default 20, max 50).")),
        ("account", S.Str("Account name (default: the default account).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Search email{(input.Str("text") is { Length: > 0 } t ? $" for \"{t}\"" : "")}{(input.Str("from") is { Length: > 0 } f ? $" from {f}" : "")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (account, password) = await email.GetAsync(ctx.UserId, input.Str("account"), ct);
        var q = new MailQuery(input.Str("text"), input.Str("from"), input.Str("subject"),
            input["sinceDays"] is null ? null : input.Int("sinceDays", 7, 1, 3650), input.Bool("unreadOnly"),
            input.Str("folder") is { Length: > 0 } f ? f : "INBOX", input.Int("limit", 20, 1, 50));
        var found = await email.Transport.SearchAsync(account, password, q, ct);
        if (found.Count == 0) return ToolResult.Ok($"No messages found in {account.Name}/{q.Folder}.");
        var sb = new StringBuilder($"{found.Count} message(s) in {account.Name}/{q.Folder}:\n\n| uid | date | from | subject |\n|---|---|---|---|\n");
        foreach (var m in found)
            sb.AppendLine($"| {m.Uid} | {m.Date.LocalDateTime:yyyy-MM-dd HH:mm} | {Cell(m.From)} | {(m.Unread ? "**" : "")}{Cell(m.Subject)}{(m.Unread ? "**" : "")} |");
        return ToolResult.Ok(sb.ToString(), untrusted: true);
    }

    internal static string Cell(string s) => BrowserAgent.Clip(s.Replace("|", "\\|").Replace("\n", " "), 80);
}

/// <summary>Reads one message (headers, text, attachment names) without marking it read.</summary>
public sealed class EmailReadTool(EmailService email) : ITool
{
    public string Name => "email_read";
    public string Description => "Read one email by uid (from email_search): headers, text body and attachment names. Does not mark it as read.";
    public JsonObject InputSchema => S.Obj(["uid"], ("uid", S.Int("Message uid.")), ("folder", S.Str("Folder (default INBOX).")), ("account", S.Str("Account name.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult($"Read email {input.Str("uid")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (account, password) = await email.GetAsync(ctx.UserId, input.Str("account"), ct);
        var m = await email.Transport.ReadAsync(account, password, input.Str("folder") is { Length: > 0 } f ? f : "INBOX", (uint)input.Int("uid", 0, 0), ct)
                ?? throw new ToolException($"No message with uid {input.Str("uid")}.");
        return ToolResult.Ok(Format(m), untrusted: true);
    }

    public static string Format(MailContent m) =>
        $"From: {m.From}\nTo: {m.To}\n{(m.Cc.Length > 0 ? $"Cc: {m.Cc}\n" : "")}Date: {m.Date.LocalDateTime:yyyy-MM-dd HH:mm}\nSubject: {m.Subject}\n" +
        (m.Attachments.Count > 0 ? $"Attachments: {string.Join(", ", m.Attachments)}\n" : "") + $"\n{m.Text}";
}

/// <summary>Shared input handling for draft and send.</summary>
internal static class MailInput
{
    public static JsonObject Schema => S.Obj(["to", "body"],
        ("to", S.Str("Recipients, comma-separated.")),
        ("cc", S.Str("Cc recipients, comma-separated.")),
        ("subject", S.Str("Subject (for a reply, leave empty to use \"Re: …\").")),
        ("body", S.Str("Plain-text body.")),
        ("replyToUid", S.Int("uid of the inbox message this replies to (keeps the thread).")),
        ("attachments", S.Array("Workspace files to attach.", S.Str("path"))),
        ("account", S.Str("Account name.")));

    public static async Task<(EmailAccount Account, string Password, MimeKit.MimeMessage Message)> BuildAsync(
        EmailService email, WorkspaceGuard guard, JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (account, password) = await email.GetAsync(ctx.UserId, input.Str("account"), ct);
        MailContent? original = null;
        if (input["replyToUid"] is not null)
            original = await email.Transport.ReadAsync(account, password, "INBOX", (uint)input.Int("replyToUid", 0, 0), ct)
                       ?? throw new ToolException("The message being replied to was not found.");
        var files = BrowserTaskTool.Strings(input["attachments"]).Select(p =>
        {
            var full = guard.Resolve(p);
            return File.Exists(full) ? full : throw new ToolException($"Attachment '{p}' does not exist.");
        }).ToList();
        var mail = new OutgoingMail([input.Required("to")], [input.Str("cc") ?? ""], input.Str("subject") ?? "", input.Required("body"),
            original?.Uid, files);
        return (account, password, EmailService.Build(account, mail, original));
    }

    public static string Preview(JsonObject input, string verb) =>
        $"{verb}\nTo: {input.Str("to")}\n{(input.Str("cc") is { Length: > 0 } cc ? $"Cc: {cc}\n" : "")}" +
        $"Subject: {(input.Str("subject") is { Length: > 0 } s ? s : input["replyToUid"] is not null ? "Re: (original subject)" : "(none)")}\n" +
        (input["attachments"] is JsonArray { Count: > 0 } a ? $"Attachments: {string.Join(", ", a)}\n" : "") +
        $"\n{ToolInput.Truncate(input.Str("body") ?? "", 4000)}";
}

/// <summary>Saves a message to the Drafts folder. Nothing is sent.</summary>
public sealed class EmailDraftTool(EmailService email, WorkspaceGuard guard) : ITool
{
    public string Name => "email_draft";
    public string Description => "Write an email (or a reply, with replyToUid) and save it in the Drafts folder for the user to check and send. Nothing is sent.";
    public JsonObject InputSchema => MailInput.Schema;
    public RiskLevel Risk => RiskLevel.Medium;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult(MailInput.Preview(input, "Save this draft (not sent):"));

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (account, password, message) = await MailInput.BuildAsync(email, guard, input, ctx, ct);
        await email.Transport.SaveDraftAsync(account, password, message, ct);
        return ToolResult.Ok($"Draft saved in {account.Name}/Drafts: \"{message.Subject}\" to {message.To}.");
    }
}

/// <summary>Sends an email. High risk: always shown in full and approved first; blocked when built from untrusted content (SEC-6).</summary>
public sealed class EmailSendTool(EmailService email, WorkspaceGuard guard, Jarvis.Core.Security.IAuditLogger audit) : ITool
{
    public string Name => "email_send";
    public string Description => "Send an email (or a reply, with replyToUid) now. Prefer email_draft unless the user asked to send.";
    public JsonObject InputSchema => MailInput.Schema;
    public RiskLevel Risk => RiskLevel.High;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult(MailInput.Preview(input, "SEND this email now:"));

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (account, password, message) = await MailInput.BuildAsync(email, guard, input, ctx, ct);
        await email.Transport.SendAsync(account, password, message, ct);
        await audit.LogAsync(ctx.UserId, "email.send", new { account = account.Name, to = message.To.ToString(), cc = message.Cc.ToString(), message.Subject, ctx.TaskId }, ct);
        return ToolResult.Ok($"Sent \"{message.Subject}\" from {account.Address} to {message.To}.");
    }
}

/// <summary>Upcoming events from ICS calendars (URLs or files). Read-only.</summary>
public sealed class CalendarEventsTool(IHttpClientFactory http, WorkspaceGuard guard, UserSettingsService settings) : ITool
{
    public string Name => "calendar_events";
    public string Description => "List calendar events in the next N days (default 7) from the user's calendars (ICS links set in Settings) or a given ICS URL or file. Recurring events are expanded.";
    public JsonObject InputSchema => S.Obj([],
        ("source", S.Str("ICS URL (https or webcal) or workspace .ics file; default: the calendars in Settings.")),
        ("days", S.Int("Days ahead (default 7, max 90).")),
        ("pastDays", S.Int("Also include the last N days (default 0).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Read calendar events for the next {input.Int("days", 7, 1, 90)} days");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var sources = input.Str("source") is { Length: > 0 } one ? [one] : (await settings.GetAsync(ctx.UserId, ct)).CalendarUrls;
        if (sources.Count == 0) throw new ToolException("No calendar is set up. Add an ICS link in Settings → Calendar, or pass source.");
        var from = DateTime.Today.AddDays(-input.Int("pastDays", 0, 0, 90));
        var to = DateTime.Today.AddDays(input.Int("days", 7, 1, 90) + 1);
        var events = new List<(DateTime Start, DateTime? End, bool AllDay, string Summary, string? Location, string Calendar)>();
        var errors = new List<string>();
        foreach (var src in sources)
        {
            try
            {
                var text = await LoadAsync(src, ct);
                events.AddRange(Expand(text, from, to).Select(e => (e.Start, e.End, e.AllDay, e.Summary, e.Location, Short(src))));
            }
            catch (ToolException ex) { errors.Add($"{Short(src)}: {ex.Message}"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add($"{Short(src)}: could not read the calendar ({ex.GetType().Name})."); }
        }
        var sb = new StringBuilder();
        if (events.Count == 0) sb.AppendLine($"No events between {from:ddd d MMM} and {to.AddDays(-1):ddd d MMM}.");
        foreach (var day in events.OrderBy(e => e.Start).GroupBy(e => e.Start.Date))
        {
            sb.AppendLine($"\n**{day.Key:dddd d MMMM}**");
            foreach (var e in day)
                sb.AppendLine($"- {(e.AllDay ? "all day" : $"{e.Start:HH:mm}{(e.End is { } end ? $"–{end:HH:mm}" : "")}")} {e.Summary}{(e.Location is { Length: > 0 } l ? $" @ {l}" : "")}");
        }
        foreach (var err in errors) sb.AppendLine($"\n⚠ {err}");
        return ToolResult.Ok(sb.ToString().Trim(), untrusted: true);
    }

    private async Task<string> LoadAsync(string src, CancellationToken ct)
    {
        if (src.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) src = "https://" + src[9..];
        if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var (body, _, _) = await SafeWeb.GetStringAsync(http.CreateClient(SafeWeb.HttpClientName), SafeWeb.ParseUrl(src), 5_000_000, ct);
            return body;
        }
        var path = guard.Resolve(src);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : throw new ToolException("file not found.");
    }

    /// <summary>Events overlapping [from, to), in local time, with recurrences expanded.</summary>
    public static IEnumerable<(DateTime Start, DateTime? End, bool AllDay, string Summary, string? Location)> Expand(string ics, DateTime from, DateTime to)
    {
        var cal = Calendar.Load(ics) ?? throw new ToolException("not an iCalendar file.");
        foreach (var o in cal.GetOccurrences(new CalDateTime(from.ToUniversalTime())).TakeWhileBefore(new CalDateTime(to.ToUniversalTime())))
        {
            if (o.Source is not CalendarEvent ev) continue;
            var start = o.Period.StartTime;
            var allDay = !start.HasTime;
            var s = allDay ? start.Value : start.AsUtc.ToLocalTime();
            var endDt = o.Period.EffectiveEndTime;
            DateTime? e = endDt is null ? null : allDay ? endDt.Value : endDt.AsUtc.ToLocalTime();
            if (s >= to || (e ?? s) < from) continue;
            yield return (s, allDay ? null : e, allDay, ev.Summary ?? "(no title)", ev.Location);
        }
    }

    private static string Short(string src) => src.Length <= 60 ? src : src[..30] + "…" + src[^20..];
}

/// <summary>Creates an .ics invitation file in the workspace (attach it with email_send or open it in a calendar app).</summary>
public sealed class CalendarInviteTool(WorkspaceGuard guard) : ITool
{
    public string Name => "calendar_invite";
    public string Description => "Create a calendar invitation (.ics file in the workspace) with title, start, end or duration, location, attendees and notes.";
    public JsonObject InputSchema => S.Obj(["title", "start"],
        ("title", S.Str("Event title.")),
        ("start", S.Str("Local start time, e.g. 2026-12-03 14:00.")),
        ("end", S.Str("Local end time.")),
        ("minutes", S.Int("Duration if no end (default 30).")),
        ("location", S.Str("Place or meeting link.")),
        ("attendees", S.Array("Attendee email addresses.", S.Str("email"))),
        ("notes", S.Str("Description.")),
        ("path", S.Str("Output file (default invites/<title>.ics).")));
    public RiskLevel Risk => RiskLevel.Medium;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (start, end) = Times(input);
        return Task.FromResult($"Create invite \"{input.Required("title")}\" {start:ddd d MMM yyyy HH:mm}–{end:HH:mm}" +
                               (input["attendees"] is JsonArray { Count: > 0 } a ? $" for {string.Join(", ", a)}" : "") + $"\nFile: {OutPath(input)}");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (start, end) = Times(input);
        var attendees = EmailService.Recipients(BrowserTaskTool.Strings(input["attendees"]), "attendees");
        var ev = new CalendarEvent
        {
            Summary = input.Required("title"),
            DtStart = new CalDateTime(start.ToUniversalTime(), "UTC"),
            DtEnd = new CalDateTime(end.ToUniversalTime(), "UTC"),
            Location = input.Str("location"),
            Description = input.Str("notes"),
            Uid = Guid.NewGuid() + "@jarvis",
        };
        foreach (var a in attendees) ev.Attendees.Add(new Attendee("mailto:" + a.Address) { CommonName = a.Name, Rsvp = true });
        var cal = new Calendar { Method = "REQUEST" };
        cal.Events.Add(ev);
        var path = guard.Resolve(OutPath(input));
        if (!path.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)) throw new ToolException("The file must end in .ics.");
        if (File.Exists(path)) throw new ToolException($"{OutPath(input)} already exists; choose another path.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, new CalendarSerializer().SerializeToString(cal), ct);
        return ToolResult.Ok($"Created {Path.GetRelativePath(guard.Workspace, path)}: \"{ev.Summary}\" {start:ddd d MMM yyyy HH:mm}–{end:HH:mm}.");
    }

    private static (DateTime Start, DateTime End) Times(JsonObject input)
    {
        static DateTime Parse(string s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d) ? d
            : throw new ToolException($"'{s}' is not a date and time like 2026-12-03 14:00.");
        var start = Parse(input.Required("start"));
        var end = input.Str("end") is { Length: > 0 } e ? Parse(e) : start.AddMinutes(input.Int("minutes", 30, 5, 24 * 60));
        return end > start ? (start, end) : throw new ToolException("The end must be after the start.");
    }

    private static string OutPath(JsonObject input) => input.Str("path") is { Length: > 0 } p ? p
        : Path.Combine("invites", string.Concat(input.Required("title").Select(c => char.IsLetterOrDigit(c) || c is '-' or ' ' ? c : '_')).Trim() + ".ics");
}
