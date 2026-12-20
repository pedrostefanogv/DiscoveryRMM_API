using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;

namespace Discovery.Tests;

/// <summary>Repositório em memória dos participantes para testes de unidade.</summary>
internal sealed class InMemoryTicketChatParticipantRepository : ITicketChatParticipantRepository
{
    public List<TicketChatParticipant> Rows { get; } = [];
    public Guid? AttachmentSessionId { get; set; }

    public InMemoryTicketChatParticipantRepository(params TicketChatParticipant[] seed)
        => Rows.AddRange(seed);

    public Task<TicketChatParticipant?> GetByIdAsync(Guid participantId, CancellationToken cancellationToken = default)
        => Task.FromResult(Rows.FirstOrDefault(p => p.Id == participantId));

    public Task<TicketChatParticipant?> GetAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
        => Task.FromResult(Rows.FirstOrDefault(p => p.SessionId == sessionId && p.UserId == userId));

    public Task<IReadOnlyList<TicketChatParticipant>> GetForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TicketChatParticipant>>(Rows.Where(p => p.SessionId == sessionId).OrderBy(p => p.CreatedAt).ToList());

    public Task<IReadOnlyList<TicketChatParticipant>> GetActiveForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TicketChatParticipant>>(Rows.Where(p => p.SessionId == sessionId && p.Status == TicketChatParticipantStatus.Active).OrderBy(p => p.CreatedAt).ToList());

    public Task<IReadOnlyList<TicketChatParticipant>> GetPendingForUserAsync(Guid userId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TicketChatParticipant>>(Rows.Where(p => p.UserId == userId && p.Status == TicketChatParticipantStatus.Invited && (p.ExpiresAt == null || p.ExpiresAt > DateTime.UtcNow)).ToList());

    public Task<int> CountActiveCollaboratorsAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => Task.FromResult(Rows.Count(p => p.SessionId == sessionId && p.Role == TicketChatParticipantRole.Collaborator && p.Status == TicketChatParticipantStatus.Active));

    public Task AddAsync(TicketChatParticipant participant, CancellationToken cancellationToken = default)
    { Rows.Add(participant); return Task.CompletedTask; }

    public Task UpdateAsync(TicketChatParticipant participant, CancellationToken cancellationToken = default)
    { participant.UpdatedAt = DateTime.UtcNow; return Task.CompletedTask; }

    public Task<int> ExpireInvitedAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var rows = Rows.Where(p => p.Status == TicketChatParticipantStatus.Invited && p.ExpiresAt != null && p.ExpiresAt < nowUtc).ToList();
        foreach (var p in rows) { p.Status = TicketChatParticipantStatus.Expired; p.UpdatedAt = nowUtc; }
        return Task.FromResult(rows.Count);
    }

    public Task<int> RevokeCollaboratorsAsync(Guid sessionId, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var rows = Rows.Where(p => p.SessionId == sessionId && p.Role == TicketChatParticipantRole.Collaborator
            && p.Status is TicketChatParticipantStatus.Active or TicketChatParticipantStatus.Invited).ToList();
        foreach (var p in rows)
        {
            p.Status = p.Status == TicketChatParticipantStatus.Invited ? TicketChatParticipantStatus.Expired : TicketChatParticipantStatus.Removed;
            p.RemovedAt = nowUtc; p.UpdatedAt = nowUtc;
        }
        return Task.FromResult(rows.Count);
    }

    public Task<Guid?> GetSessionIdForAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default)
        => Task.FromResult(AttachmentSessionId);
}
