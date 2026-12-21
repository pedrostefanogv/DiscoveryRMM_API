using Discovery.Core.Entities;

namespace Discovery.Core.Interfaces;

public interface ISupportCallRepository
{
    Task<SupportCall?> GetByIdAsync(Guid callId, CancellationToken cancellationToken = default);
    Task<SupportCall?> GetOpenForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
    Task<SupportCall?> GetLatestForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
    Task<SupportCall?> GetCurrentForAgentAsync(Guid agentId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SupportCall>> GetPendingInvitesForUserAsync(Guid userId, CancellationToken cancellationToken = default);
    Task AddAsync(SupportCall call, CancellationToken cancellationToken = default);
    Task UpdateAsync(SupportCall call, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SupportCallParticipant>> GetParticipantsAsync(Guid callId, CancellationToken cancellationToken = default);
    Task<SupportCallParticipant?> GetParticipantByIdAsync(Guid participantId, CancellationToken cancellationToken = default);
    Task<SupportCallParticipant?> GetParticipantByUserAsync(Guid callId, Guid userId, CancellationToken cancellationToken = default);
    Task<SupportCallParticipant?> GetEndUserParticipantAsync(Guid callId, Guid agentId, CancellationToken cancellationToken = default);
    Task AddParticipantAsync(SupportCallParticipant participant, CancellationToken cancellationToken = default);
    Task UpdateParticipantAsync(SupportCallParticipant participant, CancellationToken cancellationToken = default);
    Task<int> CountSeatsAsync(Guid callId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SupportCall>> GetExpiredRingingAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SupportCall>> GetExpiredHostInviteCallsAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SupportCallParticipant>> GetExpiredLeaseParticipantsAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SupportCall>> GetActiveCallsAsync(int limit, CancellationToken cancellationToken = default);
}
