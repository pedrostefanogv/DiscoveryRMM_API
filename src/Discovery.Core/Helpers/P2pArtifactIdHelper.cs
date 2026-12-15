using System.Security.Cryptography;
using System.Text;

namespace Discovery.Core.Helpers;

/// <summary>
/// Normalização e geração determinística de Artifact IDs P2P.
/// Mantém paridade exata com o agente Go (<c>normalizePackageLookupKey</c> e
/// <c>customArtifactID</c>/<c>sanitizeArtifactIDPart</c>) para que a API e os
/// agentes concordem no mesmo <see cref="Guid"/> em <c>P2pArtifactPresences</c>.
/// </summary>
public static class P2pArtifactIdHelper
{
    /// <summary>
    /// Namespace fixo (UUIDv5) para derivar Guids determinísticos de IDs
    /// sintéticos de artifact enviados pelo agent (ex.: "winget:7zip7zip").
    /// </summary>
    private static readonly Guid P2pSyntheticArtifactNamespace =
        new("6f1d0f35-2a5e-4c3b-9a0e-1f2b3c4d5e6f");

    /// <summary>
    /// Normaliza um packageId mantendo apenas [a-z0-9] em lowercase
    /// (espelho exato de <c>normalizePackageLookupKey</c> no agente Go).
    /// </summary>
    public static string NormalizePackageLookupKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Sanitiza a parte de versão de um artifact custom mantendo [a-z0-9._-]
    /// e removendo o prefixo 'v' quando seguido de dígito
    /// (espelho exato de <c>sanitizeArtifactIDPart</c> no agente Go).
    /// </summary>
    public static string SanitizeArtifactIdPart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '.' || ch == '-' || ch == '_')
                sb.Append(ch);
        }
        var result = sb.ToString();
        if (result.Length > 1 && result[0] == 'v' && result[1] >= '0' && result[1] <= '9')
            result = result[1..];
        return result;
    }

    public static string WingetArtifactId(string? packageId)
    {
        var key = NormalizePackageLookupKey(packageId);
        return key.Length == 0 ? string.Empty : $"winget:{key}";
    }

    public static string CustomArtifactId(string? packageId, string? version)
    {
        var key = NormalizePackageLookupKey(packageId);
        if (key.Length == 0) return string.Empty;
        var ver = SanitizeArtifactIdPart(version);
        return ver.Length > 0 ? $"custom:{key}:v{ver}" : $"custom:{key}";
    }

    /// <summary>
    /// Converte o artifactId informado pelo agent em (Guid, isSynthetic).
    /// Guid parseável → usado direto (isSynthetic=false). String sintética
    /// (ex.: "winget:7zip7zip") → Guid determinístico via UUIDv5 (MD5) do
    /// namespace acima (isSynthetic=true). Vazio/inválido → (Guid.Empty, false).
    /// </summary>
    public static (Guid Id, bool IsSynthetic) ResolveArtifactPresenceId(string? artifactId)
    {
        var raw = artifactId?.Trim();
        if (string.IsNullOrEmpty(raw)) return (Guid.Empty, false);

        if (Guid.TryParse(raw, out var guid)) return (guid, false);

        // UUIDv5 (RFC 4122): MD5(namespace_bytes + name_bytes), versão 5, variante RFC.
        var nameBytes = Encoding.UTF8.GetBytes(raw);
        var nsBytes = P2pSyntheticArtifactNamespace.ToByteArray();
        var hashInput = new byte[nsBytes.Length + nameBytes.Length];
        nsBytes.CopyTo(hashInput, 0);
        nameBytes.CopyTo(hashInput, nsBytes.Length);
        var hash = MD5.HashData(hashInput);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50); // version 5
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // variant RFC 4122
        return (new Guid(hash), true);
    }
}
