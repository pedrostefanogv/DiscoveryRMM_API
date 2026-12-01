using System.Text.Json;
using Discovery.Api.Filters;
using Discovery.Core.Cqrs.Configurations.Queries;
using Discovery.Core.Cqrs.Tickets.Commands;
using Discovery.Core.Cqrs.Tickets.Dtos;
using Discovery.Core.Cqrs.Support.Csat;
using Discovery.Core.Cqrs.Tickets.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/[controller]")]
public class TicketsController(
    IMediator mediator,
    ISlaService slaService,
    ICustomFieldService customFieldService,
    ITicketQueryService queryService,
    IAttachmentService attachmentService,
    IAttachmentRepository attachmentRepository,
    ITicketRepository ticketRepository,
    IScopeContext scopeContext,
    ITicketAnswerSearchService ticketAnswerSearchService,
    INotificationService notificationService,
    ITicketAccessPolicy accessPolicy,
    IWorkflowRepository workflowRepository,
    IFileLinkService fileLinkService,
    ILogger<TicketsController> logger) : ControllerBase
{
    private string Username => HttpContext.Items["Username"] as string ?? "api";
    private Guid? CurrentUserId => HttpContext.Items["UserId"] as Guid?;

    /// <summary>
    /// Autorização por chamado — agora delegada à política ÚNICA
    /// (<see cref="ITicketAccessPolicy"/>). Antes esta lógica era duplicada aqui
    /// e em <c>TicketAccessGuard</c>, e comparava apenas Cliente/Site: um usuário
    /// com Edit no cliente tratava chamados de QUALQUER departamento.
    ///
    /// As ações são mapeadas para a decisão correta em vez de virarem todas
    /// "escopo de edição":
    /// - View/Delete             -> ver o chamado (ACL de cliente/site)
    /// - Edit/Execute            -> TRATAR (membro do time do departamento)
    /// - Close (via workflow)    -> fechar (time ou solicitante do próprio)
    /// </summary>
    private Task<bool> CanAccessTicketAsync(Guid ticketId, CancellationToken ct)
        => CanAccessTicketAsync(ticketId, ActionType.View, ct);

    private async Task<bool> CanAccessTicketAsync(
        Guid ticketId,
        ActionType action = ActionType.View,
        CancellationToken ct = default)
        => (await ResolveTicketAccessAsync(ticketId, action, ct)).Allowed;

    /// <summary>Decisão completa (com motivo), usada para responder 403 explicativo.</summary>
    private async Task<TicketAccessDecision> ResolveTicketAccessAsync(
        Guid ticketId,
        ActionType action,
        CancellationToken ct = default,
        Guid? targetStateId = null)
    {
        var ticket = await ticketRepository.GetByIdAsync(ticketId);
        if (ticket is null)
            return TicketAccessDecision.Deny("Chamado não encontrado.", "NOT_FOUND");

        var decision = action switch
        {
            // Editar/executar um chamado é "tratar": exige vínculo com o time.
            ActionType.Edit or ActionType.Execute =>
                await accessPolicy.CanTreatAsync(CurrentUserId, ticket, ct),

            // Excluir é destrutivo e continua exigindo escopo de leitura no chamado;
            // a permissão de exclusão já é validada por RequirePermission.
            ActionType.Delete =>
                await accessPolicy.CanViewAsync(CurrentUserId, ticket, ct),

            _ => await accessPolicy.CanViewAsync(CurrentUserId, ticket, ct)
        };

        // Modo de observação: registra a negação e concede, para medir o impacto
        // antes de bloquear. Sem efeito quando o shadow está desligado.
        if (action is ActionType.Edit or ActionType.Execute)
            return accessPolicy.ApplyShadow(decision, CurrentUserId, ticketId, action.ToString());

        return decision;
    }

    // ── Listagem com paginação cursor ─────────────────────────────────

    [HttpGet]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAll([FromQuery] TicketFilterQuery filter)
    {
        var result = await mediator.Send(new ListTicketsQuery(filter), HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    [HttpGet("{id:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetById(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();

        var result = await mediator.Send(new GetTicketByIdQuery(id), HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    [HttpPost]
    [RequirePermission(ResourceType.Tickets, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> Create([FromBody] CreateTicketCommand command)
    {
        // Escopo no create: usuário restrito só cria para cliente/site permitidos.
        var createAccess = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.Create);
        if (!createAccess.HasGlobalAccess
            && !createAccess.AllowedClientIds.Contains(command.ClientId)
            && !(command.SiteId.HasValue && createAccess.AllowedSiteIds.Contains(command.SiteId.Value)))
        {
            return NotFound();
        }

        // Solicitante = quem está abrindo pela console (o chat/agent não tem
        // usuário; nesse caminho fica nulo e a máquina vai em AgentId).
        var result = await mediator.Send(
            command with { RequesterUserId = CurrentUserId },
            HttpContext.RequestAborted);

        // Validar o resultado ANTES de ler Value: antes o acesso result.Value!.Id
        // em uma falha de validação lançava NullReferenceException e o usuário
        // recebia 500 em vez do 400 com o motivo (campo/validação).
        if (result.IsFailure)
            return result.ToActionResult();

        var created = result.Value!;
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    [HttpPut("{id:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateTicketCommand command)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(
            command with { Id = id, ChangedByUserId = CurrentUserId }, HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    [HttpPatch("{id:guid}/workflow-state")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateWorkflowState(Guid id, [FromBody] TransitionTicketStateRequest request)
    {
        // Aceita "targetStateId" (canônico) e "workflowStateId" (legado). Sem a
        // resolução, um corpo com a grafia antiga virava 400 de validação em
        // TODA troca de estado.
        var targetStateId = request.ResolveTargetStateId();
        if (targetStateId == Guid.Empty)
        {
            return BadRequest(new
            {
                errors = new Dictionary<string, string[]>
                {
                    ["targetStateId"] = ["Informe o estado de destino (targetStateId)."]
                }
            });
        }

        // FECHAR/ALTERAR ESTADO: a regra é mais restrita que "editar".
        // Quem trata pode mover o chamado; quem apenas ABRIU pode somente
        // encerrá-lo (transição para estado final) — nunca reabrir ou pular etapas.
        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var decision = await accessPolicy.CanCloseAsync(
            CurrentUserId, ticket, targetStateId, HttpContext.RequestAborted);
        decision = accessPolicy.ApplyShadow(decision, CurrentUserId, id, "Close");

        if (!decision.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                code = decision.Code,
                message = decision.Reason
            });

        var result = await mediator.Send(
            new TransitionTicketStateCommand(id, targetStateId, CurrentUserId),
            HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    /// <summary>
    /// Move o chamado para a lixeira (soft delete). O registro é preservado com
    /// DeletedAt preenchido e deixa de aparecer nas listagens.
    ///
    /// A resposta inclui um AVISO orientando o uso correto: na maioria dos casos o
    /// certo é FECHAR o chamado como indevido (mantendo o histórico e as métricas
    /// do departamento), não removê-lo da visão de todos. Excluir deve ser reserva
    /// para engano/spam — e é reversível via <c>POST {id}/restore</c>.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Delete(Guid id)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Delete, HttpContext.RequestAborted))
            return NotFound();

        var result = await mediator.Send(
            new DeleteTicketCommand(id, CurrentUserId), HttpContext.RequestAborted);

        if (result.IsFailure)
            return result.ToActionResult();

        return Ok(new
        {
            ticketId = id,
            deleted = true,
            // Orientação de uso: excluir tira o chamado das listagens e dos
            // indicadores; encerrar como indevido preserva ambos.
            advice = "Prefira encerrar o chamado como indevido quando ele nao deveria ter sido aberto: " +
                     "isso preserva o historico e as metricas do departamento. Use a exclusao apenas para " +
                     "engano ou spam. A exclusao pode ser desfeita em POST /tickets/{id}/restore.",
            restoreEndpoint = $"/api/v1/tickets/{id}/restore"
        });
    }

    /// <summary>
    /// Restaura um chamado da lixeira.
    ///
    /// Existe porque a exclusão sempre foi soft (o registro nunca sai do banco),
    /// mas não havia caminho de volta: um clique errado tornava o chamado
    /// inalcançável pela API. Exige a permissão de exclusão (é a mesma alçada) e o
    /// mesmo escopo do chamado.
    /// </summary>
    [HttpPost("{id:guid}/restore")]
    [RequirePermission(ResourceType.Tickets, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Restore(Guid id)
    {
        // O chamado está na lixeira, então CanAccessTicketAsync (que usa
        // GetByIdAsync) não o encontraria. Valida-se o escopo direto no registro.
        var ticket = await ticketRepository.GetByIdIncludingDeletedAsync(id);
        if (ticket is null)
            return NotFound();

        var view = await accessPolicy.CanViewAsync(CurrentUserId, ticket, HttpContext.RequestAborted);
        if (!view.Allowed)
            return NotFound();

        var result = await mediator.Send(
            new RestoreTicketCommand(id, CurrentUserId), HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    [HttpGet("{id:guid}/comments")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetComments(Guid id, [FromQuery] string? cursor = null, [FromQuery] int limit = 50)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();

        // Notas internas: só quem TRATA o chamado vê (membro do time do
        // departamento, ou acesso global). Antes o critério era "pode editar o
        // chamado", que no modelo por cliente/site incluía colegas de OUTROS
        // departamentos do mesmo cliente — as notas internas do time vazavam.
        var includeInternal = await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted);

        var result = await mediator.Send(new GetTicketCommentsQuery(id, cursor, Math.Clamp(limit, 1, 200), includeInternal), HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    [HttpPost("{id:guid}/comments")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> AddComment(Guid id, [FromBody] AddTicketCommentCommand command)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();

        // Autoria sempre vem do token autenticado — nunca do payload do cliente.
        var result = await mediator.Send(command with { TicketId = id, UserId = CurrentUserId, UserName = Username }, HttpContext.RequestAborted);
        return result.Match<IActionResult>(success: r => CreatedAtAction(nameof(GetComments), new { id }, r), failure: NotFound);
    }

    /// <summary>
    /// Executa o runbook de uma macro no chamado (M242): cada passo dispara o
    /// script de automação na máquina vinculada ao chamado, aguarda a conclusão
    /// e anexa a evidência como comentário. Falha de um passo não aborta os demais.
    /// </summary>
    [HttpPost("{id:guid}/runbook/execute")]
    [RequirePermission(ResourceType.Tickets, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> ExecuteRunbook(Guid id, [FromBody] ExecuteTicketRunbookCommand command)
    {
        // Execução em MÁQUINA exige três coisas: permissão Tickets:Execute, ser do
        // time do chamado e o DEPARTAMENTO estar habilitado a executar. Um
        // departamento de compras pode ter chamado vinculado a um agent sem que seu
        // time deva rodar scripts no equipamento.
        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var decision = await accessPolicy.CanExecuteOnMachineAsync(
            CurrentUserId, ticket, HttpContext.RequestAborted);
        decision = accessPolicy.ApplyShadow(decision, CurrentUserId, id, "Runbook");

        if (!decision.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                code = decision.Code,
                message = decision.Reason
            });

        // Operator sempre vem do token autenticado — nunca do payload do cliente.
        var result = await mediator.Send(command with { TicketId = id, OperatorId = CurrentUserId, OperatorName = Username }, HttpContext.RequestAborted);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpPost("{id:guid}/merge")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> MergeTickets(Guid id, [FromBody] MergeTicketsCommand command)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var sourceTicketIds = command.SourceTicketIds;
        if (sourceTicketIds is not null)
        {
            foreach (var sourceTicketId in sourceTicketIds)
            {
                if (!await CanAccessTicketAsync(sourceTicketId, ActionType.Edit, HttpContext.RequestAborted))
                    return NotFound();
            }
        }
        var result = await mediator.Send(
            command with { TargetTicketId = id, ChangedByUserId = CurrentUserId },
            HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    [HttpGet("{id:guid}/sla")]
    [HttpGet("{id:guid}/sla/status")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSlaStatus(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new GetTicketSlaStatusQuery(id), HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    // ── By Client ───────────────────────────────────────────────────────

    [HttpGet("by-client/{clientId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetByClient(Guid clientId, [FromQuery] int limit = 100)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(clientId))
            return NotFound();

        var filter = new TicketFilterQuery(
            ClientId: clientId,
            Limit: Math.Clamp(limit, 1, 500),
            HasGlobalAccess: access.HasGlobalAccess,
            AllowedClientIds: access.AllowedClientIds,
            AllowedSiteIds: access.AllowedSiteIds);
        var page = await queryService.ListTicketsAsync(filter, HttpContext.RequestAborted);
        return Ok(page);
    }

    // ── Watchers ─────────────────────────────────────────────────────────

    [HttpGet("{id:guid}/watchers")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetWatchers(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new GetTicketWatchersQuery(id));
        return result.ToActionResult();
    }

    [HttpPost("{id:guid}/watchers")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> AddWatcher(Guid id, [FromBody] AddWatcherRequest request)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new AddTicketWatcherCommand(id, request.UserId, Username));
        return result.Match<IActionResult>(success: w => CreatedAtAction(nameof(GetWatchers), new { id }, w), failure: BadRequest);
    }

    [HttpDelete("{id:guid}/watchers/{userId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> RemoveWatcher(Guid id, Guid userId)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        await mediator.Send(new RemoveTicketWatcherCommand(id, userId));
        return NoContent();
    }

    // ── Automation Links ─────────────────────────────────────────────────

    [HttpGet("{id:guid}/automation-links")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAutomationLinks(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new GetTicketAutomationLinksQuery(id));
        return result.ToActionResult();
    }

    [HttpPost("{id:guid}/automation-links")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateAutomationLink(Guid id, [FromBody] TicketAutomationLink body)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new CreateTicketAutomationLinkCommand(id, body.AutomationTaskDefinitionId, Username, body.Note));
        return result.Match<IActionResult>(success: l => CreatedAtAction(nameof(GetAutomationLinks), new { id }, l), failure: BadRequest);
    }

    // ── Knowledge Links ──────────────────────────────────────────────────

    [HttpGet("{id:guid}/knowledge-links")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetKnowledgeLinks(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new GetTicketKnowledgeLinksQuery(id));
        return result.ToActionResult();
    }

    [HttpPost("{id:guid}/knowledge-links")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateKnowledgeLink(Guid id, [FromBody] TicketKnowledgeLink body)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new CreateTicketKnowledgeLinkCommand(id, body.ArticleId, null, body.Note));
        return result.Match<IActionResult>(success: l => CreatedAtAction(nameof(GetKnowledgeLinks), new { id }, l), failure: BadRequest);
    }

    [HttpDelete("{id:guid}/knowledge-links/{linkId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteKnowledgeLink(Guid id, Guid linkId)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new DeleteTicketKnowledgeLinkCommand(id, linkId), HttpContext.RequestAborted);
        if (!result.IsSuccess)
            return NotFound();
        return NoContent();
    }

    /// <summary>
    /// Sugestões de artigos da KB para o ticket (busca híbrida; sem q usa título+descrição).
    /// Endpoint consumido pelo console web — antes não existia (404).
    /// </summary>
    [HttpGet("{id:guid}/knowledge/suggest")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> SuggestKnowledge(Guid id, [FromQuery] string? q = null, [FromQuery] Guid? clientId = null, [FromQuery] Guid? siteId = null, [FromQuery] Guid? departmentId = null, [FromQuery] int maxResults = 5, CancellationToken ct = default)
    {
        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var accessDecision = await accessPolicy.CanViewAsync(CurrentUserId, ticket, ct);
        if (!accessDecision.Allowed)
            return NotFound();

        var hasGlobal = await accessPolicy.HasGlobalTicketAccessAsync(CurrentUserId, ct);
        if (!hasGlobal)
        {
            // Impede sobrescrever o clientId/siteId do chamado para consultar KB de outro tenant.
            clientId = ticket.ClientId;
            if (ticket.SiteId.HasValue)
                siteId = ticket.SiteId;
        }

        var result = await mediator.Send(new SuggestTicketKnowledgeQuery(id, q, clientId, siteId, departmentId, maxResults), ct);
        return result.ToActionResult();
    }

    /// <summary>
    /// Feedback (útil/não útil) em um vínculo ticket↔artigo. Completa a migration
    /// M103 — o front chamava este endpoint sem ele existir (404).
    /// </summary>
    [HttpPost("{id:guid}/knowledge/{articleId:guid}/feedback")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SetKnowledgeLinkFeedback(Guid id, Guid articleId, [FromBody] KbLinkFeedbackRequest body, CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();
        var result = await mediator.Send(new SetTicketKnowledgeLinkFeedbackCommand(id, articleId, body.Useful), ct);
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) }) : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    // ── Relations ────────────────────────────────────────────────────────

    [HttpGet("{id:guid}/relations")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetRelations(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new GetTicketRelationsQuery(id), HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    [HttpPost("{id:guid}/relations")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateRelation(Guid id, [FromBody] CreateRelationRequest request)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        if (!await CanAccessTicketAsync(request.TargetTicketId, HttpContext.RequestAborted))
            return NotFound();

        var result = await mediator.Send(
            new CreateTicketRelationCommand(id, request.TargetTicketId, request.RelationType, CurrentUserId, Username),
            HttpContext.RequestAborted);
        return result.Match<IActionResult>(success: Ok, failure: BadRequest);
    }

    [HttpDelete("{id:guid}/relations/{relationId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteRelation(Guid id, Guid relationId)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(
            new DeleteTicketRelationCommand(id, relationId, CurrentUserId), HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    // ── Lifecycle: reopen / rating (CSAT) ───────────────────────────────

    [HttpPost("{id:guid}/reopen")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Reopen(Guid id, [FromBody] ReopenTicketRequest request)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(
            new ReopenTicketCommand(id, request.Reason, CurrentUserId), HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    [HttpPost("{id:guid}/rating")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> Rate(Guid id, [FromBody] RateTicketRequest request)
    {
        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var viewDecision = await accessPolicy.CanViewAsync(CurrentUserId, ticket, HttpContext.RequestAborted);
        if (!viewDecision.Allowed)
            return NotFound();

        var isRequester = ticket.RequesterUserId.HasValue && CurrentUserId.HasValue && ticket.RequesterUserId.Value == CurrentUserId.Value;
        if (!isRequester)
        {
            var treatDecision = accessPolicy.ApplyShadow(
                await accessPolicy.CanTreatAsync(CurrentUserId, ticket, HttpContext.RequestAborted),
                CurrentUserId, id, "Rate");
            if (!treatDecision.Allowed)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = treatDecision.Reason, code = treatDecision.Code });
        }

        var result = await mediator.Send(
            new RateTicketCommand(id, request.Rating, request.Feedback, CurrentUserId, Username),
            HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    // ── Attachments ─────────────────────────────────────────────────────

    /// <summary>
    /// Lista anexos de um ticket com paginação por cursor.
    /// </summary>
    [HttpGet("{id:guid}/attachments")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAttachments(
        Guid id,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();

        var result = await mediator.Send(new GetTicketAttachmentsQuery(id, cursor, limit));
        return result.ToActionResult();
    }

    /// <summary>
    /// Lista CONSOLIDADA e paginada: repositório do chamado + anexos da conversa,
    /// com a origem de cada um. É o que a aba Anexos consome (a lista por
    /// página de comentários omitia anexos de conversas antigas).
    /// </summary>
    [HttpGet("{id:guid}/attachments/all")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAllAttachments(
        Guid id,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();

        var result = await mediator.Send(new GetTicketAttachmentsAllQuery(id, cursor, limit));
        return result.ToActionResult();
    }

    /// <summary>
    /// Baixa um anexo do ticket. Valida que o anexo pertence a ESTE ticket e
    /// redireciona para a URL pré-assinada do object storage.
    /// </summary>
    [HttpGet("{id:guid}/attachments/{attachmentId:guid}/download")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> DownloadAttachment(Guid id, Guid attachmentId, CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        var attachment = await attachmentRepository.GetByIdAsync(attachmentId, ct);
        if (attachment is null
            || attachment.IsDeleted
            || !string.Equals(attachment.EntityType, "Ticket", StringComparison.OrdinalIgnoreCase)
            || attachment.EntityId != id)
        {
            return NotFound();
        }

        try
        {
            // Streaming same-origin: um <a href> não envia Authorization e o
            // redirect para o storage exigiria CORS. Aqui a API autentica e serve.
            var stream = await attachmentService.DownloadAttachmentAsync(attachmentId, ct);
            var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
                ? "application/octet-stream"
                : attachment.ContentType;
            return File(stream, contentType, attachment.FileName);
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Não foi possível baixar o arquivo." });
        }
    }

    /// <summary>
    /// Prepara upload direto no object storage (URL pré-assinada). Respeita a
    /// configuração global de anexos de tickets (habilitação, tipos e tamanho).
    /// </summary>
    [HttpPost("{id:guid}/attachments/presigned-upload")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> PrepareAttachmentUpload(Guid id, [FromBody] PresignedUploadRequestDto req)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();

        var ticket = await queryService.GetTicketByIdAsync(id, HttpContext.RequestAborted);
        if (ticket is null)
            return NotFound();

        var settingsResult = await mediator.Send(new GetTicketAttachmentSettingsQuery(), HttpContext.RequestAborted);
        if (settingsResult.IsFailure || settingsResult.Value is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos de tickets estão desabilitados nas configurações do servidor." });

        if (string.IsNullOrWhiteSpace(req.FileName) || string.IsNullOrWhiteSpace(req.ContentType))
            return BadRequest(new { error = "Nome e tipo do arquivo são obrigatórios." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido: {req.ContentType}." });

        // Anexo do CHAMADO = repositório de arquivos grandes (aba Anexos).
        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxLargeFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo inválido. Máximo permitido: {settings.MaxLargeFileSizeBytes} bytes." });

        var result = await attachmentService.PreparePresignedUploadAsync(
            "Ticket", id, ticket.ClientId, req.FileName, req.ContentType, req.SizeBytes,
            settings.PresignedUploadUrlTtlMinutes, HttpContext.RequestAborted);

        return Ok(result);
    }

    /// <summary>
    /// Finaliza o upload pré-assinado e persiste o anexo do ticket.
    /// </summary>
    [HttpPost("{id:guid}/attachments/complete-upload")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CompleteAttachmentUpload(Guid id, [FromBody] CompleteUploadRequestDto req)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();

        var ticket = await queryService.GetTicketByIdAsync(id, HttpContext.RequestAborted);
        if (ticket is null)
            return NotFound();

        var settingsResult = await mediator.Send(new GetTicketAttachmentSettingsQuery(), HttpContext.RequestAborted);
        if (settingsResult.IsFailure || settingsResult.Value is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos de tickets estão desabilitados nas configurações do servidor." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxLargeFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo inválido. Máximo permitido: {settings.MaxLargeFileSizeBytes} bytes." });

        try
        {
            // Autor é sempre o usuário autenticado — UploadedBy do body é ignorado.
            var attachment = await attachmentService.CompletePresignedUploadAsync(
                req.AttachmentId, "Ticket", id, ticket.ClientId,
                req.FileName, req.ContentType, req.SizeBytes, req.ObjectKey,
                Username, HttpContext.RequestAborted);

            // O limite vale sobre o tamanho REAL no storage (não o declarado).
            if (attachment.SizeBytes > settings.MaxLargeFileSizeBytes)
            {
                await attachmentService.DeleteAttachmentAsync(attachment.Id, HttpContext.RequestAborted);
                return StatusCode(StatusCodes.Status413RequestEntityTooLarge, new { error = $"Arquivo excede o tamanho máximo permitido ({settings.MaxLargeFileSizeBytes} bytes)." });
            }

            // Anexo do REPOSITÓRIO (arquivo grande): avisa o outro lado. Anexo de
            // comentário não passa por aqui — ele já faz parte da conversa.
            await NotifyRepositoryAttachmentAsync(ticket, attachment.Id, attachment.FileName, attachment.SizeBytes);

            return Ok(attachment);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    // ── Links de Upload Externo (receber arquivos de máquinas sem Agent) ──

    [HttpGet("{id:guid}/upload-links")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetUploadLinks(Guid id, CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        return Ok(await fileLinkService.ListUploadLinksAsync(ticketId: id, ct: ct));
    }

    [HttpPost("{id:guid}/upload-links")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateUploadLink(Guid id, [FromBody] CreateUploadLinkRequest request, CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        try
        {
            var scopedRequest = request with
            {
                ClientId = ticket.ClientId,
                SiteId = ticket.SiteId,
                TargetFolderPath = $"/chamados/{id:N}",
                TicketId = id
            };
            var publicBaseUrl = $"{Request.Scheme}://{Request.Host}";
            return Ok(await fileLinkService.CreateUploadLinkAsync(scopedRequest, Username, ct, publicBaseUrl));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("{id:guid}/upload-links/{linkId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> RevokeUploadLink(Guid id, Guid linkId, CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var links = await fileLinkService.ListUploadLinksAsync(ticketId: id, ct: ct);
        if (!links.Any(l => l.Id == linkId))
            return NotFound(new { error = "Link não pertence a este chamado." });

        await fileLinkService.RevokeUploadLinkAsync(linkId, Username, ct);
        return NoContent();
    }

    // ── Anexos de COMENTÁRIO (nível conversa) ────────────────────────────
    //
    // O anexo do chamado (acima) é o REPOSITÓRIO de arquivos grandes. O anexo
    // de comentário faz parte da CONVERSA: pequeno (10 MB por padrão),
    // imagens/PDF, com miniatura. As duas famílias usam a mesma tabela
    // attachments e se distinguem por EntityType ("TicketComment" x "Ticket"),
    // e os limites de cada nível vêm de configurações separadas.

    /// <summary>Resolve o comentário garantindo que ele pertence a ESTE chamado.</summary>
    private async Task<TicketCommentDto?> ResolveCommentAsync(Guid ticketId, Guid commentId)
    {
        var result = await mediator.Send(
            new GetTicketCommentQuery(ticketId, commentId), HttpContext.RequestAborted);
        return result.IsSuccess ? result.Value : null;
    }

    /// <summary>Configuração do nível comentário (tamanho/tipos permitidos).</summary>
    private async Task<TicketAttachmentSettings?> ResolveCommentSettingsAsync()
    {
        var result = await mediator.Send(
            new GetCommentAttachmentSettingsQuery(), HttpContext.RequestAborted);
        return result.IsSuccess ? result.Value : null;
    }

    /// <summary>Prepara upload direto no storage para um anexo de comentário.</summary>
    [HttpPost("{id:guid}/comments/{commentId:guid}/attachments/presigned-upload")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> PrepareCommentAttachmentUpload(
        Guid id, Guid commentId, [FromBody] PresignedUploadRequestDto req)
    {
        var ct = HttpContext.RequestAborted;
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        if (await ResolveCommentAsync(id, commentId) is null)
            return NotFound();

        var ticket = await queryService.GetTicketByIdAsync(id, ct);
        if (ticket is null)
            return NotFound();

        var settings = await ResolveCommentSettingsAsync();
        if (settings is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos de comentário." });

        if (req is null || string.IsNullOrWhiteSpace(req.FileName) || string.IsNullOrWhiteSpace(req.ContentType))
            return BadRequest(new { error = "Nome e tipo do arquivo são obrigatórios." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido em comentários: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxFileSizeBytes)
            return BadRequest(new { error = $"Anexo de comentário excede o limite de {settings.MaxFileSizeBytes} bytes." });

        var result = await attachmentService.PreparePresignedUploadAsync(
            CommentEntityType, commentId, ticket.ClientId, req.FileName, req.ContentType,
            req.SizeBytes, settings.PresignedUploadUrlTtlMinutes, ct);

        return Ok(result);
    }

    /// <summary>Finaliza o upload pré-assinado e persiste o anexo do comentário.</summary>
    [HttpPost("{id:guid}/comments/{commentId:guid}/attachments/complete-upload")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CompleteCommentAttachmentUpload(
        Guid id, Guid commentId, [FromBody] CompleteUploadRequestDto req)
    {
        var ct = HttpContext.RequestAborted;
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        if (await ResolveCommentAsync(id, commentId) is null)
            return NotFound();

        var ticket = await queryService.GetTicketByIdAsync(id, ct);
        if (ticket is null)
            return NotFound();

        var settings = await ResolveCommentSettingsAsync();
        if (settings is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos de comentário." });

        if (req is null || !settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido em comentários: {req?.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxFileSizeBytes)
            return BadRequest(new { error = $"Anexo de comentário excede o limite de {settings.MaxFileSizeBytes} bytes." });

        try
        {
            // Autor sempre o usuário autenticado — nunca o body.
            var attachment = await attachmentService.CompletePresignedUploadAsync(
                req.AttachmentId, CommentEntityType, commentId, ticket.ClientId,
                req.FileName, req.ContentType, req.SizeBytes, req.ObjectKey, Username, ct);

            // O limite vale sobre o tamanho REAL no storage (não o declarado).
            if (attachment.SizeBytes > settings.MaxFileSizeBytes)
            {
                await attachmentService.DeleteAttachmentAsync(attachment.Id, ct);
                return StatusCode(StatusCodes.Status413RequestEntityTooLarge,
                    new { error = $"Arquivo excede o limite de anexo de comentário ({settings.MaxFileSizeBytes} bytes)." });
            }

            return Ok(attachment);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Baixa um anexo de comentário (stream same-origin autenticado).</summary>
    [HttpGet("{id:guid}/comments/{commentId:guid}/attachments/{attachmentId:guid}/download")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> DownloadCommentAttachment(
        Guid id, Guid commentId, Guid attachmentId, CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        if (await ResolveCommentAsync(id, commentId) is null)
            return NotFound();

        var attachment = await attachmentRepository.GetByIdAsync(attachmentId, ct);
        if (attachment is null
            || attachment.IsDeleted
            || !string.Equals(attachment.EntityType, CommentEntityType, StringComparison.OrdinalIgnoreCase)
            || attachment.EntityId != commentId)
        {
            return NotFound();
        }

        try
        {
            var stream = await attachmentService.DownloadAttachmentAsync(attachmentId, ct);
            var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
                ? "application/octet-stream"
                : attachment.ContentType;
            return File(stream, contentType, attachment.FileName);
        }
        catch (FileNotFoundException) { return NotFound(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Não foi possível baixar o arquivo." });
        }
    }

    /// <summary>
    /// Exclui (soft delete) um comentário. O comentário continua legível e
    /// marcado como excluído; os anexos da conversa saem da listagem junto.
    /// </summary>
    [HttpDelete("{id:guid}/comments/{commentId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteComment(Guid id, Guid commentId)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();

        var result = await mediator.Send(
            new DeleteTicketCommentCommand(id, commentId, CurrentUserId, Username),
            HttpContext.RequestAborted);
        return result.ToActionResult();
    }

    /// <summary>EntityType dos anexos de comentário na tabela attachments.</summary>
    private const string CommentEntityType = "TicketComment";

    /// <summary>
    /// Notifica o AGENT do chamado que o repositório ganhou um arquivo. O
    /// arquivo NÃO vai no payload (só metadado + deep link): o objetivo é o
    /// badge/toast, não trafegar o binário de volta.
    /// </summary>
    private async Task NotifyRepositoryAttachmentAsync(
        TicketDetailDto ticket, Guid attachmentId, string fileName, long sizeBytes)
    {
        if (ticket.AgentId is not Guid agentId)
            return;

        try
        {
            await notificationService.PublishAsync(new NotificationPublishRequest(
                EventType: "ticket.attachment.added",
                Topic: "tickets",
                Title: "Novo anexo no chamado",
                Message: $"{ticket.Title}: {fileName}",
                Severity: NotificationSeverity.Informational,
                Payload: new
                {
                    ticketId = ticket.Id,
                    attachmentId,
                    fileName,
                    sizeBytes,
                    origin = "console"
                },
                RecipientAgentId: agentId,
                CreatedBy: Username));
        }
        catch (Exception ex)
        {
            // Notificação é best-effort: o upload já está persistido e não pode
            // falhar (nem devolver erro) por causa do aviso.
            logger.LogWarning(ex, "Falha ao notificar anexo do chamado {TicketId}", ticket.Id);
        }
    }

    // ── Audit Timeline ───────────────────────────────────────────────────

    [HttpGet("{id:guid}/audit/timeline")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAuditTimeline(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new GetTicketAuditTimelineQuery(id));
        return result.ToActionResult();
    }

    // ── SLA Details ──────────────────────────────────────────────────────

    [HttpGet("{id:guid}/sla/details")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSlaDetails(Guid id)
    {
        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var viewDecision = await accessPolicy.CanViewAsync(CurrentUserId, ticket, HttpContext.RequestAborted);
        if (!viewDecision.Allowed)
            return NotFound();

        // Carrega o contexto (WorkflowProfile + SlaCalendar) apenas uma vez para SLA e FRT.
        var slaContext = await slaService.GetSlaContextForTicketAsync(ticket);
        var (slaHours, slaPercent, slaBreached) = slaService.GetSlaStatus(ticket, slaContext.Calendar);
        var (frtHours, frtPercent, frtBreached, frtAchieved) = slaService.GetFrtStatus(ticket, slaContext.Calendar);

        var onHold = ticket.SlaHoldStartedAt.HasValue;
        // Chamado encerrado: o SLA é congelado no ClosedAt (não conta mais tempo).
        var slaFrozen = ticket.ClosedAt.HasValue;
        var warningLevel = slaPercent >= 90 ? "critical" : slaPercent >= 75 ? "high" : slaPercent >= 50 ? "medium" : "low";

        // Contrato plano consumido pelo console (tipo SlaDetails): antes o endpoint
        // devolvia só { resolution, firstResponse }, então o painel de SLA do
        // detalhe do chamado nunca exibia percentual/expiração (campos undefined).
        return Ok(new
        {
            ticketId = id,
            slaExpiresAt = ticket?.SlaExpiresAt,
            effectiveSlaExpiresAt = ticket is null ? null : slaService.GetEffectiveSlaExpiry(ticket),
            hoursRemaining = (double)slaHours,
            percentUsed = slaPercent,
            breached = slaBreached,
            status = slaBreached ? "SLA violado" : slaFrozen ? "SLA encerrado" : onHold ? "SLA em pausa" : "SLA ativo",
            message = ticket?.SlaExpiresAt is null ? "SLA não configurado para este chamado." : null,
            onHold,
            slaFrozen,
            closedAt = ticket?.ClosedAt,
            slaHoldStartedAt = ticket?.SlaHoldStartedAt,
            slaPausedSeconds = ticket?.SlaPausedSeconds ?? 0,
            warningLevel,
            firstResponseSla = new
            {
                slaFirstResponseExpiresAt = ticket?.SlaFirstResponseExpiresAt,
                // Aditivo: expiração efetiva do FRT já com a pausa de SLA somada.
                effectiveSlaFirstResponseExpiresAt = ticket is null ? null : Discovery.Core.Helpers.SlaHold.GetEffectiveFrtExpiry(ticket),
                firstRespondedAt = ticket?.FirstRespondedAt,
                hoursRemaining = (double)frtHours,
                percentUsed = frtPercent,
                breached = frtBreached,
                achieved = frtAchieved,
            },
            // Compatibilidade com consumidores do formato antigo.
            resolution = new { hoursRemaining = slaHours, percentUsed = slaPercent, breached = slaBreached },
            firstResponse = new { hoursRemaining = frtHours, percentUsed = frtPercent, breached = frtBreached, achieved = frtAchieved },
        });
    }

    // ── Custom Fields ────────────────────────────────────────────────────

    [HttpGet("{id:guid}/custom-fields")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCustomFields(Guid id, [FromQuery] bool includeSecrets = false)
    {
        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var viewDecision = await accessPolicy.CanViewAsync(CurrentUserId, ticket, HttpContext.RequestAborted);
        if (!viewDecision.Allowed)
            return NotFound();

        if (includeSecrets)
        {
            var treatDecision = accessPolicy.ApplyShadow(
                await accessPolicy.CanTreatAsync(CurrentUserId, ticket, HttpContext.RequestAborted),
                CurrentUserId, id, "CustomFieldSecrets");
            if (!treatDecision.Allowed)
                includeSecrets = false;
        }

        return Ok(await customFieldService.GetValuesAsync(CustomFieldScopeType.Ticket, id, includeSecrets, HttpContext.RequestAborted));
    }

    [HttpPut("{id:guid}/custom-fields/{definitionId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpsertCustomField(Guid id, Guid definitionId, [FromBody] JsonElement body)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();

        // Aceita tanto o formato { "value": ... } quanto o valor cru (string, número, etc.)
        // enviado diretamente como corpo JSON. TryGetProperty só é seguro em objetos.
        var valueJson = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("value", out var prop)
            ? prop.GetRawText()
            : body.GetRawText();
        var result = await customFieldService.UpsertValueAsync(new UpsertCustomFieldValueInput(definitionId, CustomFieldScopeType.Ticket, id, valueJson, Username), HttpContext.RequestAborted);
        return Ok(result);
    }

    // ── Busca por resposta do questionário ───────────────────────────────

    /// <summary>
    /// Busca chamados pela resposta do questionário. Usa embeddings (pgvector)
    /// quando habilitado e degrada para correspondência por texto.
    /// O modo usado vem em "mode": semantic | keyword | disabled.
    /// </summary>
    [HttpGet("search/answers")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> SearchAnswers(
        [FromQuery] string q,
        [FromQuery] int limit = 10,
        [FromQuery] Guid? templateId = null,
        [FromQuery] string? questionKey = null,
        [FromQuery] double? minSimilarity = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 3)
            return Ok(new TicketAnswerSearchResult("keyword", Array.Empty<TicketAnswerSearchHit>(), 0));

        var result = await ticketAnswerSearchService.SearchAsync(
            new TicketAnswerSearchRequest(q, limit, templateId, questionKey, minSimilarity), ct);
        return Ok(result);
    }

    // ── Capacidades do ator sobre ESTE chamado ───────────────────────────

    /// <summary>
    /// Informa o que o usuário autenticado pode fazer NESTE chamado.
    ///
    /// Existe para o console não REIMPLEMENTAR a regra de autorização no cliente:
    /// a UI só esconde/desabilita o que o backend já negaria, e a decisão continua
    /// tendo uma única fonte de verdade. Sem isso, qualquer divergência entre
    /// frontend e backend vira botão que dá erro (ou pior, botão que aparece e
    /// não deveria).
    /// </summary>
    [HttpGet("{id:guid}/capabilities")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCapabilities(Guid id, CancellationToken ct)
    {
        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var canView = await accessPolicy.CanViewAsync(CurrentUserId, ticket, ct);
        if (!canView.Allowed)
            return NotFound();

        var canTreat = await accessPolicy.CanTreatAsync(CurrentUserId, ticket, ct);
        var isRequester = ticket.RequesterUserId.HasValue && ticket.RequesterUserId == CurrentUserId;

        // Cada flag reflete o caminho de execução REAL, não uma suposição de que
        // "tratar" implica todas as ações. Sem isso a UI esconderia (ou mostraria)
        // botões que divergem do que o endpoint correspondente aceita:
        // - Delete passa por ResolveTicketAccessAsync(Delete) => escopo de LEITURA.
        // - Editar/atribuir/merge/runbook passam por CanTreat.
        var deleteAccess = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.Delete);
        var hasDeletePermission = deleteAccess.HasGlobalAccess
            || deleteAccess.AllowedClientIds.Contains(ticket.ClientId)
            || (ticket.SiteId.HasValue && deleteAccess.AllowedSiteIds.Contains(ticket.SiteId.Value));
        var canDeleteByPolicy = (await ResolveTicketAccessAsync(id, ActionType.Delete, ct)).Allowed
            && hasDeletePermission;

        // "Pode fechar" depende do ESTADO DE DESTINO (só encerrar vale para o
        // solicitante), então informamos quais estados finais ele pode atingir.
        var states = await workflowRepository.GetStatesAsync(ticket.ClientId);
        var closableStateIds = new List<Guid>();
        foreach (var state in states.Where(s => s.IsFinal))
        {
            var closeDecision = await accessPolicy.CanCloseAsync(CurrentUserId, ticket, state.Id, ct);
            // O mesmo shadow aplicado pelo endpoint de workflow-state: se lá o
            // acesso é concedido durante a medição, aqui deve ser também, senão a
            // UI esconderia um botão que o backend aceitaria.
            if (accessPolicy.ApplyShadow(closeDecision, CurrentUserId, id, "Close").Allowed)
                closableStateIds.Add(state.Id);
        }

        // Em shadow mode a UI precisa refletir o que o backend REALMENTE fará,
        // senão esconderia ações ainda permitidas durante a medição.
        var treatAllowed = accessPolicy.ApplyShadow(canTreat, CurrentUserId, id, "Capabilities").Allowed;

        return Ok(new
        {
            canView = true,
            canTreat = treatAllowed,
            canEdit = treatAllowed,
            canAssign = treatAllowed,
            canMerge = treatAllowed,
            // Runbook NÃO segue "tratar": exige a permissão de execução E o
            // departamento habilitado a executar na máquina.
            canExecuteRunbook = accessPolicy.ApplyShadow(
                await accessPolicy.CanExecuteOnMachineAsync(CurrentUserId, ticket, ct),
                CurrentUserId, id, "Runbook").Allowed,
            canSeeInternalNotes = treatAllowed,
            // Excluir segue a política de escopo de leitura, igual ao endpoint DELETE.
            canDelete = canDeleteByPolicy,
            canClose = closableStateIds.Count > 0,
            closableStateIds,
            isRequester,
            // true quando o acesso vem do vínculo com o time (e não de bypass global).
            isDepartmentTeamMember = canTreat.Allowed
                && !canTreat.Reason.Contains("global", StringComparison.OrdinalIgnoreCase),
            shadowMode = accessPolicy.ShadowMode,
            // O motivo descreve o que a POLÍTICA decidiu, mesmo em shadow — é o
            // dado que permite avaliar o impacto da regra antes de ligá-la.
            reason = canTreat.Allowed ? null : canTreat.Reason,
            code = canTreat.Allowed ? null : canTreat.Code,
            // Sinaliza que o acesso foi concedido APENAS pelo modo de observação.
            grantedByShadow = !canTreat.Allowed && treatAllowed
        });
    }

    // ── Departamentos do usuário (para fila "Meu time") ──────────────────

    /// <summary>
    /// Departamentos em que o usuário é membro ativo do time de atendimento.
    /// Alimenta a fila "Meu time" e o filtro de departamento do console — hoje a
    /// UI não tem como saber os vínculos do usuário logado.
    /// </summary>
    [HttpGet("my-departments")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetMyDepartments(CancellationToken ct)
    {
        if (CurrentUserId is not { } userId)
            return Unauthorized(new { message = "Autenticação necessária." });

        var departmentIds = await accessPolicy.GetMemberDepartmentIdsAsync(userId, ct);
        return Ok(new { departmentIds });
    }

    // ── Respostas do questionário do template ────────────────────────────

    [HttpGet("{id:guid}/answers")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAnswers(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        return Ok(await queryService.GetAnswersAsync(id, HttpContext.RequestAborted));
    }

    // ── CSAT ─────────────────────────────────────────────────────────────

    /// <summary>Resumo de satisfação (CSAT) por período, cliente e departamento.</summary>
    [HttpGet("csat/summary")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCsatSummary(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? departmentId = null)
        => (await mediator.Send(new GetTicketCsatSummaryQuery(from, to, clientId, departmentId), HttpContext.RequestAborted)).ToActionResult();

    // ── KPI ──────────────────────────────────────────────────────────────

    [HttpGet("kpi")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetKpi([FromQuery] TicketFilterQuery filter)
    {
        var result = await mediator.Send(new GetTicketKpiQuery(filter));
        return result.ToActionResult();
    }

    private IActionResult BadRequest(IReadOnlyList<Discovery.Core.Cqrs.Error> errors) => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) });
    private IActionResult NotFound(IReadOnlyList<Discovery.Core.Cqrs.Error> errors) => errors[0].Code == "NotFound" ? NotFound() : BadRequest(errors);
}

public record AddWatcherRequest(Guid UserId);

public record CreateRelationRequest(Guid TargetTicketId, TicketRelationType RelationType);

public record ReopenTicketRequest(string? Reason);

public record RateTicketRequest(int Rating, string? Feedback);

public record PresignedUploadRequestDto(string FileName, string ContentType, long SizeBytes);

public record CompleteUploadRequestDto(
    Guid AttachmentId,
    string ObjectKey,
    string FileName,
    string ContentType,
    long SizeBytes,
    string? UploadedBy = null);