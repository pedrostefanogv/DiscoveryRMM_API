using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Discovery.Api.Middleware;

/// <summary>
/// Middleware que valida tokens JWT de usuário.
/// Extrai UserId e outros claims, armazenando em HttpContext.Items.
/// Não bloqueia requisições — a autorização é feita pelos action filters.
/// Rotas públicas (/api/v1/auth/login, /api/v1/auth/refresh) são liberadas sem JWT.
/// </summary>
public class UserAuthMiddleware
{
    private static readonly HashSet<string> _publicPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/v1/auth/login",
        "/api/v1/auth/captcha-config",
        "/api/v1/auth/refresh",
        "/api/v1/remote-sessions/router/exchange"
    };

    private readonly RequestDelegate _next;
    private readonly ILogger<UserAuthMiddleware> _logger;

    public UserAuthMiddleware(RequestDelegate next, ILogger<UserAuthMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        IJwtService jwtService,
        IUserSessionRepository sessionRepo)
    {
        // Caminhos públicos não precisam de validação
        if (_publicPaths.Contains(context.Request.Path.Value ?? string.Empty))
        {
            await _next(context);
            return;
        }

        var isNatsWebSocketPath = context.Request.Path.Value?.StartsWith("/nats", StringComparison.OrdinalIgnoreCase) == true;
        var isTunnelWebSocketPath = TryParseTunnelWebSocketRoute(
            context.Request.Path,
            out var tunnelAgentId,
            out var tunnelSessionId);

        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();

        // Para NATS WS, o cliente pode enviar JWT em access_token na query string.
        // Para /tunnel/ws, NUNCA aceitamos JWT longo em query string (?access_token=);
        // apenas Authorization header ou ticket opaco de uso único (?ticket=).
        if (string.IsNullOrEmpty(authHeader) && isNatsWebSocketPath)
        {
            var queryToken = context.Request.Query["access_token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(queryToken))
            {
                if (queryToken.StartsWith("mdz_", StringComparison.OrdinalIgnoreCase))
                {
                    // Token de agent — o AgentAuthMiddleware já processou, não tocamos aqui.
                    _logger.LogDebug(
                        "UserAuthMiddleware: token de agent na query string do hub, ignorando. Path={Path}",
                        context.Request.Path.Value);
                }
                else
                {
                    authHeader = $"Bearer {queryToken}";
                }
            }
        }
        else if (string.IsNullOrEmpty(authHeader) && isTunnelWebSocketPath)
        {
            var ticket = context.Request.Query["ticket"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(ticket))
            {
                var tunnelTicketService = context.RequestServices?.GetService<ITunnelTicketService>();
                var principal = tunnelTicketService is not null
                    ? await tunnelTicketService.ConsumeAsync(
                        ticket,
                        tunnelAgentId,
                        tunnelSessionId,
                        context.RequestAborted)
                    : null;

                if (principal is null)
                {
                    _logger.LogWarning(
                        "UserAuthMiddleware: ticket de túnel inválido/expirado/reutilizado. AgentId={AgentId}, SessionId={SessionId}, Path={Path}",
                        tunnelAgentId, tunnelSessionId, context.Request.Path.Value);
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        message = "Ticket de túnel inválido, expirado ou já utilizado.",
                        code = "invalid_tunnel_ticket"
                    });
                    return;
                }

                var claims = new[] { new Claim(ClaimTypes.NameIdentifier, principal.UserId.ToString()) };
                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TunnelTicket"));
                context.Items["UserId"] = principal.UserId;
                context.Items["TunnelTicketAuth"] = true;

                await _next(context);
                return;
            }
        }

        if (!string.IsNullOrEmpty(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
            !authHeader.StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..].Trim();
            var principal = jwtService.ValidateToken(token);
            if (principal is not null)
            {
                var userIdClaim = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? principal.FindFirstValue("sub");
                if (Guid.TryParse(userIdClaim, out var userId))
                {
                    // C5: publica o principal no HttpContext.User também — hoje a
                    // identidade só existia em HttpContext.Items, o que impedia o uso
                    // de [Authorize]/policies/IAuthorizationService em qualquer ponto
                    // do pipeline (filtros, SignalR, minimal APIs).
                    context.User = principal;
                    context.Items["UserId"] = userId;
                    context.Items["Username"] = principal.FindFirstValue("unique_name")
                        ?? principal.FindFirstValue(ClaimTypes.Name)
                        ?? principal.FindFirstValue("name");
                    context.Items["MfaPending"] = principal.FindFirstValue("mfa_pending") == "true";
                    context.Items["MfaSetup"] = principal.FindFirstValue("mfa_setup") == "true";
                    context.Items["MfaVerified"] = principal.FindFirstValue("mfa_verified") == "true";
                    context.Items["StepUp"] = principal.FindFirstValue("step_up") == "true";

                    var jti = principal.FindFirstValue("jti");
                    if (!string.IsNullOrEmpty(jti))
                    {
                        // Token de sessão usa o jti como SessionId; o token de pendência de MFA
                        // também tem jti, mas ele identifica o desafio (controle de uso único).
                        if (context.Items["MfaPending"] is true)
                            context.Items["MfaTokenId"] = jti;
                        else
                            context.Items["SessionId"] = jti;

                        // C6: revogação precisa valer para o ACCESS token, não só para o
                        // refresh. Sem esta checagem, um logout/troca de senha deixa o access
                        // token válido por até AccessTokenExpirationMinutes (60 min).
                        // jti só é SessionId em token de sessão completa (mfa_pending mapeia
                        // para MfaTokenId e mfa_setup/step_up não têm jti).
                        // BUGFIX: tokens temporários (mfa_pending) têm jti = id do DESAFIO,
                        // não de sessão. Validar esse jti em user_sessions sempre falhava
                        // (GetByIdAsync retorna null) e rejeitava TODA asserção de MFA com
                        // 401 session_revoked antes do filtro RequireMfaPending rodar.
                        var isTemporaryToken = context.Items["MfaPending"] is true
                            || context.Items["MfaSetup"] is true
                            || context.Items["StepUp"] is true;
                        if (!isTemporaryToken && Guid.TryParse(jti, out var sessionId))
                        {
                            var session = await sessionRepo.GetByIdAsync(sessionId);
                            var tokenHash = Convert.ToBase64String(
                                SHA256.HashData(Encoding.UTF8.GetBytes(token)));
                            // Grace de rotação: quando o refresh do PRÓPRIO cliente rotacionou
                            // a sessão (RevokeWithGracePeriodAsync), o access token antigo pode
                            // ainda estar em voo (popup de acesso remoto, requests concorrentes).
                            // Rejeitá-lo imediatamente causa a cascata 401 session_revoked
                            // observada ao abrir o acesso remoto. Dentro do grace period o
                            // access token permanece aceito; logout (RevokeAsync, sem grace)
                            // e expiração continuam rejeitados imediatamente.
                            var withinRotationGrace = session is not null
                                && session.IsRevoked
                                && session.IsWithinRefreshGracePeriod
                                && session.ExpiresAt > DateTime.UtcNow;
                            if (session is null
                                || (!session.IsValid && !withinRotationGrace)
                                || session.AccessTokenHash != tokenHash)
                            {
                                _logger.LogWarning(
                                    "UserAuthMiddleware: sessão {SessionId} inválida/revogada ou access token obsoleto. Path={Path}",
                                    sessionId, context.Request.Path.Value);
                                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                                await context.Response.WriteAsJsonAsync(new
                                {
                                    message = "Sessão inválida ou revogada. Faça login novamente.",
                                    code = "session_revoked"
                                });
                                return;
                            }
                        }
                    }

                    _logger.LogDebug(
                        "UserAuthMiddleware: JWT validado. UserId={UserId}, " +
                        "Path={Path}, MfaPending={MfaPending}, MfaSetup={MfaSetup}",
                        userId, context.Request.Path.Value,
                        context.Items["MfaPending"], context.Items["MfaSetup"]);
                }
                else
                {
                    _logger.LogWarning(
                        "UserAuthMiddleware: JWT validado mas UserId invalido. " +
                        "sub={Sub}, Path={Path}",
                        userIdClaim, context.Request.Path.Value);
                }
            }
            else if (isNatsWebSocketPath)
            {
                _logger.LogWarning(
                    "UserAuthMiddleware: JWT invalido/expirado em conexao NATS WS. " +
                    "Path={Path}, TokenPrefix={TokenPrefix}...",
                    context.Request.Path.Value,
                    token.Length > 20 ? token[..20] : token);
            }
        }

        await _next(context);
    }

    internal static bool TryParseTunnelWebSocketRoute(
        PathString path,
        out Guid agentId,
        out Guid sessionId)
    {
        agentId = Guid.Empty;
        sessionId = Guid.Empty;

        var value = path.Value;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var segments = value.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Padrão: api / v{version} / remote-sessions / {agentId} / {sessionId} / (tunnel|router) / ws
        if (segments.Length != 7)
            return false;

        var isTunnelOrRouter = string.Equals(segments[5], "tunnel", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segments[5], "router", StringComparison.OrdinalIgnoreCase);

        if (!string.Equals(segments[0], "api", StringComparison.OrdinalIgnoreCase)
            || !segments[1].StartsWith('v')
            || !string.Equals(segments[2], "remote-sessions", StringComparison.OrdinalIgnoreCase)
            || !isTunnelOrRouter
            || !string.Equals(segments[6], "ws", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Guid.TryParse(segments[3], out agentId)
            && Guid.TryParse(segments[4], out sessionId)
            && agentId != Guid.Empty
            && sessionId != Guid.Empty;
    }
}

public static class UserAuthMiddlewareExtensions
{
    public static IApplicationBuilder UseUserAuth(this IApplicationBuilder app)
        => app.UseMiddleware<UserAuthMiddleware>();
}
