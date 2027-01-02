namespace Discovery.Core.Entities;

/// <summary>
/// Registro de tempo trabalhado (worklog) em um chamado, com flag de faturamento.
/// </summary>
public class TicketWorklog
{
    public Guid Id { get; set; }
    public Guid TicketId { get; set; }
    public Guid UserId { get; set; }
    public int Minutes { get; set; }
    public string? Description { get; set; }
    public bool IsBillable { get; set; } = true;
    public string RateType { get; set; } = WorklogRateTypes.Normal;
    public Guid? WorklogClosingId { get; set; }
    public string ReviewStatus { get; set; } = "Pending";
    public Guid? ReviewedByUserId { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public DateTime WorkDate { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public Ticket Ticket { get; set; } = null!;
}
