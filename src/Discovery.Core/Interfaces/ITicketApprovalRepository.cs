using Discovery.Core.Entities;
using Discovery.Core.Enums;

namespace Discovery.Core.Interfaces;

/// <summary>Repositório de aprovações de chamados.</summary>
public interface ITicketApprovalRepository
{
    Task<IReadOnlyList<TicketApproval>> GetByTicketAsync(Guid ticketId, CancellationToken ct = default);
    Task<TicketApproval?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<TicketApproval> AddAsync(TicketApproval approval, CancellationToken ct = default);
    Task UpdateAsync(TicketApproval approval, CancellationToken ct = default);
    Task<bool> TryDecideAsync(Guid id, Guid ticketId, TicketApprovalStatus newStatus, Guid decidedByUserId, string? comment, DateTime decidedAt, CancellationToken ct = default);
    Task<bool> TryDecideByClientUserAsync(Guid id, Guid ticketId, TicketApprovalStatus newStatus, Guid decidedByClientUserId, string? comment, DateTime decidedAt, CancellationToken ct = default);
    Task<bool> TryCancelAsync(Guid id, Guid ticketId, Guid cancelledByUserId, DateTime cancelledAt, CancellationToken ct = default);
    Task<int> CountPendingBlockingCloseAsync(Guid ticketId, CancellationToken ct = default);
    Task<bool> HasPendingSlaPauseAsync(Guid ticketId, CancellationToken ct = default);
    Task<TicketTemplate?> GetTemplateAsync(Guid templateId, CancellationToken ct = default);
}
