using Discovery.Api.Filters;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.AutomationScripts.Commands;
using Discovery.Core.Cqrs.CustomFields.Queries;
using Discovery.Core.Cqrs.AutomationScripts.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Cqrs.AutomationScripts;
using Mediator;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/automation/scripts")]
public class AutomationScriptsController(
    IMediator mediator,
    IScopeContext scopeContext,
    IAutomationScriptService scriptService,
    ISiteRepository siteRepo) : ControllerBase
{
    [HttpGet]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAll(
        [FromQuery] Guid? clientId = null,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50,
        [FromQuery] bool activeOnly = true,
        [FromQuery] string? search = null,
        [FromQuery] AutomationScriptType? scriptType = null)
    {
        var result = await mediator.Send(new ListAutomationScriptsQuery(
            clientId,
            cursor,
            Math.Clamp(limit, 1, 200),
            activeOnly,
            search,
            scriptType));
        return result.ToActionResult();
    }

    [HttpGet("{id:guid}")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetById(Guid id)
    {
        var result = await mediator.Send(new GetAutomationScriptByIdQuery(id));
        return result.Match<IActionResult>(success: Ok, failure: MapFailure);
    }

    [HttpPost]
    [RequirePermission(ResourceType.Automation, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> Create([FromBody] CreateAutomationScriptCommand cmd)
    {
        var result = await mediator.Send(cmd with
        {
            ChangedBy = CurrentActor(),
            IpAddress = ClientIp(),
            CorrelationId = CorrelationId()
        });
        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetById), new { id = dto.Id }, dto),
            failure: MapFailure);
    }

    /// <summary>Campos customizados vinculados a este script (visão reversa).</summary>
    [HttpGet("{id:guid}/custom-fields")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCustomFields(Guid id)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.View);
        var script = await scriptService.GetByIdAsync(id, includeInactive: true);
        if (script is null || !await AutomationScriptReadAccess.AllowsAsync(access, script.ClientId, siteRepo))
            return NotFound();

        var result = await mediator.Send(new ListCustomFieldsQuery(null, false, null, id));
        return result.ToActionResult();
    }

    [HttpPut("{id:guid}")]
    [RequirePermission(ResourceType.Automation, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateAutomationScriptCommand cmd)
    {
        var result = await mediator.Send(cmd with
        {
            Id = id,
            ChangedBy = CurrentActor(),
            IpAddress = ClientIp(),
            CorrelationId = CorrelationId()
        });
        return result.Match<IActionResult>(success: Ok, failure: MapFailure);
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Automation, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] string? reason = null)
    {
        var result = await mediator.Send(new DeleteAutomationScriptCommand(
            id,
            reason,
            CurrentActor(),
            ClientIp(),
            CorrelationId()));
        return result.Match<IActionResult>(success: _ => NoContent(), failure: MapFailure);
    }

    /// <summary>
    /// Trilha de auditoria do script (quem mudou o quê e quando). Consumida pelo
    /// modal "Auditoria do script" e pela página /automation/audit.
    /// </summary>
    [HttpGet("{id:guid}/audit")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAudit(Guid id, [FromQuery] int limit = 50)
    {
        var result = await mediator.Send(new GetAutomationScriptAuditQuery(id, Math.Clamp(limit, 1, 200)));
        return result.ToActionResult();
    }

    /// <summary>
    /// Payload de consumo do script: conteúdo + hash SHA-256 — o mesmo material que
    /// o agent recebe — e registra um evento "Consumed" na auditoria. Usado para
    /// conferir/exportar o script sem executá-lo.
    /// </summary>
    [HttpGet("{id:guid}/consume")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> Consume(Guid id)
    {
        var result = await mediator.Send(new GetAutomationScriptConsumeQuery(id, CurrentActor(), ClientIp(), CorrelationId()));
        return result.Match<IActionResult>(success: Ok, failure: MapFailure);
    }

    /// <summary>
    /// Lista os campos customizados cadastrados no sistema (Agente/Cliente/Site)
    /// para auxiliar a autoria de scripts e inserção de snippets.
    /// </summary>
    [HttpGet("available-custom-fields")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAvailableCustomFields(
        [FromQuery] Guid? scriptId = null,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 15,
        [FromQuery] string? search = null,
        [FromQuery] string? capability = null,
        [FromQuery] bool boundOnly = false)
    {
        var result = await mediator.Send(new GetAvailableScriptCustomFieldsQuery(
            scriptId,
            cursor,
            Math.Clamp(limit, 1, 200),
            search,
            capability,
            boundOnly));
        return result.Match<IActionResult>(success: Ok, failure: MapFailure);
    }

    /// <summary>
    /// Histórico de execuções vinculadas a este script (RunNow e tarefas agendadas).
    /// </summary>
    [HttpGet("{id:guid}/executions")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetExecutions(
        Guid id,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 15,
        [FromQuery] AutomationExecutionStatus? status = null,
        [FromQuery] string? search = null)
    {
        var result = await mediator.Send(new GetScriptExecutionHistoryQuery(
            id,
            cursor,
            Math.Clamp(limit, 1, 200),
            status,
            search));
        return result.Match<IActionResult>(success: Ok, failure: MapFailure);
    }

    /// <summary>
    /// Executa um teste/debug do rascunho atual de script em um agente online.
    /// Com DryRun=true (padrão), intercepta gravações MDZ_COLLECT sem alterar o banco.
    /// </summary>
    [HttpPost("test")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> TestScript([FromBody] TestAutomationScriptRequest request)
    {
        var result = await mediator.Send(new TestAutomationScriptCommand(
            request.AgentId,
            request.ScriptId,
            request.Name,
            request.ScriptType,
            request.Content,
            request.ParameterDefinitions,
            request.Parameters,
            request.DryRun,
            request.TimeoutSeconds));
        return result.Match<IActionResult>(success: Ok, failure: MapFailure);
    }

    /// <summary>
    /// Consulta o resultado e o preview de gravação de campos de um teste de script.
    /// </summary>
    [HttpGet("test/{commandId:guid}")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> GetTestResult(Guid commandId, [FromQuery] Guid? scriptId = null)
    {
        var result = await mediator.Send(new GetScriptTestResultQuery(commandId, scriptId));
        return result.Match<IActionResult>(success: Ok, failure: MapFailure);
    }

    private IActionResult MapFailure(IReadOnlyList<Error> errors)
    {
        var body = new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) };
        return errors[0].Code switch
        {
            "NotFound" => NotFound(body),
            "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, body),
            _ => BadRequest(body)
        };
    }

    /// <summary>Ator da ação para auditoria (mesma convenção de AgentLabelsController).</summary>
    private string CurrentActor()
        => HttpContext?.Items["UserId"] is Guid userId
            ? $"user:{userId}"
            : HttpContext?.Items["Username"] as string ?? "system";

    private string? ClientIp() => HttpContext?.Connection.RemoteIpAddress?.ToString();

    private string CorrelationId()
        => HttpContext is not null && Request.Headers.TryGetValue("X-Correlation-Id", out var values) && !string.IsNullOrWhiteSpace(values.ToString())
            ? values.ToString()
            : "api";
}
