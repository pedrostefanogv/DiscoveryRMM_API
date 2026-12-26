using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Api.Controllers;
using Discovery.Api.Filters;
using Discovery.Api.Middleware;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.AgentAuth.Tickets;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Cqrs.Tickets.Chat.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Cqrs.AgentAuth.Handlers;
using Discovery.Infrastructure.Cqrs.Tickets.Chat;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class AgentPortalBrokerAndDualIdentityTests
{
    [Test]
    public async Task CrossTenant_ClientUserOfClientA_UsingAgentOfClientB_Returns403CrossTenantAndAudits()
    {
        await using var db = CreateDb();
        var clientA = new Client { Id = Guid.NewGuid(), Name = "Client A", IsActive = true };
        var clientB = new Client { Id = Guid.NewGuid(), Name = "Client B", IsActive = true };
        var siteB = new Site { Id = Guid.NewGuid(), ClientId = clientB.Id, Name = "Site B", IsActive = true };
        var agentB = new Agent { Id = Guid.NewGuid(), SiteId = siteB.Id, Hostname = "PC-B" };
        var userA = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = clientA.Id,
            Email = "usera@clienta.test",
            NormalizedEmail = "usera@clienta.test",
            FullName = "User A",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var redis = new InMemoryRedisService();
        var auditRepo = new RecordingAuthAuditLogRepository(db);
        var protector = CreateSecretProtector(true);
        var (jwtConfig, tempDir) = CreateTempJwtConfig();
        var portalJwt = new PortalJwtService(jwtConfig, CreateHostEnvironment("Development"));
        try { Directory.Delete(tempDir, true); } catch { /* ignore */ }

        var sessionA = new ClientUserSession
        {
            Id = Guid.NewGuid(),
            ClientUserId = userA.Id,
            ClientId = clientA.Id,
            AuthMethod = "oidc",
            RefreshTokenHash = "rA",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        var tokenA = portalJwt.GeneratePortalAccessToken(userA, sessionA);
        sessionA.AccessTokenHash = portalJwt.ComputeTokenHash(tokenA);

        db.Clients.AddRange(clientA, clientB);
        db.Sites.Add(siteB);
        db.Agents.Add(agentB);
        db.ClientUsers.Add(userA);
        db.ClientUserSessions.Add(sessionA);
        await db.SaveChangesAsync();

        // 1. X-Client-User-Token of Client A on Agent B -> 403 cross_tenant_user_mismatch
        var services = new ServiceCollection();
        services.AddSingleton<IAgentRepository>(new AgentRepository(db));
        services.AddSingleton<ISiteRepository>(new SiteRepository(db));
        await using var sp = services.BuildServiceProvider();

        var httpCtx = new DefaultHttpContext { RequestServices = sp };
        httpCtx.Request.Path = "/api/v1/agent-auth/me/tickets";
        httpCtx.Items["AgentId"] = agentB.Id;
        httpCtx.Request.Headers["X-Client-User-Token"] = $"Bearer {tokenA}";
        httpCtx.Response.Body = new MemoryStream();

        var nextCalled = false;
        var mw = new ClientPortalAuthMiddleware(_ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<ClientPortalAuthMiddleware>.Instance);
        await mw.InvokeAsync(httpCtx, portalJwt, new ClientUserSessionRepository(db), new ClientUserRepository(db));

        httpCtx.Response.Body.Position = 0;
        var mwBody = await new StreamReader(httpCtx.Response.Body).ReadToEndAsync();
        Assert.Multiple(() =>
        {
            Assert.That(nextCalled, Is.False);
            Assert.That(httpCtx.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));
            Assert.That(mwBody, Does.Contain("cross_tenant_user_mismatch"));
        });

        // 2. /agent-auth/me/portal-auth/exchange with code belonging to ClientUser A on Agent B -> 403 + AuditLog
        const string code = "broker-code-cross-tenant";
        const string verifier = "pkce-verifier-for-cross-tenant-check-1234567890";
        var challenge = ComputeS256(verifier);

        await redis.SetAsync($"portal:sso:agent-code:{code}", JsonSerializer.Serialize(new AgentBrokerCodePayload
        {
            ClientId = clientA.Id,
            ClientUserId = userA.Id,
            AgentId = agentB.Id,
            AuthMethod = "oidc",
            CodeChallenge = challenge
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), 60);

        var authService = new ClientPortalAuthService(
            db,
            new ClientIdentityProviderRepository(db),
            new ClientUserRepository(db),
            new ClientUserSessionRepository(db),
            portalJwt,
            NoopProxy<IOidcProtocolService>.Create(),
            NoopProxy<ISaml2ProtocolService>.Create(),
            protector,
            CreateConfigurationResolver(db, redis, protector),
            redis,
            auditRepo,
            Options.Create(DefaultPortalOptions()),
            Options.Create(DefaultPortalJwtOptions()),
            CreateHostEnvironment("Development"),
            NullLogger<ClientPortalAuthService>.Instance);

        var brokerController = new AgentAuthPortalController(authService)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { Items = { ["AgentId"] = agentB.Id } }
            }
        };

        var exchangeRes = await brokerController.Exchange(new AgentPortalExchangeRequestDto(code, verifier)) as ObjectResult;
        Assert.Multiple(() =>
        {
            Assert.That(exchangeRes, Is.Not.Null);
            Assert.That(exchangeRes!.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));
            Assert.That(JsonSerializer.Serialize(exchangeRes.Value), Does.Contain("cross_tenant_user_mismatch"));
            Assert.That(auditRepo.Entries.Any(e =>
                e.EventType == "portal.agent.cross_tenant_rejected"
                && e.ClientId == clientB.Id
                && e.ClientUserId == userA.Id
                && e.UserId == null), Is.True);
        });
    }

    [Test]
    public async Task AgentUserAuthMode_OptionalAllowsMachineFallback_RequiredReturns401AcrossTicketsAttachmentsAndChat()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "HQ", IsActive = true };
        var agent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "PC-01" };
        var cfg = new ClientConfiguration
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            AgentUserAuthMode = "optional",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var state = new WorkflowState { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Open", IsInitial = true };
        var machineTicket = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            SiteId = site.Id,
            AgentId = agent.Id,
            WorkflowStateId = state.Id,
            Title = "Legacy machine ticket",
            Description = "Machine",
            Priority = TicketPriority.Medium,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.ClientConfigurations.Add(cfg);
        db.WorkflowStates.Add(state);
        db.Tickets.Add(machineTicket);
        await db.SaveChangesAsync();

        var redis = new InMemoryRedisService();
        var resolver = CreateConfigurationResolver(db, redis);
        var ticketRepo = new TicketRepository(db, NoopProxy<IAgentMessaging>.Create());
        var agentRepo = new AgentRepository(db);
        var siteRepo = new SiteRepository(db);

        var services = new ServiceCollection();
        services.AddSingleton<IConfigurationResolver>(resolver);
        services.AddSingleton<IAgentRepository>(agentRepo);
        await using var sp = services.BuildServiceProvider();

        var ticketMediator = new DispatchMediator(async (req, ct) =>
        {
            if (req is GetMyTicketsQuery q)
                return await new GetMyTicketsHandler(ticketRepo).Handle(q, ct);
            if (req is GetMyTicketQuery gq)
                return await new GetMyTicketHandler(ticketRepo).Handle(gq, ct);
            throw new NotSupportedException(req.GetType().Name);
        });

        var ticketsCtrl = new AgentAuthTicketsController(
            ticketMediator,
            agentRepo,
            siteRepo,
            new WorkflowRepository(db),
            new DepartmentRepository(db),
            NoopProxy<IWorkflowProfileRepository>.Create(),
            NoopProxy<IDepartmentCustomFieldService>.Create(),
            NoopProxy<ITicketFormSchemaService>.Create());

        var attachmentsCtrl = new AgentAuthTicketAttachmentsController(
            ticketMediator,
            agentRepo,
            NoopProxy<IAttachmentService>.Create(),
            NoopProxy<IAttachmentRepository>.Create(),
            NoopProxy<INotificationService>.Create(),
            NullLogger<AgentAuthTicketAttachmentsController>.Instance);

        var chatCtrl = new AgentSupportChatController(
            new DispatchMediator(async (req, ct) =>
            {
                if (req is GetAgentActiveChatQuery cq)
                    return await new GetAgentActiveChatQueryHandler(new TicketChatRepository(db)).Handle(cq, ct);
                throw new NotSupportedException(req.GetType().Name);
            }),
            new TicketQueryService(db),
            new TicketChatRepository(db),
            NoopProxy<IAttachmentService>.Create(),
            NoopProxy<IAttachmentRepository>.Create(),
            NoopProxy<ITicketChatEnvelopePublisher>.Create(),
            NullLogger<AgentSupportChatController>.Instance);

        void BindHttpContext(ControllerBase c)
        {
            var http = new DefaultHttpContext { RequestServices = sp };
            http.Items["AgentId"] = agent.Id;
            c.ControllerContext = new ControllerContext { HttpContext = http };
        }

        BindHttpContext(ticketsCtrl);
        BindHttpContext(attachmentsCtrl);
        BindHttpContext(chatCtrl);

        // 1. Optional mode -> machine fallback succeeds without ClientUserId
        var optionalRes = await ticketsCtrl.GetMyTickets(null) as OkObjectResult;
        Assert.That(optionalRes, Is.Not.Null);
        var optionalList = (optionalRes!.Value as IReadOnlyList<AgentTicketDto>)!;
        Assert.That(optionalList.Select(t => t.Id), Is.EquivalentTo(new[] { machineTicket.Id }));

        // 2. Switch to required mode -> all 3 controllers return 401 end_user_auth_required
        cfg.AgentUserAuthMode = "required";
        await db.SaveChangesAsync();
        resolver.ClearCache();

        var reqTickets = await ticketsCtrl.GetMyTickets(null) as UnauthorizedObjectResult;
        var reqCreate = await ticketsCtrl.CreateMyTicket(new CreateMyTicketCommand(agent.Id, "T", "D", null, null, null, "Medium")) as UnauthorizedObjectResult;
        var reqAttach = await attachmentsCtrl.GetMyTicketAttachments(machineTicket.Id) as UnauthorizedObjectResult;
        var reqChatActive = await chatCtrl.GetActive(CancellationToken.None) as UnauthorizedObjectResult;
        var reqChatMsgs = await chatCtrl.GetMessages(Guid.NewGuid(), 0, 50, CancellationToken.None) as UnauthorizedObjectResult;
        var reqChatSend = await chatCtrl.SendMessage(Guid.NewGuid(), new AgentSendTicketChatMessageRequest("hi"), CancellationToken.None) as UnauthorizedObjectResult;

        Assert.Multiple(() =>
        {
            Assert.That(reqTickets, Is.Not.Null);
            Assert.That(JsonSerializer.Serialize(reqTickets!.Value), Does.Contain("end_user_auth_required"));
            Assert.That(reqCreate, Is.Not.Null);
            Assert.That(JsonSerializer.Serialize(reqCreate!.Value), Does.Contain("end_user_auth_required"));
            Assert.That(reqAttach, Is.Not.Null);
            Assert.That(JsonSerializer.Serialize(reqAttach!.Value), Does.Contain("end_user_auth_required"));
            Assert.That(reqChatActive, Is.Not.Null);
            Assert.That(JsonSerializer.Serialize(reqChatActive!.Value), Does.Contain("end_user_auth_required"));
            Assert.That(reqChatMsgs, Is.Not.Null);
            Assert.That(JsonSerializer.Serialize(reqChatMsgs!.Value), Does.Contain("end_user_auth_required"));
            Assert.That(reqChatSend, Is.Not.Null);
            Assert.That(JsonSerializer.Serialize(reqChatSend!.Value), Does.Contain("end_user_auth_required"));
        });
    }

    [Test]
    public async Task SharedPc_MergedListMyTicketPlusMachineLegacy_StrictlyBlocksOtherClientUserTicketsAttachmentsAndChat()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "SharedCorp", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "SharedSite", IsActive = true };
        var agent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "KIOSK-01" };
        var state = new WorkflowState { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Open", IsInitial = true };

        var userA = new ClientUser { Id = Guid.NewGuid(), ClientId = client.Id, Email = "a@corp.test", NormalizedEmail = "a@corp.test", FullName = "User A", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var userB = new ClientUser { Id = Guid.NewGuid(), ClientId = client.Id, Email = "b@corp.test", NormalizedEmail = "b@corp.test", FullName = "User B", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };

        var ticketOfAOnPortal = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            SiteId = site.Id,
            AgentId = null,
            RequesterClientUserId = userA.Id,
            RequesterAuthMethod = "oidc",
            WorkflowStateId = state.Id,
            Title = "A's Portal Ticket",
            Description = "Desc",
            Priority = TicketPriority.Medium,
            CreatedAt = DateTime.UtcNow.AddMinutes(-10),
            UpdatedAt = DateTime.UtcNow
        };
        var legacyMachineTicket = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            SiteId = site.Id,
            AgentId = agent.Id,
            RequesterClientUserId = null,
            WorkflowStateId = state.Id,
            Title = "Legacy Machine Ticket",
            Description = "Desc",
            Priority = TicketPriority.Low,
            CreatedAt = DateTime.UtcNow.AddMinutes(-20),
            UpdatedAt = DateTime.UtcNow
        };
        var ticketOfBOnSamePc = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            SiteId = site.Id,
            AgentId = agent.Id,
            RequesterClientUserId = userB.Id,
            RequesterAuthMethod = "oidc",
            WorkflowStateId = state.Id,
            Title = "B's Confidential Ticket",
            Description = "Secret",
            Priority = TicketPriority.High,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTime.UtcNow
        };

        var chatOfA = new TicketChatSession
        {
            Id = Guid.NewGuid(),
            TicketId = ticketOfAOnPortal.Id,
            AgentId = agent.Id,
            ClientId = client.Id,
            SiteId = site.Id,
            ClientUserId = userA.Id,
            Status = TicketChatSessionStatus.Active,
            StartedAt = DateTime.UtcNow.AddMinutes(-15),
            CreatedAt = DateTime.UtcNow.AddMinutes(-15),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-15)
        };
        var chatOfB = new TicketChatSession
        {
            Id = Guid.NewGuid(),
            TicketId = ticketOfBOnSamePc.Id,
            AgentId = agent.Id,
            ClientId = client.Id,
            SiteId = site.Id,
            ClientUserId = userB.Id,
            Status = TicketChatSessionStatus.Active,
            StartedAt = DateTime.UtcNow.AddMinutes(-2),
            CreatedAt = DateTime.UtcNow.AddMinutes(-2),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-2)
        };

        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.WorkflowStates.Add(state);
        db.ClientUsers.AddRange(userA, userB);
        db.Tickets.AddRange(ticketOfAOnPortal, legacyMachineTicket, ticketOfBOnSamePc);
        db.TicketChatSessions.AddRange(chatOfA, chatOfB);
        await db.SaveChangesAsync();

        var ticketRepo = new TicketRepository(db, NoopProxy<IAgentMessaging>.Create());
        var chatRepo = new TicketChatRepository(db);
        var agentRepo = new AgentRepository(db);

        // Authenticated as User A on shared PC
        var listA = await new GetMyTicketsHandler(ticketRepo).Handle(new GetMyTicketsQuery(agent.Id, null, userA.Id), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(listA.IsSuccess, Is.True);
            Assert.That(listA.Value!.Select(t => t.Id), Is.EquivalentTo(new[] { ticketOfAOnPortal.Id, legacyMachineTicket.Id }));
            Assert.That(listA.Value!.Single(t => t.Id == ticketOfAOnPortal.Id).OriginKind, Is.EqualTo("my_ticket"));
            Assert.That(listA.Value!.Single(t => t.Id == legacyMachineTicket.Id).OriginKind, Is.EqualTo("machine_legacy"));
            Assert.That(listA.Value!.Any(t => t.Id == ticketOfBOnSamePc.Id), Is.False,
                "User A MUST NEVER see User B's ticket on the shared PC.");
        });

        // Direct ticket, attachment, and comment access to B's ticket by A -> 404 NotFound
        var getBAsA = await new GetMyTicketHandler(ticketRepo).Handle(new GetMyTicketQuery(agent.Id, ticketOfBOnSamePc.Id, userA.Id), CancellationToken.None);
        var getCommentsBAsA = await new GetMyTicketCommentsHandler(ticketRepo, db).Handle(new GetMyTicketCommentsQuery(agent.Id, ticketOfBOnSamePc.Id, userA.Id), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(getBAsA.IsFailure, Is.True);
            Assert.That(getBAsA.Errors[0].Code, Is.EqualTo("NotFound"));
            Assert.That(getCommentsBAsA.IsFailure, Is.True);
        });

        var attachMediator = new DispatchMediator(async (req, ct) =>
        {
            if (req is GetMyTicketQuery gq) return await new GetMyTicketHandler(ticketRepo).Handle(gq, ct);
            throw new NotSupportedException(req.GetType().Name);
        });
        var attachCtrl = new AgentAuthTicketAttachmentsController(
            attachMediator,
            agentRepo,
            NoopProxy<IAttachmentService>.Create(),
            NoopProxy<IAttachmentRepository>.Create(),
            NoopProxy<INotificationService>.Create(),
            NullLogger<AgentAuthTicketAttachmentsController>.Instance);

        var attachCtx = new DefaultHttpContext();
        attachCtx.Items["AgentId"] = agent.Id;
        attachCtx.Items["ClientUserId"] = userA.Id;
        attachCtrl.ControllerContext = new ControllerContext { HttpContext = attachCtx };

        var attachBAsA = await attachCtrl.GetMyTicketAttachments(ticketOfBOnSamePc.Id);
        Assert.That(attachBAsA, Is.TypeOf<NotFoundResult>());

        // SupportChat isolation on shared PC:
        // 1) GetAgentActiveChatQuery for User A returns chatOfA (ignores newer chatOfB!)
        var activeForA = await new GetAgentActiveChatQueryHandler(chatRepo).Handle(new GetAgentActiveChatQuery(agent.Id, userA.Id), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(activeForA.IsSuccess, Is.True);
            Assert.That(activeForA.Value!.Session!.Id, Is.EqualTo(chatOfA.Id));
        });

        // 2) GetAgentActiveChatQuery unauthenticated (null ClientUserId) ignores both claimed chats
        var activeUnauth = await new GetAgentActiveChatQueryHandler(chatRepo).Handle(new GetAgentActiveChatQuery(agent.Id, null), CancellationToken.None);
        Assert.That(activeUnauth.Value!.HasSession, Is.False);

        // 3) Accessing chatOfB directly as User A via AgentSupportChatController returns 404 NotFound
        var chatMediator = new DispatchMediator(async (req, ct) =>
        {
            if (req is GetTicketChatSessionQuery sq) return await new GetTicketChatSessionQueryHandler(chatRepo).Handle(sq, ct);
            throw new NotSupportedException(req.GetType().Name);
        });
        var chatCtrl = new AgentSupportChatController(
            chatMediator,
            new TicketQueryService(db),
            chatRepo,
            NoopProxy<IAttachmentService>.Create(),
            NoopProxy<IAttachmentRepository>.Create(),
            NoopProxy<ITicketChatEnvelopePublisher>.Create(),
            NullLogger<AgentSupportChatController>.Instance);
        var chatCtx = new DefaultHttpContext();
        chatCtx.Items["AgentId"] = agent.Id;
        chatCtx.Items["ClientUserId"] = userA.Id;
        chatCtrl.ControllerContext = new ControllerContext { HttpContext = chatCtx };

        var getChatBAsA = await chatCtrl.GetMessages(chatOfB.Id, 0, 50, CancellationToken.None);
        var sendChatBAsA = await chatCtrl.SendMessage(chatOfB.Id, new AgentSendTicketChatMessageRequest("hijack"), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(getChatBAsA, Is.TypeOf<NotFoundResult>());
            Assert.That(sendChatBAsA, Is.TypeOf<NotFoundResult>());
        });
    }

    [Test]
    public async Task AdAgentAsserted_AllFiveGuards_EnforcedEndToEnd()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "AD Corp", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "AD Site", IsActive = true };
        var agent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "WKSTN-01" };
        var cfg = new ClientConfiguration
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ClientPortalEnabled = true,
            AdAgentAssertionEnabled = false, // Guard 1: disabled by default
            AdAllowedDomains = "[]",
            RequireStrongSsoForApprovals = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.ClientConfigurations.Add(cfg);
        await db.SaveChangesAsync();

        var redis = new InMemoryRedisService();
        var auditRepo = new RecordingAuthAuditLogRepository(db);
        var protector = CreateSecretProtector(true);
        var (jwtConfig, tempDir) = CreateTempJwtConfig();
        var portalJwt = new PortalJwtService(jwtConfig, CreateHostEnvironment("Development"));
        try { Directory.Delete(tempDir, true); } catch { /* ignore */ }
        var resolver = CreateConfigurationResolver(db, redis, protector);

        var service = new ClientPortalAuthService(
            db,
            new ClientIdentityProviderRepository(db),
            new ClientUserRepository(db),
            new ClientUserSessionRepository(db),
            portalJwt,
            NoopProxy<IOidcProtocolService>.Create(),
            NoopProxy<ISaml2ProtocolService>.Create(),
            protector,
            resolver,
            redis,
            auditRepo,
            Options.Create(DefaultPortalOptions()),
            Options.Create(DefaultPortalJwtOptions()),
            CreateHostEnvironment("Development"),
            NullLogger<ClientPortalAuthService>.Instance);

        // Guard 1a: Disabled by default
        var disabledRes = await service.AssertAdUserAsync(agent.Id,
            new AgentAdAssertRequestDto("S-1-5-21-100-200-300-1001", "jdoe@corp.local", "corp.local", "John Doe"),
            "10.0.0.1", "agent");
        Assert.Multiple(() =>
        {
            Assert.That(disabledRes.StatusCode, Is.EqualTo(403));
            Assert.That(disabledRes.ErrorCode, Is.EqualTo("ad_agent_assert_disabled"));
            Assert.That(auditRepo.Entries.Last().EventType, Is.EqualTo("portal.ad_agent_assert_rejected"));
        });

        // Guard 1b: Enable but set wildcard "*" -> rejected
        cfg.AdAgentAssertionEnabled = true;
        cfg.AdAllowedDomains = JsonSerializer.Serialize(new[] { "*" });
        await db.SaveChangesAsync();
        resolver.ClearCache();

        var wildcardRes = await service.AssertAdUserAsync(agent.Id,
            new AgentAdAssertRequestDto("S-1-5-21-100-200-300-1001", "jdoe@corp.local", "corp.local", "John Doe"),
            "10.0.0.1", "agent");
        Assert.That(wildcardRes.ErrorCode, Is.EqualTo("ad_domains_not_configured"));

        // Configure explicit domain allowlist
        cfg.AdAllowedDomains = JsonSerializer.Serialize(new[] { "corp.local", "CORP" });
        await db.SaveChangesAsync();
        resolver.ClearCache();

        // Guard 1c: Reject system/builtin SIDs and WORKGROUP / local machine accounts
        foreach (var badSid in new[] { "S-1-5-18", "S-1-5-19", "S-1-5-20", "S-1-5-32-544", "S-1-1-0", "S-1-2-0", "not-a-sid" })
        {
            var badSidRes = await service.AssertAdUserAsync(agent.Id,
                new AgentAdAssertRequestDto(badSid, "jdoe@corp.local", "corp.local", "System"),
                "10.0.0.1", "agent");
            Assert.That(badSidRes.ErrorCode, Is.EqualTo("ad_invalid_or_system_sid"), $"SID {badSid} must be rejected.");
        }

        foreach (var badDomain in new[] { "WORKGROUP", "WKSTN-01", "NT AUTHORITY", "evil.local" })
        {
            var badDomRes = await service.AssertAdUserAsync(agent.Id,
                new AgentAdAssertRequestDto("S-1-5-21-100-200-300-1001", $"user@{badDomain}", badDomain, "Local User"),
                "10.0.0.1", "agent");
            Assert.That(badDomRes.ErrorCode, Is.EqualTo("ad_domain_not_allowed"), $"Domain {badDomain} must be rejected.");
        }

        // Valid AD assertion succeeds -> Guard 3 (amr/agent_id) + Guard 5 (audit + 12h TTL)
        var beforeCall = DateTime.UtcNow;
        var okRes = await service.AssertAdUserAsync(agent.Id,
            new AgentAdAssertRequestDto("S-1-5-21-100-200-300-1001", "jdoe@corp.local", "corp.local", "John Doe"),
            "10.0.0.1", "agent");

        Assert.That(okRes.IsSuccess, Is.True);
        var tokens = okRes.Value!;
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(tokens.AccessToken);
        var dbSession = await db.ClientUserSessions.AsNoTracking()
            .SingleAsync(s => s.ClientUserId == tokens.ClientUser.Id);

        Assert.Multiple(() =>
        {
            Assert.That(jwt.Claims.FirstOrDefault(c => c.Type == "amr")?.Value, Is.EqualTo("ad_agent_asserted"));
            Assert.That(jwt.Claims.FirstOrDefault(c => c.Type == "agent_id")?.Value, Is.EqualTo(agent.Id.ToString()));
            Assert.That(dbSession.ExpiresAt - dbSession.CreatedAt, Is.EqualTo(TimeSpan.FromHours(12)).Within(TimeSpan.FromSeconds(5)));
            Assert.That(dbSession.CreatedAt, Is.GreaterThanOrEqualTo(beforeCall.AddSeconds(-2)));
            Assert.That(auditRepo.Entries.Any(e =>
                e.EventType == "portal.ad_agent_asserted"
                && e.Success
                && e.ClientUserId == tokens.ClientUser.Id
                && e.UserId == null), Is.True);
        });

        // Guard 3: amr=ad_agent_asserted rejected on /api/v1/portal/* (RequireClientUserAuth) and /api/v1/portal-auth/refresh
        var refreshRes = await service.RefreshWebAsync(tokens.RefreshToken, "10.0.0.1", "browser");
        Assert.Multiple(() =>
        {
            Assert.That(refreshRes.IsSuccess, Is.False);
            Assert.That(refreshRes.StatusCode, Is.EqualTo(403));
            Assert.That(refreshRes.ErrorCode, Is.EqualTo("portal_web_refresh_forbidden"));
        });

        var filter = new RequireClientUserAuthAttribute().CreateInstance(null!) as IAsyncActionFilter;
        var portalHttpCtx = new DefaultHttpContext();
        portalHttpCtx.Items["ClientUserId"] = tokens.ClientUser.Id;
        portalHttpCtx.Items["ClientUserClientId"] = client.Id;
        portalHttpCtx.Items["ClientUserAuthMethod"] = "ad_agent_asserted";
        var actionCtx = new ActionContext(portalHttpCtx, new RouteData(), new ActionDescriptor());
        var execCtx = new ActionExecutingContext(actionCtx, new List<IFilterMetadata>(), new Dictionary<string, object?>(), null!);
        await filter!.OnActionExecutionAsync(execCtx, () => Task.FromResult(new ActionExecutedContext(actionCtx, new List<IFilterMetadata>(), null!)));

        var filterResult = execCtx.Result as ObjectResult;
        Assert.Multiple(() =>
        {
            Assert.That(filterResult, Is.Not.Null);
            Assert.That(filterResult!.StatusCode, Is.EqualTo(403));
            Assert.That(JsonSerializer.Serialize(filterResult.Value), Does.Contain("ad_agent_asserted_web_forbidden"));
        });

        // Guard 4: require_strong_sso_for_approvals = true blocks approval with 403 strong_sso_required
        var wfState = new WorkflowState { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Open", IsInitial = true };
        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            SiteId = site.Id,
            WorkflowStateId = wfState.Id,
            Title = "Need Approval",
            Description = "VPN",
            Priority = TicketPriority.Medium,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var approval = new TicketApproval
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            Title = "Approve VPN",
            Status = TicketApprovalStatus.Pending,
            ApproverClientUserId = tokens.ClientUser.Id,
            CreatedAt = DateTime.UtcNow
        };
        db.WorkflowStates.Add(wfState);
        db.Tickets.Add(ticket);
        db.TicketApprovals.Add(approval);
        await db.SaveChangesAsync();

        var portalTicketsCtrl = new ClientPortalTicketsController(
            db,
            NoopProxy<IMediator>.Create(),
            new ClientUserRepository(db),
            new TicketRepository(db, NoopProxy<IAgentMessaging>.Create()),
            NoopProxy<ITicketCommandService>.Create(),
            new TicketQueryService(db),
            NoopProxy<ITicketSubmissionService>.Create(),
            NoopProxy<IDepartmentCustomFieldService>.Create(),
            new WorkflowRepository(db),
            new TicketApprovalRepository(db),
            NoopProxy<IAttachmentService>.Create(),
            NoopProxy<IAttachmentRepository>.Create(),
            NoopProxy<IActivityLogService>.Create(),
            NoopProxy<INotificationService>.Create(),
            resolver);

        var decideHttp = new DefaultHttpContext();
        decideHttp.Items["ClientUserId"] = tokens.ClientUser.Id;
        decideHttp.Items["ClientUserClientId"] = client.Id;
        decideHttp.Items["ClientUserAuthMethod"] = "ad_agent_asserted";
        portalTicketsCtrl.ControllerContext = new ControllerContext { HttpContext = decideHttp };

        var decideRes = await portalTicketsCtrl.DecideApproval(approval.Id, new PortalDecideApprovalRequestDto(true, "try")) as ObjectResult;
        Assert.Multiple(() =>
        {
            Assert.That(decideRes, Is.Not.Null);
            Assert.That(decideRes!.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));
            Assert.That(JsonSerializer.Serialize(decideRes.Value), Does.Contain("strong_sso_required"));
        });
    }

    private static string ComputeS256(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static (Microsoft.Extensions.Configuration.IConfiguration Config, string Dir) CreateTempJwtConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"agent-broker-jwt-{Guid.NewGuid():N}");
        var (cfg, _, _) = CreateSharedRsaConfig(dir);
        return (cfg, dir);
    }

    private sealed class DispatchMediator(Func<object, CancellationToken, Task<object>> dispatch) : IMediator
    {
        public ValueTask<TResponse> Send<TResponse>(Mediator.ICommand<TResponse> command, CancellationToken cancellationToken = default)
            => Send((IRequest<TResponse>)command, cancellationToken);
        public ValueTask<TResponse> Send<TResponse>(Mediator.IQuery<TResponse> query, CancellationToken cancellationToken = default)
            => Send((IRequest<TResponse>)query, cancellationToken);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamCommand<TResponse> command, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamQuery<TResponse> query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async ValueTask<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
            => (TResponse)await dispatch(request, cancellationToken);

        public async ValueTask Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
            => await dispatch(request, cancellationToken);

        public async ValueTask<object?> Send(object request, CancellationToken cancellationToken = default)
            => await dispatch(request, cancellationToken);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask Publish(object notification, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => ValueTask.CompletedTask;
    }
}
