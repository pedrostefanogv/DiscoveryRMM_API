using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories;

public sealed class TicketChatParticipantRepository(DiscoveryDbContext db) : ITicketChatParticipantRepository
{
    public Task<TicketChatParticipant?> GetByIdAsync(Guid participantId, CancellationToken cancellationToken = default)
        => db.TicketChatParticipants.FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken);

    public Task<TicketChatParticipant?> GetAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
        => db.TicketChatParticipants.FirstOrDefaultAsync(p => p.SessionId == sessionId && p.UserId == userId, cancellationToken);

    public async Task<IReadOnlyList<TicketChatParticipant>> GetForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => await db.TicketChatParticipants.AsNoTracking()
            .Where(p => p.SessionId == sessionId)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<TicketChatParticipant>> GetActiveForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => await db.TicketChatParticipants.AsNoTracking()
            .Where(p => p.SessionId == sessionId && p.Status == TicketChatParticipantStatus.Active)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<TicketChatParticipant>> GetPendingForUserAsync(Guid userId, CancellationToken cancellationToken = default)
        => await db.TicketChatParticipants.AsNoTracking()
            .Where(p => p.UserId == userId && p.Status == TicketChatParticipantStatus.Invited
                && (p.ExpiresAt == null || p.ExpiresAt > DateTime.UtcNow)
                && db.TicketChatSessions.Any(s => s.Id == p.SessionId
                    && (s.Status == TicketChatSessionStatus.Pending || s.Status == TicketChatSessionStatus.Active)))
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

    public Task<int> CountActiveCollaboratorsAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => db.TicketChatParticipants.CountAsync(p => p.SessionId == sessionId
            && p.Role == TicketChatParticipantRole.Collaborator
            && p.Status == TicketChatParticipantStatus.Active, cancellationToken);

    public async Task AddAsync(TicketChatParticipant participant, CancellationToken cancellationToken = default)
    {
        db.TicketChatParticipants.Add(participant);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateAsync(TicketChatParticipant participant, CancellationToken cancellationToken = default)
    {
        participant.UpdatedAt = DateTime.UtcNow;
        db.TicketChatParticipants.Update(participant);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> ExpireInvitedAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        const int batchSize = 500;
        var total = 0;
        while (true)
        {
            var rows = await db.TicketChatParticipants
                .Where(p => p.Status == TicketChatParticipantStatus.Invited && p.ExpiresAt != null && p.ExpiresAt < nowUtc)
                .OrderBy(p => p.ExpiresAt)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            if (rows.Count == 0) break;
            foreach (var p in rows) { p.Status = TicketChatParticipantStatus.Expired; p.UpdatedAt = nowUtc; }
            await db.SaveChangesAsync(cancellationToken);
            total += rows.Count;
            if (rows.Count < batchSize) break;
        }
        return total;
    }

    public async Task<int> RevokeCollaboratorsAsync(Guid sessionId, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        // O Owner permanece ativo para consulta do histórico encerrado; colaboradores
        // convidados e ativos perdem o vínculo. A checagem de sessão ativa continua
        // sendo obrigatória para escrever/operar.
        var rows = await db.TicketChatParticipants
            .Where(p => p.SessionId == sessionId && p.Role == TicketChatParticipantRole.Collaborator
                && (p.Status == TicketChatParticipantStatus.Active || p.Status == TicketChatParticipantStatus.Invited))
            .ToListAsync(cancellationToken);
        foreach (var p in rows)
        {
            p.Status = p.Status == TicketChatParticipantStatus.Invited
                ? TicketChatParticipantStatus.Expired : TicketChatParticipantStatus.Removed;
            p.RemovedAt = nowUtc;
            p.UpdatedAt = nowUtc;
        }
        if (rows.Count > 0) await db.SaveChangesAsync(cancellationToken);
        return rows.Count;
    }

    public async Task<Guid?> GetSessionIdForAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        // TicketChatMessageAttachment -> TicketChatMessage.SessionId. Necessário para
        // autorizar download de anexo antigo por vínculo, sem confiar só na ACL do ticket.
        return await (from link in db.TicketChatMessageAttachments.AsNoTracking()
                      join message in db.TicketChatMessages.AsNoTracking() on link.MessageId equals message.Id
                      where link.AttachmentId == attachmentId
                      select (Guid?)message.SessionId).FirstOrDefaultAsync(cancellationToken);
    }
}
