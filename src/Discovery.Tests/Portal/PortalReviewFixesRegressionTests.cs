using System.Text.Json;
using System.Web;
using Discovery.Api.Middleware;
using Discovery.Core.DTOs;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class PortalReviewFixesRegressionTests
{
    [Test]
    public async Task Bug1_TicketChatEnvelopePublisher_PublishesPortalUserSupportChatEvent_WhenClientUserIdPresent()
    {
        using var db = CreateDb();
        var messaging = new RecordingAgentMessaging();
        var publisher = new TicketChatEnvelopePublisher(
            messaging,
            new AgentRepository(db),
            new SiteRepository(db),
            new TicketChatRepository(db),
            NullLogger<TicketChatEnvelopePublisher>.Instance);

        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var clientUserId = Guid.NewGuid();
        var ticketId = Guid.NewGuid();

        var session = new TicketChatSession
        {
            Id = Guid.NewGuid(),
            TicketId = ticketId,
            ClientId = clientId,
            SiteId = siteId,
            ClientUserId = clientUserId,
            Status = TicketChatSessionStatus.Active
        };
        var msg = new TicketChatMessage
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            AuthorKind = TicketChatAuthorKind.Support,
            SequenceNumber = 7,
            Body = "Olá do técnico"
        };

        await publisher.PublishActivitySignalAsync(session, msg);

        Assert.That(messaging.PortalEvents, Has.Count.EqualTo(1));
        var ev = messaging.PortalEvents[0];
        Assert.That(ev.ClientId, Is.EqualTo(clientId));
        Assert.That(ev.ClientUserId, Is.EqualTo(clientUserId));
        Assert.That(ev.Channel, Is.EqualTo("supportchat"));
        Assert.That(ev.EventType, Is.EqualTo(TicketChatEnvelopePublisher.ActivityEventType));
    }

    [Test]
    public async Task Bug1_TicketChatEnvelopePublisher_SkipsPortalUserEvent_WhenClientUserIdNull()
    {
        using var db = CreateDb();
        var messaging = new RecordingAgentMessaging();
        var publisher = new TicketChatEnvelopePublisher(
            messaging,
            new AgentRepository(db),
            new SiteRepository(db),
            new TicketChatRepository(db),
            NullLogger<TicketChatEnvelopePublisher>.Instance);

        var session = new TicketChatSession
        {
            Id = Guid.NewGuid(),
            TicketId = Guid.NewGuid(),
            ClientId = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            ClientUserId = null,
            Status = TicketChatSessionStatus.Active
        };
        var msg = new TicketChatMessage
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            AuthorKind = TicketChatAuthorKind.Support,
            SequenceNumber = 1,
            Body = "Teste"
        };

        await publisher.PublishActivitySignalAsync(session, msg);

        Assert.That(messaging.PortalEvents, Is.Empty);
    }

    [Test]
    public async Task Bug4_ClientPortalAuthMiddleware_FailsClosed403_WhenAgentOrSiteIsMissing()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"portal-bug4-{Guid.NewGuid():N}");
        try
        {
            using var db = CreateDb();
            var (config, _, _) = CreateSharedRsaConfig(tempDir);
            var jwtService = new PortalJwtService(config, CreateHostEnvironment());
            var userRepo = new ClientUserRepository(db);
            var sessionRepo = new ClientUserSessionRepository(db);
            var auditRepo = new RecordingAuthAuditLogRepository();

            var clientId = Guid.NewGuid();
            var missingAgentId = Guid.NewGuid();
            var clientUser = await userRepo.CreateAsync(new ClientUser
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                Email = "user@acme.test",
                NormalizedEmail = "user@acme.test",
                FullName = "User Test",
                IsActive = true
            });

            var session = new ClientUserSession
            {
                Id = Guid.NewGuid(),
                ClientUserId = clientUser.Id,
                ClientId = clientId,
                AgentId = missingAgentId,
                AuthMethod = "oidc",
                RefreshTokenHash = "rhash",
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(7)
            };
            var token = jwtService.GeneratePortalAccessToken(clientUser, session, missingAgentId);
            session.AccessTokenHash = jwtService.ComputeTokenHash(token);
            await sessionRepo.CreateAsync(session);

            var services = new ServiceCollection();
            services.AddSingleton<IAgentRepository>(new AgentRepository(db));
            services.AddSingleton<ISiteRepository>(new SiteRepository(db));
            services.AddSingleton<IAuthAuditLogRepository>(auditRepo);
            var sp = services.BuildServiceProvider();

            var nextCalled = false;
            var middleware = new ClientPortalAuthMiddleware(
                _ => { nextCalled = true; return Task.CompletedTask; },
                NullLogger<ClientPortalAuthMiddleware>.Instance);

            var httpContext = new DefaultHttpContext
            {
                RequestServices = sp
            };
            httpContext.Request.Path = "/api/v1/agent-auth/me/tickets";
            httpContext.Request.Headers["X-Client-User-Token"] = $"Bearer {token}";
            httpContext.Items["AgentId"] = missingAgentId;
            httpContext.Response.Body = new MemoryStream();

            await middleware.InvokeAsync(httpContext, jwtService, sessionRepo, userRepo);

            Assert.That(nextCalled, Is.False);
            Assert.That(httpContext.Response.StatusCode, Is.EqualTo(StatusCodes.Status403Forbidden));
            Assert.That(httpContext.Items.ContainsKey("ClientUserId"), Is.False);
            Assert.That(auditRepo.Entries.Any(e => e.EventType == "portal.agent.cross_tenant_rejected" && e.FailureReason == "agent_not_found"), Is.True);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task Gap5_ReloginWithChangedEmailAtIdp_UpdatesClientUserEmail_UnlessCollision()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"portal-gap5-{Guid.NewGuid():N}");
        try
        {
            using var db = CreateDb();
            var (config, _, _) = CreateSharedRsaConfig(tempDir);
            var jwtService = new PortalJwtService(config, CreateHostEnvironment());
            var redis = new InMemoryRedisService();
            var protector = CreateSecretProtector(true);
            var userRepo = new ClientUserRepository(db);
            var providerRepo = new ClientIdentityProviderRepository(db);
            var sessionRepo = new ClientUserSessionRepository(db);
            var auditRepo = new RecordingAuthAuditLogRepository();

            var clientId = Guid.NewGuid();
            db.Clients.Add(new Client { Id = clientId, Name = "Acme", PortalSlug = "acme", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.ClientConfigurations.Add(new ClientConfiguration { Id = Guid.NewGuid(), ClientId = clientId, ClientPortalEnabled = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();

            var providerCfg = new ClientIdentityProviderConfigDto { ClientId = "cid", Authority = "https://idp.acme.test" };
            var provider = await providerRepo.CreateAsync(new ClientIdentityProvider
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                ProviderType = "oidc",
                DisplayName = "Acme OIDC",
                IsEnabled = true,
                JitProvisioningEnabled = true,
                AllowedEmailDomainsJson = "[\"acme.test\"]",
                Issuer = "https://idp.acme.test",
                EncryptedConfiguration = protector.Protect(JsonSerializer.Serialize(providerCfg))
            });

            var existingUser = await userRepo.CreateAsync(new ClientUser
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                Email = "old.alice@acme.test",
                NormalizedEmail = "old.alice@acme.test",
                FullName = "Alice",
                IsActive = true
            });
            await userRepo.AddExternalIdentityAsync(new ClientUserExternalIdentity
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                ClientUserId = existingUser.Id,
                ProviderId = provider.Id,
                Issuer = "https://idp.acme.test",
                ExternalSubject = "sub-alice",
                ExternalEmail = "old.alice@acme.test"
            });

            var otherUser = await userRepo.CreateAsync(new ClientUser
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                Email = "taken@acme.test",
                NormalizedEmail = "taken@acme.test",
                FullName = "Bob",
                IsActive = true
            });

            var stubOidc = new StubOidcProtocolService();
            var svc = new ClientPortalAuthService(
                db,
                providerRepo,
                userRepo,
                sessionRepo,
                jwtService,
                stubOidc,
                new NoopSamlService(),
                protector,
                CreateConfigurationResolver(db, redis, protector),
                redis,
                auditRepo,
                Options.Create(DefaultPortalOptions()),
                Options.Create(DefaultPortalJwtOptions()),
                CreateHostEnvironment(),
                NullLogger<ClientPortalAuthService>.Instance);

            // 1) Email changed to unused address -> updates ClientUser.Email
            stubOidc.NextClaims = new OidcResolvedUserClaims("sub-alice", "new.alice@acme.test", true, "Alice Renamed", null, "https://idp.acme.test", "{}");
            var start1 = await svc.StartWebSsoAsync(new PortalSsoStartRequestDto(provider.Id, "https://portal.example.com"), "portal.example.com");
            var state1 = HttpUtility.ParseQueryString(new Uri(start1.Value!.AuthorizeUrl!).Query)["state"]!;
            var cb1 = await svc.HandleOidcCallbackAsync("code1", state1, null, null, "127.0.0.1", "test");
            Assert.That(cb1.Success, Is.True);

            var updated = await userRepo.GetByIdAsync(existingUser.Id);
            Assert.That(updated!.Email, Is.EqualTo("new.alice@acme.test"));
            Assert.That(updated.NormalizedEmail, Is.EqualTo("new.alice@acme.test"));

            // 2) Email collides with another ClientUser -> preserves current email, login still succeeds
            stubOidc.NextClaims = new OidcResolvedUserClaims("sub-alice", otherUser.Email, true, "Alice Renamed", null, "https://idp.acme.test", "{}");
            var start2 = await svc.StartWebSsoAsync(new PortalSsoStartRequestDto(provider.Id, "https://portal.example.com"), "portal.example.com");
            var state2 = HttpUtility.ParseQueryString(new Uri(start2.Value!.AuthorizeUrl!).Query)["state"]!;
            var cb2 = await svc.HandleOidcCallbackAsync("code2", state2, null, null, "127.0.0.1", "test");
            Assert.That(cb2.Success, Is.True);

            var afterCollision = await userRepo.GetByIdAsync(existingUser.Id);
            Assert.That(afterCollision!.Email, Is.EqualTo("new.alice@acme.test"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public void SsoMetadataHttpClient_ResolvesViaAddHttpClient_WithoutAmbiguousConstructor()
    {
        var services = new ServiceCollection();
        services.AddHttpClient<ISsoMetadataHttpClient, SsoMetadataHttpClient>(client =>
        {
            client.Timeout = SsoMetadataHttpClient.RequestTimeout;
        });

        using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<ISsoMetadataHttpClient>();
        Assert.That(client, Is.Not.Null);
    }

    private sealed record PortalEventRecord(Guid ClientId, Guid ClientUserId, string Channel, string EventType, object Data);

    private sealed class RecordingAgentMessaging : IAgentMessaging
    {
        public List<PortalEventRecord> PortalEvents { get; } = [];
        public bool IsConnected => true;

        public Task SendCommandAsync(Guid agentId, Guid commandId, string commandType, string payload) => Task.CompletedTask;
        public Task PublishSiteFanoutCommandAsync(Guid clientId, Guid siteId, CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishClientFanoutCommandAsync(Guid clientId, CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishGlobalFanoutCommandAsync(CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishDashboardEventAsync(DashboardEventMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSyncPingAsync(Guid agentId, SyncInvalidationPingMessage ping, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSyncPingAsync(Guid agentId, SyncInvalidationPingMessage ping, Guid overrideClientId, Guid overrideSiteId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendCommandToSubjectAsync(Guid clientId, Guid siteId, Guid agentId, Guid commandId, string commandType, string payload) => Task.CompletedTask;
        public Task PublishRemoteDebugControlAsync(Guid clientId, Guid siteId, Guid agentId, string payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSupportChatServerAsync(Guid clientId, Guid siteId, Guid agentId, TicketChatEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SubscribeToAgentMessagesAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task PublishPortalUserEventAsync(Guid clientId, Guid clientUserId, string channel, string eventType, object data, CancellationToken cancellationToken = default)
        {
            PortalEvents.Add(new PortalEventRecord(clientId, clientUserId, channel, eventType, data));
            return Task.CompletedTask;
        }
    }

    private sealed class StubOidcProtocolService : IOidcProtocolService
    {
        public OidcResolvedUserClaims NextClaims { get; set; } = null!;

        public Task<OidcAuthorizationRequestResult> BuildAuthorizationRequestAsync(
            ClientIdentityProvider provider, ClientIdentityProviderConfigDto config,
            string state, string nonce, string codeChallenge, string redirectUri,
            string? loginHint = null, string? prompt = null, CancellationToken ct = default)
            => Task.FromResult(new OidcAuthorizationRequestResult($"https://idp.acme.test/auth?state={Uri.EscapeDataString(state)}"));

        public Task<OidcResolvedUserClaims> ExchangeCodeAndValidateIdTokenAsync(
            ClientIdentityProvider provider, ClientIdentityProviderConfigDto config,
            string code, string codeVerifier, string expectedNonce, string redirectUri,
            CancellationToken ct = default)
            => Task.FromResult(NextClaims);
    }

    private sealed class NoopSamlService : ISaml2ProtocolService
    {
        public SamlAuthnRequestPayload CreateAuthnRequest(ClientIdentityProvider provider, ClientIdentityProviderConfigDto config, string relayState, string? loginHint = null)
            => throw new NotImplementedException();

        public Task<Saml2ResolvedAssertion> ValidateSamlResponseAsync(ClientIdentityProvider provider, ClientIdentityProviderConfigDto config, string samlResponseBase64, string? expectedInResponseTo, CancellationToken ct = default)
            => throw new NotImplementedException();
    }
}
