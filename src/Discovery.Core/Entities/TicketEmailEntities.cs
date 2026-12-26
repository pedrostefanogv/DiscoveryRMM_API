namespace Discovery.Core.Entities;

/// <summary>
/// Link seguro de acompanhamento e evolução de um chamado enviado por e-mail
/// ao solicitante (Magic Link com OTP opcional).
/// </summary>
public class TicketAccessLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TicketId { get; set; }
    public Guid ClientId { get; set; }
    public string RecipientEmail { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public bool RequireOtp { get; set; } = true;
    public bool AllowComment { get; set; } = true;
    public bool AllowAttachments { get; set; } = false;
    public bool AllowReopen { get; set; } = true;

    public string? OtpCodeHash { get; set; }
    public DateTimeOffset? OtpExpiresAtUtc { get; set; }
    public int OtpAttempts { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
    public DateTimeOffset? LastAccessedAtUtc { get; set; }
    public int AccessCount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public static class TicketEmailPendingEventStatus
{
    public const string Pending = "pending";
    public const string Sent = "sent";
    public const string SuppressedUserActive = "suppressed_user_active";
}

/// <summary>
/// Evento pendente para envio consolidado (coalesced digest / debounce) de
/// notificações de chamados por e-mail.
/// </summary>
public class TicketEmailPendingEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TicketId { get; set; }
    public Guid ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public string RecipientEmail { get; set; } = string.Empty;
    public string? RecipientName { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string? ActorName { get; set; }
    public string? SummaryText { get; set; }
    public Guid? CommentId { get; set; }
    public string Status { get; set; } = TicketEmailPendingEventStatus.Pending;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset SendAfterUtc { get; set; }
    public DateTimeOffset MaxSendAtUtc { get; set; }
    public DateTimeOffset? ProcessedAtUtc { get; set; }
    public Guid? OutboxMessageId { get; set; }
}

public static class EmailInboundLogStatus
{
    public const string Imported = "imported";
    public const string IgnoredAutoReply = "ignored_auto_reply";
    public const string IgnoredDuplicate = "ignored_duplicate";
    public const string IgnoredUnregisteredSender = "ignored_unregistered_sender";
    public const string RejectedUnauthorizedSender = "rejected_unauthorized_sender";
    public const string Failed = "failed";
}

/// <summary>
/// Registro de auditoria e idempotência de e-mails processados via IMAP.
/// </summary>
public class EmailInboundLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public Guid? TicketId { get; set; }
    public string MessageId { get; set; } = string.Empty;
    public string FromAddress { get; set; } = string.Empty;
    public string? Subject { get; set; }
    public string Status { get; set; } = string.Empty;
    public int AttachmentsReceived { get; set; }
    public int AttachmentsImported { get; set; }
    public bool AiAnalyzed { get; set; }
    public bool PromptInjectionFlagged { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset ReceivedAtUtc { get; set; }
    public DateTimeOffset ProcessedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
