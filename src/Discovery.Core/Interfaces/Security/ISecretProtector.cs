namespace Discovery.Core.Interfaces.Security;

public interface ISecretProtector
{
    bool IsEnabled { get; }

    bool IsProtected(string? value);

    string Protect(string plaintext);

    string Unprotect(string protectedValue);

    string UnprotectOrSelf(string? value);

    /// <summary>
    /// Fail-closed encryption binding <paramref name="aadContext"/> (e.g. "tenantId:siteId") into AES-GCM AAD.
    /// Throws if encryption is disabled or master key is missing/invalid.
    /// </summary>
    string ProtectRequired(string plaintext, string aadContext)
        => throw new InvalidOperationException("ProtectRequired não implementado por este ISecretProtector (fail-closed).");

    /// <summary>
    /// Fail-closed decryption verifying <paramref name="aadContext"/> (e.g. "tenantId:siteId") against AES-GCM AAD.
    /// Throws if encryption is disabled, payload is unprotected, or AAD/tag does not match.
    /// </summary>
    string UnprotectRequired(string protectedValue, string aadContext)
        => throw new InvalidOperationException("UnprotectRequired não implementado por este ISecretProtector (fail-closed).");
}
