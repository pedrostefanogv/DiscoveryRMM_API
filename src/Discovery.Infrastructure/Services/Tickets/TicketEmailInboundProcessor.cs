using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Discovery.Core.Cqrs.Tickets.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services.Tickets;

public sealed class TicketEmailInboundProcessor(
    DiscoveryDbContext db,
    ITicketEmailSettingsResolver settingsResolver,
    ITicketCommandService ticketCommandService,
    IAttachmentService attachmentService,
    TicketEmailAiAnalyzer aiAnalyzer,
    ILogger<TicketEmailInboundProcessor> logger,
    IMediator? mediator = null,
    IConfiguration? configuration = null) : ITicketEmailInboundProcessor
{
    private static readonly Regex SubAddressRegex = new(@"\+tkt-([a-f0-9]{16,32})\.([a-f0-9]{8})@", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SubjectShortIdRegex = new(@"\[Chamado\s+#([A-Fa-f0-9]{8})\]", RegexOptions.Compiled);
    private static readonly Regex RootMessageIdRegex = new(@"<ticket\.([a-f0-9]{16,32})(?:\.[a-f0-9]+)?@", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".scr", ".msi", ".msp", ".hta", ".lnk", ".dll", ".sys",
        ".com", ".pif", ".cpl", ".reg", ".docm", ".xlsm", ".pptm"
    };

    public async Task<InboundEmailProcessResult> ProcessAsync(
        InboundEmailMessage message,
        Guid? scopeClientId,
        Guid? scopeSiteId,
        CancellationToken ct = default)
    {
        var messageId = string.IsNullOrWhiteSpace(message.MessageId)
            ? $"generated-{Guid.NewGuid():N}@inbound"
            : message.MessageId.Trim();

        if (messageId.Length > 255)
            messageId = messageId[..255];

        var fromEmail = (message.FromAddress ?? string.Empty).Trim().ToLowerInvariant();
        var subject = Truncate(message.Subject, 500);

        // 1. Deduplicação por Message-ID
        var alreadyProcessed = await db.EmailInboundLogs.AsNoTracking()
            .AnyAsync(l => l.MessageId == messageId, ct)
            .ConfigureAwait(false)
            || await db.TicketComments.AsNoTracking()
                .AnyAsync(c => c.ExternalMessageId == messageId, ct)
                .ConfigureAwait(false);

        if (alreadyProcessed)
        {
            return new InboundEmailProcessResult(EmailInboundLogStatus.IgnoredDuplicate, null, null, 0, false, false, "duplicate_message_id");
        }

        // 2. Anti-loop: ignora respostas automáticas
        if (IsAutoReply(message))
        {
            await WriteLogAsync(scopeClientId, scopeSiteId, null, messageId, fromEmail, subject,
                EmailInboundLogStatus.IgnoredAutoReply, message.Attachments.Count, 0, false, false,
                "auto_reply_header_detected", message.ReceivedAtUtc, ct).ConfigureAwait(false);
            return new InboundEmailProcessResult(EmailInboundLogStatus.IgnoredAutoReply, null, null, 0, false, false, "auto_reply_header_detected");
        }

        // 3. GATE ESTRITO: aceita SOMENTE usuários ativos cadastrados no sistema (ClientUsers ou Users)
        var registeredClientUser = await db.ClientUsers.AsNoTracking()
            .Where(u => u.IsActive && (u.NormalizedEmail == fromEmail || u.Email.ToLower() == fromEmail))
            .Select(u => new { u.Id, u.ClientId, u.FullName, u.Email })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var registeredUser = registeredClientUser is null
            ? await db.Users.AsNoTracking()
                .Where(u => u.IsActive && u.Email.ToLower() == fromEmail)
                .Select(u => new { u.Id, u.FullName, u.Email })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false)
            : null;

        if (registeredClientUser is null && registeredUser is null)
        {
            await WriteLogAsync(scopeClientId, scopeSiteId, null, messageId, fromEmail, subject,
                EmailInboundLogStatus.IgnoredUnregisteredSender, message.Attachments.Count, 0, false, false,
                "sender_not_registered", message.ReceivedAtUtc, ct).ConfigureAwait(false);
            return new InboundEmailProcessResult(EmailInboundLogStatus.IgnoredUnregisteredSender, null, null, 0, false, false, "sender_not_registered");
        }

        // 4. Correlação com o chamado
        var ticket = await CorrelateTicketAsync(message, ct).ConfigureAwait(false);
        if (ticket is null)
        {
            await WriteLogAsync(scopeClientId, scopeSiteId, null, messageId, fromEmail, subject,
                EmailInboundLogStatus.Failed, message.Attachments.Count, 0, false, false,
                "ticket_not_found_for_reply", message.ReceivedAtUtc, ct).ConfigureAwait(false);
            return new InboundEmailProcessResult(EmailInboundLogStatus.Failed, null, null, 0, false, false, "ticket_not_found_for_reply");
        }

        var settings = await settingsResolver.ResolveForScopeAsync(ticket.ClientId, ticket.SiteId, ct).ConfigureAwait(false);
        if (!settings.InboundReplyEnabled)
        {
            await WriteLogAsync(ticket.ClientId, ticket.SiteId, ticket.Id, messageId, fromEmail, subject,
                EmailInboundLogStatus.Failed, message.Attachments.Count, 0, false, false,
                "inbound_reply_disabled_for_scope", message.ReceivedAtUtc, ct).ConfigureAwait(false);
            return new InboundEmailProcessResult(EmailInboundLogStatus.Failed, ticket.Id, null, 0, false, false, "inbound_reply_disabled_for_scope");
        }

        // 5. Autorização do remetente cadastrado no chamado
        var authorized = await IsSenderAuthorizedAsync(
            ticket,
            settings.InboundSenderPolicy,
            registeredClientUser?.Id,
            registeredClientUser?.ClientId,
            registeredUser?.Id,
            ct).ConfigureAwait(false);

        if (!authorized)
        {
            await WriteLogAsync(ticket.ClientId, ticket.SiteId, ticket.Id, messageId, fromEmail, subject,
                EmailInboundLogStatus.RejectedUnauthorizedSender, message.Attachments.Count, 0, false, false,
                "sender_not_authorized_for_ticket", message.ReceivedAtUtc, ct).ConfigureAwait(false);
            return new InboundEmailProcessResult(EmailInboundLogStatus.RejectedUnauthorizedSender, ticket.Id, null, 0, false, false, "sender_not_authorized_for_ticket");
        }

        // 6. Sanitização determinística
        var sanitized = EmailReplySanitizer.Sanitize(message.TextBody, message.HtmlBody);
        var finalText = sanitized.CleanText;
        if (string.IsNullOrWhiteSpace(finalText) && message.Attachments.Count == 0)
        {
            await WriteLogAsync(ticket.ClientId, ticket.SiteId, ticket.Id, messageId, fromEmail, subject,
                EmailInboundLogStatus.Failed, 0, 0, false, sanitized.HiddenHtmlDetected || sanitized.SuspiciousUnicodeDetected,
                "empty_reply_body", message.ReceivedAtUtc, ct).ConfigureAwait(false);
            return new InboundEmailProcessResult(EmailInboundLogStatus.Failed, ticket.Id, null, 0, false, false, "empty_reply_body");
        }

        // 7. Análise opcional de IA + Prompt Injection Guard
        InboundAiAnalysisResult? aiResult = null;
        if (settings.AiImportMode != TicketEmailAiImportMode.Disabled && !string.IsNullOrWhiteSpace(finalText))
        {
            aiResult = await aiAnalyzer.AnalyzeAsync(
                ticket.Id,
                ticket.SiteId,
                ticket.DepartmentId,
                ticket.Title,
                sanitized,
                settings,
                ct).ConfigureAwait(false);

            if (settings.AiImportMode == TicketEmailAiImportMode.CleanAndEnrich
                && aiResult.Analyzed
                && !aiResult.PromptInjectionSuspected
                && !string.IsNullOrWhiteSpace(aiResult.CleanedReply))
            {
                finalText = aiResult.CleanedReply;
            }
        }

        // 8. Aviso discreto sobre anexos ignorados quando InboundAllowAttachments = false
        var eligibleAttachments = FilterAttachments(message.Attachments, settings);
        if (!settings.InboundAllowAttachments && message.Attachments.Count > 0)
        {
            var realCount = message.Attachments.Count(a => !settings.InboundIgnoreInlineSignatureImages || !a.IsInlineSignatureCandidate);
            if (realCount > 0)
                finalText = $"{finalText}\n\n[{realCount} anexo(s) ignorado(s) conforme política de recebimento por e-mail.]".Trim();
        }

        var authorName = registeredClientUser?.FullName ?? registeredUser?.FullName ?? fromEmail;
        var comment = await ticketCommandService.AddCommentAsync(
            ticket.Id,
            finalText,
            isInternal: false,
            userId: registeredUser?.Id,
            userName: authorName,
            ct: ct,
            authorClientUserId: registeredClientUser?.Id).ConfigureAwait(false);

        // Atualiza metadados de origem/idempotência/IA no comentário recém-criado
        var trackedComment = await db.TicketComments.FirstOrDefaultAsync(c => c.Id == comment.Id, ct).ConfigureAwait(false);
        if (trackedComment is not null)
        {
            trackedComment.SourceChannel = "email_inbound";
            trackedComment.ExternalMessageId = messageId;
            if (!string.Equals(finalText, sanitized.CleanText, StringComparison.Ordinal))
                trackedComment.RawSanitizedContent = sanitized.CleanText;
            if (aiResult is not null)
                trackedComment.AiAnalysisJson = JsonSerializer.Serialize(aiResult);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        // 9. Importação de anexos (quando habilitado)
        var importedAttachments = 0;
        if (settings.InboundAllowAttachments && eligibleAttachments.Count > 0)
        {
            foreach (var att in eligibleAttachments)
            {
                try
                {
                    await using var stream = new MemoryStream(att.Content, writable: false);
                    await attachmentService.UploadAttachmentAsync(
                        "TicketComment",
                        comment.Id,
                        ticket.ClientId,
                        att.FileName,
                        stream,
                        string.IsNullOrWhiteSpace(att.ContentType) ? "application/octet-stream" : att.ContentType,
                        uploadedBy: authorName,
                        cancellationToken: ct).ConfigureAwait(false);
                    importedAttachments++;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Anexo '{FileName}' recusado na importação de e-mail do chamado {TicketId}", att.FileName, ticket.Id);
                }
            }
        }

        // 10. Reabertura automática quando chamado está encerrado e política permite
        if (ticket.ClosedAt.HasValue && settings.InboundReopenOnReplyIfClosed && mediator is not null)
        {
            try
            {
                await mediator.Send(
                    new ReopenTicketCommand(ticket.Id, $"Reaberto automaticamente por resposta de e-mail de {authorName}.", registeredUser?.Id),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha ao reabrir chamado {TicketId} após resposta por e-mail.", ticket.Id);
            }
        }

        // 11. Nota interna opcional de análise de IA / alerta de prompt injection
        if (aiResult is not null && settings.AiAddInternalSummaryNote)
        {
            if (aiResult.PromptInjectionSuspected)
            {
                await ticketCommandService.AddCommentAsync(
                    ticket.Id,
                    $"[Alerta de Segurança] Possível tentativa de prompt injection detectada na resposta por e-mail de {authorName}. A análise por IA foi bloqueada (fail-closed) e apenas o texto sanitizado foi importado. Sinais: {string.Join(", ", aiResult.InjectionSignals)}.",
                    isInternal: true,
                    userId: null,
                    userName: "Segurança IA",
                    ct: ct).ConfigureAwait(false);
            }
            else if (aiResult.Analyzed && !string.IsNullOrWhiteSpace(aiResult.Summary))
            {
                await ticketCommandService.AddCommentAsync(
                    ticket.Id,
                    $"[Análise IA do E-mail]\nResumo: {aiResult.Summary}\nIntenção: {aiResult.Intent} | Sentimento: {aiResult.Sentiment} | Urgência sugerida: {aiResult.SuggestedUrgency}",
                    isInternal: true,
                    userId: null,
                    userName: "Assistente IA",
                    ct: ct).ConfigureAwait(false);
            }
        }

        var injectionFlagged = aiResult?.PromptInjectionSuspected == true
            || sanitized.HiddenHtmlDetected
            || sanitized.SuspiciousUnicodeDetected;

        await WriteLogAsync(
            ticket.ClientId,
            ticket.SiteId,
            ticket.Id,
            messageId,
            fromEmail,
            subject,
            EmailInboundLogStatus.Imported,
            message.Attachments.Count,
            importedAttachments,
            aiResult?.Analyzed == true,
            injectionFlagged,
            null,
            message.ReceivedAtUtc,
            ct).ConfigureAwait(false);

        return new InboundEmailProcessResult(
            EmailInboundLogStatus.Imported,
            ticket.Id,
            comment.Id,
            importedAttachments,
            aiResult?.Analyzed == true,
            injectionFlagged,
            null);
    }

    private async Task<Ticket?> CorrelateTicketAsync(InboundEmailMessage message, CancellationToken ct)
    {
        // 1. Sub-addressing com HMAC no To/Delivered-To
        foreach (var to in message.ToAddresses)
        {
            var match = SubAddressRegex.Match(to);
            if (!match.Success) continue;

            var threadKey = match.Groups[1].Value.ToLowerInvariant();
            var providedHmac = match.Groups[2].Value.ToLowerInvariant();
            var secret = TicketEmailNotificationService.ResolveThreadHmacSecret(configuration);
            var expectedHmac = TicketEmailNotificationService.ComputeThreadHmac(threadKey, secret);

            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedHmac),
                Encoding.UTF8.GetBytes(providedHmac)))
            {
                continue;
            }

            var byThread = await db.Tickets
                .FirstOrDefaultAsync(t => t.EmailThreadKey == threadKey && t.DeletedAt == null, ct)
                .ConfigureAwait(false);
            if (byThread is not null)
                return byThread;
        }

        // 2. Headers In-Reply-To / References
        var candidateRefs = new List<string>();
        if (!string.IsNullOrWhiteSpace(message.InReplyTo)) candidateRefs.Add(message.InReplyTo);
        candidateRefs.AddRange(message.References);

        foreach (var reference in candidateRefs)
        {
            var match = RootMessageIdRegex.Match(reference);
            if (match.Success)
            {
                var threadKey = match.Groups[1].Value.ToLowerInvariant();
                var byThread = await db.Tickets
                    .FirstOrDefaultAsync(t => t.EmailThreadKey == threadKey && t.DeletedAt == null, ct)
                    .ConfigureAwait(false);
                if (byThread is not null)
                    return byThread;
            }

            var outboxTicketId = await db.EmailOutboxMessages.AsNoTracking()
                .Where(o => o.MessageId == reference && o.TicketId != null)
                .Select(o => o.TicketId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (outboxTicketId.HasValue)
            {
                var byOutbox = await db.Tickets
                    .FirstOrDefaultAsync(t => t.Id == outboxTicketId.Value && t.DeletedAt == null, ct)
                    .ConfigureAwait(false);
                if (byOutbox is not null)
                    return byOutbox;
            }
        }

        // 3. Fallback pelo prefixo [Chamado #SHORTID] no assunto (apenas para usuários já validados)
        if (!string.IsNullOrWhiteSpace(message.Subject))
        {
            var subjMatch = SubjectShortIdRegex.Match(message.Subject);
            if (subjMatch.Success)
            {
                var prefix = subjMatch.Groups[1].Value.ToLowerInvariant();
                var candidates = await db.Tickets
                    .Where(t => t.DeletedAt == null)
                    .OrderByDescending(t => t.UpdatedAt)
                    .Take(500)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                return candidates.FirstOrDefault(t => t.Id.ToString("N").StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }
        }

        return null;
    }

    private async Task<bool> IsSenderAuthorizedAsync(
        Ticket ticket,
        TicketEmailInboundSenderPolicy policy,
        Guid? clientUserId,
        Guid? clientUserClientId,
        Guid? userId,
        CancellationToken ct)
    {
        if (policy == TicketEmailInboundSenderPolicy.SameClientRegisteredUsers)
        {
            if (clientUserId.HasValue && clientUserClientId == ticket.ClientId)
                return true;
            if (userId.HasValue)
                return true;
            return false;
        }

        // RequesterAndWatchersOnly (padrão)
        if (clientUserId.HasValue && ticket.RequesterClientUserId == clientUserId.Value)
            return true;

        if (userId.HasValue)
        {
            if (ticket.RequesterUserId == userId.Value || ticket.AssignedToUserId == userId.Value)
                return true;

            var isWatcher = await db.Set<TicketWatcher>().AsNoTracking()
                .AnyAsync(w => w.TicketId == ticket.Id && w.UserId == userId.Value, ct)
                .ConfigureAwait(false);
            if (isWatcher)
                return true;
        }

        return false;
    }

    private static List<InboundAttachmentItem> FilterAttachments(
        IReadOnlyList<InboundAttachmentItem> attachments,
        TicketEmailSettings settings)
    {
        if (!settings.InboundAllowAttachments || settings.InboundMaxAttachmentsPerEmail <= 0 || attachments.Count == 0)
            return [];

        var result = new List<InboundAttachmentItem>();
        foreach (var att in attachments)
        {
            if (result.Count >= settings.InboundMaxAttachmentsPerEmail)
                break;

            if (settings.InboundIgnoreInlineSignatureImages && att.IsInlineSignatureCandidate)
                continue;

            var ext = Path.GetExtension(att.FileName ?? string.Empty);
            if (!string.IsNullOrEmpty(ext) && BlockedExtensions.Contains(ext))
                continue;

            if (att.Content is null || att.Content.Length == 0)
                continue;

            result.Add(att);
        }

        return result;
    }

    private static bool IsAutoReply(InboundEmailMessage message)
    {
        if (message.Headers.TryGetValue("Auto-Submitted", out var autoSub)
            && !string.IsNullOrWhiteSpace(autoSub)
            && !string.Equals(autoSub.Trim(), "no", StringComparison.OrdinalIgnoreCase))
            return true;

        if (message.Headers.ContainsKey("X-Auto-Response-Suppress"))
            return true;

        if (message.Headers.TryGetValue("Precedence", out var prec)
            && prec.Trim().ToLowerInvariant() is "bulk" or "junk" or "auto_reply" or "list")
            return true;

        if (message.Headers.TryGetValue("Return-Path", out var rp)
            && (rp.Trim() == "<>" || string.IsNullOrWhiteSpace(rp)))
            return true;

        return false;
    }

    private async Task WriteLogAsync(
        Guid? clientId,
        Guid? siteId,
        Guid? ticketId,
        string messageId,
        string fromAddress,
        string? subject,
        string status,
        int attachmentsReceived,
        int attachmentsImported,
        bool aiAnalyzed,
        bool promptInjectionFlagged,
        string? reason,
        DateTimeOffset receivedAtUtc,
        CancellationToken ct)
    {
        db.EmailInboundLogs.Add(new EmailInboundLog
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            SiteId = siteId,
            TicketId = ticketId,
            MessageId = messageId,
            FromAddress = Truncate(fromAddress, 320) ?? string.Empty,
            Subject = Truncate(subject, 500),
            Status = status,
            AttachmentsReceived = attachmentsReceived,
            AttachmentsImported = attachmentsImported,
            AiAnalyzed = aiAnalyzed,
            PromptInjectionFlagged = promptInjectionFlagged,
            Reason = Truncate(reason, 1000),
            ReceivedAtUtc = receivedAtUtc,
            ProcessedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static string? Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? value : (value.Length <= max ? value : value[..max]);
}
