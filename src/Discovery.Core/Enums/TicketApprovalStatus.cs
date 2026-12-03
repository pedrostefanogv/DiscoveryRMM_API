namespace Discovery.Core.Enums;

/// <summary>
/// Estado de uma solicitação de aprovação vinculada a um chamado.
/// </summary>
public enum TicketApprovalStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Cancelled = 3
}
