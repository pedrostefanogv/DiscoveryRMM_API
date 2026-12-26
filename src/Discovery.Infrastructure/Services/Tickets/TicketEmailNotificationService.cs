using System.Net;
using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services.Tickets;

public sealed class TicketEmailNotificationService(
    DiscoveryDbContext db,
    ITicketEmailSettingsResolver settingsResolver,
    IEmailOutboxService outbox,
    IEmailTemplateRenderer templateRenderer,
    ITicketAccessLinkService accessLinkService,
    ITicketEmailOutboundAiSummarizer aiSummarizer,
    ILogger<TicketEmailNotificationService> logger,
    IConfiguration? configuration = null,
    IOptions<PortalOptions>? portalOptions = null) : ITicketEmailNotificationService
{
    public const string EventCreated = "created";
    public const string EventCommentAdded = "comment_added";
    public const string EventStateChanged = "state_changed";
    public const string EventClosed = "closed";

    private sealed record ResolvedRequester(string Email, string? Name);

    public async Task NotifyTicketEventAsync(
        Guid ticketId,
        string eventType,
        string? actorName,
        string? publicContent,
        Guid? commentId = null,
        Guid? actorUserId = null,
        Guid? actorClientUserId = null,
        CancellationToken ct = default)
    {
        try
        {
            var ticket = await db.Tickets
                .FirstOrDefaultAsync(t => t.Id == ticketId && t.DeletedAt == null, ct)
                .ConfigureAwait(false);
            if (ticket is null)
                return;

            // Evita eco se quem agiu foi o próprio solicitante (exceto na abertura,
            // onde o solicitante é o autor mas deve receber a confirmação se NotifyOnCreated=true).
            var actedByRequester =
                (actorUserId.HasValue && ticket.RequesterUserId.HasValue && actorUserId.Value == ticket.RequesterUserId.Value)
                || (actorClientUserId.HasValue && ticket.RequesterClientUserId.HasValue && actorClientUserId.Value == ticket.RequesterClientUserId.Value);

            if (eventType != EventCreated && actedByRequester)
            {
                await SuppressPendingForRequesterAsync(ticket.Id, ct).ConfigureAwait(false);
                return;
            }

            var policy = await settingsResolver.ResolveAllAsync(ticket.ClientId, ticket.SiteId, ct).ConfigureAwait(false);
            var settings = policy.TicketEmail;

            if (!settings.NotifyRequesterEnabled)
                return;

            if (!IsEventEnabled(settings, eventType))
                return;

            var requester = await ResolveRequesterAsync(ticket, ct).ConfigureAwait(false);
            if (requester is null)
                return;

            if (!await ShouldTriggerByAgentScopeAsync(ticket, settings, ct).ConfigureAwait(false))
                return;

            // Bypass do digest quando configurado para criação/encerramento ou modo imediato
            var sendImmediately = settings.DeliveryMode == TicketEmailDeliveryMode.Immediate
                || (eventType == EventCreated && settings.BypassDigestOnCreated)
                || (eventType == EventClosed && settings.BypassDigestOnClosed);

            var now = DateTimeOffset.UtcNow;
            if (sendImmediately)
            {
                var item = new TicketEmailUpdateItem(eventType, actorName, publicContent, now);
                await SendConsolidatedEmailAsync(ticket, requester, [item], policy, ct).ConfigureAwait(false);
                return;
            }

            // Coalesced Digest (debounce com teto máximo)
            var pending = await db.TicketEmailPendingEvents
                .Where(e => e.TicketId == ticket.Id
                    && e.RecipientEmail == requester.Email
                    && e.Status == TicketEmailPendingEventStatus.Pending)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var quietTarget = now.AddMinutes(settings.DigestQuietWindowMinutes);
            var maxSendAt = pending.Count > 0
                ? pending.Min(p => p.MaxSendAtUtc)
                : now.AddMinutes(settings.DigestMaxDelayMinutes);

            var sendAfter = quietTarget < maxSendAt ? quietTarget : maxSendAt;

            foreach (var existing in pending)
                existing.SendAfterUtc = sendAfter;

            db.TicketEmailPendingEvents.Add(new TicketEmailPendingEvent
            {
                Id = Guid.NewGuid(),
                TicketId = ticket.Id,
                ClientId = ticket.ClientId,
                SiteId = ticket.SiteId,
                RecipientEmail = requester.Email,
                RecipientName = requester.Name,
                EventType = eventType,
                ActorName = actorName,
                SummaryText = publicContent,
                CommentId = commentId,
                Status = TicketEmailPendingEventStatus.Pending,
                CreatedAtUtc = now,
                SendAfterUtc = sendAfter,
                MaxSendAtUtc = maxSendAt
            });

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Best-effort: notificação por e-mail nunca deve interromper o fluxo principal do chamado.
            logger.LogWarning(ex, "Falha ao processar notificação por e-mail do chamado {TicketId} ({EventType})", ticketId, eventType);
        }
    }

    public async Task SuppressPendingForRequesterAsync(Guid ticketId, CancellationToken ct = default)
    {
        try
        {
            var ticket = await db.Tickets.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == ticketId, ct)
                .ConfigureAwait(false);
            if (ticket is null)
                return;

            var settings = await settingsResolver.ResolveForScopeAsync(ticket.ClientId, ticket.SiteId, ct).ConfigureAwait(false);
            if (!settings.SuppressDigestIfRequesterInteracted)
                return;

            var now = DateTimeOffset.UtcNow;
            var pending = await db.TicketEmailPendingEvents
                .Where(e => e.TicketId == ticketId && e.Status == TicketEmailPendingEventStatus.Pending)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            if (pending.Count == 0)
                return;

            foreach (var ev in pending)
            {
                ev.Status = TicketEmailPendingEventStatus.SuppressedUserActive;
                ev.ProcessedAtUtc = now;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao suprimir digest pendente do chamado {TicketId}", ticketId);
        }
    }

    public async Task<int> ProcessDueDigestBatchAsync(int batchSize = 20, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var dueKeys = await db.TicketEmailPendingEvents.AsNoTracking()
            .Where(e => e.Status == TicketEmailPendingEventStatus.Pending
                && (e.SendAfterUtc <= now || e.MaxSendAtUtc <= now))
            .GroupBy(e => new { e.TicketId, e.RecipientEmail })
            .Select(g => new { g.Key.TicketId, g.Key.RecipientEmail })
            .Take(Math.Clamp(batchSize, 1, 100))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var processedCount = 0;
        foreach (var key in dueKeys)
        {
            try
            {
                var events = await db.TicketEmailPendingEvents
                    .Where(e => e.TicketId == key.TicketId
                        && e.RecipientEmail == key.RecipientEmail
                        && e.Status == TicketEmailPendingEventStatus.Pending)
                    .OrderBy(e => e.CreatedAtUtc)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                if (events.Count == 0)
                    continue;

                var ticket = await db.Tickets
                    .FirstOrDefaultAsync(t => t.Id == key.TicketId && t.DeletedAt == null, ct)
                    .ConfigureAwait(false);

                if (ticket is null)
                {
                    foreach (var ev in events)
                    {
                        ev.Status = TicketEmailPendingEventStatus.SuppressedUserActive;
                        ev.ProcessedAtUtc = now;
                    }
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    continue;
                }

                var policy = await settingsResolver.ResolveAllAsync(ticket.ClientId, ticket.SiteId, ct).ConfigureAwait(false);
                var requester = new ResolvedRequester(key.RecipientEmail, events[^1].RecipientName);
                var items = events
                    .Select(e => new TicketEmailUpdateItem(e.EventType, e.ActorName, e.SummaryText, e.CreatedAtUtc))
                    .ToList();

                var outboxId = await SendConsolidatedEmailAsync(ticket, requester, items, policy, ct).ConfigureAwait(false);

                foreach (var ev in events)
                {
                    ev.Status = TicketEmailPendingEventStatus.Sent;
                    ev.ProcessedAtUtc = now;
                    ev.OutboxMessageId = outboxId;
                }
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                processedCount++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha ao processar lote de digest do chamado {TicketId}", key.TicketId);
            }
        }

        return processedCount;
    }

    private async Task<Guid?> SendConsolidatedEmailAsync(
        Ticket ticket,
        ResolvedRequester requester,
        IReadOnlyList<TicketEmailUpdateItem> items,
        ResolvedTicketEmailPolicy policy,
        CancellationToken ct)
    {
        var settings = policy.TicketEmail;
        var inbound = policy.Inbound;

        if (string.IsNullOrWhiteSpace(ticket.EmailThreadKey))
        {
            ticket.EmailThreadKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var shortId = ticket.Id.ToString("N")[..8].ToUpperInvariant();
        var actionUrl = await ResolveActionUrlAsync(ticket, requester.Email, settings, ct).ConfigureAwait(false);

        var contentMode = settings.ContentMode;
        string? aiSummaryText = null;
        var aiActionRequired = false;

        if (contentMode == TicketEmailContentMode.AiSummary)
        {
            var summaryResult = await aiSummarizer.SummarizeAsync(
                ticket.Id,
                ticket.SiteId,
                ticket.DepartmentId,
                ticket.Title,
                items,
                settings.AiOutboundSummaryPrompt,
                ct).ConfigureAwait(false);

            if (!summaryResult.UsedFallback && !string.IsNullOrWhiteSpace(summaryResult.Summary))
            {
                aiSummaryText = summaryResult.Summary;
                aiActionRequired = summaryResult.ActionRequiredFromUser;
            }
            else
            {
                contentMode = settings.AiSummaryFallbackMode == TicketEmailAiSummaryFallback.FullUpdateContent
                    ? TicketEmailContentMode.FullUpdateContent
                    : TicketEmailContentMode.NotificationWithLinkOnly;
            }
        }

        var subject = items.Count == 1
            ? $"[Chamado #{shortId}] {ticket.Title}"
            : $"[Chamado #{shortId}] {items.Count} novas atualizações - {ticket.Title}";

        var branding = await ResolveBrandingAsync(ct).ConfigureAwait(false);
        var (htmlBody, textBody) = BuildBodies(ticket, shortId, items, contentMode, aiSummaryText, aiActionRequired, actionUrl, settings.InboundReplyEnabled, branding, ct);

        var threadHost = ResolveThreadHost(inbound.ReplyToAddress);
        var rootMessageId = $"<ticket.{ticket.EmailThreadKey}@{threadHost}>";
        var msgId = $"<ticket.{ticket.EmailThreadKey}.{Guid.NewGuid():N}@{threadHost}>";
        var hmacSecret = ResolveThreadHmacSecret(configuration);
        var replyTo = BuildReplyToAddress(ticket.EmailThreadKey, inbound, settings.InboundReplyEnabled, hmacSecret);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Message-ID"] = msgId,
            ["In-Reply-To"] = rootMessageId,
            ["References"] = rootMessageId,
            ["X-Discovery-Ticket-Id"] = ticket.Id.ToString(),
            ["Auto-Submitted"] = "auto-generated"
        };

        var msg = new EmailMessage(
            To: requester.Email,
            ToDisplayName: requester.Name,
            Subject: subject,
            HtmlBody: htmlBody,
            TextBody: textBody,
            ReplyTo: replyTo,
            Headers: headers);

        var saved = await outbox.EnqueueForTicketAsync(
            msg,
            ticket.Id,
            ticket.ClientId,
            ticket.SiteId,
            source: "ticket_notification",
            ct: ct).ConfigureAwait(false);

        return saved.Id;
    }

    private (string Html, string Text) BuildBodies(
        Ticket ticket,
        string shortId,
        IReadOnlyList<TicketEmailUpdateItem> items,
        TicketEmailContentMode effectiveMode,
        string? aiSummary,
        bool aiActionRequired,
        string? actionUrl,
        bool inboundReplyEnabled,
        BrandingSettings? branding,
        CancellationToken ct)
    {
        var htmlSb = new StringBuilder();
        var textSb = new StringBuilder();

        if (inboundReplyEnabled)
        {
            htmlSb.Append($"<p style=\"color:#8c959f;font-size:11px;margin:0 0 12px 0;\">{WebUtility.HtmlEncode(EmailReplySanitizer.ReplyDelimiter)}</p>");
            textSb.AppendLine(EmailReplySanitizer.ReplyDelimiter);
            textSb.AppendLine();
        }

        htmlSb.Append($"<p>Olá! O chamado <strong>#{WebUtility.HtmlEncode(shortId)}</strong> ({WebUtility.HtmlEncode(ticket.Title)}) recebeu ");
        htmlSb.Append(items.Count == 1 ? "uma nova atualização.</p>" : $"<strong>{items.Count} novas atualizações</strong>.</p>");

        textSb.AppendLine(items.Count == 1
            ? $"O chamado #{shortId} ({ticket.Title}) recebeu uma nova atualização."
            : $"O chamado #{shortId} ({ticket.Title}) recebeu {items.Count} novas atualizações.");
        textSb.AppendLine();

        if (effectiveMode == TicketEmailContentMode.AiSummary && !string.IsNullOrWhiteSpace(aiSummary))
        {
            htmlSb.Append("<div style=\"background:#f6f8fa;border:1px solid #d1d9e0;border-radius:6px;padding:12px 14px;margin:12px 0;\">");
            htmlSb.Append("<div style=\"font-size:11px;color:#59636e;margin-bottom:6px;font-weight:600;\">Resumo das atualizações</div>");
            htmlSb.Append($"<div style=\"white-space:pre-wrap;\">{WebUtility.HtmlEncode(aiSummary)}</div>");
            if (aiActionRequired)
                htmlSb.Append("<div style=\"margin-top:8px;color:#9a6700;font-size:12px;font-weight:600;\">Ação solicitada: confirme ou responda para darmos sequência ao atendimento.</div>");
            htmlSb.Append("</div>");

            textSb.AppendLine("Resumo das atualizações:");
            textSb.AppendLine(aiSummary);
            if (aiActionRequired)
                textSb.AppendLine("Ação solicitada: confirme ou responda para darmos sequência ao atendimento.");
            textSb.AppendLine();
        }
        else if (effectiveMode == TicketEmailContentMode.FullUpdateContent)
        {
            foreach (var item in items)
            {
                var label = DescribeEvent(item.EventType);
                var actor = string.IsNullOrWhiteSpace(item.ActorName) ? "Equipe de suporte" : item.ActorName;
                var when = item.OccurredAtUtc.ToString("dd/MM/yyyy HH:mm");

                htmlSb.Append("<div style=\"border-left:3px solid #1f6feb;padding:8px 12px;margin:10px 0;background:#f6f8fa;\">");
                htmlSb.Append($"<div style=\"font-size:12px;color:#59636e;margin-bottom:4px;\"><strong>{WebUtility.HtmlEncode(actor)}</strong> · {WebUtility.HtmlEncode(label)} · {when} UTC</div>");
                if (!string.IsNullOrWhiteSpace(item.PublicText))
                    htmlSb.Append($"<div style=\"white-space:pre-wrap;\">{WebUtility.HtmlEncode(item.PublicText)}</div>");
                htmlSb.Append("</div>");

                textSb.AppendLine($"[{when} UTC] {actor} — {label}");
                if (!string.IsNullOrWhiteSpace(item.PublicText))
                    textSb.AppendLine(item.PublicText);
                textSb.AppendLine();
            }
        }
        else
        {
            htmlSb.Append("<p style=\"color:#59636e;\">Para proteger as informações do atendimento, o conteúdo detalhado está disponível diretamente no painel.</p>");
            textSb.AppendLine("Para proteger as informações do atendimento, o conteúdo detalhado está disponível diretamente no painel.");
            textSb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(actionUrl))
        {
            var safeUrl = WebUtility.HtmlEncode(actionUrl);
            htmlSb.Append($"<p style=\"margin:18px 0;\"><a href=\"{safeUrl}\" style=\"display:inline-block;background:#1f6feb;color:#ffffff;text-decoration:none;padding:10px 18px;border-radius:6px;font-weight:600;\">Ver e acompanhar chamado</a></p>");
            textSb.AppendLine($"Acompanhar chamado: {actionUrl}");
        }

        var marker = $"__DISCOVERY_TICKET_BODY_{Guid.NewGuid():N}__";
        var template = new EmailTemplate(
            Subject: $"[Chamado #{shortId}] {ticket.Title}",
            HtmlTemplate: marker,
            TextTemplate: textSb.ToString());

        var rendered = templateRenderer.RenderAsync(
            template,
            new Dictionary<string, object?>(),
            branding,
            ct);

        var html = rendered.Html.Contains(marker, StringComparison.Ordinal)
            ? rendered.Html.Replace(marker, htmlSb.ToString(), StringComparison.Ordinal)
            : htmlSb.ToString();

        return (html, textSb.ToString());
    }

    private async Task<BrandingSettings?> ResolveBrandingAsync(CancellationToken ct)
    {
        try
        {
            var json = await db.ServerConfigurations.AsNoTracking()
                .OrderBy(s => s.Id)
                .Select(s => s.BrandingSettingsJson)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(json) ? null : BrandingSettingsValidator.DeserializeNormalized(json);
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> ResolveActionUrlAsync(
        Ticket ticket,
        string recipientEmail,
        TicketEmailSettings settings,
        CancellationToken ct)
    {
        var effectiveLinkMode = settings.LinkMode;
        if (effectiveLinkMode == TicketEmailLinkMode.Disabled
            && settings.ContentMode == TicketEmailContentMode.AiSummary
            && settings.AiSummaryIncludePrivateLink)
        {
            effectiveLinkMode = TicketEmailLinkMode.MagicLink;
        }

        if (effectiveLinkMode == TicketEmailLinkMode.Disabled)
            return null;

        var resolvedBaseUrl = await ResolvePublicBaseUrlAsync(ticket.ClientId, settings.PublicBaseUrl, ct).ConfigureAwait(false);

        if (effectiveLinkMode == TicketEmailLinkMode.PortalSso)
        {
            return string.IsNullOrEmpty(resolvedBaseUrl)
                ? $"/portal/tickets/{ticket.Id}"
                : $"{resolvedBaseUrl}/portal/tickets/{ticket.Id}";
        }

        var effectiveSettings = string.IsNullOrEmpty(resolvedBaseUrl)
            ? settings
            : settings with { PublicBaseUrl = resolvedBaseUrl };
        var created = await accessLinkService.CreateOrRenewAsync(ticket, recipientEmail, effectiveSettings, ct).ConfigureAwait(false);
        return created.Url;
    }

    private async Task<string?> ResolvePublicBaseUrlAsync(Guid clientId, string? configuredUrl, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(configuredUrl))
            return configuredUrl.Trim().TrimEnd('/');

        var client = await db.Clients.AsNoTracking()
            .Where(c => c.Id == clientId)
            .Select(c => new { c.PortalCustomDomain, c.PortalSlug })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(client?.PortalCustomDomain))
        {
            var domain = client.PortalCustomDomain.Trim().TrimEnd('/');
            return domain.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || domain.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? domain
                : $"https://{domain}";
        }

        var portal = portalOptions?.Value;
        if (!string.IsNullOrWhiteSpace(portal?.WildcardSuffix) && !string.IsNullOrWhiteSpace(client?.PortalSlug))
        {
            var suffix = portal.WildcardSuffix.Trim().TrimStart('.');
            return $"https://{client.PortalSlug.Trim()}.{suffix}";
        }

        if (!string.IsNullOrWhiteSpace(portal?.BaseUrl))
            return portal.BaseUrl.Trim().TrimEnd('/');

        return null;
    }

    private async Task<ResolvedRequester?> ResolveRequesterAsync(Ticket ticket, CancellationToken ct)
    {
        if (ticket.RequesterClientUserId is { } clientUserId && clientUserId != Guid.Empty)
        {
            var cu = await db.ClientUsers.AsNoTracking()
                .Where(u => u.Id == clientUserId && u.IsActive && u.Email != "")
                .Select(u => new { u.Email, u.FullName })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (cu is not null && !string.IsNullOrWhiteSpace(cu.Email))
                return new ResolvedRequester(cu.Email.Trim().ToLowerInvariant(), cu.FullName);
        }

        if (ticket.RequesterUserId is { } userId && userId != Guid.Empty)
        {
            var u = await db.Users.AsNoTracking()
                .Where(x => x.Id == userId && x.IsActive && x.Email != "")
                .Select(x => new { x.Email, x.FullName })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (u is not null && !string.IsNullOrWhiteSpace(u.Email))
                return new ResolvedRequester(u.Email.Trim().ToLowerInvariant(), u.FullName);
        }

        return null;
    }

    private async Task<bool> ShouldTriggerByAgentScopeAsync(Ticket ticket, TicketEmailSettings settings, CancellationToken ct)
    {
        return settings.TriggerScope switch
        {
            TicketEmailTriggerScope.Never => false,
            TicketEmailTriggerScope.OnlyWithoutAgent => !ticket.AgentId.HasValue,
            TicketEmailTriggerScope.Always => true,
            TicketEmailTriggerScope.SmartAgentFallback => await IsAgentInactiveOrMissingAsync(ticket, settings.SmartFallbackQuietMinutes, ct).ConfigureAwait(false),
            _ => false
        };
    }

    private async Task<bool> IsAgentInactiveOrMissingAsync(Ticket ticket, int quietMinutes, CancellationToken ct)
    {
        if (!ticket.AgentId.HasValue)
            return true;

        var cutoff = DateTime.UtcNow.AddMinutes(-Math.Clamp(quietMinutes, 1, 240));

        // Se houve atividade recente do solicitante no próprio chamado, suprime o e-mail.
        var recentRequesterComment = await db.TicketComments.AsNoTracking()
            .AnyAsync(c => c.TicketId == ticket.Id
                && c.DeletedAt == null
                && c.CreatedAt >= cutoff
                && ((ticket.RequesterClientUserId.HasValue && c.AuthorClientUserId == ticket.RequesterClientUserId)
                    || c.SourceChannel == "agent"
                    || c.SourceChannel == "portal"), ct)
            .ConfigureAwait(false);

        return !recentRequesterComment;
    }

    private static bool IsEventEnabled(TicketEmailSettings settings, string eventType) => eventType switch
    {
        EventCreated => settings.NotifyOnCreated,
        EventCommentAdded => settings.NotifyOnPublicComment,
        EventStateChanged => settings.NotifyOnStateChanged,
        EventClosed => settings.NotifyOnClosed,
        _ => false
    };

    private static string DescribeEvent(string eventType) => eventType switch
    {
        EventCreated => "Chamado aberto",
        EventCommentAdded => "Novo comentário",
        EventStateChanged => "Status alterado",
        EventClosed => "Chamado encerrado",
        _ => "Atualização"
    };

    public static string ResolveThreadHmacSecret(IConfiguration? configuration)
    {
        var configured = configuration?["Email:ThreadHmacSecret"];
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;
        var jwtKey = configuration?["Jwt:Key"];
        if (!string.IsNullOrWhiteSpace(jwtKey))
            return jwtKey;
        return "discovery-ticket-thread-v1-fallback";
    }

    public static string ComputeThreadHmac(string threadKey, string? secret = null)
    {
        var keyBytes = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(secret) ? "discovery-ticket-thread-v1-fallback" : secret);
        var dataBytes = Encoding.UTF8.GetBytes($"ticket-thread-v1:{threadKey}");
        return Convert.ToHexString(HMACSHA256.HashData(keyBytes, dataBytes))[..8].ToLowerInvariant();
    }

    private static string? BuildReplyToAddress(string threadKey, EmailInboundSettings inbound, bool inboundEnabled, string? hmacSecret)
    {
        if (!inboundEnabled || string.IsNullOrWhiteSpace(inbound.ReplyToAddress))
            return null;

        var baseAddress = inbound.ReplyToAddress.Trim();
        if (!inbound.UseSubAddressing)
            return baseAddress;

        var at = baseAddress.IndexOf('@');
        if (at <= 0 || at >= baseAddress.Length - 1)
            return baseAddress;

        var local = baseAddress[..at];
        var domain = baseAddress[(at + 1)..];
        var hmac = ComputeThreadHmac(threadKey, hmacSecret);
        return $"{local}+tkt-{threadKey}.{hmac}@{domain}";
    }

    private static string ResolveThreadHost(string? replyToAddress)
    {
        if (!string.IsNullOrWhiteSpace(replyToAddress))
        {
            var at = replyToAddress.IndexOf('@');
            if (at > 0 && at < replyToAddress.Length - 1)
                return replyToAddress[(at + 1)..].Trim();
        }
        return "discovery-rmm.local";
    }
}
