using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;

namespace Discovery.Core.Interfaces;

/// <summary>Caso de uso único das chamadas de suporte; controllers só traduzem HTTP.</summary>
public interface ISupportCallService
{
    Task<Result<SupportCallDto>> StartAsync(Guid sessionId, Guid? requesterUserId, CancellationToken ct = default);
    /// <summary>Inicia chamada pelo lado da máquina atendida; convida o Owner ativo como Host.</summary>
    Task<Result<SupportCallDto>> StartFromAgentAsync(Guid agentId, CancellationToken ct = default);
    Task<Result<SupportCallStateDto>> GetCurrentForSessionAsync(Guid sessionId, Guid? requesterUserId, CancellationToken ct = default);
    Task<Result<SupportCallStateDto>> GetCurrentForAgentAsync(Guid agentId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<SupportCallDto>>> GetPendingInvitesAsync(Guid userId, CancellationToken ct = default);
    Task<Result<SupportCallDto>> InviteGuestAsync(Guid callId, Guid targetUserId, Guid? requesterUserId, CancellationToken ct = default);
    Task<Result<SupportCallDto>> AcceptAsync(Guid callId, Guid agentId, CancellationToken ct = default);
    Task<Result<SupportCallDto>> DeclineAsync(Guid callId, Guid agentId, CancellationToken ct = default);
    /// <summary>Recusa do convite de Guest (console); não encerra a chamada dos demais.</summary>
    Task<Result<SupportCallDto>> DeclineInviteAsync(Guid callId, Guid? userId, CancellationToken ct = default);
    Task<Result<SupportCallJoinDto>> JoinAsync(Guid callId, Guid? userId, Guid? agentId, CancellationToken ct = default);
    Task<Result<SupportCallDto>> LeaveAsync(Guid callId, Guid? userId, Guid? agentId, CancellationToken ct = default);
    Task<Result<SupportCallDto>> EndAsync(Guid callId, Guid? userId, Guid? agentId, CancellationToken ct = default);
    Task<Result<SupportCallLeaseDto>> HeartbeatAsync(Guid callId, Guid? userId, Guid? agentId, int generation, CancellationToken ct = default);
    Task ReassignHostAsync(Guid sessionId, Guid fromUserId, Guid toUserId, CancellationToken ct = default);
    Task<int> ExpireStaleAsync(DateTime nowUtc, CancellationToken ct = default);
    Task<int> EndForSessionAsync(Guid sessionId, string reason, CancellationToken ct = default);
    Task<int> RemoveUserFromCallAsync(Guid sessionId, Guid userId, CancellationToken ct = default);
    Task<int> EnforceEmergencyDisabledAsync(CancellationToken ct = default);
    Task<bool> HasOpenCallAsync(Guid sessionId, CancellationToken ct = default);
}
