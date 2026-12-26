using Discovery.Core.Cqrs.Sites.Commands;
using Discovery.Core.Cqrs.Sites.Queries;
using Discovery.Core.Cqrs.Sites.PowerManagement.Commands;
using Discovery.Core.Cqrs.Notes.Commands;
using Discovery.Core.Cqrs.Notes.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Api.Controllers.Sites;
using Discovery.Api.Filters;
using Mediator;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/clients/{clientId:guid}/[controller]")]
public class SitesController(IMediator mediator, INoteService noteService) : ControllerBase
{
    /// <summary>
    /// Busca a nota e valida que ela pertence ao site da rota, prevenindo IDOR.
    /// </summary>
    private async Task<bool> NoteBelongsToSiteAsync(Guid noteId, Guid siteId, CancellationToken ct = default)
    {
        var note = await noteService.GetByIdAsync(noteId, ct);
        return note is not null && note.SiteId == siteId;
    }

    [HttpGet]
    [RequirePermission(ResourceType.Sites, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetByClient(Guid clientId, [FromQuery] bool includeInactive = false)
    {
        var result = await mediator.Send(new GetSitesByClientQuery(clientId, includeInactive));
        return result.ToActionResult();
    }

    /// <summary>
    /// Lista global de sites (escopada pelas permissões do usuário) usada pela
    /// tela /sites — evita o N+1 de buscar sites cliente a cliente.
    /// </summary>
    [HttpGet("/api/v{version:apiVersion}/sites")]
    [RequirePermission(ResourceType.Sites, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAll([FromQuery] bool includeInactive = false)
    {
        var result = await mediator.Send(new GetAllSitesQuery(includeInactive));
        return result.ToActionResult();
    }

    [HttpGet("{id:guid}")]
    [RequirePermission(ResourceType.Sites, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetById(Guid clientId, Guid id)
    {
        var result = await mediator.Send(new GetSiteByIdQuery(clientId, id));
        return result.Match<IActionResult>(success: Ok, failure: _ => NotFound());
    }

    [HttpPost]
    [RequirePermission(ResourceType.Sites, ActionType.Create, ScopeSource.FromRoute)]
    public async Task<IActionResult> Create(Guid clientId, [FromBody] CreateSiteRequest request)
    {
        var cmd = new CreateSiteCommand(clientId, request.Name, request.Notes);
        var result = await mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: created => CreatedAtAction(nameof(GetById), new { clientId, id = created.Id }, created),
            failure: Problem);
    }

    [HttpPut("{id:guid}")]
    [RequirePermission(ResourceType.Sites, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> Update(Guid clientId, Guid id, [FromBody] UpdateSiteRequest request)
    {
        var cmd = new UpdateSiteCommand(clientId, id, request.Name, request.Notes, request.IsActive);
        var result = await mediator.Send(cmd);
        return result.Match<IActionResult>(success: Ok, failure: _ => NotFound());
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Sites, ActionType.Delete, ScopeSource.FromRoute)]
    public async Task<IActionResult> Delete(Guid clientId, Guid id)
    {
        var result = await mediator.Send(new DeleteSiteCommand(clientId, id));
        return result.Match<IActionResult>(success: _ => NoContent(), failure: _ => NotFound());
    }

    [HttpGet("{id:guid}/custom-fields")]
    [RequirePermission(ResourceType.Sites, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetCustomFieldValues(
        Guid clientId, Guid id, [FromQuery] bool includeSecrets = true, [FromQuery] bool includeHidden = false, CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetSiteCustomFieldsQuery(clientId, id, includeSecrets, includeHidden), ct);
        return result.Match<IActionResult>(success: Ok, failure: _ => NotFound());
    }

    /// <summary>Schema dos campos do site para o card do detalhe (só webRead; segredos mascarados).</summary>
    [HttpGet("{id:guid}/custom-fields/schema")]
    [RequirePermission(ResourceType.Sites, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetCustomFieldSchema(
        Guid clientId, Guid id, [FromQuery] bool includeSecrets = false, CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetSiteCustomFieldSchemaQuery(clientId, id, includeSecrets), ct);
        return result.Match<IActionResult>(success: Ok, failure: _ => NotFound());
    }

    [HttpPut("{id:guid}/custom-fields/{definitionId:guid}")]
    [RequirePermission(ResourceType.Sites, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> UpsertCustomFieldValue(
        Guid clientId, Guid id, Guid definitionId,
        [FromBody] UpsertSiteCustomFieldValueRequest request, CancellationToken ct = default)
    {
        var username = HttpContext.Items["Username"] as string ?? "api";
        var cmd = new UpsertSiteCustomFieldCommand(clientId, id, definitionId, request.Value.GetRawText(), username);
        var result = await mediator.Send(cmd, ct);
        return result.ToActionResult();
    }

    // ── Notes ────────────────────────────────────────────────────────────

    [HttpGet("{id:guid}/notes/page")]
    [RequirePermission(ResourceType.Sites, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetNotesPage(
        Guid clientId, Guid id,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        var result = await mediator.Send(new ListNotesPageQuery(null, id, null, cursor, limit), ct);
        return result.ToActionResult();
    }

    [HttpGet("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Sites, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetNoteById(Guid clientId, Guid id, Guid noteId, CancellationToken ct = default)
    {
        if (!await NoteBelongsToSiteAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var result = await mediator.Send(new GetNoteByIdQuery(noteId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound() : BadRequest());
    }

    [HttpPost("{id:guid}/notes")]
    [RequirePermission(ResourceType.Sites, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> CreateNote(
        Guid clientId, Guid id, [FromBody] CreateNoteRequest request, CancellationToken ct = default)
    {
        var source = HttpContext.Items["Username"] as string ?? "api";
        var cmd = new CreateNoteCommand(null, id, null, request.Content, source, request.IsPinned);
        var result = await mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetNoteById), new { clientId, id, noteId = dto.Id }, dto),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpPut("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Sites, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> UpdateNote(
        Guid clientId, Guid id, Guid noteId, [FromBody] UpdateNoteRequest request, CancellationToken ct = default)
    {
        if (!await NoteBelongsToSiteAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var cmd = new UpdateNoteCommand(noteId, request.Content, request.IsPinned);
        var result = await mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound() : BadRequest());
    }

    [HttpDelete("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Sites, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> DeleteNote(
        Guid clientId, Guid id, Guid noteId, CancellationToken ct = default)
    {
        if (!await NoteBelongsToSiteAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var result = await mediator.Send(new DeleteNoteCommand(noteId), ct);
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: _ => NotFound());
    }

    // ── Power Management (todos os agentes do site) ─────────────────────

    [HttpPost("{id:guid}/power/restart")]
    // ESCOPO: energia e operação em MASSA (todos os agentes do site). Antes usava o
    // default Global — ou seja, as ações MAIS destrutivas do controller exigiam o
    // escopo MAIS amplo, o inverso de menor privilégio; enquanto o Delete (:81), menos
    // destrutivo, já aceitava escopo do cliente. Agora alinha com os irmãos
    // (GetById :53, Update :72, Delete :81), que usam FromRoute nesta mesma rota
    // "clients/{clientId}/sites/{id}".
    //
    // LIMITE CONHECIDO (travado por SitePowerScopeTests.FromRoute_com_clientId_e_id_...):
    // ResolveScopeFromRoute (AuthFilters.cs:327-364) procura primeiro "siteId" e
    // depois "clientId". Como esta action recebe (clientId, id) e NÃO "siteId", o
    // resolvedor para em AuthFilters.cs:345 e devolve ScopeLevel.Client com
    // scopeId = clientId — o {id} do site NÃO é aplicado pelo filtro. A autorização
    // fica no grão de CLIENTE, idêntica à do Delete. A posse do site continua
    // verificada a jusante, pelos handlers (SiteRestartCommand resolve o site dentro
    // do cliente da rota). Para exigir grão de SITE seria preciso renomear o
    // parâmetro da rota para "siteId" — mudança de contrato, fora deste patch.
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.FromRoute)]
    public async Task<IActionResult> RestartSite(Guid clientId, Guid id, [FromBody] SiteRestartRequest request, CancellationToken ct = default)
    {
        var cmd = new SiteRestartCommand(id, request.DelaySeconds, request.Force, request.NotifyUser, request.Message);
        var result = await mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: dto => Accepted(dto),
            failure: errors => FirstErrorResult(errors));
    }

    [HttpPost("{id:guid}/power/shutdown")]
    // Mesma correção de escopo do RestartSite (ver comentário acima): energia em massa
    // deixa de exigir atribuição Global e passa a aceitar o escopo do cliente da rota,
    // como o Delete (:81). O resolvedor entrega ScopeLevel.Client (grão de cliente).
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.FromRoute)]
    public async Task<IActionResult> ShutdownSite(Guid clientId, Guid id, [FromBody] SiteShutdownRequest request, CancellationToken ct = default)
    {
        var cmd = new SiteShutdownCommand(id, request.DelaySeconds, request.Force, request.NotifyUser, request.Message);
        var result = await mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: dto => Accepted(dto),
            failure: errors => FirstErrorResult(errors));
    }

    [HttpPost("{id:guid}/power/wake-on-lan")]
    // Mesma correção de escopo (ver RestartSite). Wake-on-LAN não é destrutivo, mas
    // pertence à mesma família de energia em massa e estava com o mesmo Global
    // implícito; alinhado por consistência com os irmãos.
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.FromRoute)]
    public async Task<IActionResult> WakeOnLanSite(Guid clientId, Guid id, CancellationToken ct = default)
    {
        var result = await mediator.Send(new SiteWakeOnLanCommand(id), ct);
        return result.Match<IActionResult>(
            success: dto => Accepted(dto),
            failure: errors => FirstErrorResult(errors));
    }

    [HttpPatch("/api/v{version:apiVersion}/sites/{id:guid}/maintenance")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SetSiteMaintenance(Guid id, [FromBody] SetAgentMaintenanceRequest request, CancellationToken ct = default)
    {
        var userId = HttpContext.Items["UserId"] is Guid uid ? uid : Guid.Empty;
        var result = await mediator.Send(
            new Discovery.Core.Cqrs.Agents.Maintenance.Commands.SetScopeMaintenanceCommand(
                "Site", id, null, request.Enabled, request.Reason, request.UntilUtc, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    private IActionResult FirstErrorResult(IReadOnlyList<Discovery.Core.Cqrs.Error> errors)
    {
        var first = errors[0];
        return first.Code switch
        {
            "NotFound" => NotFound(new { errors }),
            "Validation" => StatusCode(StatusCodes.Status412PreconditionFailed, new { error = first.Message }),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = first.Message })
        };
    }

    private IActionResult Problem(IReadOnlyList<Discovery.Core.Cqrs.Error> errors)
    {
        return Problem(errors[0].Message, statusCode: 400);
    }
}

public record CreateSiteRequest(string Name, string? Notes);
public record UpdateSiteRequest(string Name, string? Notes, bool IsActive);
public record UpsertSiteCustomFieldValueRequest(System.Text.Json.JsonElement Value);
