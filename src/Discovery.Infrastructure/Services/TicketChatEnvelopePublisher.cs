using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Implementação NATS do publicador de envelopes do chat de suporte.
/// </summary>
public class TicketChatEnvelopePublisher(
    IAgentMessaging messaging,
    IAgentRepository agentRepository,
    ISiteRepository siteRepository,
    ITicketChatRepository chatRepository,
    ILogger<TicketChatEnvelopePublisher> logger) : ITicketChatEnvelopePublisher
{
    /// <summary>Evento canônico do dashboard para atividade de chat (sem corpo).</summary>
    public const string ActivityEventType = "TicketChatActivity";

    /// <summary>Evento efêmero do dashboard para indicador de "digitando...".</summary>
    public const string TypingEventType = "TicketChatTyping";

    public async Task PublishSessionOpenedAsync(TicketChatSession session, CancellationToken cancellationToken = default)
        => await PublishToAgentAsync(session, new TicketChatEnvelope
        {
            EventType = TicketChatEventTypes.SessionOpened,
            SessionId = session.Id,
            TicketId = session.TicketId,
            AgentId = session.AgentId ?? Guid.Empty,
            TimestampUtc = DateTime.UtcNow
        }, cancellationToken);

    public async Task PublishMessageToAgentAsync(TicketChatSession session, TicketChatMessage message, CancellationToken cancellationToken = default)
    {
        // BUG CORRIGIDO: o envelope rumo ao agent NÃO carregava os anexos
        // ("AttachmentIds" ficava sempre nulo), apesar de o campo existir no
        // contrato. Na prática, o print/imagem enviado pelo suporte chegava ao
        // usuário final SEM o anexo: o caminho em tempo real (NATS) entregava só
        // o texto e o arquivo só aparecia se a janela do chat fosse fechada e
        // reaberta, quando o snapshot REST trazia os metadados.
        //
        // Os vínculos já foram gravados por AppendMessageAsync na MESMA transação
        // do comando, então a consulta abaixo enxerga os anexos recém-criados.
        var attachments = await chatRepository.GetAttachmentsForMessagesAsync([message.Id], cancellationToken);

        await PublishToAgentAsync(session, new TicketChatEnvelope
        {
            EventType = TicketChatEventTypes.Message,
            SessionId = session.Id,
            TicketId = session.TicketId,
            AgentId = session.AgentId ?? Guid.Empty,
            Sequence = message.SequenceNumber,
            // Autor derivado da mensagem: "support", "enduser" ou "system".
            // (Fixado em "support" antes, mensagens de sistema — como o
            // encerramento — apareciam como se o atendente as tivesse escrito.)
            AuthorKind = message.AuthorKind.ToString().ToLowerInvariant(),
            AuthorName = message.AuthorName,
            Body = message.Body,
            AttachmentIds = attachments.Count == 0
                ? null
                : attachments.Select(a => a.AttachmentId).ToArray(),
            ClientMessageId = message.ClientMessageId,
            TimestampUtc = message.CreatedAt
        }, cancellationToken);
    }

    public async Task PublishSessionEndedAsync(TicketChatSession session, CancellationToken cancellationToken = default)
        => await PublishToAgentAsync(session, new TicketChatEnvelope
        {
            EventType = TicketChatEventTypes.SessionEnded,
            SessionId = session.Id,
            TicketId = session.TicketId,
            AgentId = session.AgentId ?? Guid.Empty,
            EndReason = session.EndReason,
            TimestampUtc = session.EndedAt ?? DateTime.UtcNow
        }, cancellationToken);

    /// <summary>
    /// Recusa/expiração do convite rumo ao AGENT, no canal durável.
    ///
    /// LACUNA CORRIGIDA: o servidor só publicava o SINAL DE DASHBOARD
    /// (PublishSessionStatusSignalAsync) quando a sessão era recusada. O
    /// dashboard avisa o console; o agent não o consome, então ele só descobria
    /// a recusa no próximo poll REST (refresh de 30s) — e o log do agent
    /// continuava em "aguardando confirmação".
    ///
    /// Payload compatível com o encerramento: sessionId + ticketId + reason.
    /// `EndReason` recebe o STATUS final (declined/expired) e `Reason` o motivo
    /// granular (user_denied, timeout, no_ui...), para o agent tratar como
    /// terminal sem precisar de um contrato novo.
    /// </summary>
    public async Task PublishSessionDeclinedAsync(TicketChatSession session, CancellationToken cancellationToken = default)
        => await PublishToAgentAsync(session, new TicketChatEnvelope
        {
            EventType = TicketChatEventTypes.SessionDeclined,
            SessionId = session.Id,
            TicketId = session.TicketId,
            AgentId = session.AgentId ?? Guid.Empty,
            EndReason = session.Status.ToString().ToLowerInvariant(),
            Reason = session.DeclinedReason ?? session.EndReason,
            TimestampUtc = DateTime.UtcNow
        }, cancellationToken);

    public async Task PublishActivitySignalAsync(TicketChatSession session, TicketChatMessage message, CancellationToken cancellationToken = default)
        => await PublishSignalAsync(session, new
        {
            ticketId = session.TicketId,
            sessionId = session.Id,
            authorKind = message.AuthorKind.ToString().ToLowerInvariant(),
            sequence = message.SequenceNumber
        }, cancellationToken);

    public async Task PublishSessionStatusSignalAsync(TicketChatSession session, CancellationToken cancellationToken = default)
        => await PublishSignalAsync(session, new
        {
            ticketId = session.TicketId,
            sessionId = session.Id,
            authorKind = "system",
            status = session.Status.ToString().ToLowerInvariant()
        }, cancellationToken);

    public async Task PublishTypingAsync(TicketChatSession session, string authorKind, string? authorName, bool isTyping, CancellationToken cancellationToken = default)
    {
        if (string.Equals(authorKind, "support", StringComparison.OrdinalIgnoreCase))
        {
            await PublishToAgentAsync(session, new TicketChatEnvelope
            {
                EventType = TicketChatEventTypes.Typing,
                SessionId = session.Id,
                TicketId = session.TicketId,
                AgentId = session.AgentId ?? Guid.Empty,
                AuthorKind = "support",
                AuthorName = authorName,
                IsTyping = isTyping,
                TimestampUtc = DateTime.UtcNow
            }, cancellationToken);
            return;
        }

        var (clientId, siteId) = await ResolveTenantAsync(session, cancellationToken);
        await messaging.PublishDashboardEventAsync(
            DashboardEventMessage.Create(TypingEventType, new
            {
                ticketId = session.TicketId,
                sessionId = session.Id,
                authorKind = "enduser",
                authorName,
                isTyping
            }, clientId, siteId),
            cancellationToken);
    }

    public async Task PublishAssistedActionToAgentAsync(TicketChatSession session, string actionType, string? requestedByName, string? label, CancellationToken cancellationToken = default)
        => await PublishToAgentAsync(session, new TicketChatEnvelope
        {
            EventType = TicketChatEventTypes.AssistedAction,
            SessionId = session.Id,
            TicketId = session.TicketId,
            AgentId = session.AgentId ?? Guid.Empty,
            AuthorKind = "support",
            AuthorName = requestedByName,
            ActionType = actionType,
            Body = label,
            TimestampUtc = DateTime.UtcNow
        }, cancellationToken);

    private async Task PublishToAgentAsync(TicketChatSession session, TicketChatEnvelope envelope, CancellationToken cancellationToken)
    {
        if (session.AgentId is null || session.AgentId == Guid.Empty)
        {
            logger.LogWarning("Support chat session {SessionId} has no agent; envelope {EventType} not published.", session.Id, envelope.EventType);
            return;
        }

        var (clientId, siteId) = await ResolveTenantAsync(session, cancellationToken);
        await messaging.PublishSupportChatServerAsync(clientId, siteId, session.AgentId.Value, envelope, cancellationToken);
    }

    private async Task PublishSignalAsync(TicketChatSession session, object data, CancellationToken cancellationToken)
    {
        var (clientId, siteId) = await ResolveTenantAsync(session, cancellationToken);
        await messaging.PublishDashboardEventAsync(
            DashboardEventMessage.Create(ActivityEventType, data, clientId, siteId),
            cancellationToken);

        if (clientId != Guid.Empty && session.ClientUserId is { } clientUserId && clientUserId != Guid.Empty)
        {
            try
            {
                await messaging.PublishPortalUserEventAsync(
                    clientId,
                    clientUserId,
                    "supportchat",
                    ActivityEventType,
                    data,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Falha best-effort ao publicar evento de chat no canal NATS do portal para ClientUser {ClientUserId}.", clientUserId);
            }
        }
    }

    private async Task<(Guid ClientId, Guid SiteId)> ResolveTenantAsync(TicketChatSession session, CancellationToken cancellationToken)
    {
        var clientId = session.ClientId;
        var siteId = session.SiteId ?? Guid.Empty;

        if (siteId == Guid.Empty && session.AgentId is { } agentId && agentId != Guid.Empty)
        {
            var agent = await agentRepository.GetByIdAsync(agentId);
            if (agent is not null)
            {
                siteId = agent.SiteId;
                if (clientId == Guid.Empty)
                {
                    var site = await siteRepository.GetByIdAsync(agent.SiteId);
                    if (site is not null)
                        clientId = site.ClientId;
                }
            }
        }

        return (clientId, siteId);
    }
}
