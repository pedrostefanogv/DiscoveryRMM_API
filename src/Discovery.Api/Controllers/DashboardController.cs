using Discovery.Core.Cqrs.Dashboard.Queries;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces.Auth;
using Discovery.Api.Filters;
using Mediator;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}")]
public class DashboardController : ControllerBase
{
    private readonly IMediator _mediator;

    public DashboardController(
        IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet("dashboard/global/summary")]
    [RequirePermission(ResourceType.Dashboard, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetGlobalSummary([FromQuery] string? window = null, CancellationToken cancellationToken = default)
    {
        if (!TryParseWindow(window, out var parsedWindow, out var error))
            return BadRequest(new { error });

        var query = new GetGlobalSummaryQuery(parsedWindow);
        var result = await _mediator.Send(query, cancellationToken);
        return result.ToActionResult();
    }

    [HttpGet("clients/{clientId:guid}/dashboard/summary")]
    [RequirePermission(ResourceType.Dashboard, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetClientSummary(Guid clientId, [FromQuery] string? window = null, CancellationToken cancellationToken = default)
    {
        if (!TryParseWindow(window, out var parsedWindow, out var error))
            return BadRequest(new { error });

        var query = new GetClientSummaryQuery(clientId, parsedWindow);
        var result = await _mediator.Send(query, cancellationToken);
        return result.ToActionResult();
    }

    [HttpGet("clients/{clientId:guid}/sites/{siteId:guid}/dashboard/summary")]
    [RequirePermission(ResourceType.Dashboard, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetSiteSummary(
        Guid clientId,
        Guid siteId,
        [FromQuery] string? window = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseWindow(window, out var parsedWindow, out var error))
            return BadRequest(new { error });

        var query = new GetSiteSummaryQuery(clientId, siteId, parsedWindow);
        var result = await _mediator.Send(query, cancellationToken);
        return result.ToActionResult();
    }

    [HttpGet("dashboard/service-board")]
    [RequireUserAuth]
    public async Task<IActionResult> GetServiceBoard(
        [FromServices] IScopeContext scopeContext,
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        [FromQuery] int limit = 50,
        [FromQuery] int? pageSize = null,
        [FromQuery] int page = 1,
        [FromQuery] string? lens = null,
        [FromQuery] Guid? departmentId = null,
        [FromQuery] Guid? assignedToUserId = null,
        [FromQuery] string? kinds = null,
        [FromQuery] string? severity = null,
        [FromQuery] string? slaStatus = null,
        [FromQuery] string? search = null,
        [FromQuery] bool includeManagerMetrics = false,
        CancellationToken cancellationToken = default)
    {
        if (HttpContext.Items["UserId"] is Guid userId)
        {
            scopeContext.SetUserId(userId);
        }

        var effectiveLimit = pageSize ?? limit;
        var result = await _mediator.Send(new GetServiceBoardQuery(
            clientId,
            siteId,
            effectiveLimit,
            page,
            lens,
            departmentId,
            assignedToUserId,
            kinds,
            severity,
            slaStatus,
            search,
            includeManagerMetrics), cancellationToken);

        if (result.IsSuccess && result.Value is not null && !string.IsNullOrWhiteSpace(result.Value.ETag))
        {
            var etag = result.Value.ETag;
            Response.Headers.ETag = etag;
            Response.Headers.CacheControl = "private, no-cache";

            if (Request.Headers.TryGetValue("If-None-Match", out var ifNoneMatch) &&
                ifNoneMatch.Any(v => string.Equals(v?.Trim(), etag, StringComparison.Ordinal)))
            {
                return StatusCode(StatusCodes.Status304NotModified);
            }
        }

        return result.ToActionResult();
    }

    private static bool TryParseWindow(string? window, out TimeSpan parsedWindow, out string? error)
    {
        var normalized = window?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            parsedWindow = TimeSpan.FromHours(24);
            error = null;
            return true;
        }

        if (normalized.Equals("24h", StringComparison.OrdinalIgnoreCase))
        {
            parsedWindow = TimeSpan.FromHours(24);
            error = null;
            return true;
        }

        if (normalized.Equals("7d", StringComparison.OrdinalIgnoreCase))
        {
            parsedWindow = TimeSpan.FromDays(7);
            error = null;
            return true;
        }

        if (normalized.Equals("30d", StringComparison.OrdinalIgnoreCase))
        {
            parsedWindow = TimeSpan.FromDays(30);
            error = null;
            return true;
        }

        parsedWindow = TimeSpan.Zero;
        error = "Invalid window. Allowed values: 24h, 7d, 30d.";
        return false;
    }
}
