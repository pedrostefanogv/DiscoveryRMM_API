using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Serviço de domínio que orquestra transições de estado de workflow
/// de tickets, extraindo a lógica antes embutida no controller.
/// </summary>
public class TicketWorkflowService : ITicketWorkflowService
{
    private readonly ITicketRepository _ticketRepo;
    private readonly IWorkflowRepository _workflowRepo;
    private readonly ISlaService _slaService;
    private readonly IActivityLogService _activityLogService;
    private readonly ITicketAlertRuleRepository _alertRuleRepo;
    private readonly IAlertDispatchService _alertDispatchService;
    private readonly INotificationService _notificationService;
    private readonly ILogger<TicketWorkflowService> _logger;
    private readonly ITicketWatcherRepository? _watcherRepository;
    private readonly IAgentMessaging? _agentMessaging;
    private readonly ITicketRelationRepository? _relationRepository;
    private readonly ITicketApprovalRepository? _approvalRepository;
    private readonly ITicketEmailNotificationService? _ticketEmailNotification;
    private readonly ITicketExecutiveSummaryService? _executiveSummary;

    public TicketWorkflowService(
        ITicketRepository ticketRepo,
        IWorkflowRepository workflowRepo,
        ISlaService slaService,
        IActivityLogService activityLogService,
        ITicketAlertRuleRepository alertRuleRepo,
        IAlertDispatchService alertDispatchService,
        INotificationService notificationService,
        ILogger<TicketWorkflowService> logger,
        ITicketWatcherRepository? watcherRepository = null,
        IAgentMessaging? agentMessaging = null,
        ITicketRelationRepository? relationRepository = null,
        ITicketApprovalRepository? approvalRepository = null,
        ITicketEmailNotificationService? ticketEmailNotification = null,
        ITicketExecutiveSummaryService? executiveSummary = null)
    {
        _ticketRepo = ticketRepo;
        _workflowRepo = workflowRepo;
        _slaService = slaService;
        _activityLogService = activityLogService;
        _alertRuleRepo = alertRuleRepo;
        _alertDispatchService = alertDispatchService;
        _notificationService = notificationService;
        _logger = logger;
        _watcherRepository = watcherRepository;
        _agentMessaging = agentMessaging;
        _relationRepository = relationRepository;
        _approvalRepository = approvalRepository;
        _ticketEmailNotification = ticketEmailNotification;
        _executiveSummary = executiveSummary;
    }

    public async Task<Ticket> TransitionAsync(
        Guid ticketId,
        Guid targetStateId,
        Guid? changedByUserId,
        CancellationToken ct = default)
    {
        var ticket = await _ticketRepo.GetByIdAsync(ticketId);
        if (ticket is null)
            throw new InvalidOperationException($"Ticket {ticketId} not found");

        // Carregar estados em SEQUÊNCIA. Ambos os repositórios compartilham o
        // mesmo DbContext com escopo de request: disparar as duas queries em
        // paralelo disparava "A second operation was started on this context
        // instance before a previous operation completed" de forma
        // intermitente, derrubando a transição (e a transaction do handler)
        // mesmo com o chamado e os estados corretos.
        var oldState = await _workflowRepo.GetStateByIdAsync(ticket.WorkflowStateId);
        var newState = await _workflowRepo.GetStateByIdAsync(targetStateId);

        // Estado de destino inexistente: erro explícito em vez de "transição
        // inválida", que confundia estado removido com transição não cadastrada.
        if (newState is null)
            throw new InvalidOperationException(
                $"O estado de destino {targetStateId} não existe. Atualize a página e escolha um estado válido.");

        // Isolamento multi-tenant: o estado destino precisa ser global (ClientId null)
        // ou pertencer ao mesmo cliente do ticket.
        if (newState.ClientId.HasValue && newState.ClientId.Value != ticket.ClientId)
            throw new InvalidOperationException(
                $"O estado de destino {targetStateId} pertence a outro cliente e não pode ser aplicado a este chamado.");

        // M3: chamado com estado órfão (Guid.Empty ou estado removido) não tinha
        // nenhuma transição válida a partir da origem e ficava impossível de
        // fechar. Nesse caso adota o estado inicial do cliente como origem
        // efetiva, permitindo a transição sem depender da sanitização manual.
        var fromStateId = ticket.WorkflowStateId;
        if (oldState is null)
        {
            var initialState = await _workflowRepo.GetInitialStateAsync(ticket.ClientId);
            if (initialState is not null)
            {
                fromStateId = initialState.Id;
                oldState = initialState;
                _logger.LogWarning(
                    "Ticket {TicketId} tinha estado órfão {OrphanStateId}; adotando o estado inicial {InitialStateId} como origem da transição.",
                    ticketId, ticket.WorkflowStateId, initialState.Id);
            }
        }

        // Validar transição
        var valid = await _workflowRepo.IsTransitionValidAsync(fromStateId, targetStateId, ticket.ClientId);

        // Regra de produto (Configurações → Workflow): qualquer chamado pode ser
        // levado para um estado INICIAL ou FINAL mesmo sem uma transição
        // origem→destino cadastrada. Sem isso, um workflow que só define estados
        // (sem a malha completa de transições) deixava o chamado impossível de
        // fechar — exatamente o sintoma relatado em produção.
        if (!valid && (newState.IsInitial || newState.IsFinal))
        {
            valid = true;
            _logger.LogInformation(
                "Ticket {TicketId}: transição {FromStateId}→{ToStateId} liberada pela regra de estado inicial/final.",
                ticketId, fromStateId, targetStateId);
        }

        if (!valid)
            throw new InvalidOperationException(
                $"Transição inválida: '{oldState?.Name ?? "sem estado"}' → '{newState.Name}'. " +
                "Cadastre a transição em Configurações → Workflow, ou use um estado inicial/final.");

        // ClosedAt
        DateTime? closedAt = newState?.IsFinal == true ? DateTime.UtcNow : null;

        // Bloqueia encerramento do chamado pai enquanto houver sub-chamados abertos.
        if (newState?.IsFinal == true && _relationRepository is not null)
        {
            var relations = await _relationRepository.GetByTicketAsync(ticketId, ct);
            var childIds = relations
                .Where(r =>
                    (r.SourceTicketId == ticketId && r.RelationTypeValue == (int)TicketRelationType.ParentOf) ||
                    (r.TargetTicketId == ticketId && r.RelationTypeValue == (int)TicketRelationType.ChildOf))
                .Select(r => r.SourceTicketId == ticketId ? r.TargetTicketId : r.SourceTicketId)
                .Distinct()
                .ToList();

            var openChildren = 0;
            foreach (var childId in childIds)
            {
                var child = await _ticketRepo.GetByIdAsync(childId);
                if (child is not null && !child.ClosedAt.HasValue)
                    openChildren++;
            }

            if (openChildren > 0)
                throw new InvalidOperationException(
                    $"Não é possível encerrar o chamado pai enquanto houver {openChildren} sub-chamado(s) aberto(s).");
        }

        // Bloqueia encerramento enquanto houver aprovação pendente configurada para bloquear fechamento.
        if (newState?.IsFinal == true && _approvalRepository is not null)
        {
            var blockingApprovals = await _approvalRepository.CountPendingBlockingCloseAsync(ticketId, ct);
            if (blockingApprovals > 0)
                throw new InvalidOperationException(
                    $"Não é possível encerrar o chamado enquanto houver {blockingApprovals} aprovação(ões) pendente(s).");

            if (ticket.TemplateId.HasValue)
            {
                var template = await _approvalRepository.GetTemplateAsync(ticket.TemplateId.Value, ct);
                if (template is { RequiresApproval: true, BlockCloseUntilApproved: true })
                {
                    var existingApprovals = await _approvalRepository.GetByTicketAsync(ticketId, ct);
                    if (!existingApprovals.Any(a =>
                            a.Status == TicketApprovalStatus.Approved ||
                            a.Status == TicketApprovalStatus.Rejected))
                    {
                        throw new InvalidOperationException(
                            "Este chamado utiliza um modelo que exige aprovação antes de ser encerrado. Solicite uma aprovação primeiro.");
                    }
                }
            }
        }

        // --- SLA Hold: pausar/retomar (regra central em SlaHold) ---
        // Aplica na entidade carregada e persiste apenas o DELTA de pausa via
        // ExecuteUpdate (SlaPausedSeconds + delta), para não sobrescrever pausas
        // acumuladas por outra transição concorrente.
        var now = DateTime.UtcNow;
        var pausedBefore = ticket.SlaPausedSeconds;
        var holdBefore = ticket.SlaHoldStartedAt;

        var hasApprovalSlaHold = _approvalRepository is not null && await _approvalRepository.HasPendingSlaPauseAsync(ticketId, ct);
        SlaHold.Apply(
            ticket,
            oldState?.PausesSla == true || ticket.SlaHoldStartedAt.HasValue,
            newState!.PausesSla || hasApprovalSlaHold,
            now);

        var pausedDelta = ticket.SlaPausedSeconds - pausedBefore;
        var updateHold = ticket.SlaHoldStartedAt != holdBefore;

        await _ticketRepo.UpdateWorkflowStateWithSlaHoldAsync(
            ticketId, targetStateId, closedAt, ticket.SlaHoldStartedAt, pausedDelta, updateHold);

        // Log da mudança (usa a origem efetiva, já reparada se era órfã).
        await _activityLogService.LogStateChangeAsync(ticketId, changedByUserId, fromStateId, targetStateId);

        // --- Alertas PSADT (sequencial) ---
        // O dispatch consulta a base (regras/escopo) no mesmo DbContext do
        // request; em paralelo ele pode colidir com o ExecuteUpdate acima.
        var alertRules = await _alertRuleRepo.GetByWorkflowStateIdAsync(targetStateId);
        foreach (var rule in alertRules)
        {
            await DispatchAlertSafeAsync(rule, ticket, ct);
        }

        // Recarregar do banco
        var updatedTicket = await _ticketRepo.GetByIdAsync(ticketId);
        var stateLabel = newState?.Name ?? targetStateId.ToString();
        const string eventType = "ticket.state_changed";

        var notifiedUsers = new HashSet<Guid>();
        if (changedByUserId.HasValue) notifiedUsers.Add(changedByUserId.Value);

        // Notificar assignee
        if (updatedTicket?.AssignedToUserId.HasValue == true && notifiedUsers.Add(updatedTicket.AssignedToUserId.Value))
        {
            await _notificationService.PublishAsync(new NotificationPublishRequest(
                EventType: eventType,
                Topic: "tickets",
                Title: newState?.IsFinal == true ? "Chamado encerrado" : "Estado do ticket alterado",
                Message: $"O ticket #{ticketId} '{updatedTicket.Title}' mudou para o estado '{stateLabel}'.",
                Severity: NotificationSeverity.Informational,
                Payload: new { ticketId, ticketTitle = updatedTicket.Title, workflowStateId = targetStateId, stateName = stateLabel },
                RecipientUserId: updatedTicket.AssignedToUserId
            ), ct);
        }

        // Notificar watchers
        if (updatedTicket is not null && _watcherRepository is not null)
        {
            try
            {
                var watchers = await _watcherRepository.GetByTicketAsync(ticketId);
                foreach (var watcher in watchers)
                {
                    if (!notifiedUsers.Add(watcher.UserId)) continue;
                    await _notificationService.PublishAsync(new NotificationPublishRequest(
                        EventType: eventType,
                        Topic: "tickets",
                        Title: newState?.IsFinal == true ? "Chamado encerrado" : "Estado do ticket alterado",
                        Message: $"O chamado \"{updatedTicket.Title}\" mudou para '{stateLabel}'.",
                        Severity: NotificationSeverity.Informational,
                        Payload: new { ticketId, ticketTitle = updatedTicket.Title, workflowStateId = targetStateId, stateName = stateLabel },
                        RecipientUserId: watcher.UserId
                    ), ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao notificar watchers na transição do ticket {TicketId}", ticketId);
            }
        }

        // Notificar Agent vinculado
        if (updatedTicket?.AgentId.HasValue == true)
        {
            try
            {
                await _notificationService.PublishAsync(new NotificationPublishRequest(
                    EventType: eventType,
                    Topic: "tickets",
                    Title: newState?.IsFinal == true ? "Chamado encerrado" : "Atualização no chamado",
                    Message: $"O chamado \"{updatedTicket.Title}\" agora está em '{stateLabel}'.",
                    Severity: NotificationSeverity.Informational,
                    Payload: new { ticketId, ticketTitle = updatedTicket.Title, workflowStateId = targetStateId, stateName = stateLabel, closed = newState?.IsFinal == true },
                    RecipientAgentId: updatedTicket.AgentId.Value
                ), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao notificar agent na transição do ticket {TicketId}", ticketId);
            }
        }

        // Publicar sinal leve NATS para o Portal Web (realtime TicketDetail)
        if (updatedTicket is not null && _agentMessaging is not null)
        {
            try
            {
                await _agentMessaging.PublishDashboardEventAsync(
                    DashboardEventMessage.Create("TicketActivity", new { ticketId, action = newState?.IsFinal == true ? "closed" : "state_changed" }, updatedTicket.ClientId, updatedTicket.SiteId),
                    ct);
            }
            catch { /* realtime best-effort */ }
        }

        if (updatedTicket is not null && _ticketEmailNotification is not null)
        {
            var emailEventType = newState?.IsFinal == true ? "closed" : "state_changed";
            await _ticketEmailNotification.NotifyTicketEventAsync(
                updatedTicket.Id,
                emailEventType,
                actorName: null,
                publicContent: $"Status alterado para: {stateLabel}",
                commentId: null,
                actorUserId: changedByUserId,
                actorClientUserId: null,
                ct: ct);
        }

        if (updatedTicket is not null && _executiveSummary is not null)
        {
            try
            {
                await _executiveSummary.ScheduleOnActivityAsync(
                    updatedTicket.Id,
                    isClosingEvent: newState?.IsFinal == true,
                    ct);
            }
            catch { /* best-effort */ }
        }

        return updatedTicket!;
    }

    private async Task DispatchAlertSafeAsync(
        TicketAlertRule rule,
        Ticket ticket,
        CancellationToken ct)
    {
        try
        {
            var (scopeType, agentId, siteId, clientId) = ResolveAlertScope(ticket, rule.ScopePreference);
            var alertDef = new AgentAlertDefinition
            {
                Id = Guid.NewGuid(),
                Title = rule.Title,
                Message = rule.Message,
                AlertType = rule.AlertType,
                TimeoutSeconds = rule.TimeoutSeconds,
                ActionsJson = rule.ActionsJson,
                DefaultAction = rule.DefaultAction,
                Icon = rule.Icon,
                ScopeType = scopeType,
                ScopeAgentId = agentId,
                ScopeSiteId = siteId,
                ScopeClientId = clientId,
                TicketId = ticket.Id,
                Status = AlertDefinitionStatus.Draft,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            await _alertDispatchService.DispatchAsync(alertDef);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Alert dispatch failed for rule {RuleId} on ticket {TicketId}", rule.Id, ticket.Id);
        }
    }

    private static (AlertScopeType scopeType, Guid? agentId, Guid? siteId, Guid? clientId) ResolveAlertScope(
        Ticket ticket,
        AlertScopeType scopePreference)
    {
        switch (scopePreference)
        {
            case AlertScopeType.Agent:
                if (ticket.AgentId.HasValue)
                    return (AlertScopeType.Agent, ticket.AgentId, null, null);
                if (ticket.SiteId.HasValue)
                    return (AlertScopeType.Site, null, ticket.SiteId, null);
                return (AlertScopeType.Client, null, null, ticket.ClientId);
            case AlertScopeType.Site:
                if (ticket.SiteId.HasValue)
                    return (AlertScopeType.Site, null, ticket.SiteId, null);
                return (AlertScopeType.Client, null, null, ticket.ClientId);
            case AlertScopeType.Label:
                return (AlertScopeType.Label, null, null, null);
            default: // Client
                return (AlertScopeType.Client, null, null, ticket.ClientId);
        }
    }
}
