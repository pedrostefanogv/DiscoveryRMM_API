using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using Discovery.Api.Controllers;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Commands;
using Discovery.Core.Cqrs.Tickets.Chat.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Cqrs.Tickets.Chat;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Discovery.Infrastructure.Services.Sso;
using Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.Jwt;
using NATS.Jwt.Models;
using NATS.NKeys;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class SecurityAuditRegressionTests
{
    private const string IdpEntityId = "https://idp.example.com/saml";
    private const string CanonicalApiBase = "https://api.example.com";
    private const string ExpectedAcsUrl = CanonicalApiBase + "/api/v1/portal-auth/saml/acs";

    [Test]
    public async Task SupportChat_TechnicianStartedTicketChat_IsolatesClientUserOnSharedPc()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "SharedCorp", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "SharedSite", IsActive = true };
        var agent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "KIOSK-01", Status = AgentStatus.Online };
        var state = new WorkflowState { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Open", IsInitial = true };

        var userA = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            Email = "usera@corp.test",
            NormalizedEmail = "usera@corp.test",
            FullName = "User A",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var userB = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            Email = "userb@corp.test",
            NormalizedEmail = "userb@corp.test",
            FullName = "User B",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var ticketOfA = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            SiteId = site.Id,
            AgentId = agent.Id,
            RequesterClientUserId = userA.Id,
            RequesterAuthMethod = "oidc",
            WorkflowStateId = state.Id,
            Title = "Confidential HR issue for User A",
            Description = "Private ticket",
            Priority = TicketPriority.High,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var techUser = new User
        {
            Id = Guid.NewGuid(),
            Login = "tech1",
            FullName = "Tech One",
            Email = "tech1@msp.test",
            PasswordHash = "x",
            IsActive = true
        };

        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.WorkflowStates.Add(state);
        db.ClientUsers.AddRange(userA, userB);
        db.Tickets.Add(ticketOfA);
        db.Users.Add(techUser);
        await db.SaveChangesAsync();

        var chatRepo = new TicketChatRepository(db);
        var startHandler = new StartTicketChatSessionCommandHandler(
            chatRepo,
            new TicketChatParticipantRepository(db),
            new TicketQueryService(db),
            new AgentRepository(db),
            NoopProxy<IAgentCommandDispatcher>.Create(),
            NoopProxy<ITicketChatEnvelopePublisher>.Create(),
            NoopProxy<IActivityLogService>.Create(),
            NoopProxy<IChatUserNameResolver>.Create(),
            Options.Create(new TicketChatOptions()),
            NullLogger<StartTicketChatSessionCommandHandler>.Instance);

        var started = await startHandler.Handle(
            new StartTicketChatSessionCommand(ticketOfA.Id, techUser.Id, "Tech One"),
            CancellationToken.None);
        Assert.That(started.IsSuccess, Is.True);
        var sessionId = started.Value!.Id;

        // 1. User B on the same shared PC must NOT see User A's ticket chat in GetAgentActiveChatQuery
        var activeForB = await new GetAgentActiveChatQueryHandler(chatRepo)
            .Handle(new GetAgentActiveChatQuery(agent.Id, userB.Id), CancellationToken.None);
        Assert.That(activeForB.Value!.HasSession, Is.False,
            "User B on a shared PC must not see a ticket chat session belonging to User A's ticket.");

        // 2. User B must NOT be able to accept/hijack User A's ticket chat invite
        var respondHandler = new RespondTicketChatInviteCommandHandler(
            chatRepo,
            NoopProxy<ITicketChatEnvelopePublisher>.Create(),
            NoopProxy<IActivityLogService>.Create(),
            NullLogger<RespondTicketChatInviteCommandHandler>.Instance);

        var hijackAttempt = await respondHandler.Handle(
            new RespondTicketChatInviteCommand(sessionId, agent.Id, Accepted: true, Reason: null, ClientUserId: userB.Id),
            CancellationToken.None);
        Assert.That(hijackAttempt.IsFailure, Is.True,
            "User B must not be allowed to accept or claim User A's ticket chat session.");

        // 3. User B must receive 404 NotFound when accessing messages on User A's ticket chat session
        var chatCtrl = new AgentSupportChatController(
            new DispatchMediator((req, ct) => req switch
            {
                GetTicketChatSessionQuery sq => new GetTicketChatSessionQueryHandler(chatRepo).Handle(sq, ct).AsTask().ContinueWith(t => (object)t.Result, ct),
                _ => throw new NotSupportedException(req.GetType().Name)
            }),
            new TicketQueryService(db),
            chatRepo,
            NoopProxy<IAttachmentService>.Create(),
            NoopProxy<IAttachmentRepository>.Create(),
            NoopProxy<ITicketChatEnvelopePublisher>.Create(),
            NullLogger<AgentSupportChatController>.Instance);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Items["AgentId"] = agent.Id;
        httpCtx.Items["ClientUserId"] = userB.Id;
        chatCtrl.ControllerContext = new ControllerContext { HttpContext = httpCtx };

        var messagesRes = await chatCtrl.GetMessages(sessionId, 0, 50, CancellationToken.None);
        Assert.That(messagesRes, Is.TypeOf<NotFoundResult>(),
            "User B must not be able to read messages from User A's ticket chat session.");
    }

    [Test]
    public async Task NatsAuthCallout_DeactivatedOrRevokedClientUser_IsRejected()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"nats-revoke-audit-{Guid.NewGuid():N}");
        var (jwtCfg, _, _) = CreateSharedRsaConfig(tempDir);
        try
        {
            await using var db = CreateDb();
            var env = CreateHostEnvironment("Development");
            var techJwtService = new JwtService(jwtCfg, env);
            var portalJwtService = new PortalJwtService(jwtCfg, env);
            var accountSeed = KeyPair.CreatePair(PrefixByte.Account).GetSeed();

            var client = new Client { Id = Guid.NewGuid(), Name = "Acme", IsActive = true };
            var user = new ClientUser
            {
                Id = Guid.NewGuid(),
                ClientId = client.Id,
                Email = "revoked@acme.test",
                NormalizedEmail = "revoked@acme.test",
                FullName = "Revoked User",
                IsActive = false,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var session = new ClientUserSession
            {
                Id = Guid.NewGuid(),
                ClientUserId = user.Id,
                ClientId = client.Id,
                AuthMethod = "oidc",
                RefreshTokenHash = "r-revoked",
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(7),
                RevokedAt = DateTime.UtcNow
            };

            var token = portalJwtService.GeneratePortalAccessToken(user, session);
            session.AccessTokenHash = portalJwtService.ComputeTokenHash(token);

            db.Clients.Add(client);
            db.ClientUsers.Add(user);
            db.ClientUserSessions.Add(session);
            await db.SaveChangesAsync();

            var services = new ServiceCollection();
            services.AddSingleton<IClientUserRepository>(new ClientUserRepository(db));
            services.AddSingleton<IClientUserSessionRepository>(new ClientUserSessionRepository(db));
            services.AddSingleton<IPortalJwtService>(portalJwtService);
            await using var sp = services.BuildServiceProvider();

            var credsCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Nats:AccountSeed"] = accountSeed })
                .Build();
            var credsService = new NatsCredentialsService(
                NoopProxy<IAgentRepository>.Create(),
                NoopProxy<ISiteRepository>.Create(),
                new StubNatsConfigService(),
                credsCfg,
                NullLogger<NatsCredentialsService>.Instance);

            var calloutService = new NatsAuthCalloutBackgroundService(
                natsConnection: null!,
                configuration: credsCfg,
                scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
                reloadSignal: null!,
                logger: NullLogger<NatsAuthCalloutBackgroundService>.Instance);

            var handleMethod = typeof(NatsAuthCalloutBackgroundService)
                .GetMethod("HandleAuthRequestAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

            var authReqJwt = BuildSignedNatsAuthRequest(token);
            var invokeArgs = BuildHandleAuthArgs(
                handleMethod,
                authReqJwt,
                techJwtService,
                credsService,
                portalJwtService,
                sp);

            var respJwt = await (Task<string>)handleMethod.Invoke(calloutService, invokeArgs)!;
            var natsResp = DecodeJwtPayload(respJwt).GetProperty("nats");
            var hasJwt = natsResp.TryGetProperty("jwt", out var jwtProp)
                && jwtProp.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(jwtProp.GetString());

            Assert.Multiple(() =>
            {
                Assert.That(hasJwt, Is.False,
                    "NATS auth callout must NOT issue a NATS JWT for a revoked session or deactivated ClientUser.");
                Assert.That(natsResp.TryGetProperty("error", out var errProp) && !string.IsNullOrWhiteSpace(errProp.GetString()), Is.True);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task Saml2_ExpiredSubjectConfirmationDataNotOnOrAfter_IsRejectedEvenIfConditionsValid()
    {
        using var rsa = RSA.Create(2048);
        using var cert = CreateSelfSignedCert(rsa);
        var (provider, config, service) = CreateSamlTestSetup(cert);
        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";

        var xml = BuildSignedSamlXml(
            rsa,
            cert,
            assertionId: "_assert_scd_exp",
            responseInResponseTo: "_req_scd",
            scdInResponseTo: "_req_scd",
            recipientOnScd: ExpectedAcsUrl,
            destinationOnResponse: ExpectedAcsUrl,
            nameIdXml: "alice@acme.test",
            audience: spEntityId,
            conditionsNotBefore: DateTime.UtcNow.AddMinutes(-10),
            conditionsNotOnOrAfter: DateTime.UtcNow.AddHours(2),
            scdNotOnOrAfter: DateTime.UtcNow.AddMinutes(-10));

        var ex = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, ToB64(xml), "_req_scd"));
        Assert.That(ex!.Code, Is.EqualTo("saml_expired"));
    }

    [Test]
    public async Task Saml2_UnsignedResponseInResponseTo_CannotBypassValidationWhenAssertionLacksInResponseTo()
    {
        using var rsa = RSA.Create(2048);
        using var cert = CreateSelfSignedCert(rsa);
        var (provider, config, service) = CreateSamlTestSetup(cert, allowIdpInitiated: false);
        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";

        // Signed assertion has NO SubjectConfirmationData/@InResponseTo and NO @Recipient;
        // attacker wraps it in an UNSIGNED <Response> carrying victim's InResponseTo & Destination.
        var xml = BuildSignedSamlXml(
            rsa,
            cert,
            assertionId: "_assert_unsigned_wrap",
            responseInResponseTo: "_victim_tx_req",
            scdInResponseTo: null,
            recipientOnScd: null,
            destinationOnResponse: ExpectedAcsUrl,
            nameIdXml: "alice@acme.test",
            audience: spEntityId,
            conditionsNotBefore: DateTime.UtcNow.AddMinutes(-1),
            conditionsNotOnOrAfter: DateTime.UtcNow.AddMinutes(5),
            scdNotOnOrAfter: DateTime.UtcNow.AddMinutes(5));

        var ex = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, ToB64(xml), "_victim_tx_req"));
        Assert.That(ex!.Code, Is.AnyOf("saml_in_response_to_mismatch", "saml_recipient_mismatch"));
    }

    [Test]
    public async Task Saml2_XmlCommentInsideNameIdOrEmailAttribute_IsRejected()
    {
        using var rsa = RSA.Create(2048);
        using var cert = CreateSelfSignedCert(rsa);
        var (provider, config, service) = CreateSamlTestSetup(cert);
        var spEntityId = $"{CanonicalApiBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";

        // Valid XMLDSig signature (ExcC14N strips comments), but NameID/AttributeValue splits text via comment (CVE-2017-11427 pattern)
        var xml = BuildSignedSamlXml(
            rsa,
            cert,
            assertionId: "_assert_comment_split",
            responseInResponseTo: "_req_comment",
            scdInResponseTo: "_req_comment",
            recipientOnScd: ExpectedAcsUrl,
            destinationOnResponse: ExpectedAcsUrl,
            nameIdXml: "admin@acme.test<!--.attacker.com-->",
            audience: spEntityId,
            conditionsNotBefore: DateTime.UtcNow.AddMinutes(-1),
            conditionsNotOnOrAfter: DateTime.UtcNow.AddMinutes(5),
            scdNotOnOrAfter: DateTime.UtcNow.AddMinutes(5));

        var ex = await Assert.ThrowsAsync<SamlSecurityException>(() =>
            service.ValidateSamlResponseAsync(provider, config, ToB64(xml), "_req_comment"));
        Assert.That(ex!.Code, Is.EqualTo("saml_xml_rejected"));
    }

    [Test]
    public async Task RefreshWebAsync_AdAgentAssertedGraceCache_StillRejectedWith403()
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
            AdAgentAssertionEnabled = true,
            AdAllowedDomains = JsonSerializer.Serialize(new[] { "corp.local" }),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.ClientConfigurations.Add(cfg);
        await db.SaveChangesAsync();

        var redis = new InMemoryRedisService();
        var protector = CreateSecretProtector(true);
        var tempDir = Path.Combine(Path.GetTempPath(), $"refresh-grace-{Guid.NewGuid():N}");
        var (jwtCfg, _, _) = CreateSharedRsaConfig(tempDir);
        try
        {
            var portalJwt = new PortalJwtService(jwtCfg, CreateHostEnvironment("Development"));
            var service = new ClientPortalAuthService(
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
                new RecordingAuthAuditLogRepository(db),
                Options.Create(DefaultPortalOptions()),
                Options.Create(DefaultPortalJwtOptions()),
                CreateHostEnvironment("Development"),
                NullLogger<ClientPortalAuthService>.Instance);

            var assertRes = await service.AssertAdUserAsync(agent.Id,
                new AgentAdAssertRequestDto("S-1-5-21-100-200-300-1001", "jdoe@corp.local", "corp.local", "John Doe"),
                "10.0.0.1", "agent");
            Assert.That(assertRes.IsSuccess, Is.True);
            var originalRefresh = assertRes.Value!.RefreshToken;

            // Agent refreshes -> populates portal:refresh:grace:{hash(originalRefresh)}
            var agentRefresh = await service.RefreshAgentAsync(agent.Id, originalRefresh, "10.0.0.1", "agent");
            Assert.That(agentRefresh.IsSuccess, Is.True);

            // Replaying originalRefresh against Web /refresh within 30s grace window MUST still return 403
            var webRefresh = await service.RefreshWebAsync(originalRefresh, "10.0.0.2", "browser");
            Assert.Multiple(() =>
            {
                Assert.That(webRefresh.IsSuccess, Is.False);
                Assert.That(webRefresh.StatusCode, Is.EqualTo(403));
                Assert.That(webRefresh.ErrorCode, Is.EqualTo("portal_web_refresh_forbidden"));
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task AssertAdUserAsync_UpnDomainOutsideAllowlist_IsRejected()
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
            AdAgentAssertionEnabled = true,
            AdAllowedDomains = JsonSerializer.Serialize(new[] { "CORP" }),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.ClientConfigurations.Add(cfg);
        await db.SaveChangesAsync();

        var redis = new InMemoryRedisService();
        var protector = CreateSecretProtector(true);
        var tempDir = Path.Combine(Path.GetTempPath(), $"ad-upn-domain-{Guid.NewGuid():N}");
        var (jwtCfg, _, _) = CreateSharedRsaConfig(tempDir);
        try
        {
            var service = new ClientPortalAuthService(
                db,
                new ClientIdentityProviderRepository(db),
                new ClientUserRepository(db),
                new ClientUserSessionRepository(db),
                new PortalJwtService(jwtCfg, CreateHostEnvironment("Development")),
                NoopProxy<IOidcProtocolService>.Create(),
                NoopProxy<ISaml2ProtocolService>.Create(),
                protector,
                CreateConfigurationResolver(db, redis, protector),
                redis,
                new RecordingAuthAuditLogRepository(db),
                Options.Create(DefaultPortalOptions()),
                Options.Create(DefaultPortalJwtOptions()),
                CreateHostEnvironment("Development"),
                NullLogger<ClientPortalAuthService>.Instance);

            var res = await service.AssertAdUserAsync(
                agent.Id,
                new AgentAdAssertRequestDto("S-1-5-21-100-200-300-1001", "victim@evil-external.com", "CORP", "Victim"),
                "10.0.0.1",
                "agent");

            Assert.Multiple(() =>
            {
                Assert.That(res.IsSuccess, Is.False);
                Assert.That(res.StatusCode, Is.EqualTo(403));
                Assert.That(res.ErrorCode, Is.EqualTo("ad_domain_not_allowed"));
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static object?[] BuildHandleAuthArgs(
        MethodInfo method,
        string requestJwt,
        IJwtService techJwtService,
        INatsCredentialsService credsService,
        IPortalJwtService portalJwtService,
        IServiceProvider sp)
    {
        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            if (p.ParameterType == typeof(string)) args[i] = requestJwt;
            else if (p.ParameterType == typeof(IAgentAuthService)) args[i] = NoopProxy<IAgentAuthService>.Create();
            else if (p.ParameterType == typeof(IJwtService)) args[i] = techJwtService;
            else if (p.ParameterType == typeof(IPermissionService)) args[i] = NoopProxy<IPermissionService>.Create();
            else if (p.ParameterType == typeof(INatsCredentialsService)) args[i] = credsService;
            else if (p.ParameterType == typeof(IConfigurationService)) args[i] = new StubNatsConfigService();
            else if (p.ParameterType == typeof(IPortalJwtService)) args[i] = portalJwtService;
            else if (p.ParameterType == typeof(CancellationToken)) args[i] = CancellationToken.None;
            else if (sp.GetService(p.ParameterType) is { } svc) args[i] = svc;
            else if (p.HasDefaultValue) args[i] = p.DefaultValue;
            else args[i] = null;
        }
        return args;
    }

    private static X509Certificate2 CreateSelfSignedCert(RSA rsa)
    {
        var req = new CertificateRequest("CN=TestSamlIdp", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static (ClientIdentityProvider Provider, ClientIdentityProviderConfigDto Config, Saml2ProtocolService Service) CreateSamlTestSetup(
        X509Certificate2 cert,
        bool allowIdpInitiated = false)
    {
        var provider = new ClientIdentityProvider
        {
            Id = Guid.NewGuid(),
            ClientId = Guid.NewGuid(),
            ProviderType = "saml2",
            DisplayName = "Test SAML",
            IsEnabled = true,
            IsDefault = true,
            AllowIdpInitiatedSaml = allowIdpInitiated,
            JitProvisioningEnabled = true,
            Issuer = IdpEntityId
        };
        var config = new ClientIdentityProviderConfigDto
        {
            SamlEntityId = IdpEntityId,
            SamlSsoUrl = "https://idp.example.com/saml/sso",
            SamlSigningCertificatesPem = [cert.ExportCertificatePem()]
        };
        var service = new Saml2ProtocolService(new InMemoryRedisService(), Options.Create(DefaultPortalOptions()));
        return (provider, config, service);
    }

    private static string BuildSignedSamlXml(
        RSA rsa,
        X509Certificate2 cert,
        string assertionId,
        string? responseInResponseTo,
        string? scdInResponseTo,
        string? recipientOnScd,
        string? destinationOnResponse,
        string nameIdXml,
        string audience,
        DateTime conditionsNotBefore,
        DateTime conditionsNotOnOrAfter,
        DateTime? scdNotOnOrAfter)
    {
        var nb = conditionsNotBefore.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        var condNoa = conditionsNotOnOrAfter.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        var respDestAttr = string.IsNullOrWhiteSpace(destinationOnResponse) ? string.Empty : $" Destination=\"{destinationOnResponse}\"";
        var respIrtAttr = string.IsNullOrWhiteSpace(responseInResponseTo) ? string.Empty : $" InResponseTo=\"{responseInResponseTo}\"";
        var scdRecAttr = string.IsNullOrWhiteSpace(recipientOnScd) ? string.Empty : $" Recipient=\"{recipientOnScd}\"";
        var scdIrtAttr = string.IsNullOrWhiteSpace(scdInResponseTo) ? string.Empty : $" InResponseTo=\"{scdInResponseTo}\"";
        var scdNoaAttr = scdNotOnOrAfter.HasValue ? $" NotOnOrAfter=\"{scdNotOnOrAfter.Value.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}\"" : string.Empty;

        var xml = $"""
            <samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="_resp_{Guid.NewGuid():N}" Version="2.0" IssueInstant="{nb}"{respDestAttr}{respIrtAttr}>
              <saml:Issuer>{IdpEntityId}</saml:Issuer>
              <samlp:Status>
                <samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success" />
              </samlp:Status>
              <saml:Assertion ID="{assertionId}" Version="2.0" IssueInstant="{nb}">
                <saml:Issuer>{IdpEntityId}</saml:Issuer>
                <saml:Subject>
                  <saml:NameID Format="urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress">{nameIdXml}</saml:NameID>
                  <saml:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer">
                    <saml:SubjectConfirmationData{scdNoaAttr}{scdRecAttr}{scdIrtAttr} />
                  </saml:SubjectConfirmation>
                </saml:Subject>
                <saml:Conditions NotBefore="{nb}" NotOnOrAfter="{condNoa}">
                  <saml:AudienceRestriction>
                    <saml:Audience>{audience}</saml:Audience>
                  </saml:AudienceRestriction>
                </saml:Conditions>
                <saml:AttributeStatement>
                  <saml:Attribute Name="email"><saml:AttributeValue>{nameIdXml}</saml:AttributeValue></saml:Attribute>
                </saml:AttributeStatement>
              </saml:Assertion>
            </samlp:Response>
            """;

        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);

        var assertion = (XmlElement)doc.GetElementsByTagName("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;
        var signedXml = new SignedXml(doc) { SigningKey = rsa };
        signedXml.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;

        var reference = new Reference($"#{assertionId}");
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signedXml.AddReference(reference);

        var keyInfo = new KeyInfo();
        keyInfo.AddClause(new KeyInfoX509Data(cert));
        signedXml.KeyInfo = keyInfo;

        signedXml.ComputeSignature();
        var sigElement = signedXml.GetXml();
        var issuerNode = assertion.GetElementsByTagName("Issuer", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;
        assertion.InsertAfter(doc.ImportNode(sigElement, true), issuerNode);

        return doc.OuterXml;
    }

    private static string ToB64(string xml) => Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));

    private static string BuildSignedNatsAuthRequest(string connectToken)
    {
        using var serverKeyPair = KeyPair.CreatePair(PrefixByte.Server);
        using var userKeyPair = KeyPair.CreatePair(PrefixByte.User);
        var serverPub = serverKeyPair.GetPublicKey();
        var userNkey = userKeyPair.GetPublicKey();

        var claims = NatsJwt.NewAuthorizationRequestClaims(userNkey);
        claims.Issuer = serverPub;
        claims.Audience = "$G";
        claims.AuthorizationRequest.NatsServer = new NatsServerId { Id = serverPub, Name = "nats-test" };
        claims.AuthorizationRequest.UserNKey = userNkey;
        claims.AuthorizationRequest.NatsConnectOptions = new NatsConnectOptions { Token = connectToken };
        return NatsJwt.EncodeAuthorizationRequestClaims(claims, serverKeyPair);
    }

    private static JsonElement DecodeJwtPayload(string jwt)
    {
        var part = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        switch (part.Length % 4)
        {
            case 2: part += "=="; break;
            case 3: part += "="; break;
        }
        var bytes = Convert.FromBase64String(part);
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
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

    private sealed class StubNatsConfigService : IConfigurationService
    {
        public Task<ServerConfiguration> GetServerConfigAsync() => Task.FromResult(new ServerConfiguration
        {
            NatsAuthEnabled = true,
            NatsAgentJwtTtlMinutes = 60,
            NatsUserJwtTtlMinutes = 60
        });

        public Task<ServerConfiguration> PatchServerAsync(Dictionary<string, object> updates, string? updatedBy = null) => throw new NotSupportedException();
        public Task<ServerConfiguration> ResetServerAsync(string? resetBy = null) => throw new NotSupportedException();
        public Task<ClientConfiguration?> GetClientConfigAsync(Guid clientId) => throw new NotSupportedException();
        public Task<ClientConfiguration> CreateClientConfigAsync(Guid clientId, ClientConfiguration config, string? createdBy = null) => throw new NotSupportedException();
        public Task<ClientConfiguration> UpdateClientAsync(Guid clientId, ClientConfiguration config, string? updatedBy = null) => throw new NotSupportedException();
        public Task<ClientConfiguration> PatchClientAsync(Guid clientId, Dictionary<string, object> updates, string? updatedBy = null) => throw new NotSupportedException();
        public Task DeleteClientConfigAsync(Guid clientId, string? deletedBy = null) => throw new NotSupportedException();
        public Task ResetClientPropertyAsync(Guid clientId, string propertyName, string? resetBy = null) => throw new NotSupportedException();
        public Task<SiteConfiguration?> GetSiteConfigAsync(Guid siteId) => throw new NotSupportedException();
        public Task<SiteConfiguration> CreateSiteConfigAsync(Guid siteId, SiteConfiguration config, string? createdBy = null) => throw new NotSupportedException();
        public Task<SiteConfiguration> UpdateSiteAsync(Guid siteId, SiteConfiguration config, string? updatedBy = null) => throw new NotSupportedException();
        public Task<SiteConfiguration> PatchSiteAsync(Guid siteId, Dictionary<string, object> updates, string? updatedBy = null) => throw new NotSupportedException();
        public Task DeleteSiteConfigAsync(Guid siteId, string? deletedBy = null) => throw new NotSupportedException();
        public Task ResetSitePropertyAsync(Guid siteId, string propertyName, string? resetBy = null) => throw new NotSupportedException();
        public Task<(bool IsValid, string[] Errors)> ValidateAsync(object config) => throw new NotSupportedException();
        public Task<(bool IsValid, string[] Errors)> ValidateJsonAsync(string objectType, string json) => throw new NotSupportedException();
    }
}
