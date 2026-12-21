using Discovery.Core.DTOs.Portal;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Discovery.Api.Controllers;

/// <summary>
/// Endpoints Broker do Portal/SSO para o Agent Windows.
/// Herda diretamente de ControllerBase (NÃO de AgentAuthControllerBase)
/// preservando os contratos de GodClassRefactorParityTests.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/agent-auth/me/portal-auth")]
[AllowAnonymous]
public class AgentAuthPortalController(IClientPortalAuthService portalAuthService) : ControllerBase
{
    private string? RemoteIp => HttpContext.Connection.RemoteIpAddress?.ToString();
    private string? UserAgent => Request.Headers.UserAgent.FirstOrDefault();

    private bool TryGetAgentId(out Guid agentId)
    {
        if (HttpContext.Items["AgentId"] is Guid id && id != Guid.Empty)
        {
            agentId = id;
            return true;
        }

        agentId = Guid.Empty;
        return false;
    }

    [HttpGet("policy")]
    public async Task<IActionResult> GetPolicy(CancellationToken ct = default)
    {
        if (!TryGetAgentId(out var agentId))
            return Unauthorized(new { error = "Agent não autenticado." });

        var result = await portalAuthService.GetAgentPolicyAsync(agentId, ct);
        return ToActionResult(result);
    }

    [HttpPost("start")]
    public async Task<IActionResult> Start(
        [FromBody] AgentPortalStartRequestDto request,
        CancellationToken ct = default)
    {
        if (!TryGetAgentId(out var agentId))
            return Unauthorized(new { error = "Agent não autenticado." });

        var result = await portalAuthService.StartAgentBrokerAsync(agentId, request, ct);
        return ToActionResult(result);
    }

    [HttpPost("exchange")]
    public async Task<IActionResult> Exchange(
        [FromBody] AgentPortalExchangeRequestDto request,
        CancellationToken ct = default)
    {
        if (!TryGetAgentId(out var agentId))
            return Unauthorized(new { error = "Agent não autenticado." });

        var result = await portalAuthService.ExchangeAgentBrokerCodeAsync(agentId, request, RemoteIp, UserAgent, ct);
        return ToActionResult(result);
    }

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(
        [FromBody] AgentPortalRefreshRequestDto request,
        CancellationToken ct = default)
    {
        if (!TryGetAgentId(out var agentId))
            return Unauthorized(new { error = "Agent não autenticado." });

        var result = await portalAuthService.RefreshAgentAsync(agentId, request.RefreshToken, RemoteIp, UserAgent, ct);
        return ToActionResult(result);
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(
        [FromBody] AgentPortalLogoutRequestDto? request = null,
        CancellationToken ct = default)
    {
        if (!TryGetAgentId(out var agentId))
            return Unauthorized(new { error = "Agent não autenticado." });

        var sessionId = HttpContext.Items["ClientUserSessionId"] as Guid?;
        await portalAuthService.LogoutAgentAsync(agentId, sessionId, request?.RefreshToken, RemoteIp, UserAgent, ct);
        return NoContent();
    }

    [HttpPost("ad-assert")]
    public async Task<IActionResult> AdAssert(
        [FromBody] AgentAdAssertRequestDto request,
        CancellationToken ct = default)
    {
        if (!TryGetAgentId(out var agentId))
            return Unauthorized(new { error = "Agent não autenticado." });

        var result = await portalAuthService.AssertAdUserAsync(agentId, request, RemoteIp, UserAgent, ct);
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

internal static class AgentEndUserContextHelper
{
    public static Guid? GetClientUserId(HttpContext context)
        => context.Items["ClientUserId"] is Guid id && id != Guid.Empty ? id : null;

    public static string? GetClientUserAuthMethod(HttpContext context)
        => context.Items["ClientUserAuthMethod"] as string;

    public static async Task<string?> ResolveClientUserNameAsync(
        HttpContext context,
        Guid? clientUserId,
        CancellationToken ct = default)
    {
        if (!clientUserId.HasValue)
            return null;

        var repo = context.RequestServices?.GetService<IClientUserRepository>();
        if (repo is null)
            return null;

        var user = await repo.GetByIdAsync(clientUserId.Value, ct);
        if (user is null)
            return null;

        return !string.IsNullOrWhiteSpace(user.FullName) ? user.FullName : user.Email;
    }

    public static async Task<IActionResult?> CheckEndUserAuthRequiredAsync(
        HttpContext context,
        Guid? siteId,
        Guid? agentId,
        CancellationToken ct = default)
    {
        if (GetClientUserId(context).HasValue)
            return null;

        var resolver = context.RequestServices?.GetService<IConfigurationResolver>();
        if (resolver is null)
            return null;

        var effectiveSiteId = siteId;
        if ((!effectiveSiteId.HasValue || effectiveSiteId.Value == Guid.Empty) && agentId.HasValue)
        {
            var agentRepo = context.RequestServices?.GetService<IAgentRepository>();
            if (agentRepo is not null)
            {
                var agent = await agentRepo.GetByIdAsync(agentId.Value);
                effectiveSiteId = agent?.SiteId;
            }
        }

        if (!effectiveSiteId.HasValue || effectiveSiteId.Value == Guid.Empty)
            return null;

        var resolved = await resolver.ResolveForSiteAsync(effectiveSiteId.Value);
        if (string.Equals(resolved.AgentUserAuthMode, "required", StringComparison.OrdinalIgnoreCase))
        {
            return new UnauthorizedObjectResult(new
            {
                code = "end_user_auth_required",
                message = "Autenticação do usuário final é obrigatória nesta máquina."
            });
        }

        return null;
    }
}
