using Discovery.Core.Entities;

namespace Discovery.Core.Interfaces;

/// <summary>Persistência dos participantes internos de sessões de chat de suporte.</summary>
public interface ITicketChatParticipantRepository
{
    Task<TicketChatParticipant?> GetByIdAsync(Guid participantId, CancellationToken cancellationToken = default);
    Task<TicketChatParticipant?> GetAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TicketChatParticipant>> GetForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TicketChatParticipant>> GetActiveForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TicketChatParticipant>> GetPendingForUserAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<int> CountActiveCollaboratorsAsync(Guid sessionId, CancellationToken cancellationToken = default);
    Task AddAsync(TicketChatParticipant participant, CancellationToken cancellationToken = default);
    Task UpdateAsync(TicketChatParticipant participant, CancellationToken cancellationToken = default);
    Task<int> ExpireInvitedAsync(DateTime nowUtc, CancellationToken cancellationToken = default);
    Task<int> RevokeCollaboratorsAsync(Guid sessionId, DateTime nowUtc, CancellationToken cancellationToken = default);
    Task<Guid?> GetSessionIdForAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default);
}
