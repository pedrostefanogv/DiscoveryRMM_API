using System.Net;
using System.Text.Json;
using Discovery.Api.Controllers;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class ClientSsoAdminTests
{
    [Test]
    public async Task SsoProviders_CreateListUpdate_EncryptsSecretAndNeverExposesPlaintext()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme Corp", IsActive = true };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        var auditRepo = new RecordingAuthAuditLogRepository(db);
        var protector = CreateSecretProtector(enabled: true);
        var controller = BuildProvidersController(db, protector, auditRepo, envName: "Production");

        const string plaintextSecret = "super-secret-oidc-value-9911";
        var createResult = await controller.Create(client.Id, new UpsertClientSsoProviderRequestDto(
            ProviderType: "oidc",
            DisplayName: "Okta Prod",
            IsEnabled: true,
            IsDefault: true,
            AllowedEmailDomains: ["acme.test"],
            Issuer: "https://okta.acme.test",
            Configuration: new ClientIdentityProviderConfigDto
            {
                Authority = "https://okta.acme.test",
                ClientId = "okta-client-123",
                ClientSecret = plaintextSecret
            }));

        var created = createResult as CreatedAtActionResult;
        Assert.That(created, Is.Not.Null);
        var createdDto = created!.Value as ClientSsoProviderDto;
        Assert.That(createdDto, Is.Not.Null);

        // Stored entity must be AES-GCM encrypted and not contain plaintext secret
        var persisted = await db.ClientIdentityProviders.AsNoTracking().SingleAsync(p => p.Id == createdDto!.Id);
        Assert.Multiple(() =>
        {
            Assert.That(persisted.EncryptedConfiguration, Does.StartWith("enc:v1:"));
            Assert.That(persisted.EncryptedConfiguration, Does.Not.Contain(plaintextSecret));
            Assert.That(createdDto!.Configuration.HasClientSecret, Is.True);
            Assert.That(createdDto.Configuration.ClientSecretMasked, Is.EqualTo("********"));
        });

        // Simulate distinct HTTP request scope
        db.ChangeTracker.Clear();

        // GET List must never leak plaintext secret
        var listResult = await controller.List(client.Id) as OkObjectResult;
        Assert.That(listResult, Is.Not.Null);
        var listDtos = (listResult!.Value as IEnumerable<ClientSsoProviderDto>)!.ToList();
        Assert.Multiple(() =>
        {
            Assert.That(listDtos, Has.Count.EqualTo(1));
            Assert.That(listDtos[0].Configuration.HasClientSecret, Is.True);
            Assert.That(listDtos[0].Configuration.ClientSecretMasked, Is.EqualTo("********"));
        });

        // PUT Update omitting secret preserves existing encrypted secret and still masks output
        var updateResult = await controller.Update(client.Id, createdDto.Id, new UpsertClientSsoProviderRequestDto(
            ProviderType: "oidc",
            DisplayName: "Okta Updated",
            IsEnabled: true,
            IsDefault: true,
            AllowedEmailDomains: ["acme.test"],
            Issuer: "https://okta.acme.test",
            Configuration: new ClientIdentityProviderConfigDto
            {
                Authority = "https://okta.acme.test",
                ClientId = "okta-client-123",
                ClientSecret = "********"
            })) as OkObjectResult;

        Assert.That(updateResult, Is.Not.Null);
        var updatedDto = updateResult!.Value as ClientSsoProviderDto;
        var persistedAfterUpdate = await db.ClientIdentityProviders.AsNoTracking().SingleAsync(p => p.Id == createdDto.Id);
        var unprotectedJson = protector.UnprotectOrSelf(persistedAfterUpdate.EncryptedConfiguration);

        Assert.Multiple(() =>
        {
            Assert.That(updatedDto!.DisplayName, Is.EqualTo("Okta Updated"));
            Assert.That(updatedDto.Configuration.HasClientSecret, Is.True);
            Assert.That(updatedDto.Configuration.ClientSecretMasked, Is.EqualTo("********"));
            Assert.That(unprotectedJson, Does.Contain(plaintextSecret),
                "Updating provider with masked/omitted secret must preserve existing secret.");
            Assert.That(auditRepo.Entries.Select(e => e.EventType),
                Is.EquivalentTo(new[] { "portal.sso_provider.created", "portal.sso_provider.updated" }));
            Assert.That(auditRepo.Entries.All(e => e.ClientId == client.Id && e.EventType.Length <= 50), Is.True);
        });
    }

    [Test]
    public async Task SsoProviders_ProductionWithDisabledSecretProtector_FailsClosedWith503()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme Prod", IsActive = true };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        var disabledProtector = CreateSecretProtector(enabled: false);
        var controller = BuildProvidersController(db, disabledProtector, new RecordingAuthAuditLogRepository(db), envName: "Production");

        var result = await controller.Create(client.Id, new UpsertClientSsoProviderRequestDto(
            ProviderType: "oidc",
            DisplayName: "FailClosed",
            Configuration: new ClientIdentityProviderConfigDto { ClientId = "cid", ClientSecret = "sec" })) as ObjectResult;

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.StatusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable));
    }

    [Test]
    public async Task ClientUsers_DeactivatingUser_ImmediatelyRevokesActiveSessions_AndAuditsWithoutUserId()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Tenant A", IsActive = true };
        var techAdminId = Guid.NewGuid();
        var clientUser = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            Email = "bob@acme.test",
            NormalizedEmail = "bob@acme.test",
            FullName = "Bob EndUser",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var otherUser = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            Email = "carol@acme.test",
            NormalizedEmail = "carol@acme.test",
            FullName = "Carol EndUser",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var activeSession1 = new ClientUserSession
        {
            Id = Guid.NewGuid(),
            ClientUserId = clientUser.Id,
            ClientId = client.Id,
            AuthMethod = "oidc",
            AccessTokenHash = "ah1",
            RefreshTokenHash = "rh1",
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        var activeSession2 = new ClientUserSession
        {
            Id = Guid.NewGuid(),
            ClientUserId = clientUser.Id,
            ClientId = client.Id,
            AuthMethod = "saml2",
            AccessTokenHash = "ah2",
            RefreshTokenHash = "rh2",
            CreatedAt = DateTime.UtcNow.AddMinutes(-2),
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        var otherSession = new ClientUserSession
        {
            Id = Guid.NewGuid(),
            ClientUserId = otherUser.Id,
            ClientId = client.Id,
            AuthMethod = "oidc",
            AccessTokenHash = "ah3",
            RefreshTokenHash = "rh3",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };

        db.Clients.Add(client);
        db.ClientUsers.AddRange(clientUser, otherUser);
        db.ClientUserSessions.AddRange(activeSession1, activeSession2, otherSession);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var auditRepo = new RecordingAuthAuditLogRepository(db);
        var controller = new ClientUsersController(
            new ClientUserRepository(db),
            new ClientUserSessionRepository(db),
            auditRepo,
            db);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Items["UserId"] = techAdminId;
        httpCtx.Items["Username"] = "admin";
        controller.ControllerContext = new ControllerContext { HttpContext = httpCtx };

        var res = await controller.UpdateStatus(client.Id, clientUser.Id, new UpdateClientUserStatusRequestDto(false)) as OkObjectResult;
        Assert.That(res, Is.Not.Null);

        var refreshedUser = await db.ClientUsers.AsNoTracking().SingleAsync(u => u.Id == clientUser.Id);
        var bobSessions = await db.ClientUserSessions.AsNoTracking().Where(s => s.ClientUserId == clientUser.Id).ToListAsync();
        var carolSession = await db.ClientUserSessions.AsNoTracking().SingleAsync(s => s.Id == otherSession.Id);
        var audit = await db.AuthAuditLogs.AsNoTracking().SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(refreshedUser.IsActive, Is.False);
            Assert.That(bobSessions.All(s => s.RevokedAt.HasValue && s.RefreshTokenGracePeriodUntil == null), Is.True,
                "Deactivating ClientUser must immediately revoke all active sessions without grace period.");
            Assert.That(carolSession.RevokedAt, Is.Null,
                "Deactivating Bob must not revoke Carol's sessions.");
            Assert.That(audit.UserId, Is.Null,
                "AuthAuditLog.UserId MUST remain null for ClientUser events (FK to users(id)).");
            Assert.That(audit.ClientUserId, Is.EqualTo(clientUser.Id));
            Assert.That(audit.ClientId, Is.EqualTo(client.Id));
            Assert.That(audit.ActorUserId, Is.EqualTo(techAdminId));
            Assert.That(audit.EventType, Is.EqualTo("portal.client_user.status_changed"));
            Assert.That(audit.EventType.Length, Is.LessThanOrEqualTo(50));
        });
    }

    [Test]
    public async Task SsoProviders_DeleteForce_TestDiscovery_SamlMetadata_And_PortalSettings()
    {
        await using var db = CreateDb();
        var client = new Client
        {
            Id = Guid.NewGuid(),
            Name = "Portal Settings Co",
            PortalSlug = "initial-co",
            PortalCustomDomain = "portal.initial.test",
            PortalCustomDomainVerified = true,
            IsActive = true
        };
        var clientUser = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            Email = "u@initial.test",
            NormalizedEmail = "u@initial.test",
            FullName = "User",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var protector = CreateSecretProtector(true);
        var oidcProvider = new ClientIdentityProvider
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ProviderType = "oidc",
            DisplayName = "Okta",
            IsEnabled = true,
            Issuer = "https://idp.initial.test",
            EncryptedConfiguration = protector.Protect(JsonSerializer.Serialize(
                new ClientIdentityProviderConfigDto { Authority = "https://idp.initial.test", ClientId = "cid" },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)))
        };
        var samlProvider = new ClientIdentityProvider
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ProviderType = "saml2",
            DisplayName = "SAML",
            IsEnabled = true,
            EncryptedConfiguration = protector.Protect(JsonSerializer.Serialize(
                new ClientIdentityProviderConfigDto { SignAuthnRequests = true },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)))
        };
        var extId = new ClientUserExternalIdentity
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ClientUserId = clientUser.Id,
            ProviderId = oidcProvider.Id,
            Issuer = "https://idp.initial.test",
            ExternalSubject = "sub-1",
            CreatedAt = DateTime.UtcNow,
            LastAuthenticatedAt = DateTime.UtcNow
        };
        db.Clients.Add(client);
        db.ClientUsers.Add(clientUser);
        db.ClientIdentityProviders.AddRange(oidcProvider, samlProvider);
        db.ClientUserExternalIdentities.Add(extId);
        await db.SaveChangesAsync();

        var stubMetadata = new StubMetadataClient();
        var auditRepo = new RecordingAuthAuditLogRepository(db);
        var controller = BuildProvidersController(db, protector, auditRepo, "Production", stubMetadata);

        // 1. Delete with linked identities -> 409 unless ?force=true
        var conflictDelete = await controller.Delete(client.Id, oidcProvider.Id, force: false) as ConflictObjectResult;
        Assert.That(conflictDelete, Is.Not.Null);

        // 2. TestDiscovery: success, ssrf_blocked (400), network_error (200 Success=false)
        stubMetadata.NextBody = JsonSerializer.Serialize(new
        {
            issuer = "https://idp.initial.test",
            authorization_endpoint = "https://idp.initial.test/auth",
            token_endpoint = "https://idp.initial.test/token",
            jwks_uri = "https://idp.initial.test/jwks"
        });
        var testOk = await controller.TestDiscovery(client.Id, oidcProvider.Id) as OkObjectResult;
        Assert.That(testOk, Is.Not.Null);
        Assert.That(((SsoDiscoveryTestResultDto)testOk!.Value!).Success, Is.True);

        stubMetadata.NextException = new SsoMetadataFetchException("ssrf_blocked", "Blocked private IP");
        var testSsrf = await controller.TestDiscovery(client.Id, oidcProvider.Id) as BadRequestObjectResult;
        Assert.That(testSsrf, Is.Not.Null);

        stubMetadata.NextException = new SsoMetadataFetchException("network_error", "Connection reset");
        var testNetErr = await controller.TestDiscovery(client.Id, oidcProvider.Id) as OkObjectResult;
        Assert.That(testNetErr, Is.Not.Null);
        Assert.That(((SsoDiscoveryTestResultDto)testNetErr!.Value!).Success, Is.False);

        // 3. GetSamlSpMetadata returns canonical ACS URL & entityID
        var spMetaRes = await controller.GetSamlSpMetadata(client.Id, samlProvider.Id) as ContentResult;
        Assert.That(spMetaRes, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(spMetaRes!.ContentType, Does.StartWith("application/samlmetadata+xml"));
            Assert.That(spMetaRes.Content, Does.Contain("https://api.example.com/api/v1/portal-auth/saml/acs"));
            Assert.That(spMetaRes.Content, Does.Contain($"https://api.example.com/api/v1/portal-auth/saml/metadata/{samlProvider.Id}"));
        });

        // 4. Delete with force=true removes linked identities & provider and audits
        var forceDelete = await controller.Delete(client.Id, oidcProvider.Id, force: true);
        Assert.That(forceDelete, Is.TypeOf<NoContentResult>());
        Assert.That(await db.ClientIdentityProviders.AnyAsync(p => p.Id == oidcProvider.Id), Is.False);
        Assert.That(auditRepo.Entries.Any(e => e.EventType == "portal.sso_provider.deleted"), Is.True);

        // 5. GetPortalSettings & UpdatePortalSettings
        var getSettings = await controller.GetPortalSettings(client.Id) as OkObjectResult;
        Assert.That(getSettings, Is.Not.Null);
        Assert.That(((ClientPortalSettingsDto)getSettings!.Value!).PortalSlug, Is.EqualTo("initial-co"));

        var updateSettings = await controller.UpdatePortalSettings(client.Id, new UpdateClientPortalSettingsRequestDto(
            PortalSlug: "updated-co",
            PortalCustomDomain: "sso.updated.test",
            ClientPortalEnabled: true,
            AgentUserAuthMode: "encouraged",
            AdAgentAssertionEnabled: true,
            AdAllowedDomains: ["corp.local"],
            RequireStrongSsoForApprovals: true,
            AgentSilentSsoEnabled: true)) as OkObjectResult;

        Assert.That(updateSettings, Is.Not.Null);
        var updatedSettingsDto = (ClientPortalSettingsDto)updateSettings!.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(updatedSettingsDto.PortalSlug, Is.EqualTo("updated-co"));
            Assert.That(updatedSettingsDto.PortalCustomDomain, Is.EqualTo("sso.updated.test"));
            Assert.That(updatedSettingsDto.PortalCustomDomainVerified, Is.False,
                "Changing custom domain must reset PortalCustomDomainVerified to false.");
            Assert.That(updatedSettingsDto.EffectiveClientPortalEnabled, Is.True);
            Assert.That(updatedSettingsDto.EffectiveAgentUserAuthMode, Is.EqualTo("encouraged"));
        });
    }

    [Test]
    public async Task PortalCorsPolicyProvider_And_Cache_AllowVerifiedAndWildcardOrigins_RejectUnverified()
    {
        await using var db = CreateDb();
        var verifiedClient = new Client
        {
            Id = Guid.NewGuid(),
            Name = "Verified Co",
            PortalSlug = "verified-co",
            PortalCustomDomain = "portal.verified.test",
            PortalCustomDomainVerified = true,
            IsActive = true
        };
        var unverifiedClient = new Client
        {
            Id = Guid.NewGuid(),
            Name = "Unverified Co",
            PortalSlug = "unverified-co",
            PortalCustomDomain = "portal.unverified.test",
            PortalCustomDomainVerified = false,
            IsActive = true
        };
        db.Clients.AddRange(verifiedClient, unverifiedClient);
        await db.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddSingleton(db);
        await using var sp = services.BuildServiceProvider();

        var portalOpts = Options.Create(new PortalOptions
        {
            CanonicalApiBaseUrl = "https://api.example.com",
            BaseUrl = "https://portal.example.com",
            AllowedModes = ["PathSlug", "CustomDomain", "WildcardSubdomain"],
            WildcardSuffix = ".portal.rmm.test"
        });

        var corsCache = new PortalCorsOriginCache(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new MemoryCache(new MemoryCacheOptions()),
            portalOpts,
            CreateHostEnvironment("Production"));

        var corsConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:Cors:AllowedOrigins:0"] = "https://console.example.com",
                ["Security:Cors:AllowWildcardInDevelopment"] = "false"
            })
            .Build();
        var corsOpts = Options.Create(new CorsOptions());
        corsOpts.Value.AddPolicy("DefaultApi", p => p.WithOrigins("https://console.example.com"));

        var provider = new PortalCorsPolicyProvider(
            corsOpts,
            corsCache,
            corsConfig,
            CreateHostEnvironment("Production"));

        async Task<CorsPolicy?> EvalOrigin(string origin)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Headers.Origin = origin;
            return await provider.GetPolicyAsync(ctx, "DefaultApi");
        }

        var staticPolicy = await EvalOrigin("https://console.example.com");
        var customPolicy = await EvalOrigin("https://portal.verified.test");
        var wildcardPolicy = await EvalOrigin("https://verified-co.portal.rmm.test");
        var unverifiedPolicy = await EvalOrigin("https://portal.unverified.test");
        var roguePolicy = await EvalOrigin("https://evil.attacker.test");

        Assert.Multiple(() =>
        {
            Assert.That(staticPolicy!.Origins, Contains.Item("https://console.example.com"));
            Assert.That(customPolicy!.Origins, Contains.Item("https://portal.verified.test"));
            Assert.That(wildcardPolicy!.Origins, Contains.Item("https://verified-co.portal.rmm.test"));
            Assert.That(unverifiedPolicy!.Origins, Does.Not.Contain("https://portal.unverified.test"));
            Assert.That(roguePolicy!.Origins, Does.Not.Contain("https://evil.attacker.test"));
        });

        // Cache invalidation picks up newly verified custom domain
        unverifiedClient.PortalCustomDomainVerified = true;
        await db.SaveChangesAsync();
        await corsCache.InvalidateAsync();

        var newlyVerifiedPolicy = await EvalOrigin("https://portal.unverified.test");
        Assert.That(newlyVerifiedPolicy!.Origins, Contains.Item("https://portal.unverified.test"));
    }

    private static ClientSsoProvidersController BuildProvidersController(
        DiscoveryDbContext db,
        SecretProtector protector,
        RecordingAuthAuditLogRepository auditRepo,
        string envName,
        ISsoMetadataHttpClient? metadataClient = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        var corsCache = new PortalCorsOriginCache(
            scopeFactory,
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(DefaultPortalOptions()),
            CreateHostEnvironment(envName));

        var controller = new ClientSsoProvidersController(
            new ClientIdentityProviderRepository(db),
            protector,
            metadataClient ?? NoopProxy<ISsoMetadataHttpClient>.Create(),
            corsCache,
            CreateConfigurationResolver(db, protector: protector),
            auditRepo,
            Options.Create(DefaultPortalOptions()),
            CreateHostEnvironment(envName),
            db);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Items["UserId"] = Guid.NewGuid();
        httpCtx.Items["Username"] = "admin";
        controller.ControllerContext = new ControllerContext { HttpContext = httpCtx };
        return controller;
    }

    private sealed class StubMetadataClient : ISsoMetadataHttpClient
    {
        public string NextBody { get; set; } = "{}";
        public Exception? NextException { get; set; }

        public Task ValidateUrlAsync(string url, CancellationToken ct = default) => Task.CompletedTask;

        public Task<SsoMetadataFetchResult> FetchAsync(string url, CancellationToken ct = default)
        {
            if (NextException is not null)
            {
                var ex = NextException;
                NextException = null;
                throw ex;
            }

            return Task.FromResult(new SsoMetadataFetchResult(url, url, "application/json", NextBody, 200));
        }
    }
}
