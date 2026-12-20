using Discovery.Core.Configuration;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Ponto único de enforcement da ativação de chamadas de voz/vídeo. Deve ser
/// chamado por qualquer handler que inicie uma chamada, convide participante,
/// aceite ingresso ou emita/renove lease. Não é uma permissão de usuário: a
/// autorização da sessão/chamado continua sendo validada separadamente.
/// </summary>
public interface ISupportCallsPolicyGate
{
    /// <summary>
    /// Resolve o valor efetivo para o escopo informado. Quando há site, ele
    /// prevalece sobre o cliente; quando só há cliente, a cadeia é servidor →
    /// cliente; sem ambos, resolve o escopo global. O chamador deve obter os
    /// IDs do registro do agent, nunca de um corpo não confiável.
    /// </summary>
    Task<SupportCallsAvailability> GetAvailabilityAsync(
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct = default);

    /// <summary>
    /// Garante que a política está ativa e sem contenção global. Lança
    /// <see cref="SupportCallsUnavailableException"/> quando recusado.
    /// </summary>
    Task EnsureAvailableAsync(
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct = default);
}
