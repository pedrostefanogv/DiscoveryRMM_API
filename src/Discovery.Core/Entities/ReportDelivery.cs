namespace Discovery.Core.Entities;

/// <summary>
/// Audit record for each scheduled report delivery attempt (email or webhook).
/// Maps to table report_deliveries (migration M337).
/// </summary>
public class ReportDelivery
{
    public Guid Id { get; set; }
    public Guid ExecutionId { get; set; }
    public Guid? ScheduleId { get; set; }

    /// <summary>Delivery channel: "email" or "webhook".</summary>
    public string Channel { get; set; } = string.Empty;

    /// <summary>Target email address or webhook URL.</summary>
    public string Recipient { get; set; } = string.Empty;

    /// <summary>Effective delivery mode: "attachment", "secure_link", "both", or "webhook".</summary>
    public string DeliveryMode { get; set; } = string.Empty;

    /// <summary>Delivery outcome: "sent", "failed", or "skipped".</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Optional FileShareLink created for secure_link / both modes.</summary>
    public Guid? FileShareLinkId { get; set; }

    public string? ErrorMessage { get; set; }
    public int Attempts { get; set; } = 1;
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
}
