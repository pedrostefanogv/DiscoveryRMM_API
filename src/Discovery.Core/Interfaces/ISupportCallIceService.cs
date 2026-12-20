using Discovery.Core.Cqrs.Tickets.Chat.Dtos;

namespace Discovery.Core.Interfaces;

public interface ISupportCallIceService
{
    /// <summary>Valida que existe TURN próprio; sem ele a chamada nem começa.</summary>
    void EnsureTurnAvailable();

    /// <summary>Emite STUN/TURN efêmeros para ESTA chamada/participante (coturn REST).</summary>
    IReadOnlyList<SupportCallIceServerDto> CreateIceServers(Guid callId, Guid participantId, DateTime nowUtc);
}
