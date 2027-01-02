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
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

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
    /// AutorizaÃ§Ã£o por chamado â€” agora delegada Ã  polÃ­tica ÃšNICA
    /// (<see cref="ITicketAccessPolicy"/>). Antes esta lÃ³gica era duplicada aqui
    /// e em <c>TicketAccessGuard</c>, e comparava apenas Cliente/Site: um usuÃ¡rio
    /// com Edit no cliente tratava chamados de QUALQUER departamento.
    ///
    /// As aÃ§Ãµes sÃ£o mapeadas para a decisÃ£o correta em vez de virarem todas
    /// "escopo de ediÃ§Ã£o":
    /// - View/Delete             -> ver o chamado (ACL de cliente/site)
    /// - Edit/Execute            -> TRATAR (membro do time do departamento)
    /// - Close (via workflow)    -> fechar (time ou solicitante do prÃ³prio)
    /// </summary>
    private Task<bool> CanAccessTicketAsync(Guid ticketId, CancellationToken ct)
        => CanAccessTicketAsync(ticketId, ActionType.View, ct);

    private async Task<bool> CanAccessTicketAsync(
        Guid ticketId,
        ActionType action = ActionType.View,
        CancellationToken ct = default)
        => (await ResolveTicketAccessAsync(ticketId, action, ct)).Allowed;

    /// <summary>DecisÃ£o completa (com motivo), usada para responder 403 explicativo.</summary>
    private async Task<TicketAccessDecision> ResolveTicketAccessAsync(
        Guid ticketId,
        ActionType action,
        CancellationToken ct = default,
        Guid? targetStateId = null)
    {
        var ticket = await ticketRepository.GetByIdAsync(ticketId);
        if (ticket is null)
            return TicketAccessDecision.Deny("Chamado nÃ£o encontrado.", "NOT_FOUND");

        var decision = action switch
        {
            // Editar/executar um chamado Ã© "tratar": exige vÃ­nculo com o time.
            ActionType.Edit or ActionType.Execute =>
                await accessPolicy.CanTreatAsync(CurrentUserId, ticket, ct),

            // Excluir Ã© destrutivo e continua exigindo escopo de leitura no chamado;
            // a permissÃ£o de exclusÃ£o jÃ¡ Ã© validada por RequirePermission.
            ActionType.Delete =>
                await accessPolicy.CanViewAsync(CurrentUserId, ticket, ct),

            _ => await accessPolicy.CanViewAsync(CurrentUserId, ticket, ct)
        };

        // Modo de observaÃ§Ã£o: registra a negaÃ§Ã£o e concede, para medir o impacto
        // antes de bloquear. Sem efeito quando o shadow estÃ¡ desligado.
        if (action is ActionType.Edit or ActionType.Execute)
            return accessPolicy.ApplyShadow(decision, CurrentUserId, ticketId, action.ToString());

        return decision;
    }

    private async Task<bool> HasTicketDeletePermissionAsync(Ticket ticket, CancellationToken ct)
    {
        var deleteAccess = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.Delete);
        if (deleteAccess is null) return false;

        var hasDeleteScope = deleteAccess.HasGlobalAccess
            || deleteAccess.AllowedClientIds.Contains(ticket.ClientId)
            || (ticket.SiteId.HasValue && deleteAccess.AllowedSiteIds.Contains(ticket.SiteId.Value));

        return hasDeleteScope && (await ResolveTicketAccessAsync(ticket.Id, ActionType.Delete, ct)).Allowed;
    }

    // â”€â”€ Listagem com paginaÃ§Ã£o cursor â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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
        // Escopo no create: usuÃ¡rio restrito sÃ³ cria para cliente/site permitidos.
        var createAccess = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.Create);
        if (!createAccess.HasGlobalAccess
            && !createAccess.AllowedClientIds.Contains(command.ClientId)
            && !(command.SiteId.HasValue && createAccess.AllowedSiteIds.Contains(command.SiteId.Value)))
        {
            return NotFound();
        }

        // Solicitante = quem estÃ¡ abrindo pela console (o chat/agent nÃ£o tem
        // usuÃ¡rio; nesse caminho fica nulo e a mÃ¡quina vai em AgentId).
        var result = await mediator.Send(
            command with { RequesterUserId = CurrentUserId },
            HttpContext.RequestAborted);

        // Validar o resultado ANTES de ler Value: antes o acesso result.Value!.Id
        // em uma falha de validaÃ§Ã£o lanÃ§ava NullReferenceException e o usuÃ¡rio
        // recebia 500 em vez do 400 com o motivo (campo/validaÃ§Ã£o).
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
        // Aceita "targetStateId" (canÃ´nico) e "workflowStateId" (legado). Sem a
        // resoluÃ§Ã£o, um corpo com a grafia antiga virava 400 de validaÃ§Ã£o em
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

        // FECHAR/ALTERAR ESTADO: a regra Ã© mais restrita que "editar".
        // Quem trata pode mover o chamado; quem apenas ABRIU pode somente
        // encerrÃ¡-lo (transiÃ§Ã£o para estado final) â€” nunca reabrir ou pular etapas.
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
    /// Move o chamado para a lixeira (soft delete). O registro Ã© preservado com
    /// DeletedAt preenchido e deixa de aparecer nas listagens.
    ///
    /// A resposta inclui um AVISO orientando o uso correto: na maioria dos casos o
    /// certo Ã© FECHAR o chamado como indevido (mantendo o histÃ³rico e as mÃ©tricas
    /// do departamento), nÃ£o removÃª-lo da visÃ£o de todos. Excluir deve ser reserva
    /// para engano/spam â€” e Ã© reversÃ­vel via <c>POST {id}/restore</c>.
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
            // OrientaÃ§Ã£o de uso: excluir tira o chamado das listagens e dos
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
    /// Existe porque a exclusÃ£o sempre foi soft (o registro nunca sai do banco),
    /// mas nÃ£o havia caminho de volta: um clique errado tornava o chamado
    /// inalcanÃ§Ã¡vel pela API. Exige a permissÃ£o de exclusÃ£o (Ã© a mesma alÃ§ada) e o
    /// mesmo escopo do chamado.
    /// </summary>
    [HttpPost("{id:guid}/restore")]
    [RequirePermission(ResourceType.Tickets, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Restore(Guid id)
    {
        // O chamado estÃ¡ na lixeira, entÃ£o CanAccessTicketAsync (que usa
        // GetByIdAsync) nÃ£o o encontraria. Valida-se o escopo direto no registro.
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

        // Notas internas: sÃ³ quem TRATA o chamado vÃª (membro do time do
        // departamento, ou acesso global). Antes o critÃ©rio era "pode editar o
        // chamado", que no modelo por cliente/site incluÃ­a colegas de OUTROS
        // departamentos do mesmo cliente â€” as notas internas do time vazavam.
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

        // Autoria sempre vem do token autenticado â€” nunca do payload do cliente.
        var result = await mediator.Send(command with { TicketId = id, UserId = CurrentUserId, UserName = Username }, HttpContext.RequestAborted);
        return result.Match<IActionResult>(success: r => CreatedAtAction(nameof(GetComments), new { id }, r), failure: NotFound);
    }

    /// <summary>
    /// Executa o runbook de uma macro no chamado (M242): cada passo dispara o
    /// script de automaÃ§Ã£o na mÃ¡quina vinculada ao chamado, aguarda a conclusÃ£o
    /// e anexa a evidÃªncia como comentÃ¡rio. Falha de um passo nÃ£o aborta os demais.
    /// </summary>
    [HttpPost("{id:guid}/runbook/execute")]
    [RequirePermission(ResourceType.Tickets, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> ExecuteRunbook(Guid id, [FromBody] ExecuteTicketRunbookCommand command)
    {
        // ExecuÃ§Ã£o em MÃQUINA exige trÃªs coisas: permissÃ£o Tickets:Execute, ser do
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

        // Operator sempre vem do token autenticado â€” nunca do payload do cliente.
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

    // â”€â”€ By Client â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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

    // â”€â”€ Watchers â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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

    // â”€â”€ Automation Links â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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

    // â”€â”€ Knowledge Links â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [HttpGet("{id:guid}/knowledge-links")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetKnowledgeLinks(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new GetTicketKnowledgeLinksQuery(id));
        return result.Match<IActionResult>(
            success: links => Ok(links.Select(l => new
            {
                linkId = l.Id,
                ticketId = l.TicketId,
                articleId = l.ArticleId,
                articleTitle = l.Article?.Title ?? "Artigo indisponível",
                category = l.Article?.Category,
                status = l.Article?.Status,
                linkedBy = l.LinkedBy,
                note = l.Note,
                linkedAt = l.LinkedAt,
                feedbackUseful = l.FeedbackUseful
            }).ToList()),
            failure: errors => BadRequest(errors));
    }

    [HttpPost("{id:guid}/knowledge-links")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateKnowledgeLink(Guid id, [FromBody] TicketKnowledgeLink body)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new CreateTicketKnowledgeLinkCommand(id, body.ArticleId, CurrentUserId, body.Note));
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
    /// SugestÃµes de artigos da KB para o ticket (busca hÃ­brida; sem q usa tÃ­tulo+descriÃ§Ã£o).
    /// Endpoint consumido pelo console web â€” antes nÃ£o existia (404).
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
    /// Feedback (Ãºtil/nÃ£o Ãºtil) em um vÃ­nculo ticketâ†”artigo. Completa a migration
    /// M103 â€” o front chamava este endpoint sem ele existir (404).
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

    // â”€â”€ Relations â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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

    // â”€â”€ Lifecycle: reopen / rating (CSAT) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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

    // â”€â”€ Attachments â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// Lista anexos de um ticket com paginaÃ§Ã£o por cursor.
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
    /// Lista CONSOLIDADA e paginada: repositÃ³rio do chamado + anexos da conversa,
    /// com a origem de cada um. Ã‰ o que a aba Anexos consome (a lista por
    /// pÃ¡gina de comentÃ¡rios omitia anexos de conversas antigas).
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
    /// redireciona para a URL prÃ©-assinada do object storage.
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
            // Streaming same-origin: um <a href> nÃ£o envia Authorization e o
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
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "NÃ£o foi possÃ­vel baixar o arquivo." });
        }
    }

    /// <summary>
    /// Prepara upload direto no object storage (URL prÃ©-assinada). Respeita a
    /// configuraÃ§Ã£o global de anexos de tickets (habilitaÃ§Ã£o, tipos e tamanho).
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
            return BadRequest(new { error = "NÃ£o foi possÃ­vel ler a configuraÃ§Ã£o de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos de tickets estÃ£o desabilitados nas configuraÃ§Ãµes do servidor." });

        if (string.IsNullOrWhiteSpace(req.FileName) || string.IsNullOrWhiteSpace(req.ContentType))
            return BadRequest(new { error = "Nome e tipo do arquivo sÃ£o obrigatÃ³rios." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo nÃ£o permitido: {req.ContentType}." });

        // Anexo do CHAMADO = repositÃ³rio de arquivos grandes (aba Anexos).
        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxLargeFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo invÃ¡lido. MÃ¡ximo permitido: {settings.MaxLargeFileSizeBytes} bytes." });

        var result = await attachmentService.PreparePresignedUploadAsync(
            "Ticket", id, ticket.ClientId, req.FileName, req.ContentType, req.SizeBytes,
            settings.PresignedUploadUrlTtlMinutes, HttpContext.RequestAborted);

        return Ok(result);
    }

    /// <summary>
    /// Finaliza o upload prÃ©-assinado e persiste o anexo do ticket.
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
            return BadRequest(new { error = "NÃ£o foi possÃ­vel ler a configuraÃ§Ã£o de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos de tickets estÃ£o desabilitados nas configuraÃ§Ãµes do servidor." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo nÃ£o permitido: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxLargeFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo invÃ¡lido. MÃ¡ximo permitido: {settings.MaxLargeFileSizeBytes} bytes." });

        try
        {
            // Autor Ã© sempre o usuÃ¡rio autenticado â€” UploadedBy do body Ã© ignorado.
            var attachment = await attachmentService.CompletePresignedUploadAsync(
                req.AttachmentId, "Ticket", id, ticket.ClientId,
                req.FileName, req.ContentType, req.SizeBytes, req.ObjectKey,
                Username, HttpContext.RequestAborted);

            // O limite vale sobre o tamanho REAL no storage (nÃ£o o declarado).
            if (attachment.SizeBytes > settings.MaxLargeFileSizeBytes)
            {
                await attachmentService.DeleteAttachmentAsync(attachment.Id, HttpContext.RequestAborted);
                return StatusCode(StatusCodes.Status413RequestEntityTooLarge, new { error = $"Arquivo excede o tamanho mÃ¡ximo permitido ({settings.MaxLargeFileSizeBytes} bytes)." });
            }

            // Anexo do REPOSITÃ“RIO (arquivo grande): avisa o outro lado. Anexo de
            // comentÃ¡rio nÃ£o passa por aqui â€” ele jÃ¡ faz parte da conversa.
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

    // â”€â”€ Links de Upload Externo (receber arquivos de mÃ¡quinas sem Agent) â”€â”€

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

    [HttpPatch("{id:guid}/upload-links/{linkId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateUploadLink(
        Guid id,
        Guid linkId,
        [FromBody] UpdateUploadLinkRequest request,
        CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var links = await fileLinkService.ListUploadLinksAsync(ticketId: id, ct: ct);
        if (!links.Any(l => l.Id == linkId))
            return NotFound(new { error = "Link não pertence a este chamado." });

        try
        {
            return Ok(await fileLinkService.UpdateUploadLinkAsync(linkId, request, Username, ct));
        }
        catch (FileNotFoundException)
        {
            return NotFound(new { error = "Link não encontrado." });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPatch("{id:guid}/upload-links/{linkId:guid}/disable")]
    [HttpPatch("{id:guid}/upload-links/{linkId:guid}/enable")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SetUploadLinkDisabled(Guid id, Guid linkId, CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var links = await fileLinkService.ListUploadLinksAsync(ticketId: id, ct: ct);
        if (!links.Any(l => l.Id == linkId))
            return NotFound(new { error = "Link não pertence a este chamado." });

        var disabled = Request.Path.Value?.EndsWith("/disable", StringComparison.OrdinalIgnoreCase) == true;
        try
        {
            return Ok(await fileLinkService.SetUploadLinkDisabledAsync(linkId, disabled, Username, ct));
        }
        catch (FileNotFoundException)
        {
            return NotFound(new { error = "Link não encontrado." });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{id:guid}/upload-links/{linkId:guid}/send-email")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SendUploadLinkEmail(
        Guid id,
        Guid linkId,
        [FromBody] SendUploadLinkEmailRequest? request,
        CancellationToken ct)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var links = await fileLinkService.ListUploadLinksAsync(ticketId: id, ct: ct);
        if (!links.Any(l => l.Id == linkId))
            return NotFound(new { error = "Link não pertence a este chamado." });

        try
        {
            var publicBaseUrl = $"{Request.Scheme}://{Request.Host}";
            return Ok(await fileLinkService.SendUploadLinkEmailAsync(
                linkId,
                request?.RecipientEmail,
                Username,
                publicBaseUrl,
                ct));
        }
        catch (FileNotFoundException)
        {
            return NotFound(new { error = "Link não encontrado." });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    // â”€â”€ Anexos de COMENTÃRIO (nÃ­vel conversa) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    //
    // O anexo do chamado (acima) Ã© o REPOSITÃ“RIO de arquivos grandes. O anexo
    // de comentÃ¡rio faz parte da CONVERSA: pequeno (10 MB por padrÃ£o),
    // imagens/PDF, com miniatura. As duas famÃ­lias usam a mesma tabela
    // attachments e se distinguem por EntityType ("TicketComment" x "Ticket"),
    // e os limites de cada nÃ­vel vÃªm de configuraÃ§Ãµes separadas.

    /// <summary>Resolve o comentÃ¡rio garantindo que ele pertence a ESTE chamado.</summary>
    private async Task<TicketCommentDto?> ResolveCommentAsync(Guid ticketId, Guid commentId)
    {
        var result = await mediator.Send(
            new GetTicketCommentQuery(ticketId, commentId), HttpContext.RequestAborted);
        return result.IsSuccess ? result.Value : null;
    }

    /// <summary>ConfiguraÃ§Ã£o do nÃ­vel comentÃ¡rio (tamanho/tipos permitidos).</summary>
    private async Task<TicketAttachmentSettings?> ResolveCommentSettingsAsync()
    {
        var result = await mediator.Send(
            new GetCommentAttachmentSettingsQuery(), HttpContext.RequestAborted);
        return result.IsSuccess ? result.Value : null;
    }

    /// <summary>Prepara upload direto no storage para um anexo de comentÃ¡rio.</summary>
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
            return BadRequest(new { error = "NÃ£o foi possÃ­vel ler a configuraÃ§Ã£o de anexos de comentÃ¡rio." });

        if (req is null || string.IsNullOrWhiteSpace(req.FileName) || string.IsNullOrWhiteSpace(req.ContentType))
            return BadRequest(new { error = "Nome e tipo do arquivo sÃ£o obrigatÃ³rios." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo nÃ£o permitido em comentÃ¡rios: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxFileSizeBytes)
            return BadRequest(new { error = $"Anexo de comentÃ¡rio excede o limite de {settings.MaxFileSizeBytes} bytes." });

        var result = await attachmentService.PreparePresignedUploadAsync(
            CommentEntityType, commentId, ticket.ClientId, req.FileName, req.ContentType,
            req.SizeBytes, settings.PresignedUploadUrlTtlMinutes, ct);

        return Ok(result);
    }

    /// <summary>Finaliza o upload prÃ©-assinado e persiste o anexo do comentÃ¡rio.</summary>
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
            return BadRequest(new { error = "NÃ£o foi possÃ­vel ler a configuraÃ§Ã£o de anexos de comentÃ¡rio." });

        if (req is null || !settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo nÃ£o permitido em comentÃ¡rios: {req?.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxFileSizeBytes)
            return BadRequest(new { error = $"Anexo de comentÃ¡rio excede o limite de {settings.MaxFileSizeBytes} bytes." });

        try
        {
            // Autor sempre o usuÃ¡rio autenticado â€” nunca o body.
            var attachment = await attachmentService.CompletePresignedUploadAsync(
                req.AttachmentId, CommentEntityType, commentId, ticket.ClientId,
                req.FileName, req.ContentType, req.SizeBytes, req.ObjectKey, Username, ct);

            // O limite vale sobre o tamanho REAL no storage (nÃ£o o declarado).
            if (attachment.SizeBytes > settings.MaxFileSizeBytes)
            {
                await attachmentService.DeleteAttachmentAsync(attachment.Id, ct);
                return StatusCode(StatusCodes.Status413RequestEntityTooLarge,
                    new { error = $"Arquivo excede o limite de anexo de comentÃ¡rio ({settings.MaxFileSizeBytes} bytes)." });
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

    /// <summary>Baixa um anexo de comentÃ¡rio (stream same-origin autenticado).</summary>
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
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "NÃ£o foi possÃ­vel baixar o arquivo." });
        }
    }

    /// <summary>
    /// Exclui (soft delete) um comentÃ¡rio. O comentÃ¡rio continua legÃ­vel e
    /// marcado como excluÃ­do; os anexos da conversa saem da listagem junto.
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

    /// <summary>EntityType dos anexos de comentÃ¡rio na tabela attachments.</summary>
    private const string CommentEntityType = "TicketComment";

    /// <summary>
    /// Notifica o AGENT do chamado que o repositÃ³rio ganhou um arquivo. O
    /// arquivo NÃƒO vai no payload (sÃ³ metadado + deep link): o objetivo Ã© o
    /// badge/toast, nÃ£o trafegar o binÃ¡rio de volta.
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
            // NotificaÃ§Ã£o Ã© best-effort: o upload jÃ¡ estÃ¡ persistido e nÃ£o pode
            // falhar (nem devolver erro) por causa do aviso.
            logger.LogWarning(ex, "Falha ao notificar anexo do chamado {TicketId}", ticket.Id);
        }
    }

    // â”€â”€ Audit Timeline â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [HttpGet("{id:guid}/audit/timeline")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAuditTimeline(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        var result = await mediator.Send(new GetTicketAuditTimelineQuery(id));
        return result.ToActionResult();
    }

    // â”€â”€ SLA Details â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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
        // Chamado encerrado: o SLA Ã© congelado no ClosedAt (nÃ£o conta mais tempo).
        var slaFrozen = ticket.ClosedAt.HasValue;
        var warningLevel = slaPercent >= 90 ? "critical" : slaPercent >= 75 ? "high" : slaPercent >= 50 ? "medium" : "low";

        // Contrato plano consumido pelo console (tipo SlaDetails): antes o endpoint
        // devolvia sÃ³ { resolution, firstResponse }, entÃ£o o painel de SLA do
        // detalhe do chamado nunca exibia percentual/expiraÃ§Ã£o (campos undefined).
        return Ok(new
        {
            ticketId = id,
            slaExpiresAt = ticket?.SlaExpiresAt,
            effectiveSlaExpiresAt = ticket is null ? null : slaService.GetEffectiveSlaExpiry(ticket),
            hoursRemaining = (double)slaHours,
            percentUsed = slaPercent,
            breached = slaBreached,
            status = slaBreached ? "SLA violado" : slaFrozen ? "SLA encerrado" : onHold ? "SLA em pausa" : "SLA ativo",
            message = ticket?.SlaExpiresAt is null ? "SLA nÃ£o configurado para este chamado." : null,
            onHold,
            slaFrozen,
            closedAt = ticket?.ClosedAt,
            slaHoldStartedAt = ticket?.SlaHoldStartedAt,
            slaPausedSeconds = ticket?.SlaPausedSeconds ?? 0,
            warningLevel,
            firstResponseSla = new
            {
                slaFirstResponseExpiresAt = ticket?.SlaFirstResponseExpiresAt,
                // Aditivo: expiraÃ§Ã£o efetiva do FRT jÃ¡ com a pausa de SLA somada.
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

    // â”€â”€ Custom Fields â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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

        // Aceita tanto o formato { "value": ... } quanto o valor cru (string, nÃºmero, etc.)
        // enviado diretamente como corpo JSON. TryGetProperty sÃ³ Ã© seguro em objetos.
        var valueJson = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("value", out var prop)
            ? prop.GetRawText()
            : body.GetRawText();
        var result = await customFieldService.UpsertValueAsync(new UpsertCustomFieldValueInput(definitionId, CustomFieldScopeType.Ticket, id, valueJson, Username), HttpContext.RequestAborted);
        return Ok(result);
    }

    // â”€â”€ Busca por resposta do questionÃ¡rio â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// Busca chamados pela resposta do questionÃ¡rio. Usa embeddings (pgvector)
    /// quando habilitado e degrada para correspondÃªncia por texto.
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

    // â”€â”€ Capacidades do ator sobre ESTE chamado â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// Informa o que o usuÃ¡rio autenticado pode fazer NESTE chamado.
    ///
    /// Existe para o console nÃ£o REIMPLEMENTAR a regra de autorizaÃ§Ã£o no cliente:
    /// a UI sÃ³ esconde/desabilita o que o backend jÃ¡ negaria, e a decisÃ£o continua
    /// tendo uma Ãºnica fonte de verdade. Sem isso, qualquer divergÃªncia entre
    /// frontend e backend vira botÃ£o que dÃ¡ erro (ou pior, botÃ£o que aparece e
    /// nÃ£o deveria).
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

        // Cada flag reflete o caminho de execuÃ§Ã£o REAL, nÃ£o uma suposiÃ§Ã£o de que
        // "tratar" implica todas as aÃ§Ãµes. Sem isso a UI esconderia (ou mostraria)
        // botÃµes que divergem do que o endpoint correspondente aceita:
        // - Delete passa por ResolveTicketAccessAsync(Delete) => escopo de LEITURA.
        // - Editar/atribuir/merge/runbook passam por CanTreat.
        var deleteAccess = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.Delete);
        var hasDeletePermission = deleteAccess.HasGlobalAccess
            || deleteAccess.AllowedClientIds.Contains(ticket.ClientId)
            || (ticket.SiteId.HasValue && deleteAccess.AllowedSiteIds.Contains(ticket.SiteId.Value));
        var canDeleteByPolicy = (await ResolveTicketAccessAsync(id, ActionType.Delete, ct)).Allowed
            && hasDeletePermission;

        // "Pode fechar" depende do ESTADO DE DESTINO (sÃ³ encerrar vale para o
        // solicitante), entÃ£o informamos quais estados finais ele pode atingir.
        var states = await workflowRepository.GetStatesAsync(ticket.ClientId);
        var closableStateIds = new List<Guid>();
        foreach (var state in states.Where(s => s.IsFinal))
        {
            var closeDecision = await accessPolicy.CanCloseAsync(CurrentUserId, ticket, state.Id, ct);
            // O mesmo shadow aplicado pelo endpoint de workflow-state: se lÃ¡ o
            // acesso Ã© concedido durante a mediÃ§Ã£o, aqui deve ser tambÃ©m, senÃ£o a
            // UI esconderia um botÃ£o que o backend aceitaria.
            if (accessPolicy.ApplyShadow(closeDecision, CurrentUserId, id, "Close").Allowed)
                closableStateIds.Add(state.Id);
        }

        // Em shadow mode a UI precisa refletir o que o backend REALMENTE farÃ¡,
        // senÃ£o esconderia aÃ§Ãµes ainda permitidas durante a mediÃ§Ã£o.
        var treatAllowed = accessPolicy.ApplyShadow(canTreat, CurrentUserId, id, "Capabilities").Allowed;

        return Ok(new
        {
            canView = true,
            canTreat = treatAllowed,
            canEdit = treatAllowed,
            canAssign = treatAllowed,
            canMerge = treatAllowed,
            // Runbook NÃƒO segue "tratar": exige a permissÃ£o de execuÃ§Ã£o E o
            // departamento habilitado a executar na mÃ¡quina.
            canExecuteRunbook = accessPolicy.ApplyShadow(
                await accessPolicy.CanExecuteOnMachineAsync(CurrentUserId, ticket, ct),
                CurrentUserId, id, "Runbook").Allowed,
            canSeeInternalNotes = treatAllowed,
            // Excluir segue a polÃ­tica de escopo de leitura, igual ao endpoint DELETE.
            canDelete = canDeleteByPolicy,
            canClose = closableStateIds.Count > 0,
            closableStateIds,
            isRequester,
            // true quando o acesso vem do vÃ­nculo com o time (e nÃ£o de bypass global).
            isDepartmentTeamMember = canTreat.Allowed
                && !canTreat.Reason.Contains("global", StringComparison.OrdinalIgnoreCase),
            shadowMode = accessPolicy.ShadowMode,
            // O motivo descreve o que a POLÃTICA decidiu, mesmo em shadow â€” Ã© o
            // dado que permite avaliar o impacto da regra antes de ligÃ¡-la.
            reason = canTreat.Allowed ? null : canTreat.Reason,
            code = canTreat.Allowed ? null : canTreat.Code,
            // Sinaliza que o acesso foi concedido APENAS pelo modo de observaÃ§Ã£o.
            grantedByShadow = !canTreat.Allowed && treatAllowed
        });
    }

    // â”€â”€ Departamentos do usuÃ¡rio (para fila "Meu time") â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// Departamentos em que o usuÃ¡rio Ã© membro ativo do time de atendimento.
    /// Alimenta a fila "Meu time" e o filtro de departamento do console â€” hoje a
    /// UI nÃ£o tem como saber os vÃ­nculos do usuÃ¡rio logado.
    /// </summary>
    [HttpGet("my-departments")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetMyDepartments(CancellationToken ct)
    {
        if (CurrentUserId is not { } userId)
            return Unauthorized(new { message = "AutenticaÃ§Ã£o necessÃ¡ria." });

        var departmentIds = await accessPolicy.GetMemberDepartmentIdsAsync(userId, ct);
        return Ok(new { departmentIds });
    }

    // â”€â”€ Respostas do questionÃ¡rio do template â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [HttpGet("{id:guid}/answers")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAnswers(Guid id)
    {
        if (!await CanAccessTicketAsync(id, HttpContext.RequestAborted))
            return NotFound();
        return Ok(await queryService.GetAnswersAsync(id, HttpContext.RequestAborted));
    }

    // â”€â”€ CSAT â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>Resumo de satisfaÃ§Ã£o (CSAT) por perÃ­odo, cliente e departamento.</summary>
    [HttpGet("csat/summary")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCsatSummary(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? departmentId = null)
        => (await mediator.Send(new GetTicketCsatSummaryQuery(from, to, clientId, departmentId), HttpContext.RequestAborted)).ToActionResult();

    // â”€â”€ Remote Sessions vinculados ao chamado â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [HttpGet("{id:guid}/remote-sessions")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListRemoteSessions(
        Guid id,
        [FromServices] DiscoveryDbContext db,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        var sessions = await (
            from s in db.RemoteSessions.AsNoTracking()
            where s.TicketId == id
            join u in db.Users.AsNoTracking() on s.UserId equals u.Id into userJoin
            from u in userJoin.DefaultIfEmpty()
            orderby s.StartedAt descending
            select new
            {
                id = s.Id,
                ticketId = s.TicketId,
                agentId = s.AgentId,
                startedBy = u != null
                    ? (!string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login)
                    : s.UserId.ToString(),
                startedAt = s.StartedAt,
                endedAt = s.ClosedAt,
                status = s.Status,
                durationSeconds = s.DurationSeconds,
                note = s.Note
            })
            .Take(50)
            .ToListAsync(ct);

        return Ok(sessions);
    }

    [HttpPost("{id:guid}/remote-sessions")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> StartRemoteSession(
        Guid id,
        [FromBody] StartTicketRemoteSessionRequestDto body,
        [FromServices] DiscoveryDbContext db,
        [FromServices] IActivityLogService activityLog,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var agentId = body.AgentId ?? ticket.AgentId;
        if (!agentId.HasValue || agentId.Value == Guid.Empty)
            return BadRequest(new { error = "Chamado sem mÃ¡quina (agent) vinculada." });

        var agent = await (
            from a in db.Agents.AsNoTracking()
            join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
            where a.Id == agentId.Value
            select new { a.Id, a.SiteId, s.ClientId })
            .FirstOrDefaultAsync(ct);
        if (agent is null)
            return NotFound(new { error = "Agent nÃ£o encontrado." });
        if (agent.ClientId != ticket.ClientId)
            return Forbid();

        var now = DateTime.UtcNow;
        var session = new RemoteSession
        {
            Id = Guid.NewGuid(),
            TicketId = id,
            AgentId = agent.Id,
            UserId = CurrentUserId ?? Guid.Empty,
            TenantId = ticket.ClientId,
            SiteId = ticket.SiteId ?? agent.SiteId,
            Kind = RemoteSessionKind.Screen,
            Status = "active",
            StartedAt = now,
            ExpiresAt = now.AddHours(2),
            LastActivityAt = now,
            Note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim()
        };

        db.RemoteSessions.Add(session);
        await db.SaveChangesAsync(ct);

        await activityLog.LogActivityAsync(
            id,
            TicketActivityType.Commented,
            CurrentUserId,
            null,
            session.Id.ToString(),
            $"SessÃ£o remota iniciada por {Username}");

        return Ok(new
        {
            id = session.Id,
            ticketId = session.TicketId,
            agentId = session.AgentId,
            startedBy = Username,
            startedAt = session.StartedAt,
            endedAt = session.ClosedAt,
            status = session.Status,
            note = session.Note
        });
    }

    [HttpPatch("{id:guid}/remote-sessions/{sessionId:guid}/end")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> EndRemoteSession(
        Guid id,
        Guid sessionId,
        [FromBody] EndTicketRemoteSessionRequestDto? body,
        [FromServices] DiscoveryDbContext db,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var session = await db.RemoteSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.TicketId == id, ct);
        if (session is null)
            return NotFound();

        if (!session.ClosedAt.HasValue)
        {
            var now = DateTime.UtcNow;
            session.ClosedAt = now;
            session.Status = "closed";
            session.DurationSeconds = (int)Math.Max(0, (now - session.StartedAt).TotalSeconds);
            if (!string.IsNullOrWhiteSpace(body?.Note))
                session.Note = body.Note.Trim();
            await db.SaveChangesAsync(ct);
        }

        var startedByName = await db.Users.AsNoTracking()
            .Where(u => u.Id == session.UserId)
            .Select(u => !string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login)
            .FirstOrDefaultAsync(ct);

        return Ok(new
        {
            id = session.Id,
            ticketId = session.TicketId,
            agentId = session.AgentId,
            startedBy = startedByName ?? session.UserId.ToString(),
            startedAt = session.StartedAt,
            endedAt = session.ClosedAt,
            status = session.Status,
            durationSeconds = session.DurationSeconds,
            note = session.Note
        });
    }

    // â”€â”€ PresenÃ§a / Collision Detection no detalhe do chamado â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [HttpPost("{id:guid}/presence")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> TouchPresence(
        Guid id,
        [FromQuery] string? clientId,
        [FromServices] ITicketChatPresenceService presenceService,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        if (CurrentUserId.HasValue)
            await presenceService.TouchTicketViewAsync(CurrentUserId.Value, Username, id, clientId, ct);

        var viewers = await presenceService.GetTicketViewersAsync(id, CurrentUserId, ct);
        return Ok(new { viewers, ttlSeconds = presenceService.TtlSeconds });
    }

    [HttpDelete("{id:guid}/presence")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ClearPresence(
        Guid id,
        [FromQuery] string? clientId,
        [FromServices] ITicketChatPresenceService presenceService,
        CancellationToken ct = default)
    {
        if (CurrentUserId.HasValue)
            await presenceService.ClearTicketViewAsync(CurrentUserId.Value, id, clientId, ct);

        return NoContent();
    }

    [HttpGet("{id:guid}/presence")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetPresence(
        Guid id,
        [FromServices] ITicketChatPresenceService presenceService,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        var viewers = await presenceService.GetTicketViewersAsync(id, CurrentUserId, ct);
        return Ok(new { viewers, ttlSeconds = presenceService.TtlSeconds });
    }

    // â”€â”€ Worklogs (Registro de Tempo e Faturamento) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [HttpGet("{id:guid}/worklogs")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListWorklogs(
        Guid id,
        [FromServices] DiscoveryDbContext db,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        var items = await (
            from w in db.TicketWorklogs.AsNoTracking()
            where w.TicketId == id
            join u in db.Users.AsNoTracking() on w.UserId equals u.Id into userJoin
            from u in userJoin.DefaultIfEmpty()
            orderby w.WorkDate descending, w.CreatedAt descending
            select new
            {
                id = w.Id,
                ticketId = w.TicketId,
                userId = w.UserId,
                userName = u != null
                    ? (!string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login)
                    : w.UserId.ToString(),
                minutes = w.Minutes,
                description = w.Description,
                isBillable = w.IsBillable,
                rateType = w.RateType,
                worklogClosingId = w.WorklogClosingId,
                workDate = w.WorkDate,
                createdAt = w.CreatedAt
            })
            .ToListAsync(ct);

        var totalMinutes = items.Sum(i => i.minutes);
        var billableMinutes = items.Where(i => i.isBillable).Sum(i => i.minutes);
        return Ok(new
        {
            items,
            totalMinutes,
            billableMinutes,
            nonBillableMinutes = totalMinutes - billableMinutes
        });
    }

    [HttpPost("{id:guid}/worklogs")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateWorklog(
        Guid id,
        [FromBody] CreateTicketWorklogRequestDto body,
        [FromServices] DiscoveryDbContext db,
        [FromServices] IActivityLogService activityLog,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        if (!CurrentUserId.HasValue || CurrentUserId.Value == Guid.Empty)
            return Unauthorized();

        if (body.Minutes is < 1 or > 14400)
            return BadRequest(new { error = "Informe uma duraÃ§Ã£o entre 1 e 14.400 minutos." });

        var rateType = string.IsNullOrWhiteSpace(body.RateType) ? WorklogRateTypes.Normal : body.RateType.Trim();
        if (rateType is not (WorklogRateTypes.Normal or WorklogRateTypes.AfterHours or WorklogRateTypes.Emergency))
            return BadRequest(new { error = "RateType inválido. Use Normal, AfterHours ou Emergency." });

        var now = DateTime.UtcNow;
        var worklog = new TicketWorklog
        {
            Id = Guid.NewGuid(),
            TicketId = id,
            UserId = CurrentUserId.Value,
            Minutes = body.Minutes,
            Description = string.IsNullOrWhiteSpace(body.Description) ? null : body.Description.Trim(),
            IsBillable = body.IsBillable,
            RateType = rateType,
            WorkDate = body.WorkDate?.ToUniversalTime() ?? now,
            CreatedAt = now
        };

        db.TicketWorklogs.Add(worklog);
        await db.SaveChangesAsync(ct);

        var billLabel = worklog.IsBillable ? "faturÃ¡vel" : "nÃ£o faturÃ¡vel";
        await activityLog.LogActivityAsync(
            id,
            TicketActivityType.Commented,
            CurrentUserId,
            null,
            $"{worklog.Minutes}m",
            $"Tempo registrado por {Username}: {worklog.Minutes} min ({billLabel})");

        return Ok(new
        {
            id = worklog.Id,
            ticketId = worklog.TicketId,
            userId = worklog.UserId,
            userName = Username,
            minutes = worklog.Minutes,
            description = worklog.Description,
            isBillable = worklog.IsBillable,
            rateType = worklog.RateType,
            worklogClosingId = worklog.WorklogClosingId,
            workDate = worklog.WorkDate,
            createdAt = worklog.CreatedAt
        });
    }

    [HttpDelete("{id:guid}/worklogs/{worklogId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteWorklog(
        Guid id,
        Guid worklogId,
        [FromServices] DiscoveryDbContext db,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var worklog = await db.TicketWorklogs
            .FirstOrDefaultAsync(w => w.Id == worklogId && w.TicketId == id, ct);
        if (worklog is null)
            return NotFound();

        if (worklog.WorklogClosingId.HasValue)
            return Conflict(new { error = "Worklog pertence a uma competência fechada e não pode ser excluído.", closingId = worklog.WorklogClosingId });

        if (worklog.UserId != CurrentUserId && !await CanAccessTicketAsync(id, ActionType.Delete, ct))
            return Forbid();

        db.TicketWorklogs.Remove(worklog);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPatch("{id:guid}/worklogs/{worklogId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateWorklog(
        Guid id,
        Guid worklogId,
        [FromBody] UpdateTicketWorklogRequestDto body,
        [FromServices] DiscoveryDbContext db,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var worklog = await db.TicketWorklogs
            .FirstOrDefaultAsync(w => w.Id == worklogId && w.TicketId == id, ct);
        if (worklog is null)
            return NotFound();

        if (worklog.WorklogClosingId.HasValue)
            return Conflict(new { error = "Worklog pertence a uma competência fechada e não pode ser alterado.", closingId = worklog.WorklogClosingId });

        if (worklog.UserId != CurrentUserId && !await CanAccessTicketAsync(id, ActionType.Delete, ct))
            return Forbid();

        if (body.Minutes.HasValue)
        {
            if (body.Minutes.Value is < 1 or > 14400)
                return BadRequest(new { error = "Informe uma duração entre 1 e 14.400 minutos." });
            worklog.Minutes = body.Minutes.Value;
        }
        if (body.Description is not null)
            worklog.Description = string.IsNullOrWhiteSpace(body.Description) ? null : body.Description.Trim();
        if (body.IsBillable.HasValue)
            worklog.IsBillable = body.IsBillable.Value;
        if (!string.IsNullOrWhiteSpace(body.RateType))
        {
            var rt = body.RateType.Trim();
            if (rt is not (WorklogRateTypes.Normal or WorklogRateTypes.AfterHours or WorklogRateTypes.Emergency))
                return BadRequest(new { error = "RateType inválido. Use Normal, AfterHours ou Emergency." });
            worklog.RateType = rt;
        }
        if (body.WorkDate.HasValue)
            worklog.WorkDate = body.WorkDate.Value.ToUniversalTime();

        worklog.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var userName = await db.Users.AsNoTracking()
            .Where(u => u.Id == worklog.UserId)
            .Select(u => !string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login)
            .FirstOrDefaultAsync(ct);

        return Ok(new
        {
            id = worklog.Id,
            ticketId = worklog.TicketId,
            userId = worklog.UserId,
            userName = userName ?? worklog.UserId.ToString(),
            minutes = worklog.Minutes,
            description = worklog.Description,
            isBillable = worklog.IsBillable,
            rateType = worklog.RateType,
            worklogClosingId = worklog.WorklogClosingId,
            workDate = worklog.WorkDate,
            createdAt = worklog.CreatedAt
        });
    }

    [HttpGet("worklogs/report")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetWorklogsReport(
        [FromServices] DiscoveryDbContext db,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] Guid? clientId = null,
        [FromQuery] bool billableOnly = false,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.View);
        if (access is null)
            return Forbid();

        if (!access.HasGlobalAccess && clientId.HasValue && !access.AllowedClientIds.Contains(clientId.Value))
        {
            return Ok(new
            {
                totalMinutes = 0,
                billableMinutes = 0,
                nonBillableMinutes = 0,
                totalCount = 0,
                truncated = false,
                byClient = Array.Empty<object>(),
                items = Array.Empty<object>()
            });
        }

        var query =
            from w in db.TicketWorklogs.AsNoTracking()
            join t in db.Tickets.AsNoTracking() on w.TicketId equals t.Id
            join c in db.Clients.AsNoTracking() on t.ClientId equals c.Id into clientJoin
            from c in clientJoin.DefaultIfEmpty()
            join u in db.Users.AsNoTracking() on w.UserId equals u.Id into userJoin
            from u in userJoin.DefaultIfEmpty()
            where t.DeletedAt == null
            select new { w, t, c, u };

        if (!access.HasGlobalAccess)
        {
            var allowedClients = access.AllowedClientIds;
            var allowedSites = access.AllowedSiteIds;
            query = query.Where(x =>
                allowedClients.Contains(x.t.ClientId) ||
                (x.t.SiteId.HasValue && allowedSites.Contains(x.t.SiteId.Value)));
        }

        if (clientId.HasValue)
            query = query.Where(x => x.t.ClientId == clientId.Value);
        if (billableOnly)
            query = query.Where(x => x.w.IsBillable);
        if (from.HasValue)
        {
            var fromUtc = from.Value.TimeOfDay == TimeSpan.Zero
                ? DateTime.SpecifyKind(from.Value.Date, DateTimeKind.Utc)
                : from.Value.ToUniversalTime();
            query = query.Where(x => x.w.WorkDate >= fromUtc);
        }
        if (to.HasValue)
        {
            var toUtc = to.Value.TimeOfDay == TimeSpan.Zero
                ? DateTime.SpecifyKind(to.Value.Date.AddDays(1), DateTimeKind.Utc)
                : to.Value.ToUniversalTime();
            query = query.Where(x => x.w.WorkDate < toUtc);
        }

        // Agregações em SQL ANTES do .Take(1000) para não truncar totais nem agrupamento por cliente.
        var byClient = await query
            .GroupBy(x => new { x.t.ClientId, ClientName = x.c != null ? x.c.Name : "Cliente" })
            .Select(g => new
            {
                clientId = g.Key.ClientId,
                clientName = g.Key.ClientName,
                entriesCount = g.Count(),
                totalMinutes = g.Sum(x => x.w.Minutes),
                billableMinutes = g.Sum(x => x.w.IsBillable ? x.w.Minutes : 0),
                nonBillableMinutes = g.Sum(x => !x.w.IsBillable ? x.w.Minutes : 0)
            })
            .OrderByDescending(c => c.totalMinutes)
            .ToListAsync(ct);

        var totalCount = byClient.Sum(c => c.entriesCount);
        var totalMinutes = byClient.Sum(c => c.totalMinutes);
        var billableMinutes = byClient.Sum(c => c.billableMinutes);
        var nonBillableMinutes = byClient.Sum(c => c.nonBillableMinutes);

        var items = await query
            .OrderByDescending(x => x.w.WorkDate)
            .ThenByDescending(x => x.w.CreatedAt)
            .Take(1000)
            .Select(x => new
            {
                id = x.w.Id,
                ticketId = x.t.Id,
                ticketTitle = x.t.Title,
                clientId = x.t.ClientId,
                clientName = x.c != null ? x.c.Name : "Cliente",
                userName = x.u != null
                    ? (!string.IsNullOrWhiteSpace(x.u.FullName) ? x.u.FullName : x.u.Login)
                    : x.w.UserId.ToString(),
                minutes = x.w.Minutes,
                description = x.w.Description,
                isBillable = x.w.IsBillable,
                workDate = x.w.WorkDate
            })
            .ToListAsync(ct);

        return Ok(new
        {
            totalMinutes,
            billableMinutes,
            nonBillableMinutes,
            totalCount,
            truncated = totalCount > items.Count,
            byClient,
            items
        });
    }

    // â”€â”€ Sub-chamados (Pai / Filho com Progresso) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [HttpGet("{id:guid}/subtasks")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListSubtasks(
        Guid id,
        [FromServices] DiscoveryDbContext db,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        var relations = await db.TicketRelations
            .AsNoTracking()
            .Where(r =>
                (r.SourceTicketId == id && (r.RelationTypeValue == (int)TicketRelationType.ParentOf || r.RelationTypeValue == (int)TicketRelationType.ChildOf)) ||
                (r.TargetTicketId == id && (r.RelationTypeValue == (int)TicketRelationType.ParentOf || r.RelationTypeValue == (int)TicketRelationType.ChildOf)))
            .ToListAsync(ct);

        var childIds = relations
            .Where(r =>
                (r.SourceTicketId == id && r.RelationTypeValue == (int)TicketRelationType.ParentOf) ||
                (r.TargetTicketId == id && r.RelationTypeValue == (int)TicketRelationType.ChildOf))
            .Select(r => r.SourceTicketId == id ? r.TargetTicketId : r.SourceTicketId)
            .Distinct()
            .ToList();

        var parentId = relations
            .Where(r =>
                (r.SourceTicketId == id && r.RelationTypeValue == (int)TicketRelationType.ChildOf) ||
                (r.TargetTicketId == id && r.RelationTypeValue == (int)TicketRelationType.ParentOf))
            .Select(r => r.SourceTicketId == id ? r.TargetTicketId : r.SourceTicketId)
            .FirstOrDefault();

        object? parentDto = null;
        if (parentId != Guid.Empty)
        {
            parentDto = await db.Tickets.AsNoTracking()
                .Where(t => t.Id == parentId)
                .Select(t => new { id = t.Id, title = t.Title, closedAt = t.ClosedAt })
                .FirstOrDefaultAsync(ct);
        }

        var items = childIds.Count == 0
            ? []
            : await (
                from t in db.Tickets.AsNoTracking()
                where childIds.Contains(t.Id)
                join s in db.WorkflowStates.AsNoTracking() on t.WorkflowStateId equals s.Id into stateJoin
                from s in stateJoin.DefaultIfEmpty()
                join u in db.Users.AsNoTracking() on t.AssignedToUserId equals u.Id into userJoin
                from u in userJoin.DefaultIfEmpty()
                orderby t.CreatedAt
                select new
                {
                    id = t.Id,
                    title = t.Title,
                    priority = t.Priority.ToString(),
                    workflowStateName = s != null ? s.Name : null,
                    workflowStateColor = s != null ? s.Color : null,
                    isCompleted = t.ClosedAt != null || (s != null && s.IsFinal),
                    assignedToName = u != null ? (!string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login) : null,
                    createdAt = t.CreatedAt,
                    closedAt = t.ClosedAt
                })
                .ToListAsync(ct);

        var total = items.Count;
        var completed = items.Count(i => i.isCompleted);
        var progressPercent = total == 0 ? 0 : (int)Math.Round(completed * 100.0 / total);

        return Ok(new
        {
            parent = parentDto,
            total,
            completed,
            open = total - completed,
            progressPercent,
            items
        });
    }

    [HttpPost("{id:guid}/subtasks")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateSubtask(
        Guid id,
        [FromBody] CreateTicketSubtaskRequestDto body,
        [FromServices] ITicketCommandService ticketCommandService,
        [FromServices] ITicketRelationRepository relationRepository,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var title = body.Title?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200)
            return BadRequest(new { error = "Informe um tÃ­tulo vÃ¡lido (1 a 200 caracteres)." });

        var parent = await ticketRepository.GetByIdAsync(id);
        if (parent is null)
            return NotFound();

        var priority = body.Priority.HasValue && Enum.IsDefined(typeof(TicketPriority), body.Priority.Value)
            ? (TicketPriority)body.Priority.Value
            : parent.Priority;

        var child = await ticketCommandService.CreateTicketAsync(
            title: title,
            description: string.IsNullOrWhiteSpace(body.Description)
                ? $"Sub-chamado de #{parent.Id.ToString()[..8]} ({parent.Title})."
                : body.Description.Trim(),
            priority: priority,
            clientId: parent.ClientId,
            siteId: parent.SiteId,
            agentId: parent.AgentId,
            departmentId: parent.DepartmentId,
            workflowProfileId: parent.WorkflowProfileId,
            assignedToUserId: body.AssignedToUserId ?? parent.AssignedToUserId,
            category: parent.Category,
            ct: ct,
            requesterUserId: parent.RequesterUserId);

        await relationRepository.AddAsync(new TicketRelation
        {
            Id = Guid.NewGuid(),
            SourceTicketId = parent.Id,
            TargetTicketId = child.Id,
            RelationTypeValue = (int)TicketRelationType.ParentOf,
            CreatedBy = Username,
            CreatedAt = DateTime.UtcNow
        }, ct);

        return Ok(new
        {
            id = child.Id,
            title = child.Title,
            priority = child.Priority.ToString(),
            createdAt = child.CreatedAt
        });
    }

    // ── Aprovações ───────────────────────────────────────────────────────

    [HttpGet("approvers")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> ListApprovers(
        [FromServices] DiscoveryDbContext db,
        [FromQuery] Guid? ticketId = null,
        [FromQuery] string? search = null,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        Ticket? ticket = null;
        if (ticketId.HasValue)
        {
            if (!await CanAccessTicketAsync(ticketId.Value, ActionType.Edit, ct))
                return NotFound();

            ticket = await ticketRepository.GetByIdAsync(ticketId.Value);
            if (ticket is null)
                return NotFound();
        }

        var effectiveLimit = Math.Clamp(limit, 1, 200);
        var query = db.Users.AsNoTracking().Where(u => u.IsActive);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(u =>
                (!string.IsNullOrEmpty(u.FullName) && u.FullName.ToLower().Contains(term)) ||
                u.Login.ToLower().Contains(term));
        }

        var candidates = await query
            .OrderBy(u => u.FullName != null && u.FullName != "" ? u.FullName : u.Login)
            .Take(ticket is null ? effectiveLimit : Math.Min(effectiveLimit * 3, 500))
            .Select(u => new
            {
                id = u.Id,
                fullName = u.FullName,
                login = u.Login,
                isActive = u.IsActive
            })
            .ToListAsync(ct);

        if (ticket is null)
            return Ok(candidates);

        var eligible = new List<object>(Math.Min(candidates.Count, effectiveLimit));
        foreach (var candidate in candidates)
        {
            var decision = await accessPolicy.CanViewAsync(candidate.id, ticket, ct);
            if (decision.Allowed)
            {
                eligible.Add(candidate);
                if (eligible.Count >= effectiveLimit)
                    break;
            }
        }

        return Ok(eligible);
    }

    [HttpGet("{id:guid}/approvals")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListApprovals(
        Guid id,
        [FromServices] DiscoveryDbContext db,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        var ticket = await db.Tickets.AsNoTracking()
            .Where(t => t.Id == id)
            .Select(t => new { t.Id, t.TemplateId })
            .FirstOrDefaultAsync(ct);
        if (ticket is null)
            return NotFound();

        var templateInfo = ticket.TemplateId.HasValue
            ? await db.TicketTemplates.AsNoTracking()
                .Where(tpl => tpl.Id == ticket.TemplateId.Value && tpl.DeletedAt == null)
                .Select(tpl => new { tpl.RequiresApproval, tpl.BlockCloseUntilApproved, tpl.ApprovalPrompt })
                .FirstOrDefaultAsync(ct)
            : null;

        var rows = await db.TicketApprovals.AsNoTracking()
            .Where(a => a.TicketId == id)
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(ct);

        var userIds = rows
            .SelectMany(a => new[] { a.RequestedByUserId, a.ApproverUserId, a.DecidedByUserId })
            .Where(u => u.HasValue && u.Value != Guid.Empty)
            .Select(u => u!.Value)
            .Distinct()
            .ToList();

        var userNames = userIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Users.AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(
                    u => u.Id,
                    u => !string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login,
                    ct);

        var clientUserIds = rows
            .SelectMany(a => new[] { a.ApproverClientUserId, a.DecidedByClientUserId })
            .Where(u => u.HasValue && u.Value != Guid.Empty)
            .Select(u => u!.Value)
            .Distinct()
            .ToList();

        var clientUserNames = clientUserIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.ClientUsers.AsNoTracking()
                .Where(cu => clientUserIds.Contains(cu.Id))
                .ToDictionaryAsync(
                    cu => cu.Id,
                    cu => !string.IsNullOrWhiteSpace(cu.FullName) ? cu.FullName : cu.Email,
                    ct);

        var items = rows.Select(a => new
        {
            id = a.Id,
            ticketId = a.TicketId,
            title = a.Title,
            reason = a.Reason,
            status = a.Status.ToString(),
            requestedByUserId = a.RequestedByUserId,
            requestedByName = a.RequestedByUserId.HasValue && userNames.TryGetValue(a.RequestedByUserId.Value, out var rn) ? rn : null,
            approverUserId = a.ApproverUserId,
            approverClientUserId = a.ApproverClientUserId,
            approverName = a.ApproverUserId.HasValue
                ? (userNames.TryGetValue(a.ApproverUserId.Value, out var an) ? an : a.ApproverUserId.Value.ToString())
                : (a.ApproverClientUserId.HasValue
                    ? (clientUserNames.TryGetValue(a.ApproverClientUserId.Value, out var can) ? can : a.ApproverClientUserId.Value.ToString())
                    : null),
            decidedByUserId = a.DecidedByUserId,
            decidedByClientUserId = a.DecidedByClientUserId,
            decidedByName = a.DecidedByUserId.HasValue && userNames.TryGetValue(a.DecidedByUserId.Value, out var dn)
                ? dn
                : (a.DecidedByClientUserId.HasValue && clientUserNames.TryGetValue(a.DecidedByClientUserId.Value, out var dcn) ? dcn : null),
            decisionComment = a.DecisionComment,
            pauseSla = a.PauseSla,
            blockCloseUntilApproved = a.BlockCloseUntilApproved,
            createdAt = a.CreatedAt,
            decidedAt = a.DecidedAt
        }).ToList();

        var pendingCount = rows.Count(a => a.Status == TicketApprovalStatus.Pending);
        var hasDecidedApproval = rows.Any(a => a.Status is TicketApprovalStatus.Approved or TicketApprovalStatus.Rejected);
        var templateBlocksClose = templateInfo is { RequiresApproval: true, BlockCloseUntilApproved: true } && !hasDecidedApproval;
        var blocksClose = rows.Any(a => a.Status == TicketApprovalStatus.Pending && a.BlockCloseUntilApproved) || templateBlocksClose;
        var templateNeedsApprovalRequest = (templateInfo?.RequiresApproval ?? false) && pendingCount == 0 && !hasDecidedApproval;

        return Ok(new
        {
            templateRequiresApproval = templateInfo?.RequiresApproval ?? false,
            templateNeedsApprovalRequest,
            templateApprovalPrompt = templateInfo?.ApprovalPrompt,
            pendingCount,
            blocksClose,
            items
        });
    }

    [HttpPost("{id:guid}/approvals")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateApproval(
        Guid id,
        [FromBody] CreateTicketApprovalRequestDto body,
        [FromServices] DiscoveryDbContext db,
        [FromServices] INotificationService notificationService,
        [FromServices] IActivityLogService activityLog,
        [FromServices] IAgentMessaging? agentMessaging = null,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        var title = body.Title?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200)
            return BadRequest(new { error = "Informe um título válido para a aprovação (1 a 200 caracteres)." });

        var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason.Trim();
        if (reason is { Length: > 1000 })
            return BadRequest(new { error = "O motivo/detalhes da aprovação deve ter no máximo 1000 caracteres." });

        var approverIds = new List<Guid>();
        if (body.ApproverUserId.HasValue && body.ApproverUserId.Value != Guid.Empty)
            approverIds.Add(body.ApproverUserId.Value);
        if (body.ApproverUserIds is not null)
            approverIds.AddRange(body.ApproverUserIds.Where(u => u != Guid.Empty));

        var clientApproverIds = new List<Guid>();
        if (body.ApproverClientUserId.HasValue && body.ApproverClientUserId.Value != Guid.Empty)
            clientApproverIds.Add(body.ApproverClientUserId.Value);
        if (body.ApproverClientUserIds is not null)
            clientApproverIds.AddRange(body.ApproverClientUserIds.Where(u => u != Guid.Empty));

        approverIds = approverIds.Distinct().ToList();
        clientApproverIds = clientApproverIds.Distinct().ToList();
        var totalApprovers = approverIds.Count + clientApproverIds.Count;
        if (totalApprovers == 0 || totalApprovers > 20)
            return BadRequest(new { error = "Selecione entre 1 e 20 aprovadores válidos." });

        var validApprovers = approverIds.Count == 0
            ? []
            : await db.Users.AsNoTracking()
                .Where(u => approverIds.Contains(u.Id) && u.IsActive)
                .Select(u => new { u.Id, Name = !string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login })
                .ToListAsync(ct);

        if (validApprovers.Count != approverIds.Count)
            return BadRequest(new { error = "Um ou mais aprovadores selecionados não existem ou estão inativos." });

        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        if (ticket.ClosedAt.HasValue)
            return Conflict(new { error = "Não é possível solicitar aprovação em um chamado encerrado." });

        var validClientApprovers = clientApproverIds.Count == 0
            ? []
            : await db.ClientUsers.AsNoTracking()
                .Where(cu => clientApproverIds.Contains(cu.Id) && cu.ClientId == ticket.ClientId && cu.IsActive)
                .Select(cu => new { cu.Id, Name = !string.IsNullOrWhiteSpace(cu.FullName) ? cu.FullName : cu.Email })
                .ToListAsync(ct);

        if (validClientApprovers.Count != clientApproverIds.Count)
            return BadRequest(new { error = "Um ou mais aprovadores do cliente selecionados não pertencem ao cliente ou estão inativos." });

        foreach (var approver in validApprovers)
        {
            var canView = await accessPolicy.CanViewAsync(approver.Id, ticket, ct);
            if (!canView.Allowed)
                return BadRequest(new { error = $"O aprovador '{approver.Name}' não possui acesso a este chamado." });
        }

        var now = DateTime.UtcNow;
        var created = new List<TicketApproval>();

        foreach (var approver in validApprovers)
        {
            var approval = new TicketApproval
            {
                Id = Guid.NewGuid(),
                TicketId = id,
                Title = title,
                Reason = reason,
                Status = TicketApprovalStatus.Pending,
                RequestedByUserId = CurrentUserId,
                ApproverUserId = approver.Id,
                PauseSla = body.PauseSla,
                BlockCloseUntilApproved = body.BlockCloseUntilApproved,
                CreatedAt = now
            };
            db.TicketApprovals.Add(approval);
            created.Add(approval);
        }

        foreach (var clientApprover in validClientApprovers)
        {
            var approval = new TicketApproval
            {
                Id = Guid.NewGuid(),
                TicketId = id,
                Title = title,
                Reason = reason,
                Status = TicketApprovalStatus.Pending,
                RequestedByUserId = CurrentUserId,
                ApproverClientUserId = clientApprover.Id,
                PauseSla = body.PauseSla,
                BlockCloseUntilApproved = body.BlockCloseUntilApproved,
                CreatedAt = now
            };
            db.TicketApprovals.Add(approval);
            created.Add(approval);
        }

        await db.SaveChangesAsync(ct);

        if (body.PauseSla && !ticket.SlaHoldStartedAt.HasValue)
        {
            await ticketRepository.TryStartSlaHoldAsync(id, now, ct);
        }

        var approverNamesText = string.Join(", ",
            validApprovers.Select(a => a.Name).Concat(validClientApprovers.Select(a => a.Name)));
        await activityLog.LogActivityAsync(
            id,
            TicketActivityType.ApprovalRequested,
            CurrentUserId,
            null,
            "Pending",
            $"Aprovação solicitada por {Username} para: {approverNamesText} ({title}).");

        foreach (var approval in created.Where(a => a.ApproverUserId.HasValue))
        {
            await notificationService.PublishAsync(new NotificationPublishRequest(
                EventType: "ticket.approval_requested",
                Topic: "tickets",
                Title: "Aprovação pendente",
                Message: $"{Username} solicitou sua aprovação no chamado \"{ticket.Title}\": {title}.",
                Severity: NotificationSeverity.Warning,
                Payload: new { ticketId = id, ticketTitle = ticket.Title, approvalId = approval.Id },
                RecipientUserId: approval.ApproverUserId), ct);
        }

        if (agentMessaging is not null)
        {
            try
            {
                await agentMessaging.PublishDashboardEventAsync(
                    Discovery.Core.DTOs.DashboardEventMessage.Create(
                        "TicketActivity",
                        new { ticketId = id, action = "approval_requested" },
                        ticket.ClientId,
                        ticket.SiteId),
                    ct);
            }
            catch { /* realtime best-effort */ }
        }

        return Ok(created.Select(a => new
        {
            id = a.Id,
            ticketId = a.TicketId,
            title = a.Title,
            status = a.Status.ToString(),
            approverUserId = a.ApproverUserId,
            approverClientUserId = a.ApproverClientUserId,
            createdAt = a.CreatedAt
        }));
    }

    [HttpPost("{id:guid}/approvals/{approvalId:guid}/decision")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> DecideApproval(
        Guid id,
        Guid approvalId,
        [FromBody] DecideTicketApprovalRequestDto body,
        [FromServices] DiscoveryDbContext db,
        [FromServices] ITicketApprovalRepository approvalRepository,
        [FromServices] INotificationService notificationService,
        [FromServices] IActivityLogService activityLog,
        [FromServices] IAgentMessaging? agentMessaging = null,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ct))
            return NotFound();

        if (!CurrentUserId.HasValue || CurrentUserId.Value == Guid.Empty)
            return Unauthorized();

        var comment = string.IsNullOrWhiteSpace(body.Comment) ? null : body.Comment.Trim();
        if (comment is { Length: > 1000 })
            return BadRequest(new { error = "O comentário da decisão deve ter no máximo 1000 caracteres." });

        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var approval = await db.TicketApprovals
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == approvalId && a.TicketId == id, ct);
        if (approval is null)
            return NotFound();

        if (approval.Status != TicketApprovalStatus.Pending)
            return Conflict(new { error = "Esta aprovação já foi finalizada." });

        if (approval.ApproverUserId != CurrentUserId.Value && !await HasTicketDeletePermissionAsync(ticket, ct))
            return Forbid();

        var now = DateTime.UtcNow;
        var newStatus = body.Approved ? TicketApprovalStatus.Approved : TicketApprovalStatus.Rejected;
        var updated = await approvalRepository.TryDecideAsync(
            approvalId, id, newStatus, CurrentUserId.Value, comment, now, ct);
        if (!updated)
            return Conflict(new { error = "Esta aprovação já foi finalizada." });

        await TryResumeSlaAfterApprovalChangeAsync(ticket, db, approvalRepository, now, ct);

        var actionLabel = body.Approved ? "aprovada" : "rejeitada";
        var commentSuffix = string.IsNullOrWhiteSpace(comment) ? "" : $" — {comment}";
        await activityLog.LogActivityAsync(
            id,
            body.Approved ? TicketActivityType.ApprovalApproved : TicketActivityType.ApprovalRejected,
            CurrentUserId,
            "Pending",
            newStatus.ToString(),
            $"Aprovação '{approval.Title}' {actionLabel} por {Username}{commentSuffix}");

        var notifyUsers = new HashSet<Guid>();
        if (ticket.AssignedToUserId.HasValue && ticket.AssignedToUserId.Value != CurrentUserId.Value)
            notifyUsers.Add(ticket.AssignedToUserId.Value);
        if (approval.RequestedByUserId.HasValue && approval.RequestedByUserId.Value != CurrentUserId.Value)
            notifyUsers.Add(approval.RequestedByUserId.Value);

        foreach (var targetUserId in notifyUsers)
        {
            await notificationService.PublishAsync(new NotificationPublishRequest(
                EventType: body.Approved ? "ticket.approval_approved" : "ticket.approval_rejected",
                Topic: "tickets",
                Title: body.Approved ? "Aprovação concedida" : "Aprovação rejeitada",
                Message: $"{Username} {(body.Approved ? "aprovou" : "rejeitou")} '{approval.Title}' no chamado \"{ticket.Title}\"{commentSuffix}.",
                Severity: body.Approved ? NotificationSeverity.Informational : NotificationSeverity.Warning,
                Payload: new { ticketId = id, ticketTitle = ticket.Title, approvalId = approval.Id, approved = body.Approved },
                RecipientUserId: targetUserId), ct);
        }

        if (agentMessaging is not null)
        {
            try
            {
                await agentMessaging.PublishDashboardEventAsync(
                    Discovery.Core.DTOs.DashboardEventMessage.Create(
                        "TicketActivity",
                        new { ticketId = id, action = body.Approved ? "approval_approved" : "approval_rejected" },
                        ticket.ClientId,
                        ticket.SiteId),
                    ct);
            }
            catch { /* realtime best-effort */ }
        }

        return Ok(new
        {
            id = approval.Id,
            status = newStatus.ToString(),
            decidedAt = now,
            decisionComment = comment
        });
    }

    [HttpPost("{id:guid}/approvals/{approvalId:guid}/cancel")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CancelApproval(
        Guid id,
        Guid approvalId,
        [FromServices] DiscoveryDbContext db,
        [FromServices] ITicketApprovalRepository approvalRepository,
        [FromServices] IActivityLogService activityLog,
        [FromServices] IAgentMessaging? agentMessaging = null,
        CancellationToken ct = default)
    {
        if (!await CanAccessTicketAsync(id, ActionType.Edit, ct))
            return NotFound();

        if (!CurrentUserId.HasValue || CurrentUserId.Value == Guid.Empty)
            return Unauthorized();

        var ticket = await ticketRepository.GetByIdAsync(id);
        if (ticket is null)
            return NotFound();

        var approval = await db.TicketApprovals
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == approvalId && a.TicketId == id, ct);
        if (approval is null)
            return NotFound();

        if (approval.Status != TicketApprovalStatus.Pending)
            return Conflict(new { error = "Apenas aprovações pendentes podem ser canceladas." });

        if (approval.RequestedByUserId != CurrentUserId && !await HasTicketDeletePermissionAsync(ticket, ct))
            return Forbid();

        var now = DateTime.UtcNow;
        var cancelled = await approvalRepository.TryCancelAsync(approvalId, id, CurrentUserId.Value, now, ct);
        if (!cancelled)
            return Conflict(new { error = "Apenas aprovações pendentes podem ser canceladas." });

        await TryResumeSlaAfterApprovalChangeAsync(ticket, db, approvalRepository, now, ct);

        await activityLog.LogActivityAsync(
            id,
            TicketActivityType.ApprovalCancelled,
            CurrentUserId,
            "Pending",
            "Cancelled",
            $"Solicitação de aprovação '{approval.Title}' cancelada por {Username}.");

        if (agentMessaging is not null)
        {
            try
            {
                await agentMessaging.PublishDashboardEventAsync(
                    Discovery.Core.DTOs.DashboardEventMessage.Create(
                        "TicketActivity",
                        new { ticketId = id, action = "approval_cancelled" },
                        ticket.ClientId,
                        ticket.SiteId),
                    ct);
            }
            catch { /* realtime best-effort */ }
        }

        return NoContent();
    }

    [HttpGet("approvals/pending-mine")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListMyPendingApprovals(
        [FromServices] DiscoveryDbContext db,
        CancellationToken ct = default)
    {
        if (!CurrentUserId.HasValue || CurrentUserId.Value == Guid.Empty)
            return Ok(new { totalCount = 0, items = Array.Empty<object>() });

        var access = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.View);
        if (access is null)
            return Forbid();

        var query =
            from a in db.TicketApprovals.AsNoTracking()
            join t in db.Tickets.AsNoTracking() on a.TicketId equals t.Id
            join u in db.Users.AsNoTracking() on a.RequestedByUserId equals u.Id into reqJoin
            from u in reqJoin.DefaultIfEmpty()
            where a.ApproverUserId == CurrentUserId.Value
               && a.Status == TicketApprovalStatus.Pending
               && t.DeletedAt == null
               && t.ClosedAt == null
            select new { a, t, u };

        if (!access.HasGlobalAccess)
        {
            var allowedClients = access.AllowedClientIds;
            var allowedSites = access.AllowedSiteIds;
            query = query.Where(x =>
                allowedClients.Contains(x.t.ClientId) ||
                (x.t.SiteId.HasValue && allowedSites.Contains(x.t.SiteId.Value)));
        }

        var totalCount = await query.CountAsync(ct);

        var items = await query
            .OrderByDescending(x => x.a.CreatedAt)
            .Take(50)
            .Select(x => new
            {
                approvalId = x.a.Id,
                ticketId = x.t.Id,
                ticketTitle = x.t.Title,
                title = x.a.Title,
                reason = x.a.Reason,
                requestedByName = x.u != null ? (!string.IsNullOrWhiteSpace(x.u.FullName) ? x.u.FullName : x.u.Login) : null,
                createdAt = x.a.CreatedAt
            })
            .ToListAsync(ct);

        return Ok(new { totalCount, items });
    }

    private async Task TryResumeSlaAfterApprovalChangeAsync(
        Ticket ticket,
        DiscoveryDbContext db,
        ITicketApprovalRepository approvalRepository,
        DateTime now,
        CancellationToken ct)
    {
        if (!ticket.SlaHoldStartedAt.HasValue)
            return;

        if (await approvalRepository.HasPendingSlaPauseAsync(ticket.Id, ct))
            return;

        var statePausesSla = await db.WorkflowStates.AsNoTracking()
            .Where(s => s.Id == ticket.WorkflowStateId)
            .Select(s => s.PausesSla)
            .FirstOrDefaultAsync(ct);
        if (statePausesSla)
            return;

        var elapsed = Discovery.Core.Helpers.SlaHold.ElapsedSeconds(ticket.SlaHoldStartedAt, now);
        await ticketRepository.TryResumeSlaHoldAsync(ticket.Id, ticket.SlaHoldStartedAt.Value, elapsed, ct);
    }

    // â”€â”€ KPI â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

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

public record StartTicketRemoteSessionRequestDto(
    Guid? AgentId = null,
    string? MeshNodeId = null,
    string? SessionUrl = null,
    string? StartedBy = null,
    string? Note = null);

public record EndTicketRemoteSessionRequestDto(string? Note = null);

public record CreateTicketWorklogRequestDto(
    int Minutes,
    string? Description = null,
    bool IsBillable = true,
    DateTime? WorkDate = null,
    string? RateType = null);

public record UpdateTicketWorklogRequestDto(
    int? Minutes = null,
    string? Description = null,
    bool? IsBillable = null,
    DateTime? WorkDate = null,
    string? RateType = null);

public record CreateTicketApprovalRequestDto(
    string Title,
    Guid? ApproverUserId = null,
    List<Guid>? ApproverUserIds = null,
    string? Reason = null,
    bool PauseSla = true,
    bool BlockCloseUntilApproved = true,
    Guid? ApproverClientUserId = null,
    List<Guid>? ApproverClientUserIds = null);

public record DecideTicketApprovalRequestDto(
    bool Approved,
    string? Comment = null);

public record CreateTicketSubtaskRequestDto(
    string Title,
    string? Description = null,
    int? Priority = null,
    Guid? AssignedToUserId = null);
