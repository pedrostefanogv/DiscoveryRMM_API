using Asp.Versioning;
using Discovery.Api.Filters;
using Discovery.Core.DTOs;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;

namespace Discovery.Api.Controllers;

/// <summary>
/// Gestão interna de TVs / Wallboards autorizados (protegida pela permissão RBAC separada Displays.*).
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/displays")]
public sealed class WallboardsController(
    WallboardService wallboardService,
    IReportScopeResolver scopeResolver) : ControllerBase
{
    private Guid? CurrentUserGuid()
        => HttpContext.Items["UserId"] is Guid userId ? userId : (Guid.TryParse(User.Identity?.Name, out var parsed) ? parsed : null);

    [HttpGet]
    [RequirePermission(ResourceType.Displays, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> List(
        [FromQuery] Guid? clientId = null,
        [FromQuery] bool includeArchived = false,
        CancellationToken ct = default)
    {
        var scope = await scopeResolver.ResolveAsync(ResourceType.Reports, ActionType.View, clientId, null, ct, allowMultipleClients: true);
        if (!scope.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = scope.Error });

        var items = await wallboardService.ListAsync(clientId, scope, includeArchived, ct);
        return Ok(items);
    }

    [HttpGet("pair/{userCode}")]
    [RequirePermission(ResourceType.Displays, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> PreviewPairing(string userCode, CancellationToken ct)
    {
        var preview = await wallboardService.GetPairingPreviewAsync(userCode, ct);
        if (preview is null)
            return NotFound(new { message = "Código inválido ou expirado." });
        return Ok(preview);
    }

    [HttpPost("pair/approve")]
    [RequirePermission(ResourceType.Displays, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> ApprovePairing([FromBody] ApproveDisplayPairingRequest request, CancellationToken ct)
    {
        var userId = CurrentUserGuid();
        if (!userId.HasValue) return Unauthorized();

        var scope = await scopeResolver.ResolveAsync(ResourceType.Reports, ActionType.View, request.ClientId, request.SiteId, ct, allowMultipleClients: true);
        if (!scope.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = scope.Error });

        try
        {
            var device = await wallboardService.ApprovePairingAsync(request, scope, userId.Value, ct);
            return Ok(device);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
        catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message }); }
    }

    [HttpPut("{id:guid}")]
    [RequirePermission(ResourceType.Displays, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateDisplayDeviceRequest request, CancellationToken ct)
    {
        var userId = CurrentUserGuid();
        if (!userId.HasValue) return Unauthorized();

        var scope = await scopeResolver.ResolveAsync(ResourceType.Reports, ActionType.View, request.ClientId, request.SiteId, ct, allowMultipleClients: true);
        if (!scope.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = scope.Error });

        try
        {
            var updated = await wallboardService.UpdateAsync(id, request, scope, userId.Value, ct);
            return updated is null ? NotFound() : Ok(updated);
        }
        catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpPost("{id:guid}/renew")]
    [RequirePermission(ResourceType.Displays, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Renew(Guid id, [FromBody] RenewDisplayRequest request, CancellationToken ct)
    {
        var userId = CurrentUserGuid();
        if (!userId.HasValue) return Unauthorized();

        var scope = await scopeResolver.ResolveAsync(ResourceType.Reports, ActionType.View, null, null, ct, allowMultipleClients: true);
        if (!scope.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = scope.Error });

        var updated = await wallboardService.RenewAsync(id, request, scope, userId.Value, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpPost("{id:guid}/repair")]
    [RequirePermission(ResourceType.Displays, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Repair(Guid id, [FromBody] RepairDisplayRequest request, CancellationToken ct)
    {
        var userId = CurrentUserGuid();
        if (!userId.HasValue) return Unauthorized();

        var scope = await scopeResolver.ResolveAsync(ResourceType.Reports, ActionType.View, null, null, ct, allowMultipleClients: true);
        if (!scope.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = scope.Error });

        try
        {
            var updated = await wallboardService.RepairAsync(id, request, scope, userId.Value, ct);
            return updated is null ? NotFound() : Ok(updated);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
        catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message }); }
    }

    [HttpPost("{id:guid}/revoke")]
    [RequirePermission(ResourceType.Displays, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        var userId = CurrentUserGuid();
        if (!userId.HasValue) return Unauthorized();

        var scope = await scopeResolver.ResolveAsync(ResourceType.Reports, ActionType.View, null, null, ct, allowMultipleClients: true);
        if (!scope.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = scope.Error });

        var ok = await wallboardService.RevokeAsync(id, userId.Value, scope, ct);
        return ok ? Ok(new { revoked = true }) : NotFound();
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Displays, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Archive(Guid id, CancellationToken ct)
    {
        var scope = await scopeResolver.ResolveAsync(ResourceType.Reports, ActionType.View, null, null, ct, allowMultipleClients: true);
        if (!scope.Allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = scope.Error });

        try
        {
            var ok = await wallboardService.ArchiveAsync(id, scope, ct);
            return ok ? Ok(new { archived = true }) : NotFound();
        }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }
}
