using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

/// <summary>
/// Solicitação de aprovação (automática via template ou manual) vinculada a um chamado.
/// </summary>
public class TicketApproval
{
    public Guid Id { get; set; }
    public Guid TicketId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public TicketApprovalStatus Status { get; set; } = TicketApprovalStatus.Pending;
    public Guid? RequestedByUserId { get; set; }
    public Guid? ApproverUserId { get; set; }
    public Guid? ApproverClientUserId { get; set; }
    public Guid? DecidedByUserId { get; set; }
    public Guid? DecidedByClientUserId { get; set; }
    public string? DecisionComment { get; set; }
    public bool PauseSla { get; set; } = true;
    public bool BlockCloseUntilApproved { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }

    public Ticket Ticket { get; set; } = null!;
}
