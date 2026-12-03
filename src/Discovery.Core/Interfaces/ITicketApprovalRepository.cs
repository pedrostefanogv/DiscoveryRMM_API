using Discovery.Core.Entities;

namespace Discovery.Core.Interfaces;

/// <summary>Repositório de aprovações de chamados.</summary>
public interface ITicketApprovalRepository
{
    Task<IReadOnlyList<TicketApproval>> GetByTicketAsync(Guid ticketId, CancellationToken ct = default);
    Task<TicketApproval?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<TicketApproval> AddAsync(TicketApproval approval, CancellationToken ct = default);
    Task UpdateAsync(TicketApproval approval, CancellationToken ct = default);
    Task<int> CountPendingBlockingCloseAsync(Guid ticketId, CancellationToken ct = default);
    Task<bool> HasPendingSlaPauseAsync(Guid ticketId, CancellationToken ct = default);
    Task<TicketTemplate?> GetTemplateAsync(Guid templateId, CancellationToken ct = default);
}
