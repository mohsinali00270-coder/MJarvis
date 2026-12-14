using AngleSharp.Html.Parser;
using Jarvis.Core.Entities;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Data;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace Jarvis.Infrastructure.Email;

public sealed record MailSummary(uint Uid, DateTimeOffset Date, string From, string Subject, bool Unread);

public sealed record MailContent(
    uint Uid, DateTimeOffset Date, string From, string To, string Cc, string Subject, string Text,
    IReadOnlyList<string> Attachments, string? MessageId, IReadOnlyList<string> References);

public sealed record MailQuery(string? Text = null, string? From = null, string? Subject = null, int? SinceDays = null, bool UnreadOnly = false, string Folder = "INBOX", int Limit = 20);

/// <summary>The IMAP/SMTP side, replaced in tests.</summary>
public interface IMailTransport
{
    Task<IReadOnlyList<MailSummary>> SearchAsync(EmailAccount account, string password, MailQuery query, CancellationToken ct);
    Task<MailContent?> ReadAsync(EmailAccount account, string password, string folder, uint uid, CancellationToken ct);
    /// <summary>Inbox messages with a UID above <paramref name="afterUid"/>, oldest first, plus the highest UID in the inbox.</summary>
    Task<(IReadOnlyList<MailContent> Messages, uint MaxUid)> NewSinceAsync(EmailAccount account, string password, uint afterUid, int max, CancellationToken ct);
    Task SendAsync(EmailAccount account, string password, MimeMessage message, CancellationToken ct);
    Task SaveDraftAsync(EmailAccount account, string password, MimeMessage message, CancellationToken ct);
    Task TestAsync(EmailAccount account, string password, CancellationToken ct);
}

public sealed class MailKitTransport : IMailTransport
{
    private static async Task<ImapClient> ImapAsync(EmailAccount a, string password, CancellationToken ct)
    {
        var client = new ImapClient { Timeout = 30_000 };
        await client.ConnectAsync(a.ImapHost, a.ImapPort, a.ImapPort == 143 ? SecureSocketOptions.StartTlsWhenAvailable : SecureSocketOptions.SslOnConnect, ct);
        await client.AuthenticateAsync(a.Username, password, ct);
        return client;
    }

    public async Task<IReadOnlyList<MailSummary>> SearchAsync(EmailAccount a, string password, MailQuery q, CancellationToken ct)
    {
        using var client = await ImapAsync(a, password, ct);
        var folder = await client.GetFolderAsync(q.Folder, ct);
        await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        SearchQuery query = SearchQuery.All;
        if (q.Text is { Length: > 0 }) query = query.And(SearchQuery.SubjectContains(q.Text).Or(SearchQuery.BodyContains(q.Text)).Or(SearchQuery.FromContains(q.Text)));
        if (q.From is { Length: > 0 }) query = query.And(SearchQuery.FromContains(q.From));
        if (q.Subject is { Length: > 0 }) query = query.And(SearchQuery.SubjectContains(q.Subject));
        if (q.SinceDays is { } days) query = query.And(SearchQuery.DeliveredAfter(DateTime.Today.AddDays(-days)));
        if (q.UnreadOnly) query = query.And(SearchQuery.NotSeen);
        var uids = (await folder.SearchAsync(query, ct)).Reverse().Take(q.Limit).ToList();
        if (uids.Count == 0) return [];
        var items = await folder.FetchAsync(uids, MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.UniqueId, ct);
        return items.OrderByDescending(i => i.Date).Select(i => new MailSummary(i.UniqueId.Id, i.Date, i.Envelope.From.ToString(), i.Envelope.Subject ?? "",
            !(i.Flags ?? MessageFlags.None).HasFlag(MessageFlags.Seen))).ToList();
    }

    public async Task<MailContent?> ReadAsync(EmailAccount a, string password, string folderName, uint uid, CancellationToken ct)
    {
        using var client = await ImapAsync(a, password, ct);
        var folder = await client.GetFolderAsync(folderName, ct);
        await folder.OpenAsync(FolderAccess.ReadOnly, ct); // reading through JARVIS does not mark the message as read
        try { return EmailText.ToContent(uid, await folder.GetMessageAsync(new UniqueId(uid), ct)); }
        catch (MessageNotFoundException) { return null; }
    }

    public async Task<(IReadOnlyList<MailContent>, uint)> NewSinceAsync(EmailAccount a, string password, uint afterUid, int max, CancellationToken ct)
    {
        using var client = await ImapAsync(a, password, ct);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
        var all = await inbox.SearchAsync(SearchQuery.All, ct);
        var maxUid = all.Count == 0 ? 0u : all.Max(u => u.Id);
        var list = new List<MailContent>();
        foreach (var uid in all.Where(u => u.Id > afterUid).OrderBy(u => u.Id).Take(max))
            list.Add(EmailText.ToContent(uid.Id, await inbox.GetMessageAsync(uid, ct)));
        return (list, maxUid);
    }

    public async Task SendAsync(EmailAccount a, string password, MimeMessage message, CancellationToken ct)
    {
        using var smtp = new SmtpClient { Timeout = 60_000 };
        await smtp.ConnectAsync(a.SmtpHost, a.SmtpPort, a.SmtpPort == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct);
        await smtp.AuthenticateAsync(a.Username, password, ct);
        await smtp.SendAsync(message, ct);
        await smtp.DisconnectAsync(true, ct);
    }

    public async Task SaveDraftAsync(EmailAccount a, string password, MimeMessage message, CancellationToken ct)
    {
        using var client = await ImapAsync(a, password, ct);
        var drafts = client.GetFolder(SpecialFolder.Drafts) ?? await client.GetFolderAsync("Drafts", ct);
        await drafts.AppendAsync(message, MessageFlags.Draft | MessageFlags.Seen, ct);
    }

    public async Task TestAsync(EmailAccount a, string password, CancellationToken ct)
    {
        using (var client = await ImapAsync(a, password, ct)) await client.DisconnectAsync(true, ct);
        using var smtp = new SmtpClient { Timeout = 30_000 };
        await smtp.ConnectAsync(a.SmtpHost, a.SmtpPort, a.SmtpPort == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct);
        await smtp.AuthenticateAsync(a.Username, password, ct);
        await smtp.DisconnectAsync(true, ct);
    }
}

public static class EmailText
{
    public const int MaxBody = 20_000;

    public static MailContent ToContent(uint uid, MimeMessage m)
    {
        var text = m.TextBody;
        if (string.IsNullOrWhiteSpace(text) && m.HtmlBody is { } html)
            text = new HtmlParser().ParseDocument(html).Body?.TextContent ?? "";
        text = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\n{3,}", "\n\n").Trim();
        return new MailContent(uid, m.Date, m.From.ToString(), m.To.ToString(), m.Cc.ToString(), m.Subject ?? "",
            ToolInput.Truncate(text, MaxBody), m.Attachments.Select(a => a.ContentDisposition?.FileName ?? a.ContentType.Name ?? "attachment").ToList(),
            m.MessageId, m.References.ToList());
    }
}

public sealed record OutgoingMail(IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Subject, string Body, uint? ReplyToUid = null, IReadOnlyList<string>? Attachments = null);

/// <summary>Email accounts (passwords in the vault) and message building for the email tools and triggers.</summary>
public sealed class EmailService(IDbContextFactory<JarvisDbContext> dbFactory, ISecretVault vault, IMailTransport transport, IAuditLogger audit)
{
    public IMailTransport Transport => transport;

    public async Task<List<EmailAccount>> ListAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.EmailAccounts.AsNoTracking().Where(a => a.UserId == userId).OrderByDescending(a => a.IsDefault).ThenBy(a => a.Name).ToListAsync(ct);
    }

    /// <summary>Adds or updates an account. A null or empty password keeps the stored one.</summary>
    public async Task<EmailAccount> SaveAsync(string userId, EmailAccount input, string? password, CancellationToken ct = default)
    {
        var name = input.Name.Trim().ToLowerInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9_-]{1,32}$")) throw new ToolException("Account name: 1–32 letters, digits, - or _.");
        if (!IsAddress(input.Address)) throw new ToolException($"'{input.Address}' is not a valid email address.");
        if (string.IsNullOrWhiteSpace(input.ImapHost) || string.IsNullOrWhiteSpace(input.SmtpHost)) throw new ToolException("IMAP and SMTP hosts are required.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.EmailAccounts.FirstOrDefaultAsync(a => a.UserId == userId && (a.Id == input.Id || a.Name == name), ct);
        if (existing is null)
        {
            if (string.IsNullOrEmpty(password)) throw new ToolException("A password (or app password) is required.");
            existing = new EmailAccount { UserId = userId };
            db.EmailAccounts.Add(existing);
        }
        existing.Name = name;
        existing.Address = input.Address.Trim();
        existing.ImapHost = input.ImapHost.Trim();
        existing.ImapPort = input.ImapPort;
        existing.SmtpHost = input.SmtpHost.Trim();
        existing.SmtpPort = input.SmtpPort;
        existing.Username = string.IsNullOrWhiteSpace(input.Username) ? input.Address.Trim() : input.Username.Trim();
        if (!string.IsNullOrEmpty(password)) existing.PasswordCipher = vault.Protect(password);
        var others = await db.EmailAccounts.Where(a => a.UserId == userId && a.Id != existing.Id).ToListAsync(ct);
        existing.IsDefault = input.IsDefault || others.All(o => !o.IsDefault);
        if (existing.IsDefault) foreach (var o in others) o.IsDefault = false;
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "email.account.save", new { existing.Name, existing.Address, existing.ImapHost, existing.SmtpHost }, ct);
        return existing;
    }

    public async Task DeleteAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.EmailAccounts.Where(a => a.UserId == userId && a.Id == id).ExecuteDeleteAsync(ct);
        await audit.LogAsync(userId, "email.account.delete", new { id }, ct);
    }

    /// <summary>The named account, or the default one.</summary>
    public async Task<(EmailAccount Account, string Password)> GetAsync(string userId, string? name, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.EmailAccounts.AsNoTracking().Where(a => a.UserId == userId);
        var account = name is { Length: > 0 }
            ? await q.FirstOrDefaultAsync(a => a.Name == name.Trim().ToLowerInvariant(), ct)
            : await q.OrderByDescending(a => a.IsDefault).FirstOrDefaultAsync(ct);
        if (account is null)
            throw new ToolException(name is { Length: > 0 } ? $"No email account named '{name}'." : "No email account is set up. Add one in Settings → Email.");
        var password = vault.Unprotect(account.PasswordCipher) ?? throw new ToolException($"The password for '{account.Name}' cannot be decrypted; enter it again in Settings.");
        return (account, password);
    }

    public async Task<string> TestAsync(string userId, Guid id, CancellationToken ct = default)
    {
        var accounts = await ListAsync(userId, ct);
        var a = accounts.FirstOrDefault(x => x.Id == id) ?? throw new ToolException("Unknown account.");
        var (account, password) = await GetAsync(userId, a.Name, ct);
        try { await transport.TestAsync(account, password, ct); return "IMAP and SMTP sign-in worked."; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return "Failed: " + ex.Message; }
    }

    /// <summary>A full user@domain.tld address (MimeKit alone also accepts bare local names).</summary>
    public static bool IsAddress(string? s) =>
        MailboxAddress.TryParse(s, out var m) && m.Address.IndexOf('@') is var at && at > 0 && m.Address[(at + 1)..].Contains('.') && !m.Address.EndsWith('.');

    public static IReadOnlyList<MailboxAddress> Recipients(IEnumerable<string> list, string field)
    {
        var result = new List<MailboxAddress>();
        foreach (var r in list.SelectMany(x => x.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            result.Add(MailboxAddress.TryParse(r, out var m) && IsAddress(m.Address) ? m : throw new ToolException($"{field}: '{r}' is not a valid email address."));
        if (result.Count > 20) throw new ToolException($"{field}: at most 20 recipients.");
        return result;
    }

    /// <summary>Builds the message; a reply keeps the thread (In-Reply-To, References, "Re:").</summary>
    public static MimeMessage Build(EmailAccount from, OutgoingMail mail, MailContent? original)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress(null, from.Address));
        m.To.AddRange(Recipients(mail.To, "to"));
        m.Cc.AddRange(Recipients(mail.Cc, "cc"));
        if (m.To.Count == 0) throw new ToolException("At least one recipient is required.");
        m.Subject = mail.Subject.Length > 0 ? mail.Subject
            : original is null ? "" : original.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? original.Subject : "Re: " + original.Subject;
        if (original?.MessageId is { } id)
        {
            m.InReplyTo = id;
            foreach (var r in original.References) m.References.Add(r);
            m.References.Add(id);
        }
        var body = new BodyBuilder { TextBody = mail.Body };
        foreach (var path in mail.Attachments ?? []) body.Attachments.Add(path);
        m.Body = body.ToMessageBody();
        return m;
    }
}
