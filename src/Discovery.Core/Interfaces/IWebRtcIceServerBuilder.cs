using Discovery.Core.Configuration;

namespace Discovery.Core.Interfaces;

/// <summary>Servidor ICE já resolvido, no formato que navegador, Pion e console consomem.</summary>
public sealed record WebRtcIceServerCredential(IReadOnlyList<string> Urls, string? Username, string? Credential);

/// <summary>Construtor compartilhado de ICE/TURN (acesso remoto e chamadas de suporte).</summary>
public interface IWebRtcIceServerBuilder
{
    /// <summary>
    /// Usa usuário/credencial fixos da política quando ambos existem; caso contrário
    /// gera coturn REST HMAC com escopo (ex.: sessionId/participantId) e TTL da política.
    /// Nunca usa um segredo hardcoded; segredo ausente gera credencial vazia (fail-closed).
    /// </summary>
    IReadOnlyList<WebRtcIceServerCredential> Build(
        RemoteAccessWebRtcPolicy policy,
        Guid scopeId,
        string? ephemeralSecret,
        DateTimeOffset? nowUtc = null);
}
