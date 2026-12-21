using Discovery.Api.Filters;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Interfaces.Portal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/portal-auth")]
[AllowAnonymous]
public sealed class ClientPortalAuthController(IClientPortalAuthService portalAuthService) : ControllerBase
{
    private string? RemoteIp => HttpContext.Connection.RemoteIpAddress?.ToString();
    private string? UserAgent => Request.Headers.UserAgent.FirstOrDefault();

    [HttpGet("discover")]
    public async Task<IActionResult> Discover(
        [FromQuery] string? email = null,
        [FromQuery] string? slug = null,
        CancellationToken ct = default)
    {
        var result = await portalAuthService.DiscoverAsync(Request.Host.Host, email, slug, ct);
        return ToActionResult(result);
    }

    [HttpPost("sso/start")]
    public async Task<IActionResult> StartSso(
        [FromBody] PortalSsoStartRequestDto request,
        CancellationToken ct = default)
    {
        var result = await portalAuthService.StartWebSsoAsync(request, Request.Host.Host, ct);
        return ToActionResult(result);
    }

    private static readonly HashSet<string> AllowedAuthorizePrompts =
        new(StringComparer.Ordinal) { "none", "select_account", "login" };

    [HttpGet("agent/authorize")]
    public async Task<IActionResult> AgentAuthorize(
        [FromQuery] string tx,
        [FromQuery] string? prompt = null,
        CancellationToken ct = default)
    {
        string? validatedPrompt = null;
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            var trimmed = prompt.Trim();
            if (!AllowedAuthorizePrompts.Contains(trimmed))
            {
                return BadRequest(new
                {
                    code = "invalid_prompt",
                    message = "Parâmetro prompt inválido. Valores permitidos: none, select_account, login."
                });
            }
            validatedPrompt = trimmed;
        }

        var cspNonce = HttpContext.Items["CspNonce"] as string;
        var result = await portalAuthService.BuildAgentAuthorizeDispatchAsync(tx, validatedPrompt, cspNonce, ct);
        if (!result.IsSuccess || result.Value is null)
            return ToActionResult(result);

        var dispatch = result.Value;
        if (dispatch.IsRedirect && !string.IsNullOrWhiteSpace(dispatch.RedirectUrl))
            return Redirect(dispatch.RedirectUrl);

        if (!string.IsNullOrWhiteSpace(dispatch.TargetOrigin))
            HttpContext.Items["PortalCspFormActionOrigin"] = dispatch.TargetOrigin;

        return Content(dispatch.PostHtmlBody ?? string.Empty, "text/html; charset=utf-8");
    }

    [HttpGet("oidc/callback")]
    public async Task<IActionResult> OidcCallback(
        [FromQuery] string? code = null,
        [FromQuery] string? state = null,
        [FromQuery] string? error = null,
        [FromQuery(Name = "error_description")] string? errorDescription = null,
        CancellationToken ct = default)
    {
        var outcome = await portalAuthService.HandleOidcCallbackAsync(
            code, state, error, errorDescription, RemoteIp, UserAgent, ct);
        return Redirect(outcome.RedirectUrl);
    }

    [HttpPost("saml/acs")]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> SamlAcs(
        [FromForm(Name = "SAMLResponse")] string? samlResponse = null,
        [FromForm(Name = "RelayState")] string? relayState = null,
        CancellationToken ct = default)
    {
        var outcome = await portalAuthService.HandleSamlAcsAsync(
            samlResponse, relayState, RemoteIp, UserAgent, ct);
        return Redirect(outcome.RedirectUrl);
    }

    [HttpPost("exchange")]
    public async Task<IActionResult> Exchange(
        [FromBody] PortalExchangeRequestDto request,
        CancellationToken ct = default)
    {
        var result = await portalAuthService.ExchangeWebCodeAsync(request.Code, ct);
        return ToActionResult(result);
    }

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(
        [FromBody] PortalRefreshRequestDto request,
        CancellationToken ct = default)
    {
        var result = await portalAuthService.RefreshWebAsync(request.RefreshToken, RemoteIp, UserAgent, ct);
        return ToActionResult(result);
    }

    [HttpPost("logout")]
    [RequireClientUserAuth]
    public async Task<IActionResult> Logout(
        [FromBody] PortalLogoutRequestDto? request = null,
        CancellationToken ct = default)
    {
        _ = request;
        if (HttpContext.Items["ClientUserId"] is not Guid clientUserId
            || HttpContext.Items["ClientUserClientId"] is not Guid clientId
            || HttpContext.Items["ClientUserSessionId"] is not Guid sessionId)
        {
            return Unauthorized();
        }

        await portalAuthService.LogoutWebAsync(sessionId, clientUserId, clientId, RemoteIp, UserAgent, ct);
        return NoContent();
    }

    [HttpGet("me")]
    [RequireClientUserAuth]
    public async Task<IActionResult> Me(CancellationToken ct = default)
    {
        if (HttpContext.Items["ClientUserId"] is not Guid clientUserId)
            return Unauthorized();

        var authMethod = HttpContext.Items["ClientUserAuthMethod"] as string ?? "oidc";
        var amr = new[] { HttpContext.Items["ClientUserAmr"] as string ?? authMethod };
        var result = await portalAuthService.GetMeAsync(clientUserId, authMethod, amr, ct);
        return ToActionResult(result);
    }

    private IActionResult ToActionResult<T>(PortalServiceResult<T> result)
    {
        if (result.IsSuccess)
            return Ok(result.Value);

        return StatusCode(result.StatusCode, new
        {
            code = result.ErrorCode,
            message = result.ErrorMessage,
            error = result.ErrorMessage
        });
    }
}
