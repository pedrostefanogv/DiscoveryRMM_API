using Asp.Versioning;
using Discovery.Api.Middleware;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Discovery.Api.Controllers;

/// <summary>
/// Endpoints públicos e isolados de pareamento/exibição de TVs (Wallboards).
/// - /pair/start e /pair/poll: sem auth, protegidos por rate limit + deviceSecret em RAM.
/// - /me e /me/data/{explorerId}: exigem EXCLUSIVAMENTE X-Display-Token validado pelo
///   DisplayTokenAuthMiddleware (nunca aceitam JWT nem alteram filtros/datasets).
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/displays")]
[AllowAnonymous]
public sealed class WallboardPublicController(WallboardService wallboardService) : ControllerBase
{
    [HttpPost("pair/start")]
    [EnableRateLimiting("DisplaysPairStart")]
    public async Task<IActionResult> StartPairing(CancellationToken ct)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        if (Request.Headers.TryGetValue("Origin", out var origHeader) && !string.IsNullOrWhiteSpace(origHeader))
            origin = origHeader.ToString().Trim();

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var ua = Request.Headers.UserAgent.ToString();

        Response.Headers.CacheControl = "no-store, private";
        var result = await wallboardService.StartPairingAsync(ip, ua, origin, ct);
        return Ok(result);
    }

    [HttpPost("pair/poll")]
    [EnableRateLimiting("DisplaysPairPoll")]
    public async Task<IActionResult> PollPairing([FromBody] PollDisplayPairingRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store, private";
        var result = await wallboardService.PollPairingAsync(request, ct);
        return result.Status switch
        {
            "approved" => Ok(result),
            "pending" => StatusCode(StatusCodes.Status202Accepted, result),
            "denied" => StatusCode(StatusCodes.Status403Forbidden, result),
            _ => StatusCode(StatusCodes.Status410Gone, result)
        };
    }

    [HttpGet("me")]
    [EnableRateLimiting("DisplaysMe")]
    public async Task<IActionResult> GetMyConfig(CancellationToken ct)
    {
        if (HttpContext.Items[DisplayTokenAuthMiddleware.DisplayDeviceItemKey] is not DisplayDevice device)
            return Unauthorized(new { error = "display_token_missing" });

        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString();
        var etag = $"\"v{device.ConfigVersion}\"";
        if (Request.Headers.IfNoneMatch.Any(v => v == etag))
        {
            await wallboardService.TouchHeartbeatAsync(device, clientIp, ct);
            return StatusCode(StatusCodes.Status304NotModified);
        }

        Response.Headers.CacheControl = "no-store, private";
        Response.Headers.ETag = etag;
        var config = await wallboardService.BuildPublicConfigAsync(device, clientIp, ct);
        return Ok(config);
    }

    [HttpGet("me/data/{explorerId:guid}")]
    [EnableRateLimiting("DisplaysMe")]
    public async Task<IActionResult> GetMyData(Guid explorerId, CancellationToken ct)
    {
        if (HttpContext.Items[DisplayTokenAuthMiddleware.DisplayDeviceItemKey] is not DisplayDevice device)
            return Unauthorized(new { error = "display_token_missing" });

        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString();
        try
        {
            var (payload, etag, cacheHit) = await wallboardService.GetDisplayDataAsync(device, explorerId, clientIp, ct);
            if (Request.Headers.IfNoneMatch.Any(v => v == etag))
                return StatusCode(StatusCodes.Status304NotModified);

            Response.Headers.CacheControl = "no-store, private";
            Response.Headers.ETag = etag;
            Response.Headers["X-Wallboard-Cache"] = cacheHit ? "HIT" : "MISS";
            return Ok(payload);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "display_scope_invalid", message = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }
}
