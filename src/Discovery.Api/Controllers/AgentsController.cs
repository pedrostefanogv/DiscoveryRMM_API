using Discovery.Api.Filters;
using Discovery.Core.Cqrs.Agents.Automation.Commands;
using Discovery.Core.Cqrs.Agents.Automation.Queries;
using Discovery.Core.Cqrs.Agents.CommandsTokens.Commands;
using Discovery.Core.Cqrs.Agents.CommandsTokens.Queries;
using Discovery.Core.Cqrs.Agents.Crud.Commands;
using Discovery.Core.Cqrs.Agents.Crud.Queries;
using Discovery.Core.Cqrs.Agents.Fanout.Commands;
using Discovery.Core.Cqrs.Agents.Inventory.Queries;
using Discovery.Core.Cqrs.Agents.Maintenance.Commands;
using Discovery.Core.Cqrs.Agents.PowerManagement.Commands;
using Discovery.Core.Cqrs.Agents.Recovery.Commands;
using Discovery.Core.Cqrs.Agents.RemoteDebug.Commands;
using Discovery.Core.Cqrs.Agents.RemoteDebug.Queries;
using Discovery.Core.Cqrs.Agents.Software.Commands;
using Discovery.Core.Cqrs.Agents.StartupTasks.Commands;
using Discovery.Core.Cqrs.Agents.Transfer.Commands;
using Discovery.Core.Cqrs.Notes.Commands;
using Discovery.Core.Cqrs.Notes.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/[controller]")]
public class AgentsController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly INoteService _noteService;
    private readonly IScopeContext _scopeContext;
    private readonly ILogger<AgentsController> _logger;

    public AgentsController(
        IMediator mediator,
        INoteService noteService,
        IScopeContext scopeContext,
        ILogger<AgentsController> logger)
    {
        _mediator = mediator;
        _noteService = noteService;
        _scopeContext = scopeContext;
        _logger = logger;
    }

    /// <summary>Username do usuário autenticado (ou fallback).</summary>
    private string CurrentUser => HttpContext.Items["Username"] as string ?? "api";

    /// <summary>
    /// Busca a nota e valida que ela pertence ao agente da rota, prevenindo IDOR.
    /// </summary>
    private async Task<bool> NoteBelongsToAsync(Guid noteId, Guid agentId, CancellationToken ct = default)
    {
        var note = await _noteService.GetByIdAsync(noteId, ct);
        return note is not null && note.AgentId == agentId;
    }

    private async Task<IActionResult?> EnsureAgentAccessAsync(
        Guid agentId,
        ActionType action,
        IAgentRepository agentRepo,
        ISiteRepository siteRepo)
    {
        var agent = await agentRepo.GetByIdAsync(agentId);
        if (agent is null)
            return NotFound(new { error = "Agent not found." });

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await _scopeContext.GetAccessAsync(ResourceType.Agents, action);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Você não tem acesso a este agente." });

        return null;
    }

    // ── CRUD ──────────────────────────────────────────────────────────────

    [HttpPost("{agentId:guid}/approve-zero-touch")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> ApproveZeroTouch(Guid agentId, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new ApproveZeroTouchCommand(agentId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpGet("by-site/{siteId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetBySite(Guid siteId)
    {
        var result = await _mediator.Send(new GetAgentsBySiteQuery(siteId));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                "NotFound" => NotFound(),
                _ => BadRequest()
            });
    }

    [HttpGet("by-client/{clientId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetByClient(Guid clientId)
    {
        var result = await _mediator.Send(new GetAgentsByClientQuery(clientId));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                "NotFound" => NotFound(),
                _ => BadRequest()
            });
    }

    /// <summary>
    /// Lixeira: agentes soft-deleted, paginados (filtros opcionais por cliente/site
    /// e busca textual). Usa AccessList para que usuários com escopo vejam apenas
    /// os clientes permitidos.
    /// </summary>
    [HttpGet("deleted")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetDeleted(
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        var access = await _scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.View);
        var result = await _mediator.Send(new GetDeletedAgentsQuery(
            clientId, siteId, page, pageSize, search, access.HasGlobalAccess, access.AllowedClientIds, access.AllowedSiteIds));
        return result.Match<IActionResult>(success: Ok, failure: _ => BadRequest());
    }

    [HttpGet("{id:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetById(Guid id)
    {
        var result = await _mediator.Send(new GetAgentByIdQuery(id));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    [HttpPost]
    [RequirePermission(ResourceType.Agents, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> Create([FromBody] CreateAgentCommand cmd)
    {
        var result = await _mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetById), new { id = dto.Id }, dto),
            failure: errors => errors[0].Code == "Forbidden"
                ? StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPut("{id:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateAgentCommand cmd)
    {
        var result = await _mediator.Send(cmd with { Id = id });
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    public sealed record SetMachineTypeRequest(string? MachineType);
    public sealed record SetMachineTypeBulkRequest(IReadOnlyList<Guid> AgentIds, string? MachineType);

    [HttpPatch("{id:guid}/machine-type")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SetMachineType(Guid id, [FromBody] SetMachineTypeRequest req, CancellationToken ct)
    {
        var userId = Guid.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var parsed)
            ? parsed
            : (Guid?)null;
        var result = await _mediator.Send(new SetAgentMachineTypeCommand(id, req?.MachineType, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    [HttpPatch("machine-type/bulk")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SetMachineTypeBulk([FromBody] SetMachineTypeBulkRequest req, CancellationToken ct)
    {
        var userId = Guid.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var parsed)
            ? parsed
            : (Guid?)null;
        var result = await _mediator.Send(new SetAgentMachineTypeBulkCommand(req?.AgentIds ?? [], req?.MachineType, userId), ct);
        return result.Match<IActionResult>(
            success: count => Ok(new { updated = count }),
            failure: errors => errors[0].Code switch
            {
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) })
            });
    }

    /// <summary>
    /// Sem permanent: soft delete (vai para a lixeira, restaurável).
    /// Com permanent=true: exclusão física; sem force=true recusa quando o
    /// agente tem chamados vinculados (409 com a contagem).
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] bool force = false, [FromQuery] bool permanent = false, CancellationToken ct = default)
    {
        var result = permanent
            ? await _mediator.Send(new PurgeAgentCommand(id, force), ct)
            : await _mediator.Send(new DeleteAgentCommand(id), ct);

        // Pós-commit e best-effort: o comando de descomissionamento é um efeito
        // IRREVERSÍVEL (o PC se desinstala) e por isso NÃO pode sair dentro da
        // transação do soft delete — se algo falhasse depois do publish, o
        // rollback desfaria a lixeira e o agente continuaria ativo no painel já
        // removido da máquina. Aqui a exclusão já está commitada.
        //
        // A exclusão definitiva (purge) não pede de novo: ela exige que o agente
        // já esteja na lixeira, e o pedido foi feito ao movê-lo para lá (enviar
        // antes do purge poderia desinstalar o PC mesmo com o purge rejeitado
        // por chamados vinculados).
        if (!permanent && result.IsSuccess)
        {
            try
            {
                await _mediator.Send(new RequestAgentDecommissionCommand(id), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao solicitar o descomissionamento remoto do agente {AgentId}.", id);
            }
        }

        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                "Conflict" => Conflict(new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Reenvia o comando de descomissionamento remoto (o agente se desinstala
    /// da máquina). Útil quando o primeiro envio não chegou (agente offline no
    /// momento do delete, NATS indisponível) — o comando é persistido como
    /// Pending e reentregue quando o agente voltar a ser visto online.
    /// </summary>
    [HttpPost("{id:guid}/decommission")]
    [RequirePermission(ResourceType.Agents, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> RequestDecommission(Guid id, CancellationToken ct)
    {
        var result = await _mediator.Send(new RequestAgentDecommissionCommand(id, "resend"), ct);
        return result.Match<IActionResult>(
            // Devolve o desfecho (sent/queued): o painel precisa distinguir
            // "comando enviado" de "comando enfileirado" para não exibir um
            // sucesso que não aconteceu.
            success: dto => Ok(new { sent = dto.Sent, queued = dto.Queued, message = dto.Message }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>Tira o agente da lixeira (volta a aparecer na listagem).</summary>
    [HttpPost("{id:guid}/restore")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Restore(Guid id)
    {
        var result = await _mediator.Send(new RestoreAgentCommand(id));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Mapa dos campos de agente visíveis no portal + valores por agente,
    /// para a coluna/filtro da lista de agentes.
    /// </summary>
    [HttpGet("custom-fields/map")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCustomFieldMap([FromQuery] bool includeInactive = false, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new GetAgentCustomFieldMapQuery(includeInactive), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "Forbidden"
                ? StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message })
                : BadRequest(new { error = errors[0].Message }));
    }

    [HttpGet("{id:guid}/custom-fields")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCustomFieldValues(Guid id, [FromQuery] bool includeSecrets = true, [FromQuery] bool includeHidden = false, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new GetAgentCustomFieldsQuery(id, includeSecrets, includeHidden), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    /// <summary>
    /// Schema completo dos campos do agente para o card do detalhe: tipo, opções,
    /// capacidades, destaque e valores (segredos mascarados por padrão). Só campos
    /// com visibilidade no portal (webRead).
    /// </summary>
    [HttpGet("{id:guid}/custom-fields/schema")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCustomFieldSchema(Guid id, [FromQuery] bool includeSecrets = false, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new GetAgentCustomFieldSchemaQuery(id, includeSecrets), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    [HttpPut("{id:guid}/custom-fields/{definitionId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpsertCustomFieldValue(Guid id, Guid definitionId, [FromBody] UpsertAgentCustomFieldCommand cmd, CancellationToken ct = default)
    {
        var result = await _mediator.Send(cmd with { AgentId = id, DefinitionId = definitionId }, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    // ── Inventory ─────────────────────────────────────────────────────────

    [HttpGet("{id:guid}/hardware")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetHardware(Guid id)
    {
        var result = await _mediator.Send(new GetAgentHardwareReportQuery(id));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    [HttpGet("{id:guid}/hardware/components")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetHardwareComponents(Guid id, [FromQuery] bool includeNetwork = true)
    {
        var result = await _mediator.Send(new GetAgentHardwareComponentsQuery(id, includeNetwork));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    /// <summary>
    /// Paginação por cursor (ponteiro) das portas em escuta do snapshot de
    /// componentes do agente — o browser carrega uma página por vez em vez da
    /// lista inteira.
    /// </summary>
    [HttpGet("{id:guid}/hardware/network/ports")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetListeningPortsPage(
        Guid id,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50,
        [FromQuery] string? search = null)
    {
        var result = await _mediator.Send(new GetAgentListeningPortsPageQuery(id, cursor, limit, search));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Paginação por cursor (ponteiro) das conexões abertas do snapshot de
    /// componentes do agente, incluindo o estado TCP de cada conexão.
    /// </summary>
    [HttpGet("{id:guid}/hardware/network/sockets")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetOpenSocketsPage(
        Guid id,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50,
        [FromQuery] string? search = null,
        [FromQuery] string? state = null)
    {
        var result = await _mediator.Send(new GetAgentOpenSocketsPageQuery(id, cursor, limit, search, state));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpGet("{id:guid}/software")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSoftware(
        Guid id,
        [FromServices] IAgentRepository agentRepo,
        [FromServices] ISiteRepository siteRepo,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 100,
        [FromQuery] string? search = null,
        [FromQuery] string order = "asc")
    {
        if (await EnsureAgentAccessAsync(id, ActionType.View, agentRepo, siteRepo) is { } denied)
            return denied;

        var normalizedOrder = order.Trim().ToLowerInvariant();
        if (normalizedOrder is not ("asc" or "desc"))
            return BadRequest(new { error = "Invalid order. Use 'asc' or 'desc'." });

        var result = await _mediator.Send(new GetAgentSoftwareQuery(id, cursor, Math.Clamp(limit, 1, 500), search, normalizedOrder == "desc"));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound() : BadRequest());
    }

    [HttpGet("{id:guid}/software/snapshot")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSoftwareSnapshot(Guid id)
    {
        var result = await _mediator.Send(new GetAgentSoftwareSnapshotQuery(id));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    /// <summary>
    /// Paginação por offset com total filtrado — usada pelo detalhe do agente
    /// para navegação direta de páginas (sem fetch-all por cursor no cliente).
    /// </summary>
    [HttpGet("{id:guid}/software/page")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSoftwarePage(
        Guid id,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] string order = "asc",
        [FromQuery] bool onlyUpdates = false)
    {
        var normalizedOrder = order.Trim().ToLowerInvariant();
        if (normalizedOrder is not ("asc" or "desc"))
            return BadRequest(new { error = "Invalid order. Use 'asc' or 'desc'." });

        var result = await _mediator.Send(new GetAgentSoftwarePageQuery(
            id, page, pageSize, search, normalizedOrder == "desc", onlyUpdates));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    // ── Automation ────────────────────────────────────────────────────────

    /// <summary>
    /// Correlation id enviado pelo cliente (header X-Correlation-Id). É gravado no
    /// report de execução para permitir rastrear a operação disparada na UI.
    /// </summary>
    private string? RequestCorrelationId()
        => Request.Headers.TryGetValue("X-Correlation-Id", out var values)
            ? values.FirstOrDefault()
            : null;

    [HttpPost("{id:guid}/automation/tasks/{taskId:guid}/run-now")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RunAutomationTaskNow(Guid id, Guid taskId, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new RunAutomationTaskCommand(id, taskId, RequestCorrelationId()), ct);
        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetCommands), new { id }, dto),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    public sealed record RunAutomationTasksBatchRequest(IReadOnlyList<Guid>? TaskIds = null, string? Mode = null);

    [HttpPost("{id:guid}/automation/tasks/run-batch")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RunAutomationTasksBatch(
        Guid id,
        [FromBody] RunAutomationTasksBatchRequest request,
        [FromServices] IAutomationTaskService taskService,
        CancellationToken ct = default)
    {
        List<Guid> targetIds;
        if (request.TaskIds is { Count: > 0 })
        {
            targetIds = request.TaskIds.Where(t => t != Guid.Empty).Distinct().ToList();
        }
        else
        {
            var preview = await taskService.GetApplicablePoliciesForAgentAsync(id, ct);
            var wantFailed = string.Equals(request.Mode, "failed", StringComparison.OrdinalIgnoreCase);
            targetIds = preview.Tasks
                .Where(t => !wantFailed || t.LastExecutionStatus == AutomationExecutionStatus.Failed)
                .Select(t => t.TaskId)
                .Distinct()
                .ToList();
        }

        var rawBase = RequestCorrelationId();
        var correlationBase = string.IsNullOrWhiteSpace(rawBase)
            ? $"batch-{Guid.NewGuid():N}"[..24]
            : rawBase.Trim();
        var dispatched = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var taskId in targetIds)
        {
            var suffix = $"-{taskId:N}";
            var maxBaseLen = Math.Max(0, 64 - suffix.Length);
            var trimmedBase = correlationBase.Length > maxBaseLen ? correlationBase[..maxBaseLen] : correlationBase;
            var correlationId = $"{trimmedBase}{suffix}";
            var res = await _mediator.Send(
                new RunAutomationTaskCommand(id, taskId, correlationId),
                ct);
            if (res.IsSuccess)
            {
                dispatched++;
            }
            else
            {
                failed++;
                errors.Add(res.Errors[0].Message);
            }
        }

        return Ok(new
        {
            total = targetIds.Count,
            dispatched,
            failed,
            errors
        });
    }

    [HttpPost("{id:guid}/automation/scripts/{scriptId:guid}/run-now")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RunAutomationScriptNow(
        Guid id,
        Guid scriptId,
        [FromBody] Discovery.Core.DTOs.RunAutomationScriptRequest? request = null,
        CancellationToken ct = default)
    {
        var result = await _mediator.Send(new RunAutomationScriptCommand(id, scriptId, RequestCorrelationId(), request?.Parameters), ct);
        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetCommands), new { id }, dto),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpPost("{id:guid}/automation/force-sync")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> ForceAutomationSync(Guid id, [FromBody] ForceAutomationSyncCommand cmd)
    {
        var result = await _mediator.Send(cmd with
        {
            AgentId = id,
            // Header vence o body: é o valor gerado pela UI para rastreio.
            CorrelationId = RequestCorrelationId() ?? cmd.CorrelationId
        });
        return result.Match<IActionResult>(
            success: _ => CreatedAtAction(nameof(GetCommands), new { id }, new { sync = "dispatched" }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpPost("{id:guid}/p2p/preload")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RequestP2pPreload(
        Guid id,
        [FromBody] Discovery.Core.Cqrs.Agents.P2p.Commands.P2pPreloadScopeBody body,
        CancellationToken ct = default)
    {
        var result = await _mediator.Send(
            new Discovery.Core.Cqrs.Agents.P2p.Commands.RequestP2pPreloadCommand(id, body.Packages, body.Action),
            ct);
        return result.Match<IActionResult>(
            success: _ => CreatedAtAction(nameof(GetCommands), new { id }, new { preload = "dispatched" }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpPost("{id:guid}/refresh-data")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RefreshAgentData(Guid id, [FromBody] RefreshAgentDataRequest request, CancellationToken ct = default)
    {
        var cmd = new RefreshAgentDataCommand(
            AgentId: id,
            ListeningPorts: request.ListeningPorts,
            OpenConnections: request.OpenConnections,
            Software: request.Software,
            Printers: request.Printers,
            Hardware: request.Hardware,
            StartupItems: request.StartupItems,
            ScheduledTasks: request.ScheduledTasks,
            WindowsUpdates: request.WindowsUpdates
        );
        var result = await _mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            // `sent`/`queued` informam o DESFECHO do dispatch: queued significa que o
            // agente estava offline (ou o transporte caiu) e o comando só será
            // entregue na reentrega. Sem isso a UI não distingue "enviado agora" de
            // "entrou na fila" — e prometeria uma coleta que ainda não começou.
            // O `success` continua sendo devolvido para não quebrar os chamadores
            // atuais, que só leem esse campo.
            success: r => Ok(new
            {
                success = true,
                commandId = r.CommandId,
                sent = r.Sent,
                queued = r.Queued,
                status = r.Sent ? "Sent" : "Pending"
            }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                // "Validation" (nenhuma flag informada) e demais erros de entrada.
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Habilita/desabilita um item de inicialização do Windows no agent
    /// (registro Run/RunOnce, pasta Startup ou serviço automático).
    /// </summary>
    [HttpPost("{id:guid}/startup-items/action")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> StartupItemAction(Guid id, [FromBody] StartupItemActionRequest request, CancellationToken ct = default)
    {
        var cmd = new StartupItemActionCommand(
            AgentId: id,
            Action: request.Action,
            Type: request.Type,
            Name: request.Name,
            Source: request.Source,
            Hive: request.Hive
        );
        var result = await _mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: _ => Accepted(new { success = true, dispatched = true }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Executa uma ação sobre uma tarefa agendada do agent (habilitar,
    /// desabilitar, executar agora, excluir ou editar gatilho/ação).
    /// </summary>
    [HttpPost("{id:guid}/scheduled-tasks/action")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> ScheduledTaskAction(Guid id, [FromBody] ScheduledTaskActionRequest request, CancellationToken ct = default)
    {
        var cmd = new ScheduledTaskActionCommand(
            AgentId: id,
            Action: request.Action,
            TaskName: request.TaskName,
            TaskPath: request.TaskPath,
            Edit: request.Edit is null ? null : new ScheduledTaskEditDto(
                TriggerType: request.Edit.TriggerType,
                Time: request.Edit.Time,
                DaysOfWeek: request.Edit.DaysOfWeek,
                DaysInterval: request.Edit.DaysInterval ?? 1,
                ActionPath: request.Edit.ActionPath,
                ActionArgs: request.Edit.ActionArgs
            )
        );
        var result = await _mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: _ => Accepted(new { success = true, dispatched = true }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Dispara a atualização de um aplicativo instalado no agent, resolvendo o
    /// item no inventário de software (installId/origem reportados pelo agent) e
    /// enviando winget upgrade / choco upgrade via dispatcher.
    /// </summary>
    [HttpPost("{id:guid}/software/{inventoryId:guid}/update")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateSoftware(
        Guid id,
        Guid inventoryId,
        [FromBody] UpdateSoftwareRequest? request = null,
        CancellationToken ct = default)
    {
        var result = await _mediator.Send(
            new UpdateAgentSoftwareCommand(id, inventoryId, request?.ConfirmUnapproved ?? false), ct);

        return result.Match<IActionResult>(
            success: _ => Accepted(new { success = true, dispatched = true }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                // Pacote bloqueado pela loja: exige confirmação explícita.
                "Conflict" => Conflict(new { requiresConfirmation = true, error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Instala no agent um aplicativo do catálogo da loja (winget/chocolatey/
    /// custom) que ainda não está na máquina. Sem inventoryId: a identidade vem
    /// do catálogo (packageId + tipo de instalação).
    /// </summary>
    [HttpPost("{id:guid}/software/install")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> InstallSoftware(
        Guid id,
        [FromBody] InstallSoftwareRequest? request = null,
        CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.PackageId))
            return BadRequest(new { error = "O identificador do pacote é obrigatório." });

        var result = await _mediator.Send(
            new InstallAgentSoftwareCommand(
                id, request.PackageId, request.InstallationType, request.ConfirmUnapproved ?? false),
            ct);

        return result.Match<IActionResult>(
            success: _ => Accepted(new { success = true, dispatched = true }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                // Pacote bloqueado pela loja: exige confirmação explícita.
                "Conflict" => Conflict(new { requiresConfirmation = true, error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Desinstala um aplicativo instalado no agent. O agent resolve a
    /// estratégia (gerenciador → MSI ProductCode → UninstallString).
    /// </summary>
    [HttpPost("{id:guid}/software/{inventoryId:guid}/uninstall")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> UninstallSoftware(Guid id, Guid inventoryId, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new UninstallAgentSoftwareCommand(id, inventoryId), ct);
        return result.Match<IActionResult>(
            success: _ => Accepted(new { success = true, dispatched = true }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Histórico de execuções de automação do agent. Filtros opcionais
    /// (status, origem, tarefa, script) alimentam a página de operações.
    /// </summary>
    /// <summary>
    /// Cancela uma execução ainda pendente. Marca o comando como terminal, o que
    /// o remove da reentrega automática (útil para lotes enfileirados para
    /// agentes offline). Não interrompe execução já em andamento no agent.
    /// </summary>
    [HttpPost("{id:guid}/automation/executions/{executionId:guid}/cancel")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> CancelAutomationExecution(Guid id, Guid executionId, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new CancelAutomationExecutionCommand(id, executionId, RequestCorrelationId()), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                "Conflict" => Conflict(new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Políticas de automação aplicáveis ao agent (mesmo conjunto do
    /// policy-sync). A aba "Políticas" do detalhe usa para conferir o que a
    /// máquina recebe: escopo, gatilhos, tags, pacote/script e fingerprint.
    /// </summary>
    [HttpGet("{id:guid}/automation/policies")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAutomationPolicies(Guid id, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new GetAgentAutomationPoliciesQuery(id), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpGet("{id:guid}/automation/executions")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAutomationExecutionHistory(
        Guid id,
        [FromQuery] int limit = 50,
        [FromQuery] AutomationExecutionStatus? status = null,
        [FromQuery] AutomationExecutionSourceType? sourceType = null,
        [FromQuery] Guid? taskId = null,
        [FromQuery] Guid? scriptId = null,
        [FromQuery] string? correlationId = null)
    {
        var result = await _mediator.Send(new GetAutomationExecutionsQuery(
            id, limit, status, sourceType, taskId, scriptId, correlationId));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    // ── Commands & Tokens ─────────────────────────────────────────────────

    [HttpGet("{id:guid}/commands")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCommands(
        Guid id,
        [FromServices] IAgentRepository agentRepo,
        [FromServices] ISiteRepository siteRepo,
        [FromQuery] int limit = 50)
    {
        if (await EnsureAgentAccessAsync(id, ActionType.View, agentRepo, siteRepo) is { } denied)
            return denied;

        var result = await _mediator.Send(new GetAgentCommandsQuery(id, limit));
        return result.Match<IActionResult>(success: Ok, failure: _ => BadRequest());
    }

    [HttpPost("{id:guid}/commands")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> SendCommand(Guid id, [FromBody] SendAgentCommandCommand cmd)
    {
        var result = await _mediator.Send(cmd with { AgentId = id });
        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetCommands), new { id }, dto),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpGet("{id:guid}/tokens")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetTokens(Guid id)
    {
        var result = await _mediator.Send(new GetAgentTokensQuery(id));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    [HttpPost("{id:guid}/tokens")]
    [RequirePermission(ResourceType.Agents, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateToken(Guid id, [FromBody] CreateAgentTokenCommand cmd)
    {
        var result = await _mediator.Send(cmd with { AgentId = id });
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpDelete("{id:guid}/tokens/{tokenId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> RevokeToken(Guid id, Guid tokenId)
    {
        var result = await _mediator.Send(new RevokeAgentTokenCommand(id, tokenId));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    [HttpDelete("{id:guid}/tokens")]
    [RequirePermission(ResourceType.Agents, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> RevokeAllTokens(Guid id)
    {
        var result = await _mediator.Send(new RevokeAllAgentTokensCommand(id));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest()
            });
    }

    // ── Fanout ────────────────────────────────────────────────────────────

    [HttpPost("commands/fanout/site/{siteId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> SendFanoutCommandToSite(Guid siteId, [FromBody] SendSiteFanoutCommand cmd, CancellationToken ct = default)
    {
        var result = await _mediator.Send(cmd with { SiteId = siteId }, ct);
        return result.Match<IActionResult>(
            success: dto => Accepted(dto),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                "Validation" => BadRequest(new { error = errors[0].Message }),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = errors[0].Message })
            });
    }

    [HttpPost("commands/fanout/client/{clientId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> SendFanoutCommandToClient(Guid clientId, [FromBody] SendClientFanoutCommand cmd, CancellationToken ct = default)
    {
        var result = await _mediator.Send(cmd with { ClientId = clientId }, ct);
        return result.Match<IActionResult>(
            success: dto => Accepted(dto),
            failure: errors => errors[0].Code switch
            {
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                "Validation" => BadRequest(new { error = errors[0].Message }),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = errors[0].Message })
            });
    }

    [HttpPost("commands/fanout/global")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> SendFanoutCommandGlobal([FromBody] SendGlobalFanoutCommand cmd, CancellationToken ct = default)
    {
        var result = await _mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: dto => Accepted(dto),
            failure: errors => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = errors[0].Message }));
    }

    // ── Maintenance ───────────────────────────────────────────────────────

    [HttpPatch("{id:guid}/maintenance")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SetMaintenance(Guid id, [FromBody] SetAgentMaintenanceRequest request, CancellationToken ct = default)
    {
        var userId = HttpContext.Items["UserId"] is Guid uid ? uid : Guid.Empty;
        var result = await _mediator.Send(new SetAgentMaintenanceCommand(id, request.Enabled, request.Reason, request.UntilUtc, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpPatch("maintenance/bulk")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SetMaintenanceBulk([FromBody] SetBulkAgentsMaintenanceRequest request, CancellationToken ct = default)
    {
        if (request.AgentIds is null || request.AgentIds.Count == 0)
            return BadRequest(new { error = "Selecione ao menos um agente." });
        if (request.AgentIds.Count > 500)
            return BadRequest(new { error = "Máximo de 500 agentes por operação." });

        var userId = HttpContext.Items["UserId"] is Guid uid ? uid : Guid.Empty;
        var result = await _mediator.Send(
            new SetScopeMaintenanceCommand("Bulk", null, request.AgentIds, request.Enabled, request.Reason, request.UntilUtc, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    // ── Power Management ──────────────────────────────────────────────────

    [HttpPost("{id:guid}/restart")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RestartAgent(Guid id, [FromBody] RestartAgentCommand? cmd)
    {
        // Corpo opcional: o endpoint é um "trigger" (POST sem body é uso legítimo
        // do console/CLI) — sem isso um POST sem corpo devolvia 415 em vez de
        // executar com os defaults do comando.
        var result = await _mediator.Send((cmd ?? new RestartAgentCommand(id)) with { AgentId = id });
        return result.Match<IActionResult>(
            success: commandId => Accepted(new { agentId = id, commandType = "restart", commandId }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpPost("{id:guid}/shutdown")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> ShutdownAgent(Guid id, [FromBody] ShutdownAgentCommand cmd)
    {
        var result = await _mediator.Send(cmd with { AgentId = id });
        return result.Match<IActionResult>(
            success: commandId => Accepted(new { agentId = id, commandType = "shutdown", commandId }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Comando genérico de energia. Verbos expostos: <c>restart-firmware</c>
    /// (setup do firmware — exclusivo de boot UEFI), <c>restart-advanced</c>
    /// (Opções Avançadas de inicialização / WinRE), <c>cancel</c> (cancela
    /// desligamento/reinício pendente) e <c>lock</c> (bloqueia a sessão).
    /// O agent valida a capacidade de cada verbo e devolve falha tipada.
    /// </summary>
    [HttpPost("{id:guid}/power")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> PowerAction(Guid id, [FromBody] PowerActionCommand cmd)
    {
        // Fail-fast do campo obrigatório: sem isto um payload sem "action" só
        // falharia no validador do dispatcher (InvalidOperationException -> 500).
        if (string.IsNullOrWhiteSpace(cmd.Action))
            return BadRequest(new { error = "field 'action' is required." });

        var result = await _mediator.Send(cmd with { AgentId = id });
        return result.Match<IActionResult>(
            success: commandId => Accepted(new { agentId = id, commandType = "poweraction", action = cmd.Action, commandId }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>
    /// Recuperação de fábrica do agente: o agente apaga toda a configuração
    /// local (ProgramData/Discovery), limpa o cache de artefatos P2P
    /// (Windows/Temp/Discovery) e reinicia o próprio serviço, PRESERVANDO
    /// apenas o token de comunicação com a API e o endereço do servidor.
    ///
    /// Ação destrutiva no cliente (perde logs, histórico local e caches) e
    /// irreversível — a UI exige confirmação com o nome do agente.
    ///
    /// Corpo OPCIONAL: a omissão é o caminho mais seguro (limpar tudo e
    /// reiniciar o serviço). Não existe campo obrigatório de propósito — uma
    /// falha de validação no dispatcher vira InvalidOperationException, isto é,
    /// HTTP 500.
    /// </summary>
    [HttpPost("{id:guid}/recovery")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RecoverAgent(Guid id, [FromBody] RecoveryAgentCommand? cmd)
    {
        var result = await _mediator.Send((cmd ?? new RecoveryAgentCommand(id)) with { AgentId = id });
        return result.Match<IActionResult>(
            // Devolve o desfecho real (sent/queued): a UI não pode prometer uma
            // recuperação que ainda está na fila.
            success: dto => Accepted(new
            {
                agentId = id,
                commandType = "recovery",
                sent = dto.Sent,
                queued = dto.Queued,
                message = dto.Message
            }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                "Conflict" => Conflict(new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    [HttpPost("{id:guid}/wake-on-lan")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> WakeOnLan(Guid id, CancellationToken ct = default)
    {
        var result = await _mediator.Send(new WakeOnLanCommand(id), ct);
        return result.Match<IActionResult>(
            success: _ => Accepted(new { agentId = id, commandType = "wake-on-lan" }),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                "Validation" => StatusCode(StatusCodes.Status412PreconditionFailed, new { error = errors[0].Message }),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = errors[0].Message })
            });
    }

    // ── Remote Debug ──────────────────────────────────────────────────────

    [HttpPost("{id:guid}/remote-debug/start")]
    public async Task<IActionResult> StartRemoteDebug(Guid id, [FromBody] StartRemoteDebugCommand cmd)
    {
        if (HttpContext.Items["UserId"] is Guid userId)
            cmd = cmd with { AgentId = id, UserId = userId };
        else
            return Unauthorized(new { error = "User not authenticated." });

        var result = await _mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message })
                : errors[0].Code == "Forbidden" ? StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message })
                : BadRequest(new { error = errors[0].Message }));
    }

    [HttpPost("{id:guid}/remote-debug/{sessionId:guid}/stop")]
    public async Task<IActionResult> StopRemoteDebug(Guid id, Guid sessionId)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "User not authenticated." });

        var result = await _mediator.Send(new StopRemoteDebugCommand(id, sessionId, userId));
        return result.Match<IActionResult>(
            success: _ => Ok(new { sessionId, stoppedAtUtc = DateTime.UtcNow }),
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message })
                : errors[0].Code == "Forbidden" ? StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message })
                : BadRequest(new { error = errors[0].Message }));
    }

    [HttpPost("{id:guid}/remote-debug/{sessionId:guid}/nats-credentials")]
    public async Task<IActionResult> GetRemoteDebugCredentials(Guid id, Guid sessionId)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "User not authenticated." });

        var result = await _mediator.Send(new GetRemoteDebugCredentialsQuery(id, sessionId, userId));
        return result.ToActionResult();
    }

    /// <summary>
    /// Renova o TTL da sessao de debug remoto (keepalive do viewer). Sem
    /// renovacao o servidor encerra por keepalive-timeout, evitando sessao presa.
    /// </summary>
    [HttpPost("{id:guid}/remote-debug/{sessionId:guid}/renew")]
    public async Task<IActionResult> RenewRemoteDebug(Guid id, Guid sessionId)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "User not authenticated." });

        var result = await _mediator.Send(new RenewRemoteDebugCommand(id, sessionId, userId));
        return result.ToActionResult();
    }

    /// <summary>
    /// Troca o nivel de log da sessao viva, sem reiniciar. O servidor segue dono
    /// do estado/auditoria e entrega o comando ao agente pelo canal de controle.
    /// </summary>
    [HttpPut("{id:guid}/remote-debug/{sessionId:guid}/level")]
    public async Task<IActionResult> SetRemoteDebugLogLevel(Guid id, Guid sessionId, [FromBody] SetRemoteDebugLevelRequest request)
    {
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "User not authenticated." });

        var result = await _mediator.Send(new SetRemoteDebugLogLevelCommand(id, sessionId, userId, request?.LogLevel));
        return result.ToActionResult();
    }

    // ── Transfer ──────────────────────────────────────────────────────────

    [HttpPost("{agentId:guid}/transfer")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> TransferAgent(Guid agentId, [FromBody] TransferAgentCommand cmd, CancellationToken ct = default)
    {
        if (HttpContext.Items["UserId"] is Guid userId)
        {
            cmd = cmd with { AgentId = agentId, UserId = userId };
            // Motivo opcional vem do corpo; mantém só texto útil e dentro do limite da UI.
            var reason = string.IsNullOrWhiteSpace(cmd.Reason) ? null : cmd.Reason.Trim();
            if (reason is { Length: > 500 }) reason = reason[..500];
            cmd = cmd with { Reason = reason };
        }
        else
            return Unauthorized(new { error = "User not authenticated." });

        var result = await _mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "Forbidden" ? StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message })
                : BadRequest(new { error = errors[0].Message }));
    }

    [HttpPost("transfer/bulk")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> BulkTransferAgents([FromBody] BulkTransferAgentsCommand cmd, CancellationToken ct = default)
    {
        if (HttpContext.Items["UserId"] is Guid userId)
        {
            cmd = cmd with { UserId = userId };
            var bulkReason = string.IsNullOrWhiteSpace(cmd.Reason) ? null : cmd.Reason.Trim();
            if (bulkReason is { Length: > 500 }) bulkReason = bulkReason[..500];
            cmd = cmd with { Reason = bulkReason };
        }
        else
            return Unauthorized(new { error = "User not authenticated." });

        if (cmd.AgentIds is null || cmd.AgentIds.Count == 0)
            return BadRequest(new { error = "At least one agent ID is required." });
        if (cmd.AgentIds.Count > 100)
            return BadRequest(new { error = "Maximum of 100 agents per bulk transfer." });

        var result = await _mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "Forbidden"
                ? StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message })
                : BadRequest());
    }

    [HttpGet("{agentId:guid}/validate-transfer")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ValidateTransfer(Guid agentId, [FromQuery] Guid targetSiteId, CancellationToken ct = default)
    {
        // A validação de permissão depende de QUEM está pedindo; sem o UserId do token o
        // handler negaria sempre (era o bug: Guid.Empty).
        if (HttpContext.Items["UserId"] is not Guid userId)
            return Unauthorized(new { error = "User not authenticated." });

        var result = await _mediator.Send(new ValidateAgentTransferQuery(agentId, targetSiteId, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "Unauthorized"
                ? Unauthorized(new { error = errors[0].Message })
                : errors[0].Code == "Forbidden"
                    ? StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message })
                    : BadRequest(new { error = errors[0].Message }));
    }

    [HttpGet("{id:guid}/notes/page")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetNotesPage(
        Guid id,
        [FromServices] IAgentRepository agentRepo,
        [FromServices] ISiteRepository siteRepo,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (await EnsureAgentAccessAsync(id, ActionType.View, agentRepo, siteRepo) is { } denied)
            return denied;

        var result = await _mediator.Send(new ListNotesPageQuery(null, null, id, cursor, limit), ct);
        return result.ToActionResult();
    }

    [HttpGet("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetNoteById(
        Guid id,
        Guid noteId,
        [FromServices] IAgentRepository agentRepo,
        [FromServices] ISiteRepository siteRepo,
        CancellationToken ct = default)
    {
        if (await EnsureAgentAccessAsync(id, ActionType.View, agentRepo, siteRepo) is { } denied)
            return denied;

        if (!await NoteBelongsToAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var result = await _mediator.Send(new GetNoteByIdQuery(noteId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPost("{id:guid}/notes")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateNote(
        Guid id,
        [FromBody] CreateNoteRequest request,
        [FromServices] IAgentRepository agentRepo,
        [FromServices] ISiteRepository siteRepo)
    {
        if (await EnsureAgentAccessAsync(id, ActionType.Edit, agentRepo, siteRepo) is { } denied)
            return denied;

        var cmd = new CreateNoteCommand(null, null, id, request.Content, CurrentUser, request.IsPinned);
        var result = await _mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetNoteById), new { id, noteId = dto.Id }, dto),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpPut("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateNote(
        Guid id,
        Guid noteId,
        [FromBody] UpdateNoteRequest request,
        [FromServices] IAgentRepository agentRepo,
        [FromServices] ISiteRepository siteRepo,
        CancellationToken ct = default)
    {
        if (await EnsureAgentAccessAsync(id, ActionType.Edit, agentRepo, siteRepo) is { } denied)
            return denied;

        if (!await NoteBelongsToAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var cmd = new UpdateNoteCommand(noteId, request.Content, request.IsPinned);
        var result = await _mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpDelete("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteNote(
        Guid id,
        Guid noteId,
        [FromServices] IAgentRepository agentRepo,
        [FromServices] ISiteRepository siteRepo,
        CancellationToken ct = default)
    {
        if (await EnsureAgentAccessAsync(id, ActionType.Edit, agentRepo, siteRepo) is { } denied)
            return denied;

        if (!await NoteBelongsToAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var result = await _mediator.Send(new DeleteNoteCommand(noteId), ct);
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }
}