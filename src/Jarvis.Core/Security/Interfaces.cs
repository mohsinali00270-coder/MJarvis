namespace Jarvis.Core.Security;

/// <summary>SEC-2: secrets are stored encrypted and never written to logs or sent to models.</summary>
public interface ISecretVault
{
    string Protect(string plaintext);
    string? Unprotect(string? ciphertext);
}

/// <summary>SEC-7: every plan, tool call, approval and model use is recorded.</summary>
public interface IAuditLogger
{
    Task LogAsync(string actor, string action, object? details = null, CancellationToken ct = default);
}
