using Discovery.Core.Entities;
using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

public sealed record ResolvedTicketEmailPolicy(
    TicketEmailSettings TicketEmail,
    EmailInboundSettings Inbound);

public interface ITicketEmailSettingsResolver
{
    Task<TicketEmailSettings> ResolveForScopeAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default);
    Task<EmailInboundSettings> ResolveInboundForScopeAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default);
    Task<ResolvedTicketEmailPolicy> ResolveAllAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default);
}

public interface ITicketEmailNotificationService
{
    Task NotifyTicketEventAsync(
        Guid ticketId,
        string eventType,
        string? actorName,
        string? publicContent,
        Guid? commentId = null,
        Guid? actorUserId = null,
        Guid? actorClientUserId = null,
        CancellationToken ct = default);

    Task SuppressPendingForRequesterAsync(Guid ticketId, CancellationToken ct = default);
    Task<int> ProcessDueDigestBatchAsync(int batchSize = 20, CancellationToken ct = default);
}

public sealed record TicketEmailSummaryResult(
    string? Summary,
    bool ActionRequiredFromUser,
    bool UsedFallback,
    string? FallbackReason);

public sealed record TicketEmailUpdateItem(
    string EventType,
    string? ActorName,
    string? PublicText,
    DateTimeOffset OccurredAtUtc);

public interface ITicketEmailOutboundAiSummarizer
{
    Task<TicketEmailSummaryResult> SummarizeAsync(
        Guid ticketId,
        Guid? siteId,
        Guid? departmentId,
        string ticketTitle,
        IReadOnlyList<TicketEmailUpdateItem> publicUpdates,
        string? customPrompt,
        CancellationToken ct = default);
}

public sealed record TicketAccessLinkCreated(
    TicketAccessLink Link,
    string RawToken,
    string Url);

public interface ITicketAccessLinkService
{
    Task<TicketAccessLinkCreated> CreateOrRenewAsync(
        Ticket ticket,
        string recipientEmail,
        TicketEmailSettings settings,
        CancellationToken ct = default);

    Task<TicketAccessLink?> ValidateTokenAsync(string rawToken, CancellationToken ct = default);
    Task<bool> RevokeAsync(Guid linkId, Guid ticketId, CancellationToken ct = default);
    Task<bool> RequestOtpAsync(string rawToken, string? email = null, CancellationToken ct = default);
    Task<bool> VerifyOtpAsync(string rawToken, string code, CancellationToken ct = default);
    string HashToken(string rawToken);
}

public sealed record InboundAttachmentItem(
    string FileName,
    string ContentType,
    byte[] Content,
    bool IsInlineSignatureCandidate);

public sealed record InboundEmailMessage(
    string MessageId,
    string FromAddress,
    string? FromName,
    IReadOnlyList<string> ToAddresses,
    string? Subject,
    string? TextBody,
    string? HtmlBody,
    string? InReplyTo,
    IReadOnlyList<string> References,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<InboundAttachmentItem> Attachments,
    DateTimeOffset ReceivedAtUtc);

public sealed record InboundEmailProcessResult(
    string Status,
    Guid? TicketId,
    Guid? CommentId,
    int AttachmentsImported,
    bool AiAnalyzed,
    bool PromptInjectionFlagged,
    string? Reason);

public interface ITicketEmailInboundProcessor
{
    Task<InboundEmailProcessResult> ProcessAsync(
        InboundEmailMessage message,
        Guid? scopeClientId,
        Guid? scopeSiteId,
        CancellationToken ct = default);
}

public interface IBackgroundServiceHeartbeat
{
    void MarkStarted(string serviceName);
    void Heartbeat(string serviceName);
    void MarkStopped(string serviceName);
}
