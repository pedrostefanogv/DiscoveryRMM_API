using Discovery.Core.Cqrs.Clients.Commands;
using Discovery.Core.Cqrs.Clients.Queries;
using Discovery.Core.Cqrs.Notes.Commands;
using Discovery.Core.Cqrs.Notes.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Api.Filters;
using Mediator;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/[controller]")]
public class ClientsController(IMediator mediator, INoteService noteService) : ControllerBase
{
    /// <summary>Username do usuário autenticado (ou fallback).</summary>
    private string CurrentUser => HttpContext.Items["Username"] as string ?? "api";

    /// <summary>Valida que a nota pertence ao client da rota, prevenindo IDOR.</summary>
    private async Task<bool> NoteBelongsToAsync(Guid noteId, Guid clientId, CancellationToken ct = default)
    {
        var note = await noteService.GetByIdAsync(noteId, ct);
        return note is not null && note.ClientId == clientId;
    }

    private async Task<IActionResult?> EnsureClientAccessAsync(Guid clientId, ActionType action, IScopeContext scopeContext)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Clients, action);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(clientId))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Você não tem acesso a este cliente." });
        return null;
    }

    [HttpGet]
    [RequirePermission(ResourceType.Clients, ActionType.View, ScopeSource.AccessList)]
    [Microsoft.AspNetCore.OutputCaching.OutputCache(PolicyName = "Medium")]
    public async Task<IActionResult> GetAll([FromQuery] bool includeInactive = false)
    {
        var result = await mediator.Send(new GetAllClientsQuery(includeInactive));
        return result.ToActionResult();
    }

    [HttpGet("{id:guid}")]
    [RequirePermission(ResourceType.Clients, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetById(Guid id)
    {
        var result = await mediator.Send(new GetClientByIdQuery(id));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => Problem(errors)
            });
    }

    [HttpPost]
    [RequirePermission(ResourceType.Clients, ActionType.Create, ScopeSource.Global)]
    public async Task<IActionResult> Create([FromBody] CreateClientRequest request)
    {
        var cmd = new CreateClientCommand(request.Name, request.Notes);
        var result = await mediator.Send(cmd);

        // Validar o resultado ANTES de ler Value: em falha de validação o acesso
        // result.Value!.Id lançava NullReferenceException (500) em vez do 400
        // com o motivo.
        if (result.IsFailure)
            return result.ToActionResult();

        var created = result.Value!;
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    [HttpPut("{id:guid}")]
    [RequirePermission(ResourceType.Clients, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateClientRequest request)
    {
        var cmd = new UpdateClientCommand(id, request.Name, request.Notes, request.IsActive);
        var result = await mediator.Send(cmd);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => Problem(errors)
            });
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Clients, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Delete(Guid id)
    {
        var result = await mediator.Send(new DeleteClientCommand(id));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => Problem(errors)
            });
    }

    [HttpGet("{id:guid}/notes/page")]
    [RequirePermission(ResourceType.Clients, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetNotesPage(
        Guid id,
        [FromServices] IScopeContext scopeContext,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (await EnsureClientAccessAsync(id, ActionType.View, scopeContext) is { } denied)
            return denied;

        var result = await mediator.Send(new ListNotesPageQuery(id, null, null, cursor, limit), ct);
        return result.ToActionResult();
    }

    [HttpPost("{id:guid}/notes")]
    [RequirePermission(ResourceType.Clients, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateNote(
        Guid id,
        [FromBody] CreateNoteRequest request,
        [FromServices] IScopeContext scopeContext,
        CancellationToken ct = default)
    {
        if (await EnsureClientAccessAsync(id, ActionType.Edit, scopeContext) is { } denied)
            return denied;

        var source = CurrentUser;
        var cmd = new CreateNoteCommand(id, null, null, request.Content, source, request.IsPinned);
        var result = await mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetNoteById), new { id, noteId = dto.Id }, dto),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpGet("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Clients, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetNoteById(
        Guid id,
        Guid noteId,
        [FromServices] IScopeContext scopeContext,
        CancellationToken ct = default)
    {
        if (await EnsureClientAccessAsync(id, ActionType.View, scopeContext) is { } denied)
            return denied;

        if (!await NoteBelongsToAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var result = await mediator.Send(new GetNoteByIdQuery(noteId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound() : BadRequest());
    }

    [HttpPut("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Clients, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateNote(
        Guid id,
        Guid noteId,
        [FromBody] UpdateNoteRequest request,
        [FromServices] IScopeContext scopeContext,
        CancellationToken ct = default)
    {
        if (await EnsureClientAccessAsync(id, ActionType.Edit, scopeContext) is { } denied)
            return denied;

        if (!await NoteBelongsToAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var cmd = new UpdateNoteCommand(noteId, request.Content, request.IsPinned);
        var result = await mediator.Send(cmd, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound() : BadRequest());
    }

    [HttpDelete("{id:guid}/notes/{noteId:guid}")]
    [RequirePermission(ResourceType.Clients, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteNote(
        Guid id,
        Guid noteId,
        [FromServices] IScopeContext scopeContext,
        CancellationToken ct = default)
    {
        if (await EnsureClientAccessAsync(id, ActionType.Edit, scopeContext) is { } denied)
            return denied;

        if (!await NoteBelongsToAsync(noteId, id, ct))
            return NotFound(new { errors = new[] { new { code = "NotFound", message = $"Note {noteId} not found" } } });

        var result = await mediator.Send(new DeleteNoteCommand(noteId), ct);
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: _ => NotFound());
    }

    [HttpGet("{id:guid}/custom-fields")]
    [RequirePermission(ResourceType.Clients, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCustomFieldValues(Guid id, [FromQuery] bool includeSecrets = true, [FromQuery] bool includeHidden = false, CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetClientCustomFieldsQuery(id, includeSecrets, includeHidden), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => Problem(errors)
            });
    }

    /// <summary>Schema dos campos do cliente para o card do detalhe (só webRead; segredos mascarados).</summary>
    [HttpGet("{id:guid}/custom-fields/schema")]
    [RequirePermission(ResourceType.Clients, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCustomFieldSchema(Guid id, [FromQuery] bool includeSecrets = false, CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetClientCustomFieldSchemaQuery(id, includeSecrets), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => Problem(errors)
            });
    }

    [HttpPut("{id:guid}/custom-fields/{definitionId:guid}")]
    [RequirePermission(ResourceType.Clients, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpsertCustomFieldValue(
        Guid id, Guid definitionId,
        [FromBody] UpsertClientCustomFieldValueRequest request,
        CancellationToken ct = default)
    {
        var username = HttpContext.Items["Username"] as string ?? "api";
        var cmd = new UpsertClientCustomFieldCommand(id, definitionId, request.Value.GetRawText(), username);
        var result = await mediator.Send(cmd, ct);
        return result.ToActionResult();
    }

    [HttpPatch("{id:guid}/maintenance")]
    [RequirePermission(ResourceType.Agents, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SetClientMaintenance(Guid id, [FromBody] SetAgentMaintenanceRequest request, CancellationToken ct = default)
    {
        var userId = HttpContext.Items["UserId"] is Guid uid ? uid : Guid.Empty;
        var result = await mediator.Send(
            new Discovery.Core.Cqrs.Agents.Maintenance.Commands.SetScopeMaintenanceCommand(
                "Client", id, null, request.Enabled, request.Reason, request.UntilUtc, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = errors[0].Message }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    private IActionResult Problem(IReadOnlyList<Discovery.Core.Cqrs.Error> errors)
    {
        return Problem(errors[0].Message, statusCode: 400);
    }
}

public record CreateClientRequest(string Name, string? Notes);
public record UpdateClientRequest(string Name, string? Notes, bool IsActive);
public record UpsertClientCustomFieldValueRequest(System.Text.Json.JsonElement Value);
