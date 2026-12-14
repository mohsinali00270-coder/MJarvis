using System.Text.Json;
using Jarvis.Core.Entities;
using Jarvis.Core.Security;
using Jarvis.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jarvis.Infrastructure.Security;

/// <summary>SEC-2: provider keys encrypted with the ASP.NET Core Data Protection API (keys persisted under the data folder).</summary>
public sealed class DataProtectionVault(IDataProtectionProvider provider, ILogger<DataProtectionVault> logger) : ISecretVault
{
    private readonly IDataProtector _protector = provider.CreateProtector("Jarvis.ProviderKeys.v1");

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public string? Unprotect(string? ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return null;
        try { return _protector.Unprotect(ciphertext); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Never log the value itself.
            logger.LogWarning("A stored secret could not be decrypted (key ring changed?). Re-enter it in Settings.");
            return null;
        }
    }
}

/// <summary>SEC-7: append-only audit trail. Details must never contain secrets or full prompts.</summary>
public sealed class AuditLogger(IDbContextFactory<JarvisDbContext> dbFactory, ILogger<AuditLogger> logger) : IAuditLogger
{
    public async Task LogAsync(string actor, string action, object? details = null, CancellationToken ct = default)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.AuditLog.Add(new AuditLog
            {
                Actor = actor,
                Action = action,
                DetailsJson = details is null ? "{}" : JsonSerializer.Serialize(details),
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Auditing must not break the request, but the failure must be visible.
            logger.LogError(ex, "Failed to write audit entry {Action} for {Actor}", action, actor);
        }
    }
}
