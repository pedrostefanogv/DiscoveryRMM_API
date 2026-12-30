using Discovery.Core.Cqrs.Tickets.Dtos;
using Discovery.Core.Cqrs.Tickets.Events;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Identity;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Implementação de ITicketCommandService.
/// Encapsula a criação, atualização e orquestração de tickets.
/// </summary>
public sealed class TicketCommandService : ITicketCommandService
{
    private readonly ITicketRepository _repo;
    private readonly IActivityLogService _activityLog;
    private readonly INotificationService _notification;
    private readonly IWorkflowRepository _workflowRepo;
    private readonly IWorkflowProfileRepository _workflowProfileRepo;
    private readonly ISlaService _slaService;
    private readonly ITicketAutoAssignmentService _autoAssignment;
    private readonly IMediator _mediator;
    private readonly IUserRepository _userRepository;
    private readonly ITicketAssignmentOverrideTracker _overrideTracker;
    private readonly IDepartmentService _departmentService;
    private readonly IDepartmentTeamResolver _departmentTeamResolver;
    private readonly IAgentRepository? _agentRepository;
    private readonly ISiteRepository? _siteRepository;
    private readonly ITicketAccessPolicy? _accessPolicy;
    private readonly ITicketWatcherRepository? _watcherRepository;
    private readonly IAgentMessaging? _agentMessaging;
    private readonly ITicketApprovalRepository? _approvalRepository;
    private readonly ITicketEmailNotificationService? _ticketEmailNotification;
    private readonly ITicketExecutiveSummaryService? _executiveSummary;
    private readonly ILogger<TicketCommandService>? _logger;

    public TicketCommandService(
        ITicketRepository repo,
        IActivityLogService activityLog,
        INotificationService notification,
        IWorkflowRepository workflowRepo,
        IWorkflowProfileRepository workflowProfileRepo,
        ISlaService slaService,
        ITicketAutoAssignmentService autoAssignment,
        IMediator mediator,
        IUserRepository userRepository,
        ITicketAssignmentOverrideTracker overrideTracker,
        IDepartmentService departmentService,
        IDepartmentTeamResolver departmentTeamResolver,
        IAgentRepository? agentRepository = null,
        ISiteRepository? siteRepository = null,
        ITicketAccessPolicy? accessPolicy = null,
        ITicketWatcherRepository? watcherRepository = null,
        IAgentMessaging? agentMessaging = null,
        ITicketApprovalRepository? approvalRepository = null,
        ILogger<TicketCommandService>? logger = null,
        ITicketEmailNotificationService? ticketEmailNotification = null,
        ITicketExecutiveSummaryService? executiveSummary = null)
    {
        _repo = repo;
        _activityLog = activityLog;
        _notification = notification;
        _workflowRepo = workflowRepo;
        _workflowProfileRepo = workflowProfileRepo;
        _slaService = slaService;
        _autoAssignment = autoAssignment;
        _mediator = mediator;
        _userRepository = userRepository;
        _overrideTracker = overrideTracker;
        _departmentService = departmentService;
        _departmentTeamResolver = departmentTeamResolver;
        _agentRepository = agentRepository;
        _siteRepository = siteRepository;
        _accessPolicy = accessPolicy;
        _watcherRepository = watcherRepository;
        _agentMessaging = agentMessaging;
        _approvalRepository = approvalRepository;
        _logger = logger;
        _ticketEmailNotification = ticketEmailNotification;
        _executiveSummary = executiveSummary;
    }

    public Task<Ticket> CreateTicketAsync(
        string title, string description, TicketPriority priority,
        Guid clientId, Guid? siteId, Guid? agentId, Guid? departmentId,
        Guid? workflowProfileId, Guid? assignedToUserId, string? category,
        CancellationToken ct = default,
        string? submissionSnapshotMarkdown = null,
        Guid? templateId = null,
        string? templateName = null,
        Guid? requesterUserId = null)
        => CreateTicketAsync(
            title, description, priority, clientId, siteId, agentId, departmentId,
            workflowProfileId, assignedToUserId, category, ct, submissionSnapshotMarkdown,
            templateId, templateName, requesterUserId, null, null);

    public async Task<Ticket> CreateTicketAsync(
        string title, string description, TicketPriority priority,
        Guid clientId, Guid? siteId, Guid? agentId, Guid? departmentId,
        Guid? workflowProfileId, Guid? assignedToUserId, string? category,
        CancellationToken ct,
        string? submissionSnapshotMarkdown,
        Guid? templateId,
        string? templateName,
        Guid? requesterUserId,
        Guid? requesterClientUserId,
        string? requesterAuthMethod)
    {
        var now = DateTime.UtcNow;

        // Estado inicial do workflow do cliente (sem ele o ticket fica "órfão"
        // de estado e as transições não funcionam).
        var initialState = await _workflowRepo.GetInitialStateAsync(clientId);

        // B7: sem estado inicial o ticket nasceria com WorkflowStateId = Guid.Empty e
        // todas as transições falhariam. Falha explícita (400) em vez de dado órfão.
        if (initialState is null)
            throw new InvalidOperationException(
                $"Nenhum estado inicial de workflow configurado para o cliente {clientId}. Configure em Workflow.");

        // O console oferece a opção "Padrao do departamento" (envia
        // workflowProfileId nulo). Sem resolver o perfil aqui, o chamado ficava
        // sem SLA mesmo existindo perfil ativo no departamento. Preferência:
        // perfil do próprio cliente > perfil global > primeiro ativo.
        var resolvedProfileId = workflowProfileId;
        if (!resolvedProfileId.HasValue && departmentId.HasValue)
        {
            resolvedProfileId = await ResolveDefaultWorkflowProfileAsync(clientId, departmentId.Value, ct);
        }

        // Auto-atribuição por estratégia do departamento (round-robin/least-open)
        // quando nenhum responsável foi informado. Na estratégia de triagem por
        // IA o chamado nasce sem responsável e entra na fila assíncrona abaixo.
        // A MESMA regra vale para chamados criados por alerta
        // (AlertToTicketService usa o mesmo serviço).
        var resolution = new AutoAssignmentResolution(assignedToUserId, false, null);
        if (!assignedToUserId.HasValue && departmentId.HasValue)
        {
            try
            {
                resolution = await _autoAssignment.ResolveAsync(departmentId.Value, null, ct);
                assignedToUserId = resolution.AssignedToUserId;
            }
            catch
            {
                // Falha de auto-atribuição não pode impedir a criação do chamado.
                assignedToUserId = null;
            }
        }

        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            Title = title,
            Description = description,
            Priority = priority,
            ClientId = clientId,
            SiteId = siteId,
            AgentId = agentId,
            DepartmentId = departmentId,
            WorkflowProfileId = resolvedProfileId,
            AssignedToUserId = assignedToUserId,
            RequesterUserId = requesterUserId,
            RequesterClientUserId = requesterClientUserId,
            RequesterAuthMethod = string.IsNullOrWhiteSpace(requesterAuthMethod) ? null : requesterAuthMethod.Trim(),
            Category = category,
            WorkflowStateId = initialState.Id,
            TemplateId = templateId,
            TemplateName = templateName,
            SubmissionSnapshotMarkdown = submissionSnapshotMarkdown,
            CreatedAt = now,
            UpdatedAt = now
        };

        // SLA/FRT: calculados a partir do perfil de workflow (quando houver).
        if (resolvedProfileId.HasValue)
        {
            try
            {
                ticket.SlaExpiresAt = await _slaService.CalculateSlaExpiryAsync(resolvedProfileId.Value, now);
                ticket.SlaFirstResponseExpiresAt = await _slaService.CalculateFirstResponseExpiryAsync(resolvedProfileId.Value, now);
                ticket.FirstResponseSlaStartedAt = now;
            }
            catch (InvalidOperationException)
            {
                // Perfil inexistente/inválido: não bloqueia a criação do chamado.
            }
        }

        // Estado inicial que pausa o SLA já nasce em hold.
        SlaHold.Apply(ticket, false, initialState.PausesSla, now);

        await _repo.CreateAsync(ticket);

        // Fila da triagem por IA: o job processa em segundos e o sweep de
        // segurança cobre o chamado mesmo se o enfileiramento falhar.
        if (resolution.QueueAiTriage && departmentId.HasValue)
        {
            try
            {
                await _autoAssignment.ApplyAfterCreateAsync(ticket, ct);
            }
            catch
            {
                // Enfileiramento não pode impedir a criação do chamado.
            }
        }

        await _activityLog.LogActivityAsync(ticket.Id, TicketActivityType.Created,
            null, null, null, "Ticket created");
        await _mediator.Publish(new TicketCreatedEvent(ticket.Id, ticket.Title,
            ticket.ClientId, ticket.SiteId, ticket.AssignedToUserId, ticket.CreatedAt), ct);

        if (_ticketEmailNotification is not null)
        {
            await _ticketEmailNotification.NotifyTicketEventAsync(
                ticket.Id,
                "created",
                actorName: null,
                publicContent: ticket.Description,
                commentId: null,
                actorUserId: requesterUserId,
                actorClientUserId: requesterClientUserId,
                ct: ct);
        }

        // Aprovação automática configurada no template (quando há aprovador padrão definido)
        if (templateId.HasValue && _approvalRepository is not null)
        {
            try
            {
                var template = await _approvalRepository.GetTemplateAsync(templateId.Value, ct);
                if (template is { RequiresApproval: true, DefaultApproverUserId: Guid approverId } && approverId != Guid.Empty)
                {
                    var approver = await _userRepository.GetByIdAsync(approverId);
                    if (approver is { IsActive: true })
                    {
                        var rawTitle = string.IsNullOrWhiteSpace(template.Title) ? ticket.Title : template.Title.Trim();
                        var approvalTitle = rawTitle.Length > 200 ? rawTitle[..200] : rawTitle;
                        var rawReason = string.IsNullOrWhiteSpace(template.ApprovalPrompt) ? null : template.ApprovalPrompt.Trim();
                        var approvalReason = rawReason is not null && rawReason.Length > 1000 ? rawReason[..1000] : rawReason;

                        var approval = new TicketApproval
                        {
                            Id = Guid.NewGuid(),
                            TicketId = ticket.Id,
                            Title = approvalTitle,
                            Reason = approvalReason,
                            Status = TicketApprovalStatus.Pending,
                            RequestedByUserId = requesterUserId,
                            ApproverUserId = approverId,
                            PauseSla = template.PauseSlaOnApproval,
                            BlockCloseUntilApproved = template.BlockCloseUntilApproved,
                            CreatedAt = now
                        };
                        await _approvalRepository.AddAsync(approval, ct);

                        if (template.PauseSlaOnApproval && !ticket.SlaHoldStartedAt.HasValue)
                        {
                            if (await _repo.TryStartSlaHoldAsync(ticket.Id, now, ct))
                                ticket.SlaHoldStartedAt = now;
                        }

                        await _activityLog.LogActivityAsync(
                            ticket.Id,
                            TicketActivityType.ApprovalRequested,
                            requesterUserId,
                            null,
                            "Pending",
                            $"Aprovação automática solicitada pelo modelo '{template.Name}'.");

                        await _notification.PublishAsync(new NotificationPublishRequest(
                            EventType: "ticket.approval_requested",
                            Topic: "tickets",
                            Title: "Aprovação pendente",
                            Message: $"O chamado \"{ticket.Title}\" aguarda sua aprovação.",
                            Severity: NotificationSeverity.Warning,
                            Payload: new { ticketId = ticket.Id, ticketTitle = ticket.Title, approvalId = approval.Id },
                            RecipientUserId: approverId), ct);
                    }
                    else
                    {
                        _logger?.LogWarning(
                            "Aprovação automática ignorada no chamado {TicketId}: aprovador padrão {ApproverId} do modelo {TemplateId} não existe ou está inativo.",
                            ticket.Id, approverId, templateId.Value);
                    }
                }
            }
            catch (Exception ex)
            {
                // Falha na criação automática de aprovação não deve bloquear a abertura do chamado
                _logger?.LogWarning(
                    ex,
                    "Falha ao criar aprovação automática para o chamado {TicketId} usando o modelo {TemplateId}.",
                    ticket.Id, templateId.Value);
            }
        }

        return ticket;
    }

    public async Task<Ticket> UpdateTicketAsync(
        Guid ticketId, string? title, string? description,
        TicketPriority? priority, Guid? departmentId, Guid? workflowProfileId,
        Guid? assignedToUserId, string? category,
        bool clearDepartment = false, bool clearWorkflowProfile = false,
        CancellationToken ct = default,
        Guid? requesterUserId = null, bool clearRequester = false,
        Guid? agentId = null, bool clearAgent = false,
        Guid? changedByUserId = null)
    {
        var ticket = await _repo.GetByIdAsync(ticketId);
        if (ticket is null)
            throw new KeyNotFoundException($"Ticket {ticketId} not found");

        var oldDescription = ticket.Description;
        var oldCategory = ticket.Category;

        if (title is not null) ticket.Title = title;
        if (description is not null) ticket.Description = description;

        if (priority.HasValue && priority.Value != ticket.Priority)
        {
            var oldPriority = ticket.Priority;
            ticket.Priority = priority.Value;
            await _activityLog.LogPriorityChangeAsync(ticketId, changedByUserId,
                oldPriority.ToString(), priority.Value.ToString());
        }

        var assignmentChanged = false;
        if (assignedToUserId != ticket.AssignedToUserId)
        {
            var oldAssignee = ticket.AssignedToUserId;
            ticket.AssignedToUserId = assignedToUserId;
            assignmentChanged = true;
            await _activityLog.LogAssignmentAsync(ticketId, changedByUserId, oldAssignee, assignedToUserId);
            if (assignedToUserId.HasValue)
            {
                await _notification.PublishAsync(new NotificationPublishRequest(
                    "ticket.assigned", "tickets", "Chamado atribuído",
                    $"Chamado \"{ticket.Title}\" atribuído a você.",
                    NotificationSeverity.Informational,
                    new { ticketId, ticketTitle = ticket.Title, clientId = ticket.ClientId },
                    assignedToUserId), ct);
            }
        }

        // Solicitante (quem abriu): permite definir/trocar/limpar. Um solicitante
        // inexistente travaria a avaliação (só o solicitante pode avaliar), então
        // o usuário é validado.
        if (requesterUserId.HasValue && !clearRequester)
        {
            var requester = await _userRepository.GetByIdAsync(requesterUserId.Value);
            if (requester is null)
                throw new KeyNotFoundException($"Requester {requesterUserId.Value} not found");
        }

        var newRequesterId = clearRequester
            ? null
            : (requesterUserId.HasValue ? requesterUserId.Value : ticket.RequesterUserId);
        if (newRequesterId != ticket.RequesterUserId)
        {
            // Auditoria própria do solicitante (antes registrava uma atribuição
            // vazia, poluindo a timeline).
            var oldRequester = ticket.RequesterUserId;
            ticket.RequesterUserId = newRequesterId;
            await _activityLog.LogActivityAsync(
                ticketId,
                TicketActivityType.RequesterChanged,
                changedByUserId,
                oldRequester?.ToString(),
                newRequesterId?.ToString(),
                "Solicitante atualizado");
        }

        // Agent (máquina) vinculado ao chamado.
        var newAgentId = clearAgent
            ? null
            : (agentId.HasValue ? agentId.Value : ticket.AgentId);
        if (newAgentId != ticket.AgentId)
        {
            if (newAgentId.HasValue && _agentRepository is not null)
            {
                var agent = await _agentRepository.GetByIdAsync(newAgentId.Value);
                if (agent is null)
                    throw new InvalidOperationException("Agent inválido.");
                if (_siteRepository is not null)
                {
                    var site = await _siteRepository.GetByIdAsync(agent.SiteId);
                    if (site is null || site.ClientId != ticket.ClientId)
                        throw new InvalidOperationException("Agent pertencente a outro cliente.");
                }
            }
            var oldAgentId = ticket.AgentId;
            ticket.AgentId = newAgentId;
            await _activityLog.LogActivityAsync(
                ticketId,
                TicketActivityType.AgentChanged,
                changedByUserId,
                oldAgentId?.ToString(),
                newAgentId?.ToString(),
                "Agent do chamado atualizado");
        }

        var oldDepartmentId = ticket.DepartmentId;
        var oldWorkflowProfileId = ticket.WorkflowProfileId;

        // B9: permite limpar departamento/perfil explicitamente (antes, null era
        // indistinguível de "não enviado" e nunca removia o vínculo).
        var newDepartmentId = clearDepartment
            ? null
            : (departmentId.HasValue ? departmentId.Value : ticket.DepartmentId);
        var departmentChanged = newDepartmentId != oldDepartmentId;

        // Transferência de departamento: valida o destino com as mesmas regras do
        // create (existe, ativo e do próprio cliente ou global), senão um PUT
        // forjado moveria o chamado para fora do escopo do cliente.
        if (departmentChanged && newDepartmentId.HasValue)
            await EnsureDepartmentBelongsToClientAsync(
                ticket.ClientId, newDepartmentId.Value, ct, changedByUserId);

        ticket.DepartmentId = newDepartmentId;

        Guid? newWorkflowProfileId;
        if (clearWorkflowProfile)
        {
            newWorkflowProfileId = null;
            // SLA era derivado do perfil; sem perfil não há prazo.
            ticket.SlaExpiresAt = null;
            ticket.SlaFirstResponseExpiresAt = null;
        }
        else if (workflowProfileId.HasValue)
        {
            // Perfil explícito (ex.: seleção manual no console) tem precedência.
            // Se o perfil existir e pertencer a outro cliente, bloqueia cross-tenant.
            var profile = await _workflowProfileRepo.GetByIdAsync(workflowProfileId.Value);
            if (profile is not null && profile.ClientId.HasValue && profile.ClientId.Value != ticket.ClientId)
                throw new InvalidOperationException("Perfil de workflow inválido para este cliente.");

            newWorkflowProfileId = workflowProfileId.Value;
        }
        else if (departmentChanged)
        {
            // Trocar de departamento re-herda o perfil default do novo
            // departamento (cliente > global > primeiro ativo) e recalcula o SLA
            // a partir do instante da transferência. Sem perfil, limpa os prazos.
            newWorkflowProfileId = newDepartmentId.HasValue
                ? await ResolveDefaultWorkflowProfileAsync(ticket.ClientId, newDepartmentId.Value, ct)
                : null;
            await RecalculateSlaForProfileAsync(ticket, newWorkflowProfileId);
        }
        else if (departmentId.HasValue && !clearDepartment && ticket.WorkflowProfileId is null)
        {
            // B: chamado sem perfil (ex.: criado antes de o departamento ter SLA)
            // adota o default do departamento quando o departamento é (re)enviado
            // no update, sem exigir uma troca real de departamento. Um perfil
            // explicitamente limpo (clearWorkflowProfile) não é reatribuído aqui.
            newWorkflowProfileId = await ResolveDefaultWorkflowProfileAsync(
                ticket.ClientId, departmentId.Value, ct);
            await RecalculateSlaForProfileAsync(ticket, newWorkflowProfileId);
        }
        else
        {
            newWorkflowProfileId = ticket.WorkflowProfileId;
        }

        ticket.WorkflowProfileId = newWorkflowProfileId;

        ticket.Category = category ?? ticket.Category;
        ticket.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(ticket);

        // Feedback da triagem por IA DEPOIS do update: o tracker chama SaveChanges
        // e, se rodasse antes, poderia comitar um update que ainda falharia nas
        // validações posteriores (ex.: solicitante inexistente).
        if (assignmentChanged)
            await _overrideTracker.MarkIfOverriddenAsync(ticketId, assignedToUserId, changedByUserId, ct);

        // Logs DEPOIS do update: um log gravado antes da escrita vira órfão se o
        // update falhar.
        if (departmentChanged)
            await _activityLog.LogDepartmentChangeAsync(ticketId, changedByUserId,
                oldDepartmentId?.ToString() ?? "none", newDepartmentId?.ToString() ?? "none");

        if (newWorkflowProfileId != oldWorkflowProfileId)
            await _activityLog.LogActivityAsync(ticketId, TicketActivityType.StateChanged, changedByUserId,
                oldWorkflowProfileId?.ToString(), newWorkflowProfileId?.ToString(), "Workflow profile changed");

        // B8: categoria e descrição passam a ser auditadas.
        if (ticket.Category != oldCategory)
            await _activityLog.LogActivityAsync(ticketId, TicketActivityType.CategoryChanged, changedByUserId,
                Truncate(oldCategory), Truncate(ticket.Category), "Categoria alterada");

        if (ticket.Description != oldDescription)
            await _activityLog.LogActivityAsync(ticketId, TicketActivityType.DescriptionUpdated, changedByUserId,
                Truncate(oldDescription), Truncate(ticket.Description), "Descrição atualizada");

        if (_agentMessaging is not null && ticket.RequesterClientUserId is { } portalClientUserId && portalClientUserId != Guid.Empty)
        {
            try
            {
                await _agentMessaging.PublishPortalUserEventAsync(
                    ticket.ClientId,
                    portalClientUserId,
                    "tickets",
                    "TicketActivity",
                    new { ticketId, action = "ticket_updated" },
                    ct);
            }
            catch { /* realtime best-effort */ }
        }

        if (_executiveSummary is not null)
        {
            try
            {
                await _executiveSummary.ScheduleOnActivityAsync(ticketId, isClosingEvent: false, ct);
            }
            catch { /* best-effort */ }
        }

        return ticket;
    }

    /// <summary>
    /// Backfill de SLA (correção A): aplica um perfil de workflow ativo aos
    /// chamados abertos do departamento que ainda estão sem perfil. Caso típico:
    /// chamado criado antes de o departamento receber seu SLA ficava
    /// definitivamente "Sem SLA definido", pois o perfil não era reaplicado.
    /// O SLA é recalculado a partir do instante do backfill (mesma semântica da
    /// transferência), preservando pausas e histórico de violação. Chamados que
    /// já possuem perfil (mesmo outro) NÃO são tocados.
    /// </summary>
    public async Task<int> BackfillDepartmentProfileAsync(
        WorkflowProfile profile, Guid? changedByUserId = null, CancellationToken ct = default)
    {
        if (profile is null || !profile.IsActive || profile.DepartmentId == Guid.Empty)
            return 0;

        var tickets = await _repo.GetOpenWithoutProfileByDepartmentAsync(profile.DepartmentId);
        var applied = 0;

        foreach (var ticket in tickets)
        {
            ticket.WorkflowProfileId = profile.Id;
            await RecalculateSlaForProfileAsync(ticket, profile.Id);
            ticket.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(ticket);

            // Auditoria própria do backfill, para não se confundir com o
            // "Workflow profile changed" registrado na transferência manual.
            await _activityLog.LogActivityAsync(
                ticket.Id,
                TicketActivityType.StateChanged,
                changedByUserId,
                null,
                profile.Id.ToString(),
                "SLA do departamento aplicado retroativamente");

            applied++;
        }

        return applied;
    }

    /// <summary>
    /// Resolve o perfil de workflow default de um departamento, na mesma
    /// preferência usada no create: perfil do cliente > global > primeiro ativo.
    /// </summary>
    private async Task<Guid?> ResolveDefaultWorkflowProfileAsync(
        Guid clientId, Guid departmentId, CancellationToken ct = default)
    {
        var candidates = await _workflowProfileRepo.GetByDepartmentAsync(departmentId);
        var preferred = candidates.FirstOrDefault(p => p.ClientId == clientId)
            ?? candidates.FirstOrDefault(p => p.ClientId == null)
            ?? candidates.FirstOrDefault();
        return preferred?.Id;
    }

    /// <summary>
    /// Valida que o departamento destino existe, está ativo e é do cliente do
    /// chamado (ou global). Mesma regra do create para não permitir mover um
    /// chamado para um departamento de outro cliente via API.
    ///
    /// Além disso exige que o AUTOR da transferência seja membro do time do
    /// departamento de DESTINO. Sem isso, mover o chamado era a forma mais fácil
    /// de contornar a autorização por departamento: um usuário de fora transferia
    /// o chamado para o próprio time e passava a tratá-lo.
    /// </summary>
    private async Task EnsureDepartmentBelongsToClientAsync(
        Guid clientId, Guid departmentId, CancellationToken ct,
        Guid? changedByUserId = null)
    {
        var department = await _departmentService.GetByIdAsync(departmentId, ct);
        if (department is null || !department.IsActive
            || (department.ClientId.HasValue && department.ClientId.Value != clientId))
        {
            throw new InvalidOperationException("Departamento inválido para este cliente.");
        }

        // Sem autor identificado (rotinas internas/background) ou com acesso global
        // a checagem de membership no departamento destino não se aplica.
        if (changedByUserId is null)
            return;

        if (_accessPolicy is not null && await _accessPolicy.HasGlobalTicketAccessAsync(changedByUserId, ct))
            return;

        var members = await _departmentTeamResolver.ResolveMembersAsync(departmentId, ct);
        if (members.All(m => m.UserId != changedByUserId.Value))
        {
            throw new InvalidOperationException(
                "Você só pode transferir chamados para um departamento do qual faz parte do time de atendimento.");
        }
    }

    /// <summary>
    /// Recalcula as expirações de SLA/FRT a partir do instante atual para um
    /// perfil recém-vinculado (transferência de departamento). Sem perfil, os
    /// prazos são limpos. Preserva pausas e o histórico de violação.
    /// </summary>
    private async Task RecalculateSlaForProfileAsync(Ticket ticket, Guid? workflowProfileId)
    {
        if (!workflowProfileId.HasValue)
        {
            ticket.SlaExpiresAt = null;
            ticket.SlaFirstResponseExpiresAt = null;
            return;
        }

        var now = DateTime.UtcNow;
        try
        {
            ticket.SlaExpiresAt = await _slaService.CalculateSlaExpiryAsync(workflowProfileId.Value, now);
            ticket.SlaFirstResponseExpiresAt = await _slaService.CalculateFirstResponseExpiryAsync(workflowProfileId.Value, now);
            // O FRT só reinicia quando ainda não houve primeira resposta.
            if (!ticket.FirstRespondedAt.HasValue)
                ticket.FirstResponseSlaStartedAt = now;
        }
        catch (InvalidOperationException)
        {
            // Perfil inválido não pode impedir a transferência (tolerância igual à do create).
            ticket.SlaExpiresAt = null;
            ticket.SlaFirstResponseExpiresAt = null;
        }
    }

    private static string? Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.Length <= 1000 ? value : value[..1000];
    }

    public Task<TicketComment> AddCommentAsync(
        Guid ticketId, string content, bool isInternal,
        Guid? userId, string? userName, CancellationToken ct = default)
        => AddCommentAsync(ticketId, content, isInternal, userId, userName, ct, null);

    public async Task<TicketComment> AddCommentAsync(
        Guid ticketId, string content, bool isInternal,
        Guid? userId, string? userName, CancellationToken ct,
        Guid? authorClientUserId)
    {
        var ticket = await _repo.GetByIdAsync(ticketId);
        if (ticket is null)
            throw new KeyNotFoundException($"Ticket {ticketId} not found");

        var comment = new TicketComment
        {
            Id = Guid.NewGuid(),
            TicketId = ticketId,
            Author = userName ?? "system",
            AuthorClientUserId = authorClientUserId,
            Content = content,
            IsInternal = isInternal,
            CreatedAt = DateTime.UtcNow
        };

        await _repo.AddCommentAsync(comment);

        // Primeira resposta pública de um TECNICO/AGENTE marca o FRT.
        // Comentários internos e respostas do próprio cliente (portal/magic link) NÃO contam.
        if (!isInternal && !authorClientUserId.HasValue && userId.HasValue && !ticket.FirstRespondedAt.HasValue)
        {
            ticket.FirstRespondedAt = comment.CreatedAt;
            await _repo.UpdateAsync(ticket);
        }

        await _activityLog.LogActivityAsync(ticketId, TicketActivityType.Commented,
            userId, null, null, $"Comment by {comment.Author}");

        // Notificar responsável + watchers (excluindo o autor) + agent (se comentário público).
        var notifiedUsers = new HashSet<Guid>();
        if (userId.HasValue) notifiedUsers.Add(userId.Value);

        if (ticket.AssignedToUserId.HasValue && notifiedUsers.Add(ticket.AssignedToUserId.Value))
        {
            try
            {
                await _notification.PublishAsync(new NotificationPublishRequest(
                    EventType: "ticket.comment_added",
                    Topic: "tickets",
                    Title: isInternal ? "Nova nota interna no chamado" : "Novo comentário no chamado",
                    Message: $"{comment.Author} comentou em \"{ticket.Title}\".",
                    Severity: NotificationSeverity.Informational,
                    Payload: new { ticketId, ticketTitle = ticket.Title, commentId = comment.Id, isInternal },
                    RecipientUserId: ticket.AssignedToUserId.Value
                ), ct);
            }
            catch { /* notificação nunca deve abortar o comentário */ }
        }

        if (_watcherRepository is not null)
        {
            try
            {
                var watchers = await _watcherRepository.GetByTicketAsync(ticketId);
                foreach (var watcher in watchers)
                {
                    if (!notifiedUsers.Add(watcher.UserId)) continue;
                    if (isInternal && ticket.RequesterUserId.HasValue && watcher.UserId == ticket.RequesterUserId.Value)
                        continue;

                    await _notification.PublishAsync(new NotificationPublishRequest(
                        EventType: "ticket.comment_added",
                        Topic: "tickets",
                        Title: isInternal ? "Nova nota interna no chamado" : "Novo comentário no chamado",
                        Message: $"{comment.Author} comentou em \"{ticket.Title}\".",
                        Severity: NotificationSeverity.Informational,
                        Payload: new { ticketId, ticketTitle = ticket.Title, commentId = comment.Id, isInternal },
                        RecipientUserId: watcher.UserId
                    ), ct);
                }
            }
            catch { /* notificação nunca deve abortar o comentário */ }
        }

        if (!isInternal && ticket.AgentId.HasValue)
        {
            try
            {
                await _notification.PublishAsync(new NotificationPublishRequest(
                    EventType: "ticket.comment_added",
                    Topic: "tickets",
                    Title: "Nova resposta no chamado",
                    Message: $"{comment.Author} respondeu ao chamado \"{ticket.Title}\".",
                    Severity: NotificationSeverity.Informational,
                    Payload: new { ticketId, ticketTitle = ticket.Title, commentId = comment.Id },
                    RecipientAgentId: ticket.AgentId.Value
                ), ct);
            }
            catch { /* não aborta o comentário */ }
        }

        if (_agentMessaging is not null)
        {
            try
            {
                await _agentMessaging.PublishDashboardEventAsync(
                    Discovery.Core.DTOs.DashboardEventMessage.Create("TicketActivity", new { ticketId, action = "comment_added" }, ticket.ClientId, ticket.SiteId),
                    ct);
            }
            catch { /* realtime best-effort */ }

            if (!isInternal && ticket.RequesterClientUserId is { } portalClientUserId && portalClientUserId != Guid.Empty)
            {
                try
                {
                    await _agentMessaging.PublishPortalUserEventAsync(
                        ticket.ClientId,
                        portalClientUserId,
                        "tickets",
                        "TicketActivity",
                        new { ticketId, commentId = comment.Id, action = "comment_added" },
                        ct);
                }
                catch { /* realtime best-effort */ }
            }
        }

        if (!isInternal && _ticketEmailNotification is not null)
        {
            await _ticketEmailNotification.NotifyTicketEventAsync(
                ticketId,
                "comment_added",
                comment.Author,
                comment.Content,
                commentId: comment.Id,
                actorUserId: userId,
                actorClientUserId: authorClientUserId,
                ct: ct);
        }

        if (_executiveSummary is not null)
        {
            try
            {
                await _executiveSummary.ScheduleOnActivityAsync(ticketId, isClosingEvent: false, ct);
            }
            catch { /* best-effort */ }
        }

        return comment;
    }

    public async Task<Ticket> AssignTicketAsync(
        Guid ticketId, Guid? assignedToUserId, Guid? changedByUserId,
        CancellationToken ct = default)
    {
        var ticket = await _repo.GetByIdAsync(ticketId);
        if (ticket is null)
            throw new KeyNotFoundException($"Ticket {ticketId} not found");

        var oldAssignee = ticket.AssignedToUserId;
        ticket.AssignedToUserId = assignedToUserId;
        ticket.UpdatedAt = DateTime.UtcNow;

        await _repo.UpdateAsync(ticket);
        await _activityLog.LogAssignmentAsync(ticketId, changedByUserId,
            oldAssignee, assignedToUserId);

        // Feedback da triagem por IA (mesmo caminho do UpdateTicketAsync).
        await _overrideTracker.MarkIfOverriddenAsync(ticketId, assignedToUserId, changedByUserId, ct);

        return ticket;
    }

    /// <summary>Mapeia Ticket → TicketDetailDto.</summary>
    public static TicketDetailDto ToDto(Ticket t) => new(
        t.Id, t.ClientId, t.SiteId, t.AgentId, t.Title, t.Description,
        t.Category, t.Priority, t.WorkflowStateId, t.AssignedToUserId,
        t.SlaExpiresAt, t.SlaBreached, t.CreatedAt, t.UpdatedAt,
        t.ClosedAt, t.DaysOpen, t.Rating, t.RatingFeedback, t.RatedAt, t.RatedBy,
        t.SubmissionSnapshotMarkdown, t.TemplateId, t.TemplateName, t.RequesterUserId,
        t.DepartmentId, t.WorkflowProfileId,
        t.RequesterClientUserId, null, null, t.RequesterAuthMethod);
}
