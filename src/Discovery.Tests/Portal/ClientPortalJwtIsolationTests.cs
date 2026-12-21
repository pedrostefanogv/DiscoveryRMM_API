using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Discovery.Api.Controllers;
using Discovery.Api.DependencyInjection;
using Discovery.Api.Filters;
using Discovery.Api.Middleware;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Portal;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class ClientPortalJwtIsolationTests
{
    private string _tempDir = null!;
    private IConfiguration _sharedRsaConfig = null!;
    private JwtService _techJwtService = null!;
    private PortalJwtService _portalJwtService = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"portal-jwt-iso-{Guid.NewGuid():N}");
        (_sharedRsaConfig, _, _) = CreateSharedRsaConfig(_tempDir);
        var env = CreateHostEnvironment("Development");
        _techJwtService = new JwtService(_sharedRsaConfig, env);
        _portalJwtService = new PortalJwtService(_sharedRsaConfig, env);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Test]
    public void JwtService_RejectsPortalToken_EvenWhenSharingSameRsaKeys()
    {
        var clientId = Guid.NewGuid();
        var clientUser = CreateActiveClientUser(clientId);
        var session = CreateActiveSession(clientUser, "oidc");

        var portalJwt = _portalJwtService.GeneratePortalAccessToken(clientUser, session);
        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(portalJwt);

        Assert.Multiple(() =>
        {
            Assert.That(parsed.Audiences, Contains.Item("Discovery.Portal"));
            Assert.That(parsed.Claims.FirstOrDefault(c => c.Type == "actor_type")?.Value, Is.EqualTo("client_user"));
            Assert.That(_techJwtService.ValidateToken(portalJwt), Is.Null,
                "JwtService (aud=Discovery) MUST reject portal JWTs (aud=Discovery.Portal) even with identical signing keys.");
            Assert.That(_portalJwtService.ValidatePortalToken(portalJwt), Is.Not.Null);
        });
    }

    [Test]
    public void PortalJwtService_RejectsTechnicianToken_EvenWhenSharingSameRsaKeys()
    {
        var techJwt = _techJwtService.GenerateAccessToken(Guid.NewGuid(), Guid.NewGuid());
        Assert.That(_portalJwtService.ValidatePortalToken(techJwt), Is.Null,
            "PortalJwtService MUST reject technician JWTs lacking aud=Discovery.Portal and actor_type=client_user.");
    }

    [TestCase(typeof(TicketsController), "/api/v1/tickets")]
    [TestCase(typeof(RemoteSessionsController), "/api/v1/remote-sessions")]
    [TestCase(typeof(UsersController), "/api/v1/users")]
    [TestCase(typeof(AgentsController), "/api/v1/agents")]
    [TestCase(typeof(NatsAuthController), "/api/v1/nats-auth/credentials")]
    [TestCase(typeof(ClientSsoProvidersController), "/api/v1/clients/00000000-0000-0000-0000-000000000001/sso-providers")]
    [TestCase(typeof(ClientUsersController), "/api/v1/clients/00000000-0000-0000-0000-000000000001/portal-users")]
    public async Task PortalToken_IsRejectedWith401_OnAllTechnicianControllers(Type controllerType, string path)
    {
        Assert.That(controllerType.GetCustomAttribute<AllowAnonymousAttribute>(), Is.Null,
            $"{controllerType.Name} must not carry class-level [AllowAnonymous].");

        await using var db = CreateDb();
        var clientId = Guid.NewGuid();
        var clientUser = CreateActiveClientUser(clientId);
        var session = CreateActiveSession(clientUser, "oidc");
        var portalJwt = _portalJwtService.GeneratePortalAccessToken(clientUser, session);
        session.AccessTokenHash = _portalJwtService.ComputeTokenHash(portalJwt);

        db.ClientUsers.Add(clientUser);
        db.ClientUserSessions.Add(session);
        await db.SaveChangesAsync();

        var sessionRepo = new ClientUserSessionRepository(db);
        var clientUserRepo = new ClientUserRepository(db);
        var userSessionRepo = NoopProxy<IUserSessionRepository>.Create();

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.Headers.Authorization = $"Bearer {portalJwt}";
        context.Response.Body = new MemoryStream();

        int? filterStatusCode = null;
        object? itemUserIdSeenAtEndpoint = "sentinel";

        var userMiddleware = new UserAuthMiddleware(async ctx =>
        {
            var portalMiddleware = new ClientPortalAuthMiddleware(async innerCtx =>
            {
                itemUserIdSeenAtEndpoint = innerCtx.Items["UserId"];
                var filter = new RequireUserAuthAttribute().CreateInstance(null!) as IAsyncActionFilter;
                var actionContext = new ActionContext(innerCtx, new RouteData(), new ActionDescriptor
                {
                    EndpointMetadata = Array.Empty<object>()
                });
                var executingContext = new ActionExecutingContext(
                    actionContext,
                    new List<IFilterMetadata>(),
                    new Dictionary<string, object?>(),
                    controller: null!);

                await filter!.OnActionExecutionAsync(executingContext, () => Task.FromResult(
                    new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), controller: null!)));

                if (executingContext.Result is UnauthorizedObjectResult or UnauthorizedResult)
                {
                    filterStatusCode = StatusCodes.Status401Unauthorized;
                    innerCtx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                }
            }, NullLogger<ClientPortalAuthMiddleware>.Instance);

            await portalMiddleware.InvokeAsync(ctx, _portalJwtService, sessionRepo, clientUserRepo);
        }, NullLogger<UserAuthMiddleware>.Instance);

        await userMiddleware.InvokeAsync(context, _techJwtService, userSessionRepo);

        Assert.Multiple(() =>
        {
            Assert.That(itemUserIdSeenAtEndpoint, Is.Null,
                $"Portal token on {path} must NEVER populate HttpContext.Items[\"UserId\"].");
            Assert.That(filterStatusCode, Is.EqualTo(StatusCodes.Status401Unauthorized),
                $"Portal token must be rejected with 401 on {controllerType.Name} ({path}).");
            Assert.That(context.Items.ContainsKey("ClientUserId"), Is.False,
                "ClientPortalAuthMiddleware must not authenticate Authorization: Bearer on non-portal paths.");
        });
    }

    [Test]
    public async Task ClientPortalAuthMiddleware_NeverPopulatesUserId_OnPortalOrAgentHeaderPaths()
    {
        await using var db = CreateDb();
        var clientId = Guid.NewGuid();
        var clientUser = CreateActiveClientUser(clientId);
        var session = CreateActiveSession(clientUser, "oidc");
        var portalJwt = _portalJwtService.GeneratePortalAccessToken(clientUser, session);
        session.AccessTokenHash = _portalJwtService.ComputeTokenHash(portalJwt);

        db.ClientUsers.Add(clientUser);
        db.ClientUserSessions.Add(session);
        await db.SaveChangesAsync();

        var sessionRepo = new ClientUserSessionRepository(db);
        var clientUserRepo = new ClientUserRepository(db);

        // 1. Portal path with Authorization: Bearer <portalJwt>
        var portalCtx = new DefaultHttpContext();
        portalCtx.Request.Path = "/api/v1/portal/tickets";
        portalCtx.Request.Headers.Authorization = $"Bearer {portalJwt}";

        var nextCalled = false;
        var mw = new ClientPortalAuthMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<ClientPortalAuthMiddleware>.Instance);

        await mw.InvokeAsync(portalCtx, _portalJwtService, sessionRepo, clientUserRepo);

        Assert.Multiple(() =>
        {
            Assert.That(nextCalled, Is.True);
            Assert.That(portalCtx.Items.ContainsKey("UserId"), Is.False,
                "ClientPortalAuthMiddleware MUST NEVER set HttpContext.Items[\"UserId\"].");
            Assert.That(portalCtx.Items["ClientUserId"], Is.EqualTo(clientUser.Id));
            Assert.That(portalCtx.Items["ClientUserClientId"], Is.EqualTo(clientId));
            Assert.That(portalCtx.Items["ClientUserSessionId"], Is.EqualTo(session.Id));
            Assert.That(portalCtx.Items["ClientUserAuthMethod"], Is.EqualTo("oidc"));
            Assert.That(portalCtx.Items["ClientUserAmr"], Is.EqualTo("oidc"));
        });

        // 2. Agent path with X-Client-User-Token: Bearer <portalJwt>
        var agentCtx = new DefaultHttpContext();
        agentCtx.Request.Path = "/api/v1/agent-auth/me/tickets";
        agentCtx.Items["AgentId"] = Guid.NewGuid();
        agentCtx.Request.Headers["X-Client-User-Token"] = $"Bearer {portalJwt}";

        await mw.InvokeAsync(agentCtx, _portalJwtService, sessionRepo, clientUserRepo);

        Assert.Multiple(() =>
        {
            Assert.That(agentCtx.Items.ContainsKey("UserId"), Is.False);
            Assert.That(agentCtx.Items["ClientUserId"], Is.EqualTo(clientUser.Id));
        });
    }

    [Test]
    public async Task ClientPortalAuthMiddleware_RejectsRevokedGraceClearedAndInactiveSessions()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Tenant", IsActive = true };
        var user = CreateActiveClientUser(client.Id);
        var activeSession = CreateActiveSession(user, "oidc");
        var rotatedGraceSession = new ClientUserSession
        {
            Id = Guid.NewGuid(),
            ClientUserId = user.Id,
            ClientId = client.Id,
            AuthMethod = "oidc",
            AccessTokenHash = "pending",
            RefreshTokenHash = "rh-grace",
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(7),
            RevokedAt = DateTime.UtcNow.AddSeconds(-5),
            RefreshTokenGracePeriodUntil = DateTime.UtcNow.AddSeconds(25)
        };

        var activeJwt = _portalJwtService.GeneratePortalAccessToken(user, activeSession);
        activeSession.AccessTokenHash = _portalJwtService.ComputeTokenHash(activeJwt);
        var graceJwt = _portalJwtService.GeneratePortalAccessToken(user, rotatedGraceSession);
        rotatedGraceSession.AccessTokenHash = _portalJwtService.ComputeTokenHash(graceJwt);

        db.Clients.Add(client);
        db.ClientUsers.Add(user);
        db.ClientUserSessions.AddRange(activeSession, rotatedGraceSession);
        await db.SaveChangesAsync();

        var sessionRepo = new ClientUserSessionRepository(db);
        var clientUserRepo = new ClientUserRepository(db);

        // 1. Grace period session is initially accepted before explicit revocation
        var graceOkCtx = new DefaultHttpContext();
        graceOkCtx.Request.Path = "/api/v1/portal/tickets";
        graceOkCtx.Request.Headers.Authorization = $"Bearer {graceJwt}";
        var nextCalled = false;
        var mw = new ClientPortalAuthMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<ClientPortalAuthMiddleware>.Instance);
        await mw.InvokeAsync(graceOkCtx, _portalJwtService, sessionRepo, clientUserRepo);
        Assert.That(nextCalled, Is.True);

        // 2. RevokeAllByClientUserIdAsync must revoke active sessions AND clear RefreshTokenGracePeriodUntil
        var revokedCount = await sessionRepo.RevokeAllByClientUserIdAsync(user.Id);
        Assert.That(revokedCount, Is.EqualTo(2));

        foreach (var jwt in new[] { activeJwt, graceJwt })
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = "/api/v1/portal/tickets";
            ctx.Request.Headers.Authorization = $"Bearer {jwt}";
            ctx.Response.Body = new MemoryStream();
            var passed = false;
            var checkMw = new ClientPortalAuthMiddleware(_ => { passed = true; return Task.CompletedTask; },
                NullLogger<ClientPortalAuthMiddleware>.Instance);
            await checkMw.InvokeAsync(ctx, _portalJwtService, sessionRepo, clientUserRepo);
            ctx.Response.Body.Position = 0;
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            Assert.Multiple(() =>
            {
                Assert.That(passed, Is.False);
                Assert.That(ctx.Response.StatusCode, Is.EqualTo(StatusCodes.Status401Unauthorized));
                Assert.That(body, Does.Contain("session_revoked"));
            });
        }

        // 3. Inactive ClientUser rejected with 401 client_user_disabled
        var newSession = CreateActiveSession(user, "oidc");
        var newJwt = _portalJwtService.GeneratePortalAccessToken(user, newSession);
        newSession.AccessTokenHash = _portalJwtService.ComputeTokenHash(newJwt);
        db.ClientUserSessions.Add(newSession);
        user.IsActive = false;
        await db.SaveChangesAsync();

        var inactiveCtx = new DefaultHttpContext();
        inactiveCtx.Request.Path = "/api/v1/portal/tickets";
        inactiveCtx.Request.Headers.Authorization = $"Bearer {newJwt}";
        inactiveCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(inactiveCtx, _portalJwtService, sessionRepo, clientUserRepo);
        inactiveCtx.Response.Body.Position = 0;
        var inactiveBody = await new StreamReader(inactiveCtx.Response.Body).ReadToEndAsync();
        Assert.Multiple(() =>
        {
            Assert.That(inactiveCtx.Response.StatusCode, Is.EqualTo(StatusCodes.Status401Unauthorized));
            Assert.That(inactiveBody, Does.Contain("client_user_disabled"));
        });
    }

    [Test]
    public async Task ClientPortalAuthMiddleware_AgentIdAndCrossTenantMismatches_Return403AndAudit()
    {
        await using var db = CreateDb();
        var clientA = new Client { Id = Guid.NewGuid(), Name = "Client A", IsActive = true };
        var clientB = new Client { Id = Guid.NewGuid(), Name = "Client B", IsActive = true };
        var siteA = new Site { Id = Guid.NewGuid(), ClientId = clientA.Id, Name = "Site A", IsActive = true };
        var siteB = new Site { Id = Guid.NewGuid(), ClientId = clientB.Id, Name = "Site B", IsActive = true };
        var agentA1 = new Agent { Id = Guid.NewGuid(), SiteId = siteA.Id, Hostname = "PC-A1" };
        var agentA2 = new Agent { Id = Guid.NewGuid(), SiteId = siteA.Id, Hostname = "PC-A2" };
        var agentB1 = new Agent { Id = Guid.NewGuid(), SiteId = siteB.Id, Hostname = "PC-B1" };
        var userA = CreateActiveClientUser(clientA.Id);

        var boundSession = new ClientUserSession
        {
            Id = Guid.NewGuid(),
            ClientUserId = userA.Id,
            ClientId = clientA.Id,
            AgentId = agentA1.Id,
            AuthMethod = "oidc",
            RefreshTokenHash = "rh-bound",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        var boundJwt = _portalJwtService.GeneratePortalAccessToken(userA, boundSession, agentA1.Id);
        boundSession.AccessTokenHash = _portalJwtService.ComputeTokenHash(boundJwt);

        var unboundSession = CreateActiveSession(userA, "oidc");
        var unboundJwt = _portalJwtService.GeneratePortalAccessToken(userA, unboundSession);
        unboundSession.AccessTokenHash = _portalJwtService.ComputeTokenHash(unboundJwt);

        db.Clients.AddRange(clientA, clientB);
        db.Sites.AddRange(siteA, siteB);
        db.Agents.AddRange(agentA1, agentA2, agentB1);
        db.ClientUsers.Add(userA);
        db.ClientUserSessions.AddRange(boundSession, unboundSession);
        await db.SaveChangesAsync();

        var auditRepo = new RecordingAuthAuditLogRepository(db);
        var services = new ServiceCollection();
        services.AddSingleton<IAgentRepository>(new AgentRepository(db));
        services.AddSingleton<ISiteRepository>(new SiteRepository(db));
        services.AddSingleton<IAuthAuditLogRepository>(auditRepo);
        await using var sp = services.BuildServiceProvider();

        var sessionRepo = new ClientUserSessionRepository(db);
        var clientUserRepo = new ClientUserRepository(db);
        var mw = new ClientPortalAuthMiddleware(_ => Task.CompletedTask, NullLogger<ClientPortalAuthMiddleware>.Instance);

        // 1. Agent-bound token used on different Agent in same tenant -> 403 + audit
        var agentMismatchCtx = new DefaultHttpContext { RequestServices = sp };
        agentMismatchCtx.Request.Path = "/api/v1/agent-auth/me/tickets";
        agentMismatchCtx.Items["AgentId"] = agentA2.Id;
        agentMismatchCtx.Request.Headers["X-Client-User-Token"] = $"Bearer {boundJwt}";
        agentMismatchCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(agentMismatchCtx, _portalJwtService, sessionRepo, clientUserRepo);
        Assert.That(agentMismatchCtx.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));

        // 2. Client A user token used on Client B agent -> 403 + audit
        var crossTenantCtx = new DefaultHttpContext { RequestServices = sp };
        crossTenantCtx.Request.Path = "/api/v1/agent-auth/me/tickets";
        crossTenantCtx.Items["AgentId"] = agentB1.Id;
        crossTenantCtx.Request.Headers["X-Client-User-Token"] = $"Bearer {unboundJwt}";
        crossTenantCtx.Response.Body = new MemoryStream();
        await mw.InvokeAsync(crossTenantCtx, _portalJwtService, sessionRepo, clientUserRepo);
        Assert.That(crossTenantCtx.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));

        Assert.Multiple(() =>
        {
            Assert.That(auditRepo.Entries, Has.Count.EqualTo(2));
            Assert.That(auditRepo.Entries.All(e =>
                e.EventType == "portal.agent.cross_tenant_rejected"
                && e.UserId == null
                && e.ClientId == clientA.Id
                && e.ClientUserId == userA.Id
                && !e.Success), Is.True);
        });
    }

    [Test]
    public async Task RateLimiting_PortalDiscover_PortalAuth_And_AgentAdAssert_ResolveDedicatedPartitions()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:RateLimiting:PortalDiscover:PermitLimit"] = "1",
                ["Security:RateLimiting:PortalDiscover:WindowSeconds"] = "60",
                ["Security:RateLimiting:PortalAuth:PermitLimit"] = "2",
                ["Security:RateLimiting:PortalAuth:WindowSeconds"] = "60",
                ["Security:RateLimiting:AgentAdAssert:PermitLimit"] = "1",
                ["Security:RateLimiting:AgentAdAssert:WindowSeconds"] = "60",
                ["Security:RateLimiting:Agent:PermitLimit"] = "50",
                ["Security:RateLimiting:Agent:WindowSeconds"] = "60",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDiscoveryRateLimiting(config);
        await using var sp = services.BuildServiceProvider();

        var app = new ApplicationBuilder(sp);
        app.UseRateLimiter();
        app.Run(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });
        var pipeline = app.Build();

        // 1. AgentAdAssert (limit 1) must NOT be shadowed by agent-id (limit 50)
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/agent-auth/me/portal-auth/ad-assert", "agent-1"), Is.EqualTo(200));
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/agent-auth/me/portal-auth/ad-assert", "agent-1"), Is.EqualTo(429),
            "AgentAdAssert must enforce its strict 1-req partition even when X-Agent-ID is present.");

        // Generic agent-auth with the SAME X-Agent-ID must still succeed (separate partition!)
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/agent-auth/me/tickets", "agent-1"), Is.EqualTo(200),
            "agent-id partition must remain independent from AgentAdAssert.");

        // 2. Agent portal-auth (/start) uses PortalAuth (limit 2), separate from ad-assert and agent-id
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/agent-auth/me/portal-auth/start", "agent-1"), Is.EqualTo(200));
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/agent-auth/me/portal-auth/start", "agent-1"), Is.EqualTo(200));
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/agent-auth/me/portal-auth/start", "agent-1"), Is.EqualTo(429));

        // 3. PortalDiscover (limit 1) precedes PortalAuth (limit 2)
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/portal-auth/discover"), Is.EqualTo(200));
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/portal-auth/discover"), Is.EqualTo(429),
            "PortalDiscover must enforce its stricter 1-req limit before generic PortalAuth.");

        // 4. PortalAuth (/sso/start) remains independent from PortalDiscover
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/portal-auth/sso/start"), Is.EqualTo(200));
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/portal-auth/sso/start"), Is.EqualTo(200));
        Assert.That(await InvokeRateLimitedAsync(pipeline, sp, "/api/v1/portal-auth/sso/start"), Is.EqualTo(429));
    }

    private static async Task<int> InvokeRateLimitedAsync(
        RequestDelegate pipeline,
        IServiceProvider sp,
        string path,
        string? agentIdHeader = null)
    {
        var ctx = new DefaultHttpContext
        {
            RequestServices = sp
        };
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        if (!string.IsNullOrEmpty(agentIdHeader))
            ctx.Request.Headers["X-Agent-ID"] = agentIdHeader;

        await pipeline(ctx);
        return ctx.Response.StatusCode;
    }

    private static ClientUser CreateActiveClientUser(Guid clientId) => new()
    {
        Id = Guid.NewGuid(),
        ClientId = clientId,
        Email = "alice@acme.test",
        NormalizedEmail = "alice@acme.test",
        FullName = "Alice Portal",
        PortalRole = "member",
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private static ClientUserSession CreateActiveSession(ClientUser user, string authMethod) => new()
    {
        Id = Guid.NewGuid(),
        ClientUserId = user.Id,
        ClientId = user.ClientId,
        AuthMethod = authMethod,
        AccessTokenHash = "pending",
        RefreshTokenHash = "refresh-hash",
        CreatedAt = DateTime.UtcNow,
        ExpiresAt = DateTime.UtcNow.AddDays(7)
    };
}
