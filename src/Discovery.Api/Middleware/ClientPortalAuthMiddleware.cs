using System.Security.Claims;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Entities.Security;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Discovery.Core.Interfaces.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Discovery.Api.Middleware;

/// <summary>
/// Middleware de autenticação isolada para usuários do Portal do Cliente (ClientUser).
/// Valida tokens JWT com audience "Discovery.Portal" e actor_type "client_user".
/// NUNCA escreve HttpContext.Items["UserId"] — mantendo isolamento estrutural dos
/// endpoints operacionais de técnicos.
/// </summary>
public class ClientPortalAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ClientPortalAuthMiddleware> _logger;

    public ClientPortalAuthMiddleware(RequestDelegate next, ILogger<ClientPortalAuthMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        IPortalJwtService portalJwtService,
        IClientUserSessionRepository sessionRepo,
        IClientUserRepository clientUserRepo)
    {
        var path = context.Request.Path;
        var hasClientUserHeader = context.Request.Headers.TryGetValue("X-Client-User-Token", out var clientUserHeaderValues)
            && !string.IsNullOrWhiteSpace(clientUserHeaderValues.FirstOrDefault());

        string? token = null;
        var fromExplicitHeader = false;

        if (hasClientUserHeader)
        {
            var raw = clientUserHeaderValues.FirstOrDefault()!.Trim();
            token = raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? raw["Bearer ".Length..].Trim()
                : raw;
            fromExplicitHeader = true;
        }
        else if (IsPortalPath(path) && context.Items["UserId"] is null && context.Items["AgentId"] is null)
        {
            var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authHeader)
                && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                && !authHeader.StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
            {
                token = authHeader["Bearer ".Length..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            await _next(context);
            return;
        }

        var principal = portalJwtService.ValidatePortalToken(token);
        if (principal is null)
        {
            if (fromExplicitHeader)
            {
                _logger.LogWarning("ClientPortalAuthMiddleware: X-Client-User-Token inválido ou expirado. Path={Path}", path.Value);
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = "invalid_client_user_token",
                    message = "Token de usuário do portal inválido ou expirado."
                });
                return;
            }

            await _next(context);
            return;
        }

        var subClaim = principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var jtiClaim = principal.FindFirstValue("jti");
        var clientIdClaim = principal.FindFirstValue("client_id");

        if (!Guid.TryParse(subClaim, out var clientUserId)
            || !Guid.TryParse(jtiClaim, out var sessionId)
            || !Guid.TryParse(clientIdClaim, out var tokenClientId))
        {
            if (fromExplicitHeader)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = "invalid_client_user_token",
                    message = "Claims obrigatórias ausentes no token do portal."
                });
                return;
            }

            await _next(context);
            return;
        }

        var session = await sessionRepo.GetByIdAsync(sessionId, context.RequestAborted);
        var tokenHash = portalJwtService.ComputeTokenHash(token);
        var withinRotationGrace = session is not null
            && session.IsRevoked
            && session.IsWithinRefreshGracePeriod
            && session.ExpiresAt > DateTime.UtcNow;

        if (session is null
            || session.ClientUserId != clientUserId
            || session.ClientId != tokenClientId
            || (!session.IsValid && !withinRotationGrace)
            || !string.Equals(session.AccessTokenHash, tokenHash, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "ClientPortalAuthMiddleware: sessão do portal inválida ou revogada. SessionId={SessionId}, Path={Path}",
                sessionId, path.Value);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new
            {
                code = "session_revoked",
                message = "Sessão do portal inválida ou revogada. Faça login novamente."
            });
            return;
        }

        var clientUser = await clientUserRepo.GetByIdAsync(clientUserId, context.RequestAborted);
        if (clientUser is null || !clientUser.IsActive || clientUser.ClientId != session.ClientId)
        {
            _logger.LogWarning(
                "ClientPortalAuthMiddleware: ClientUser inativo ou inconsistente. ClientUserId={ClientUserId}, Path={Path}",
                clientUserId, path.Value);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new
            {
                code = "client_user_disabled",
                message = "Usuário do portal desativado ou inválido."
            });
            return;
        }

        // Isolamento cross-tenant e vinculação ao Agent quando enviado pelo canal do Agent
        if (context.Items["AgentId"] is Guid agentId)
        {
            var tokenAgentClaim = principal.FindFirstValue("agent_id");
            if (Guid.TryParse(tokenAgentClaim, out var claimAgentId) && claimAgentId != agentId)
            {
                _logger.LogWarning(
                    "ClientPortalAuthMiddleware: token vinculado ao agent {TokenAgentId} recusado no agent {RequestAgentId}.",
                    claimAgentId, agentId);
                await RecordCrossTenantRejectedAsync(
                    context,
                    clientUser,
                    agentId,
                    $"Token vinculado ao agent {claimAgentId} recusado no agent {agentId}.",
                    "agent_id_claim_mismatch");
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = "cross_tenant_user_mismatch",
                    message = "Sessão do usuário pertence a outro dispositivo."
                });
                return;
            }

            if (session.AgentId.HasValue && session.AgentId.Value != agentId)
            {
                await RecordCrossTenantRejectedAsync(
                    context,
                    clientUser,
                    agentId,
                    $"Sessão vinculada ao agent {session.AgentId.Value} recusada no agent {agentId}.",
                    "session_agent_id_mismatch");
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = "cross_tenant_user_mismatch",
                    message = "Sessão do usuário pertence a outro dispositivo."
                });
                return;
            }

            var agentRepo = context.RequestServices?.GetService<IAgentRepository>();
            var siteRepo = context.RequestServices?.GetService<ISiteRepository>();
            if (agentRepo is not null && siteRepo is not null)
            {
                var agent = await agentRepo.GetByIdAsync(agentId);
                var site = agent is not null ? await siteRepo.GetByIdAsync(agent.SiteId) : null;
                if (agent is null || site is null || site.ClientId != clientUser.ClientId)
                {
                    var failureReason = agent is null
                        ? "agent_not_found"
                        : (site is null ? "agent_site_not_found" : "cross_tenant_client_mismatch");
                    var detail = agent is null
                        ? $"Agent={agentId} não encontrado na validação cross-tenant para ClientUser={clientUser.Id}."
                        : (site is null
                            ? $"Site={agent.SiteId} do Agent={agentId} não encontrado na validação cross-tenant para ClientUser={clientUser.Id}."
                            : $"Bloqueio cross-tenant Agent={agentId} (Client={site.ClientId}) vs ClientUser={clientUser.Id} (Client={clientUser.ClientId}).");

                    _logger.LogWarning(
                        "ClientPortalAuthMiddleware: bloqueio fail-closed Agent={AgentId} (Reason={Reason}) vs ClientUser={ClientUserId} (Client={UserClientId}).",
                        agentId, failureReason, clientUser.Id, clientUser.ClientId);
                    await RecordCrossTenantRejectedAsync(
                        context,
                        clientUser,
                        agentId,
                        detail,
                        failureReason);
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        code = "cross_tenant_user_mismatch",
                        message = "Usuário não pertence ao cliente deste dispositivo."
                    });
                    return;
                }
            }
        }

        // Popula exclusivamente as chaves de contexto do Portal (NUNCA HttpContext.Items["UserId"]).
        context.Items["ClientUserId"] = clientUser.Id;
        context.Items["ClientUserClientId"] = clientUser.ClientId;
        context.Items["ClientUserSessionId"] = session.Id;
        context.Items["ClientUserAuthMethod"] = session.AuthMethod;
        context.Items["ClientUserAmr"] = principal.FindFirstValue("amr") ?? session.AuthMethod;

        if (context.Items["UserId"] is null && context.Items["AgentId"] is null)
        {
            context.User = principal;
        }

        await _next(context);
    }

    private async Task RecordCrossTenantRejectedAsync(
        HttpContext context,
        ClientUser clientUser,
        Guid agentId,
        string detail,
        string failureReason)
    {
        var auditLogRepo = context.RequestServices?.GetService<IAuthAuditLogRepository>();
        if (auditLogRepo is null)
            return;

        try
        {
            await auditLogRepo.AddAsync(new AuthAuditLog
            {
                Id = IdGenerator.NewId(),
                UserId = null, // NUNCA gravar ClientUserId em UserId (FK users(id))
                ClientUserId = clientUser.Id,
                ClientId = clientUser.ClientId,
                ActorLogin = clientUser.Email,
                TargetType = "Agent",
                TargetId = agentId,
                EventType = "portal.agent.cross_tenant_rejected",
                Success = false,
                FailureReason = failureReason,
                IpAddress = context.Connection.RemoteIpAddress?.ToString(),
                UserAgent = context.Request.Headers.UserAgent.FirstOrDefault(),
                Detail = detail,
                OccurredAt = DateTime.UtcNow
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ClientPortalAuthMiddleware: falha ao registrar auditoria cross-tenant.");
        }
    }

    private static bool IsPortalPath(PathString path)
    {
        if (!path.HasValue)
            return false;

        var value = path.Value!;
        return value.StartsWith("/api/v1/portal/", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/api/v1/portal", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/api/v1/portal-auth/", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/api/v1/portal-auth", StringComparison.OrdinalIgnoreCase);
    }
}

public static class ClientPortalAuthMiddlewareExtensions
{
    public static IApplicationBuilder UseClientPortalAuth(this IApplicationBuilder app)
        => app.UseMiddleware<ClientPortalAuthMiddleware>();
}
