using System.Threading.RateLimiting;

namespace Discovery.Api.DependencyInjection;

/// <summary>
/// Registers partitioned rate limiting: auth, agent, and general tiers.
/// </summary>
public static class RateLimitingServiceCollectionExtensions
{
    public static IServiceCollection AddDiscoveryRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var generalPermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:General:PermitLimit") ?? 240);
        var generalWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:General:WindowSeconds") ?? 60);
        var generalQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:General:QueueLimit") ?? 0);

        var authPermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:Auth:PermitLimit") ?? 20);
        var authWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:Auth:WindowSeconds") ?? 60);
        var authQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:Auth:QueueLimit") ?? 0);

        var agentPermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:Agent:PermitLimit") ?? 600);
        var agentWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:Agent:WindowSeconds") ?? 60);
        var agentQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:Agent:QueueLimit") ?? 0);

        // Download tier: public stage2 endpoint — moderate rate for installer downloads
        var downloadPermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:Download:PermitLimit") ?? 30);
        var downloadWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:Download:WindowSeconds") ?? 60);
        var downloadQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:Download:QueueLimit") ?? 5);

        // Ticket creation tier: prevent abuse
        var ticketCreatePermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:TicketCreate:PermitLimit") ?? 30);
        var ticketCreateWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:TicketCreate:WindowSeconds") ?? 60);
        var ticketCreateQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:TicketCreate:QueueLimit") ?? 0);

        // Identity administration tier (usuários/papéis/grupos). Antes caía no bucket
        // genérico (240/min por IP), que permite varredura e mutação em massa do
        // diretório de identidade. É uma superfície sensível: limite mais apertado.
        var identityPermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:Identity:PermitLimit") ?? 60);
        var identityWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:Identity:WindowSeconds") ?? 60);
        var identityQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:Identity:QueueLimit") ?? 0);

        var portalAuthPermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:PortalAuth:PermitLimit") ?? 30);
        var portalAuthWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:PortalAuth:WindowSeconds") ?? 60);
        var portalAuthQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:PortalAuth:QueueLimit") ?? 0);

        var portalDiscoverPermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:PortalDiscover:PermitLimit") ?? 15);
        var portalDiscoverWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:PortalDiscover:WindowSeconds") ?? 60);
        var portalDiscoverQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:PortalDiscover:QueueLimit") ?? 0);

        var agentAdAssertPermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:AgentAdAssert:PermitLimit") ?? 20);
        var agentAdAssertWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:AgentAdAssert:WindowSeconds") ?? 60);
        var agentAdAssertQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:AgentAdAssert:QueueLimit") ?? 0);

        var reportsExplorePermit = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:ReportsExplore:PermitLimit") ?? 30);
        var reportsExploreWindow = Math.Max(1, configuration.GetValue<int?>("Security:RateLimiting:ReportsExplore:WindowSeconds") ?? 60);
        var reportsExploreQueue = Math.Max(0, configuration.GetValue<int?>("Security:RateLimiting:ReportsExplore:QueueLimit") ?? 0);

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
            {
                if (context.HttpContext.Response.HasStarted)
                    return;

                context.HttpContext.Response.ContentType = "application/json";
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { error = "Too many requests. Try again later." },
                    cancellationToken: token);
            };

            options.AddPolicy("ReportsExplore", httpContext =>
            {
                var userId = httpContext.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? httpContext.User?.FindFirst("sub")?.Value;
                var partitionKey = !string.IsNullOrWhiteSpace(userId)
                    ? $"reports-explore:user:{userId.Trim()}"
                    : $"reports-explore:ip:{ResolveClientIp(httpContext)}";

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: partitionKey,
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = reportsExplorePermit,
                        Window = TimeSpan.FromSeconds(reportsExploreWindow),
                        QueueLimit = reportsExploreQueue,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        AutoReplenishment = true
                    });
            });

            options.AddPolicy("DisplaysPairStart", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"displays-pair-start:ip:{ResolveClientIp(httpContext)}",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromSeconds(60),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy("PublicAssetQrTicket", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"public-asset-qr:ip:{ResolveClientIp(httpContext)}",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromSeconds(60),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy("DisplaysPairPoll", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"displays-pair-poll:ip:{ResolveClientIp(httpContext)}",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromSeconds(60),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy("DisplaysMe", httpContext =>
            {
                var displayKey = httpContext.Items["DisplayDeviceId"] is Guid did
                    ? $"displays-me:dev:{did:N}"
                    : $"displays-me:ip:{ResolveClientIp(httpContext)}";
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: displayKey,
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 60,
                        Window = TimeSpan.FromSeconds(60),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
            {
                var ip = ResolveClientIp(httpContext);
                var path = httpContext.Request.Path;

                // Trocas/resets de senha usam o bucket de autenticação (20/min por IP) em vez
                // do bucket genérico (240/min): são operações sensíveis e sujeitas a brute force.
                var isPasswordMutation = path.Value is not null
                    && (path.Value.Contains("/change-password", StringComparison.OrdinalIgnoreCase)
                        || path.Value.Contains("/force-password-reset", StringComparison.OrdinalIgnoreCase));

                if (path.StartsWithSegments("/api/v1/auth", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/api/v1/agent-install", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/api/v1/mfa", StringComparison.OrdinalIgnoreCase)
                    || isPasswordMutation)
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"auth:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = authPermit,
                            Window = TimeSpan.FromSeconds(authWindow),
                            QueueLimit = authQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                // Superfície de administração de identidade: bucket próprio e restrito.
                // Particionado por IP (o usuário ainda não foi resolvido neste ponto do
                // pipeline), suficiente para conter varredura/enumeração em massa.
                var isIdentityAdminPath = path.Value is not null
                    && (path.StartsWithSegments("/api/v1/users", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWithSegments("/api/v1/roles", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWithSegments("/api/v1/user-groups", StringComparison.OrdinalIgnoreCase));

                if (isIdentityAdminPath)
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"identity:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = identityPermit,
                            Window = TimeSpan.FromSeconds(identityWindow),
                            QueueLimit = identityQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                if (path.StartsWithSegments("/api/v1/agent-auth/me/portal-auth/ad-assert", StringComparison.OrdinalIgnoreCase))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"agent-ad-assert:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = agentAdAssertPermit,
                            Window = TimeSpan.FromSeconds(agentAdAssertWindow),
                            QueueLimit = agentAdAssertQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                if (path.StartsWithSegments("/api/v1/agent-auth/me/portal-auth", StringComparison.OrdinalIgnoreCase))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"agent-portal-auth:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = portalAuthPermit,
                            Window = TimeSpan.FromSeconds(portalAuthWindow),
                            QueueLimit = portalAuthQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                if (path.StartsWithSegments("/api/v1/portal-auth/discover", StringComparison.OrdinalIgnoreCase))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"portal-discover:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = portalDiscoverPermit,
                            Window = TimeSpan.FromSeconds(portalDiscoverWindow),
                            QueueLimit = portalDiscoverQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                if (path.StartsWithSegments("/api/v1/portal-auth", StringComparison.OrdinalIgnoreCase))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"portal-auth:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = portalAuthPermit,
                            Window = TimeSpan.FromSeconds(portalAuthWindow),
                            QueueLimit = portalAuthQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                if (path.StartsWithSegments("/api/v1/agent-auth", StringComparison.OrdinalIgnoreCase))
                {
                    // P1 (escala): particiona por X-Agent-ID quando presente —
                    // clientes corporativos com centenas de agentes atrás do
                    // mesmo NAT não podem estrangular uns aos outros por IP.
                    // Limita o tamanho da chave para evitar cardinalidade
                    // descontrolada com headers maliciosos.
                    var agentIdHeader = httpContext.Request.Headers["X-Agent-ID"].FirstOrDefault() ?? string.Empty;
                    agentIdHeader = agentIdHeader.Trim();
                    if (agentIdHeader.Length > 64)
                    {
                        agentIdHeader = agentIdHeader[..64];
                    }
                    var agentPartition = agentIdHeader.Length > 0
                        ? $"agent-id:{agentIdHeader}"
                        : $"agent:{ip}";
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: agentPartition,
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = agentPermit,
                            Window = TimeSpan.FromSeconds(agentWindow),
                            QueueLimit = agentQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                if (path.StartsWithSegments("/api/v1/public", StringComparison.OrdinalIgnoreCase)
                    && path.Value?.EndsWith("/verify", StringComparison.OrdinalIgnoreCase) == true)
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"public-passcode:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 10,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                if (path.StartsWithSegments("/api/v1/download", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/api/v1/public/downloads", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/api/v1/public/uploads", StringComparison.OrdinalIgnoreCase))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"download:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = downloadPermit,
                            Window = TimeSpan.FromSeconds(downloadWindow),
                            QueueLimit = downloadQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                // Ticket creation: stricter rate limiting
                if (httpContext.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase)
                    && (path.StartsWithSegments("/api/v", StringComparison.OrdinalIgnoreCase)
                        && path.Value?.Contains("/tickets", StringComparison.OrdinalIgnoreCase) == true
                        && !path.Value.Contains("/comments", StringComparison.OrdinalIgnoreCase)
                        && !path.Value.Contains("/attachments", StringComparison.OrdinalIgnoreCase)
                        && !path.Value.Contains("/audit", StringComparison.OrdinalIgnoreCase)
                        && !path.Value.Contains("/watchers", StringComparison.OrdinalIgnoreCase)
                        && !path.Value.Contains("/ai", StringComparison.OrdinalIgnoreCase)
                        && !path.Value.Contains("/sla", StringComparison.OrdinalIgnoreCase)
                        && !path.Value.Contains("/custom-fields", StringComparison.OrdinalIgnoreCase)))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: $"tickets-create:{ip}",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = ticketCreatePermit,
                            Window = TimeSpan.FromSeconds(ticketCreateWindow),
                            QueueLimit = ticketCreateQueue,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
                }

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"general:{ip}",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = generalPermit,
                        Window = TimeSpan.FromSeconds(generalWindow),
                        QueueLimit = generalQueue,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        AutoReplenishment = true
                    });
            });
        });

        return services;
    }

    /// <summary>
    /// Resolves the client IP. After the ForwardedHeaders middleware has processed
    /// X-Forwarded-For from trusted proxies, Connection.RemoteIpAddress contains
    /// the real client IP. CF-Connecting-IP is only trusted when the connection
    /// originates from a known Cloudflare IP range (configured in Security:TrustedProxies).
    /// </summary>
    private static string ResolveClientIp(HttpContext context)
    {
        // Primary source: RemoteIpAddress already resolved by ForwardedHeaders middleware
        var remoteIp = context.Connection.RemoteIpAddress?.ToString();
        if (!string.IsNullOrWhiteSpace(remoteIp))
            return remoteIp;

        return "unknown";
    }
}
