using Discovery.Core.Entities;

namespace Discovery.Core.Interfaces;

public sealed record EmailOutboxSummary(
    int Pending,
    int Sent,
    int Failed,
    int DeadLetter,
    int Filedrop);

public sealed record EmailOutboxHistoryResponse(
    IReadOnlyList<EmailOutboxMessage> Items,
    EmailOutboxSummary Summary);

public interface IEmailOutboxService
{
    Task<EmailOutboxMessage> EnqueueAsync(
        EmailMessage message,
        Guid? clientId = null,
        Guid? siteId = null,
        string? source = null,
        int maxAttempts = 5,
        CancellationToken ct = default);

    Task<EmailOutboxMessage> EnqueueForTicketAsync(
        EmailMessage message,
        Guid ticketId,
        Guid? clientId = null,
        Guid? siteId = null,
        string? source = null,
        int maxAttempts = 5,
        CancellationToken ct = default)
        => EnqueueAsync(message, clientId, siteId, source, maxAttempts, ct);

    Task<EmailOutboxMessage> RecordImmediateResultAsync(
        EmailMessage message,
        EmailSendResult result,
        Guid? clientId = null,
        Guid? siteId = null,
        string? source = null,
        CancellationToken ct = default);

    Task<int> ProcessDueBatchAsync(int batchSize = 20, CancellationToken ct = default);

    Task<EmailOutboxHistoryResponse> ListHistoryAsync(
        int take = 50,
        string? status = null,
        CancellationToken ct = default);

    Task<EmailOutboxMessage?> RetryAsync(Guid id, CancellationToken ct = default);
}
