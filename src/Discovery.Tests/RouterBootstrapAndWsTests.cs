using Discovery.Api.Controllers;
using Discovery.Api.Middleware;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Identity;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Services.Remote.Recording;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Discovery.Tests;

[TestFixture]
public class RouterBootstrapAndWsTests
{
    [Test]
    public async Task RouterBootstrapService_EnforcesSingleUseAndExpiry()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var fakeTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var svc = new RouterBootstrapService(cache, NullLogger<RouterBootstrapService>.Instance, timeProvider: fakeTime);

        var userId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();

        var issued = await svc.IssueAsync(userId, agentId, sessionId, "SRV-EDGE-01");
        Assert.That(issued.Ticket, Is.Not.Empty);
        Assert.That(issued.ExpiresInSeconds, Is.EqualTo(RouterBootstrapService.DefaultTtlSeconds));

        var first = await svc.ConsumeAsync(issued.Ticket);
        Assert.That(first, Is.Not.Null);
        Assert.That(first!.UserId, Is.EqualTo(userId));
        Assert.That(first.AgentId, Is.EqualTo(agentId));
        Assert.That(first.SessionId, Is.EqualTo(sessionId));
        Assert.That(first.AgentHostname, Is.EqualTo("SRV-EDGE-01"));

        // Single-use: segundo consumo deve retornar null.
        var second = await svc.ConsumeAsync(issued.Ticket);
        Assert.That(second, Is.Null);

        // Expiração após TTL.
        var expiredIssued = await svc.IssueAsync(userId, agentId, sessionId, "SRV-EDGE-02");
        fakeTime.Advance(TimeSpan.FromSeconds(RouterBootstrapService.DefaultTtlSeconds + 1));
        var expired = await svc.ConsumeAsync(expiredIssued.Ticket);
        Assert.That(expired, Is.Null);
    }

    [Test]
    public async Task UserAuthMiddleware_RouterWs_AcceptsSingleUseTicketAndRouterExchangeIsPublic()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var ticketSvc = new TunnelTicketService(cache, NullLogger<TunnelTicketService>.Instance);
        var userId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var issued = await ticketSvc.IssueAsync(userId, agentId, sessionId);

        var sp = new ServiceCollection().AddSingleton<ITunnelTicketService>(ticketSvc).BuildServiceProvider();
        var ctx = new DefaultHttpContext { RequestServices = sp };
        ctx.Request.Path = $"/api/v1/remote-sessions/{agentId}/{sessionId}/router/ws";
        ctx.Request.QueryString = new QueryString($"?ticket={Uri.EscapeDataString(issued.Ticket)}");
        ctx.Response.Body = new MemoryStream();

        var nextCalled = false;
        var mw = new UserAuthMiddleware(_ => { nextCalled = true; return Task.CompletedTask; }, NullLogger<UserAuthMiddleware>.Instance);
        await mw.InvokeAsync(ctx, F02NullProxy<IJwtService>.Create(), F02NullProxy<IUserSessionRepository>.Create());

        Assert.That(nextCalled, Is.True);
        Assert.That(ctx.Items["UserId"], Is.EqualTo(userId));

        // /router/exchange deve passar sem JWT (autenticado por ticket no body).
        var exchangeNext = false;
        var exchangeCtx = new DefaultHttpContext();
        exchangeCtx.Request.Path = "/api/v1/remote-sessions/router/exchange";
        var mwExchange = new UserAuthMiddleware(_ => { exchangeNext = true; return Task.CompletedTask; }, NullLogger<UserAuthMiddleware>.Instance);
        await mwExchange.InvokeAsync(exchangeCtx, F02NullProxy<IJwtService>.Create(), F02NullProxy<IUserSessionRepository>.Create());
        Assert.That(exchangeNext, Is.True);
    }

    [Test]
    public async Task IssueAndExchangeBootstrap_FullRoundtrip_ReturnsWsTicketAndPolicies()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var ticketSvc = new TunnelTicketService(cache, NullLogger<TunnelTicketService>.Instance);
        var bootstrapSvc = new RouterBootstrapService(cache, NullLogger<RouterBootstrapService>.Instance);

        var userId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var siteId = Guid.NewGuid();

        var session = new RemoteSession
        {
            Id = sessionId,
            AgentId = agentId,
            UserId = userId,
            TenantId = tenantId,
            SiteId = siteId,
            Kind = RemoteSessionKind.Proxy,
            Status = Discovery.Core.Enums.RemoteSessionStatus.Active,
            NatsSubject = $"tenant.{tenantId:N}.site.{siteId:N}.agent.{agentId:N}.remote.session.{sessionId:N}"
        };

        var sessionManager = F02NullProxy<IRemoteSessionManager>.Create((m, args) =>
            m.Name == nameof(IRemoteSessionManager.GetRawSessionAsync)
                ? Task.FromResult<RemoteSession?>(args?[0] is Guid id && id == sessionId ? session : null)
                : Task.CompletedTask);

        var scopeContext = F02ScopeContextStub.ForClients(tenantId);

        var http = new DefaultHttpContext();
        http.Items["UserId"] = userId;

        var remoteAccessOptions = new RemoteAccessOptions
        {
            Enabled = true,
            Proxy = new RemoteAccessProxyOptions
            {
                DefaultAllowlist = ["192.168.10.0/24"],
                AllowedPorts = [8006, 443],
                AllowLoopback = false
            }
        };
        remoteAccessOptions.WebRtc.Enabled = true;
        remoteAccessOptions.WebRtc.StunUrls = ["stun:stun.l.google.com:19302"];
        var opts = Options.Create(remoteAccessOptions);

        var webrtcPolicyJson = """
            {"enabled":true,"kinds":["screen","rdp","proxy"],"fallbackToNats":true,"ice":{"stunUrls":["stun:stun.l.google.com:19302"]}}
            """;
        var configResolver = F02NullProxy<IConfigurationResolver>.Create((m, args) =>
        {
            if (m.Name == nameof(IConfigurationResolver.GetEffectiveValueAsync))
            {
                var key = args?[1] as string;
                if (key == nameof(ServerConfiguration.RemoteAccessWebRtcPolicyJson))
                    return Task.FromResult(webrtcPolicyJson);
                if (key == nameof(ServerConfiguration.RemoteAccessWebRtcEnabled))
                    return Task.FromResult(true);
                if (key == nameof(ServerConfiguration.RemoteProxyPolicyJson))
                    return Task.FromResult("{}");
            }
            return null;
        });

        var controller = new RemoteSessionsController(
            F02NullProxy<IMediator>.Create(),
            F02NullProxy<ITerminalRecordingService>.Create(),
            scopeContext,
            sessionManager,
            opts,
            null!,
            NullLogger<RemoteSessionsController>.Instance,
            ticketSvc,
            bootstrapSvc,
            configResolver)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var bootResult = await controller.IssueRouterBootstrap(agentId, sessionId);
        Assert.That(bootResult, Is.TypeOf<OkObjectResult>());
        var bootDto = (RouterBootstrapResponseDto)((OkObjectResult)bootResult).Value!;
        Assert.That(bootDto.Ticket, Is.Not.Empty);

        var exchangeResult = await controller.ExchangeRouterBootstrap(new RouterExchangeRequestDto(bootDto.Ticket));
        Assert.That(exchangeResult, Is.TypeOf<OkObjectResult>());
        var exDto = (RouterExchangeResponseDto)((OkObjectResult)exchangeResult).Value!;

        Assert.That(exDto.AgentId, Is.EqualTo(agentId));
        Assert.That(exDto.SessionId, Is.EqualTo(sessionId));
        Assert.That(exDto.WsPath, Is.EqualTo($"/api/v1/remote-sessions/{agentId:D}/{sessionId:D}/router/ws"));
        Assert.That(exDto.WsTicket, Is.Not.Empty);
        Assert.That(exDto.ProxyPolicy.Mode, Is.EqualTo(RemoteProxyPolicy.ModeAllowlist));
        Assert.That(exDto.ProxyPolicy.Entries.Select(e => e.Cidr), Contains.Item("192.168.10.0/24"));
        Assert.That(exDto.WebRtc.Enabled, Is.True);
        Assert.That(exDto.WebRtc.IceServers, Is.Not.Empty);

        // Reuso do ticket de bootstrap deve retornar 401.
        var replay = await controller.ExchangeRouterBootstrap(new RouterExchangeRequestDto(bootDto.Ticket));
        Assert.That(replay, Is.TypeOf<UnauthorizedObjectResult>());
    }

    [Test]
    public void ExchangeRouterBootstrap_DeclaresAllowAnonymousAttribute()
    {
        var method = typeof(RemoteSessionsController).GetMethod(nameof(RemoteSessionsController.ExchangeRouterBootstrap));
        Assert.That(method, Is.Not.Null);
        var hasAllowAnonymous = method!.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).Length > 0;
        Assert.That(hasAllowAnonymous, Is.True);
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
