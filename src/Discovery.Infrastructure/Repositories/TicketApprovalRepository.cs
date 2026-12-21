using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories;

public class TicketApprovalRepository(DiscoveryDbContext db) : ITicketApprovalRepository
{
    public async Task<IReadOnlyList<TicketApproval>> GetByTicketAsync(Guid ticketId, CancellationToken ct = default)
        => await db.TicketApprovals
            .AsNoTracking()
            .Where(a => a.TicketId == ticketId)
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(ct);

    public async Task<TicketApproval?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => await db.TicketApprovals.FirstOrDefaultAsync(a => a.Id == id, ct);

    public async Task<TicketApproval> AddAsync(TicketApproval approval, CancellationToken ct = default)
    {
        db.TicketApprovals.Add(approval);
        await db.SaveChangesAsync(ct);
        return approval;
    }

    public async Task UpdateAsync(TicketApproval approval, CancellationToken ct = default)
    {
        db.TicketApprovals.Update(approval);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> TryDecideAsync(
        Guid id,
        Guid ticketId,
        TicketApprovalStatus newStatus,
        Guid decidedByUserId,
        string? comment,
        DateTime decidedAt,
        CancellationToken ct = default)
    {
        if (db.Database.IsRelational())
        {
            var affected = await db.TicketApprovals
                .Where(a => a.Id == id && a.TicketId == ticketId && a.Status == TicketApprovalStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.Status, _ => newStatus)
                    .SetProperty(a => a.DecidedByUserId, _ => decidedByUserId)
                    .SetProperty(a => a.DecisionComment, _ => comment)
                    .SetProperty(a => a.DecidedAt, _ => decidedAt), ct);
            return affected > 0;
        }

        var row = await db.TicketApprovals
            .FirstOrDefaultAsync(a => a.Id == id && a.TicketId == ticketId && a.Status == TicketApprovalStatus.Pending, ct);
        if (row is null)
            return false;

        row.Status = newStatus;
        row.DecidedByUserId = decidedByUserId;
        row.DecisionComment = comment;
        row.DecidedAt = decidedAt;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> TryDecideByClientUserAsync(
        Guid id,
        Guid ticketId,
        TicketApprovalStatus newStatus,
        Guid decidedByClientUserId,
        string? comment,
        DateTime decidedAt,
        CancellationToken ct = default)
    {
        if (db.Database.IsRelational())
        {
            var affected = await db.TicketApprovals
                .Where(a => a.Id == id && a.TicketId == ticketId && a.Status == TicketApprovalStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.Status, _ => newStatus)
                    .SetProperty(a => a.DecidedByClientUserId, _ => decidedByClientUserId)
                    .SetProperty(a => a.DecisionComment, _ => comment)
                    .SetProperty(a => a.DecidedAt, _ => decidedAt), ct);
            return affected > 0;
        }

        var row = await db.TicketApprovals
            .FirstOrDefaultAsync(a => a.Id == id && a.TicketId == ticketId && a.Status == TicketApprovalStatus.Pending, ct);
        if (row is null)
            return false;

        row.Status = newStatus;
        row.DecidedByClientUserId = decidedByClientUserId;
        row.DecisionComment = comment;
        row.DecidedAt = decidedAt;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> TryCancelAsync(
        Guid id,
        Guid ticketId,
        Guid cancelledByUserId,
        DateTime cancelledAt,
        CancellationToken ct = default)
    {
        if (db.Database.IsRelational())
        {
            var affected = await db.TicketApprovals
                .Where(a => a.Id == id && a.TicketId == ticketId && a.Status == TicketApprovalStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.Status, _ => TicketApprovalStatus.Cancelled)
                    .SetProperty(a => a.DecidedByUserId, _ => cancelledByUserId)
                    .SetProperty(a => a.DecidedAt, _ => cancelledAt), ct);
            return affected > 0;
        }

        var row = await db.TicketApprovals
            .FirstOrDefaultAsync(a => a.Id == id && a.TicketId == ticketId && a.Status == TicketApprovalStatus.Pending, ct);
        if (row is null)
            return false;

        row.Status = TicketApprovalStatus.Cancelled;
        row.DecidedByUserId = cancelledByUserId;
        row.DecidedAt = cancelledAt;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<int> CountPendingBlockingCloseAsync(Guid ticketId, CancellationToken ct = default)
        => await db.TicketApprovals
            .AsNoTracking()
            .CountAsync(a => a.TicketId == ticketId
                && a.Status == TicketApprovalStatus.Pending
                && a.BlockCloseUntilApproved, ct);

    public async Task<bool> HasPendingSlaPauseAsync(Guid ticketId, CancellationToken ct = default)
        => await db.TicketApprovals
            .AsNoTracking()
            .AnyAsync(a => a.TicketId == ticketId
                && a.Status == TicketApprovalStatus.Pending
                && a.PauseSla, ct);

    public async Task<TicketTemplate?> GetTemplateAsync(Guid templateId, CancellationToken ct = default)
        => await db.TicketTemplates
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == templateId && t.DeletedAt == null, ct);
}
