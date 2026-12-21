using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories;

public sealed class SupportCallRepository(DiscoveryDbContext db) : ISupportCallRepository
{
    public Task<SupportCall?> GetByIdAsync(Guid callId, CancellationToken cancellationToken = default)
        => db.SupportCalls.Include(c => c.Participants).FirstOrDefaultAsync(c => c.Id == callId, cancellationToken);

    public Task<SupportCall?> GetOpenForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => db.SupportCalls.Include(c => c.Participants).Where(c => c.ChatSessionId == sessionId
                && (c.Status == SupportCallStatus.Ringing || c.Status == SupportCallStatus.Active))
            .OrderByDescending(c => c.CreatedAt).FirstOrDefaultAsync(cancellationToken);

    public Task<SupportCall?> GetLatestForSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => db.SupportCalls.AsNoTracking().Where(c => c.ChatSessionId == sessionId)
            .OrderByDescending(c => c.CreatedAt).FirstOrDefaultAsync(cancellationToken);

    public Task<SupportCall?> GetCurrentForAgentAsync(Guid agentId, CancellationToken cancellationToken = default)
        => db.SupportCalls.Where(c => c.AgentId == agentId
                && (c.Status == SupportCallStatus.Ringing || c.Status == SupportCallStatus.Active))
            .OrderByDescending(c => c.UpdatedAt).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<SupportCall>> GetPendingInvitesForUserAsync(Guid userId, CancellationToken cancellationToken = default)
        => await db.SupportCalls.AsNoTracking()
            .Where(c => (c.Status == SupportCallStatus.Ringing || c.Status == SupportCallStatus.Active)
                && db.SupportCallParticipants.Any(p => p.CallId == c.Id && p.UserId == userId
                    && p.Role == SupportCallParticipantRole.Guest && p.Status == SupportCallParticipantStatus.Invited
                    && (p.ExpiresAt == null || p.ExpiresAt > DateTime.UtcNow)))
            .OrderByDescending(c => c.CreatedAt).ToListAsync(cancellationToken);

    public async Task AddAsync(SupportCall call, CancellationToken cancellationToken = default)
    { db.SupportCalls.Add(call); await db.SaveChangesAsync(cancellationToken); }

    public async Task UpdateAsync(SupportCall call, CancellationToken cancellationToken = default)
    {
        call.UpdatedAt = DateTime.UtcNow;
        db.SupportCalls.Update(call);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SupportCallParticipant>> GetParticipantsAsync(Guid callId, CancellationToken cancellationToken = default)
        => await db.SupportCallParticipants.AsNoTracking().Where(p => p.CallId == callId)
            .OrderBy(p => p.CreatedAt).ToListAsync(cancellationToken);

    public Task<SupportCallParticipant?> GetParticipantByIdAsync(Guid participantId, CancellationToken cancellationToken = default)
        => db.SupportCallParticipants.FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken);

    public Task<SupportCallParticipant?> GetParticipantByUserAsync(Guid callId, Guid userId, CancellationToken cancellationToken = default)
        => db.SupportCallParticipants.FirstOrDefaultAsync(p => p.CallId == callId && p.UserId == userId, cancellationToken);

    public Task<SupportCallParticipant?> GetEndUserParticipantAsync(Guid callId, Guid agentId, CancellationToken cancellationToken = default)
        => db.SupportCallParticipants.FirstOrDefaultAsync(p => p.CallId == callId && p.AgentId == agentId
            && p.Role == SupportCallParticipantRole.EndUser, cancellationToken);

    public async Task AddParticipantAsync(SupportCallParticipant participant, CancellationToken cancellationToken = default)
    { db.SupportCallParticipants.Add(participant); await db.SaveChangesAsync(cancellationToken); }

    public async Task UpdateParticipantAsync(SupportCallParticipant participant, CancellationToken cancellationToken = default)
    { participant.UpdatedAt = DateTime.UtcNow; db.SupportCallParticipants.Update(participant); await db.SaveChangesAsync(cancellationToken); }

    public Task<int> CountSeatsAsync(Guid callId, CancellationToken cancellationToken = default)
        => db.SupportCallParticipants.CountAsync(p => p.CallId == callId
            && (p.Status == SupportCallParticipantStatus.Active
                || (p.Status == SupportCallParticipantStatus.Invited && (p.ExpiresAt == null || p.ExpiresAt > DateTime.UtcNow))), cancellationToken);

    public async Task<IReadOnlyList<SupportCall>> GetExpiredRingingAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default)
        => await db.SupportCalls.Include(c => c.Participants).Where(c => c.Status == SupportCallStatus.Ringing && c.RingExpiresAt <= nowUtc)
            .OrderBy(c => c.RingExpiresAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SupportCall>> GetExpiredHostInviteCallsAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default)
        => await db.SupportCalls.Include(c => c.Participants)
            .Where(c => c.Status == SupportCallStatus.Active && c.RingExpiresAt <= nowUtc
                && c.Participants.Any(p => p.Role == SupportCallParticipantRole.Host && p.Status == SupportCallParticipantStatus.Invited))
            .OrderBy(c => c.RingExpiresAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SupportCallParticipant>> GetExpiredLeaseParticipantsAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default)
        => await db.SupportCallParticipants.AsNoTracking()
            .Where(p => p.Status == SupportCallParticipantStatus.Active && p.LeaseExpiresAt != null && p.LeaseExpiresAt <= nowUtc)
            .OrderBy(p => p.LeaseExpiresAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SupportCall>> GetActiveCallsAsync(int limit, CancellationToken cancellationToken = default)
        => await db.SupportCalls.Include(c => c.Participants)
            .Where(c => c.Status == SupportCallStatus.Active || c.Status == SupportCallStatus.Ringing)
            .OrderBy(c => c.CreatedAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(cancellationToken);
}
