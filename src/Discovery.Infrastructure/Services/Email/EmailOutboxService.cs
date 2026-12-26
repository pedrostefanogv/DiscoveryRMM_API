using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services.Email;

public sealed class EmailOutboxService : IEmailOutboxService
{
    private readonly DiscoveryDbContext _db;
    private readonly IEmailSettingsResolver _settingsResolver;
    private readonly IEmailSender _emailSender;
    private readonly ILogger<EmailOutboxService> _logger;

    public EmailOutboxService(
        DiscoveryDbContext db,
        IEmailSettingsResolver settingsResolver,
        IEmailSender emailSender,
        ILogger<EmailOutboxService> logger)
    {
        _db = db;
        _settingsResolver = settingsResolver;
        _emailSender = emailSender;
        _logger = logger;
    }

    public static TimeSpan ComputeNextRetryDelay(int attemptCount) => attemptCount switch
    {
        <= 1 => TimeSpan.FromSeconds(30),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(10),
        4 => TimeSpan.FromMinutes(30),
        _ => TimeSpan.FromHours(2),
    };

    public Task<EmailOutboxMessage> EnqueueAsync(
        EmailMessage message,
        Guid? clientId = null,
        Guid? siteId = null,
        string? source = null,
        int maxAttempts = 5,
        CancellationToken ct = default)
        => EnqueueInternalAsync(message, null, clientId, siteId, source, maxAttempts, ct);

    public Task<EmailOutboxMessage> EnqueueForTicketAsync(
        EmailMessage message,
        Guid ticketId,
        Guid? clientId = null,
        Guid? siteId = null,
        string? source = null,
        int maxAttempts = 5,
        CancellationToken ct = default)
        => EnqueueInternalAsync(message, ticketId, clientId, siteId, source, maxAttempts, ct);

    private async Task<EmailOutboxMessage> EnqueueInternalAsync(
        EmailMessage message,
        Guid? ticketId,
        Guid? clientId,
        Guid? siteId,
        string? source,
        int maxAttempts,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var headersJson = message.Headers is { Count: > 0 }
            ? System.Text.Json.JsonSerializer.Serialize(message.Headers)
            : null;
        var entity = new EmailOutboxMessage
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            SiteId = siteId,
            TicketId = ticketId,
            ToAddress = Truncate(message.To, 320),
            ToDisplayName = TruncateNullable(message.ToDisplayName, 200),
            FromAddress = TruncateNullable(message.FromAddress, 320),
            FromName = TruncateNullable(message.FromName, 200),
            ReplyTo = TruncateNullable(message.ReplyTo, 320),
            Subject = Truncate(message.Subject, 500),
            HtmlBody = message.HtmlBody,
            TextBody = message.TextBody,
            HeadersJson = headersJson,
            Status = EmailOutboxStatus.Pending,
            AttemptCount = 0,
            MaxAttempts = Math.Clamp(maxAttempts, 1, 20),
            NextAttemptAtUtc = now,
            Source = TruncateNullable(source, 64),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        _db.EmailOutboxMessages.Add(entity);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return entity;
    }

    public async Task<EmailOutboxMessage> RecordImmediateResultAsync(
        EmailMessage message,
        EmailSendResult result,
        Guid? clientId = null,
        Guid? siteId = null,
        string? source = null,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var entity = new EmailOutboxMessage
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            SiteId = siteId,
            ToAddress = Truncate(message.To, 320),
            ToDisplayName = TruncateNullable(message.ToDisplayName, 200),
            FromAddress = TruncateNullable(message.FromAddress, 320),
            FromName = TruncateNullable(message.FromName, 200),
            ReplyTo = TruncateNullable(message.ReplyTo, 320),
            Subject = Truncate(message.Subject, 500),
            HtmlBody = message.HtmlBody,
            TextBody = message.TextBody,
            AttemptCount = 1,
            MaxAttempts = 1,
            LastAttemptAtUtc = now,
            NextAttemptAtUtc = now,
            Source = TruncateNullable(source, 64),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        ApplySendResult(entity, result, now);
        _db.EmailOutboxMessages.Add(entity);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return entity;
    }

    public async Task<int> ProcessDueBatchAsync(int batchSize = 20, CancellationToken ct = default)
    {
        var bounded = Math.Clamp(batchSize, 1, 100);
        var now = DateTimeOffset.UtcNow;
        var staleProcessingCutoff = now.AddMinutes(-5);

        var dueItems = await _db.EmailOutboxMessages
            .Where(x => ((x.Status == EmailOutboxStatus.Pending || x.Status == EmailOutboxStatus.Failed)
                    && x.NextAttemptAtUtc <= now)
                || (x.Status == EmailOutboxStatus.Processing && x.UpdatedAtUtc <= staleProcessingCutoff))
            .OrderBy(x => x.NextAttemptAtUtc)
            .Take(bounded)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (dueItems.Count == 0)
            return 0;

        foreach (var item in dueItems)
        {
            item.Status = EmailOutboxStatus.Processing;
            item.UpdatedAtUtc = now;
        }
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        var processed = 0;
        foreach (var item in dueItems)
        {
            await DispatchItemAsync(item, ct).ConfigureAwait(false);
            processed++;
        }

        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return processed;
    }

    public async Task<EmailOutboxHistoryResponse> ListHistoryAsync(
        int take = 50,
        string? status = null,
        CancellationToken ct = default)
    {
        var bounded = Math.Clamp(take, 1, 200);
        var query = _db.EmailOutboxMessages.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = status.Trim().ToLowerInvariant();
            query = query.Where(x => x.Status == normalized);
        }

        var items = await query
            .OrderByDescending(x => x.CreatedAtUtc)
            .Take(bounded)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var grouped = await _db.EmailOutboxMessages
            .AsNoTracking()
            .GroupBy(x => x.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        int CountOf(string s) => grouped.FirstOrDefault(g => g.Status == s)?.Count ?? 0;

        var summary = new EmailOutboxSummary(
            Pending: CountOf(EmailOutboxStatus.Pending) + CountOf(EmailOutboxStatus.Processing),
            Sent: CountOf(EmailOutboxStatus.Sent),
            Failed: CountOf(EmailOutboxStatus.Failed),
            DeadLetter: CountOf(EmailOutboxStatus.DeadLetter),
            Filedrop: CountOf(EmailOutboxStatus.Filedrop));

        return new EmailOutboxHistoryResponse(items, summary);
    }

    public async Task<EmailOutboxMessage?> RetryAsync(Guid id, CancellationToken ct = default)
    {
        var item = await _db.EmailOutboxMessages.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (item is null)
            return null;

        var now = DateTimeOffset.UtcNow;
        item.MaxAttempts = Math.Max(item.MaxAttempts, item.AttemptCount + 3);
        item.Status = EmailOutboxStatus.Pending;
        item.NextAttemptAtUtc = now;
        item.UpdatedAtUtc = now;

        await DispatchItemAsync(item, ct).ConfigureAwait(false);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return item;
    }

    private async Task DispatchItemAsync(EmailOutboxMessage item, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        item.AttemptCount++;
        item.LastAttemptAtUtc = now;
        item.UpdatedAtUtc = now;

        try
        {
            var settings = item.SiteId.HasValue
                ? await _settingsResolver.ResolveForSiteAsync(item.SiteId.Value, ct).ConfigureAwait(false)
                : item.ClientId.HasValue
                    ? await _settingsResolver.ResolveForClientAsync(item.ClientId.Value, ct).ConfigureAwait(false)
                    : await _settingsResolver.ResolveServerAsync(ct).ConfigureAwait(false);
            IReadOnlyDictionary<string, string>? headers = null;
            if (!string.IsNullOrWhiteSpace(item.HeadersJson))
            {
                try
                {
                    headers = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(item.HeadersJson);
                }
                catch { /* header JSON malformado não bloqueia envio */ }
            }

            var msg = new EmailMessage(
                To: item.ToAddress,
                Subject: item.Subject,
                HtmlBody: item.HtmlBody,
                TextBody: item.TextBody,
                FromAddress: item.FromAddress ?? settings.FromAddress,
                FromName: item.FromName ?? settings.FromName,
                ReplyTo: item.ReplyTo ?? settings.ReplyTo,
                ToDisplayName: item.ToDisplayName,
                Headers: headers);

            var result = await _emailSender.SendAsync(msg, settings, ct).ConfigureAwait(false);
            ApplySendResult(item, result, now);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro inesperado ao despachar e-mail da fila {OutboxId}", item.Id);
            ApplySendResult(
                item,
                new EmailSendResult(false, null, null, ex.Message, Retryable: true),
                now);
        }
    }

    private static void ApplySendResult(EmailOutboxMessage item, EmailSendResult result, DateTimeOffset now)
    {
        item.Transport = result.Transport;
        item.MessageId = result.MessageId;
        item.FallbackReason = result.FallbackReason;
        item.UpdatedAtUtc = now;

        if (result.Sent && string.Equals(result.Transport, FileDropEmailSender.TransportName, StringComparison.OrdinalIgnoreCase))
        {
            item.Status = EmailOutboxStatus.Filedrop;
            item.LastError = result.FallbackReason ?? result.Error;
            return;
        }

        if (result.Sent)
        {
            item.Status = EmailOutboxStatus.Sent;
            item.SentAtUtc = now;
            item.LastError = null;
            return;
        }

        item.LastError = result.Error ?? "Falha no envio de e-mail.";
        if (result.Retryable && item.AttemptCount < item.MaxAttempts)
        {
            item.Status = EmailOutboxStatus.Failed;
            item.NextAttemptAtUtc = now.Add(ComputeNextRetryDelay(item.AttemptCount));
        }
        else
        {
            item.Status = EmailOutboxStatus.DeadLetter;
        }
    }

    private static string Truncate(string value, int max)
        => string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= max ? value : value[..max]);

    private static string? TruncateNullable(string? value, int max)
        => string.IsNullOrEmpty(value) ? value : (value.Length <= max ? value : value[..max]);
}
