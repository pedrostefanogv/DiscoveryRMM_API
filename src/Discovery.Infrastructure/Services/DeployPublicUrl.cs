using Microsoft.Extensions.Configuration;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Resolve a origem pública do servidor (scheme://host[:porta], SEM /api/) usada
/// pelo convite (enrollmentCode) e pelo one-liner do install.ps1. A fonte é a
/// mesma configuração AgentPackage usada pelo instalador (PublicApiScheme/PublicApiServer).
/// </summary>
internal static class DeployPublicUrl
{
    public static string ResolveServerUrl(IConfiguration configuration)
    {
        var configuredServer = configuration["AgentPackage:PublicApiServer"];
        if (string.IsNullOrWhiteSpace(configuredServer))
            throw new InvalidOperationException("AgentPackage:PublicApiServer is not configured.");

        var configuredScheme = (configuration["AgentPackage:PublicApiScheme"] ?? "https").Trim().ToLowerInvariant();
        var server = configuredServer.Trim();

        var candidate = server.Contains("://", StringComparison.Ordinal)
            ? server
            : configuredScheme + "://" + server;

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(parsed.Host))
        {
            throw new InvalidOperationException("AgentPackage public API URL is invalid.");
        }

        // Origem-base: descarta path (ex.: /api/ vindo da configuração antiga), query e fragmento.
        return parsed.Scheme + "://" + parsed.Authority;
    }
}
