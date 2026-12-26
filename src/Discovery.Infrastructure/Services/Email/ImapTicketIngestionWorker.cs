using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Worker em segundo plano que lê respostas de e-mail via IMAP (MailKit) para
/// o servidor e quaisquer clientes/sites com caixa IMAP própria configurada,
/// deduplicando conexões idênticas e delegando ao ITicketEmailInboundProcessor.
/// </summary>
public sealed class ImapTicketIngestionWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<ImapTicketIngestionWorker> logger,
    IBackgroundServiceHeartbeat? heartbeat = null) : BackgroundService
{
    private const string ServiceName = "ImapTicketIngestionWorker";
    private const int MaxMessagesPerCycle = 25;
    private const int InlineSignatureMaxBytes = 50 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeat?.MarkStarted(ServiceName);

        // Aguarda inicialização da API
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            heartbeat?.MarkStopped(ServiceName);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delaySeconds = 60;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
                var resolver = scope.ServiceProvider.GetRequiredService<ITicketEmailSettingsResolver>();
                var processor = scope.ServiceProvider.GetRequiredService<ITicketEmailInboundProcessor>();

                var polledMailboxes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 1. Escopo Servidor
                var serverPolicy = await resolver.ResolveAllAsync(null, null, stoppingToken).ConfigureAwait(false);
                delaySeconds = Math.Clamp(serverPolicy.Inbound.PollIntervalSeconds, 15, 3600);
                await TryPollScopeAsync(serverPolicy, null, null, polledMailboxes, processor, stoppingToken).ConfigureAwait(false);

                // 2. Escopos Cliente com override próprio de inbound
                var clientIds = await db.ClientConfigurations.AsNoTracking()
                    .Where(c => c.EmailInboundSettingsJson != null && c.EmailInboundSettingsJson != "{}")
                    .Select(c => c.ClientId)
                    .ToListAsync(stoppingToken)
                    .ConfigureAwait(false);

                foreach (var clientId in clientIds)
                {
                    var policy = await resolver.ResolveAllAsync(clientId, null, stoppingToken).ConfigureAwait(false);
                    await TryPollScopeAsync(policy, clientId, null, polledMailboxes, processor, stoppingToken).ConfigureAwait(false);
                }

                // 3. Escopos Site com override próprio de inbound
                var siteScopes = await db.SiteConfigurations.AsNoTracking()
                    .Where(s => s.EmailInboundSettingsJson != null && s.EmailInboundSettingsJson != "{}")
                    .Select(s => new { s.ClientId, s.SiteId })
                    .ToListAsync(stoppingToken)
                    .ConfigureAwait(false);

                foreach (var s in siteScopes)
                {
                    var policy = await resolver.ResolveAllAsync(s.ClientId, s.SiteId, stoppingToken).ConfigureAwait(false);
                    await TryPollScopeAsync(policy, s.ClientId, s.SiteId, polledMailboxes, processor, stoppingToken).ConfigureAwait(false);
                }

                heartbeat?.Heartbeat(ServiceName);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha no ciclo de ingestão IMAP de respostas de chamados.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        heartbeat?.MarkStopped(ServiceName);
    }

    private async Task TryPollScopeAsync(
        ResolvedTicketEmailPolicy policy,
        Guid? clientId,
        Guid? siteId,
        HashSet<string> polledMailboxes,
        ITicketEmailInboundProcessor processor,
        CancellationToken ct)
    {
        if (!policy.TicketEmail.InboundReplyEnabled
            || !policy.Inbound.Enabled
            || string.IsNullOrWhiteSpace(policy.Inbound.Host)
            || string.IsNullOrWhiteSpace(policy.Inbound.Username)
            || string.IsNullOrWhiteSpace(policy.Inbound.Password))
        {
            return;
        }

        var key = $"{policy.Inbound.Host.Trim()}|{policy.Inbound.Port}|{policy.Inbound.Username.Trim()}|{policy.Inbound.MailboxFolder.Trim()}";
        if (!polledMailboxes.Add(key))
            return;

        try
        {
            await PollMailboxAsync(policy.Inbound, processor, clientId, siteId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao ler caixa IMAP {Host}/{Folder} (client={ClientId}, site={SiteId}).",
                policy.Inbound.Host, policy.Inbound.MailboxFolder, clientId, siteId);
        }
    }

    public static async Task<bool> TestConnectionAsync(EmailInboundSettings settings, CancellationToken ct = default)
    {
        using var client = new ImapClient
        {
            Timeout = Math.Clamp(settings.TimeoutSeconds, 5, 120) * 1000
        };

        var secureOptions = settings.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(settings.Host!, settings.Port, secureOptions, ct).ConfigureAwait(false);
        await client.AuthenticateAsync(settings.Username!, settings.Password!, ct).ConfigureAwait(false);
        var folder = await client.GetFolderAsync(settings.MailboxFolder, ct).ConfigureAwait(false);
        await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
        return true;
    }

    private async Task PollMailboxAsync(
        EmailInboundSettings settings,
        ITicketEmailInboundProcessor processor,
        Guid? scopeClientId,
        Guid? scopeSiteId,
        CancellationToken ct)
    {
        using var client = new ImapClient
        {
            Timeout = Math.Clamp(settings.TimeoutSeconds, 5, 120) * 1000
        };

        var secureOptions = settings.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(settings.Host!, settings.Port, secureOptions, ct).ConfigureAwait(false);
        await client.AuthenticateAsync(settings.Username!, settings.Password!, ct).ConfigureAwait(false);

        var inbox = await client.GetFolderAsync(settings.MailboxFolder, ct).ConfigureAwait(false);
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);

        IMailFolder? processedFolder = null;
        if (!string.IsNullOrWhiteSpace(settings.ProcessedFolder))
        {
            try { processedFolder = await client.GetFolderAsync(settings.ProcessedFolder, ct).ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Pasta processada IMAP '{Folder}' não encontrada.", settings.ProcessedFolder); }
        }

        var uids = await inbox.SearchAsync(SearchQuery.NotSeen, ct).ConfigureAwait(false);
        foreach (var uid in uids.Take(MaxMessagesPerCycle))
        {
            try
            {
                var mime = await inbox.GetMessageAsync(uid, ct).ConfigureAwait(false);
                var inbound = MapMimeMessage(mime);

                await processor.ProcessAsync(inbound, scopeClientId, scopeSiteId, ct).ConfigureAwait(false);

                await inbox.AddFlagsAsync(uid, MessageFlags.Seen, true, ct).ConfigureAwait(false);
                if (processedFolder is not null)
                    await inbox.MoveToAsync(uid, processedFolder, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha ao processar e-mail IMAP UID {Uid}.", uid);
            }
        }

        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
    }

    private static InboundEmailMessage MapMimeMessage(MimeMessage mime)
    {
        var from = mime.From.Mailboxes.FirstOrDefault();
        var toList = mime.To.Mailboxes.Select(m => m.Address).Where(a => !string.IsNullOrWhiteSpace(a)).ToList();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in mime.Headers)
        {
            if (!headers.ContainsKey(h.Field))
                headers[h.Field] = h.Value;
        }

        var attachments = new List<InboundAttachmentItem>();
        foreach (var entity in mime.BodyParts)
        {
            if (entity is not MimePart part)
                continue;

            var isAttachment = part.IsAttachment;
            var isInline = part.ContentDisposition?.Disposition?.Equals(ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase) == true
                && !string.IsNullOrWhiteSpace(part.ContentId);

            if (!isAttachment && !isInline)
                continue;

            if (part.Content is null)
                continue;

            using var ms = new MemoryStream();
            part.Content.DecodeTo(ms);
            var bytes = ms.ToArray();

            var fileName = part.FileName ?? $"anexo-{attachments.Count + 1}";
            var isSignatureCandidate = isInline && part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase) && bytes.Length < InlineSignatureMaxBytes;

            attachments.Add(new InboundAttachmentItem(
                FileName: fileName,
                ContentType: part.ContentType.MimeType,
                Content: bytes,
                IsInlineSignatureCandidate: isSignatureCandidate));
        }

        var references = mime.References?.Where(r => !string.IsNullOrWhiteSpace(r)).ToList() ?? [];
        return new InboundEmailMessage(
            MessageId: mime.MessageId ?? $"imap-{Guid.NewGuid():N}",
            FromAddress: from?.Address ?? string.Empty,
            FromName: from?.Name,
            ToAddresses: toList,
            Subject: mime.Subject,
            TextBody: mime.TextBody,
            HtmlBody: mime.HtmlBody,
            InReplyTo: mime.InReplyTo,
            References: references,
            Headers: headers,
            Attachments: attachments,
            ReceivedAtUtc: mime.Date == default ? DateTimeOffset.UtcNow : mime.Date.ToUniversalTime());
    }
}
