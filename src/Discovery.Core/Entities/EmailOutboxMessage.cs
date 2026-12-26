namespace Discovery.Core.Entities;

public static class EmailOutboxStatus
{
    public const string Pending = "pending";
    public const string Processing = "processing";
    public const string Sent = "sent";
    public const string Failed = "failed";
    public const string DeadLetter = "dead_letter";
    public const string Filedrop = "filedrop";
}

/// <summary>
/// Registro persistido da fila/histórico de envios de e-mail transacionais.
/// </summary>
public class EmailOutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public string ToAddress { get; set; } = string.Empty;
    public string? ToDisplayName { get; set; }
    public string? FromAddress { get; set; }
    public string? FromName { get; set; }
    public string? ReplyTo { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string? HtmlBody { get; set; }
    public string? TextBody { get; set; }
    public string Status { get; set; } = EmailOutboxStatus.Pending;
    public string? Transport { get; set; }
    public string? MessageId { get; set; }
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public DateTimeOffset NextAttemptAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastAttemptAtUtc { get; set; }
    public DateTimeOffset? SentAtUtc { get; set; }
    public string? LastError { get; set; }
    public string? FallbackReason { get; set; }
    public string? Source { get; set; }
    public string? HeadersJson { get; set; }
    public Guid? TicketId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
