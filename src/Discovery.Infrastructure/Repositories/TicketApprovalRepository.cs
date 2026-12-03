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
