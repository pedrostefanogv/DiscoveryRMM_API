using System.Reflection;
using System.Text;
using System.Text.Json;
using Discovery.Api.Services;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Jwt;
using NATS.Jwt.Models;
using NATS.NKeys;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class NatsClientUserIsolationTests
{
    private static readonly string TestAccountSeed = KeyPair.CreatePair(PrefixByte.Account).GetSeed();

    [Test]
    public async Task IssueForClientUserAsync_GrantsOnlyPortalUserSubscribe_ZeroPublish_ZeroWildcards()
    {
        var clientId = Guid.NewGuid();
        var clientUserId = Guid.NewGuid();
        var credsSvc = BuildCredentialsService();

        var creds = await credsSvc.IssueForClientUserAsync(clientId, clientUserId);
        var expectedSub = $"tenant.{clientId}.portal.user.{clientUserId}.>";

        Assert.Multiple(() =>
        {
            Assert.That(creds.PublishSubjects, Is.Empty,
                "Portal ClientUser NATS credentials must have ZERO publish permissions.");
            Assert.That(creds.SubscribeSubjects, Is.EquivalentTo(new[] { expectedSub }),
                "Portal ClientUser NATS credentials must subscribe ONLY to tenant.{clientId}.portal.user.{clientUserId}.>.");
            Assert.That(creds.SubscribeSubjects.Any(s =>
                s.Contains("agent.", StringComparison.OrdinalIgnoreCase)
                || s.Contains("remote.session.", StringComparison.OrdinalIgnoreCase)
                || s.Contains("remote-debug.", StringComparison.OrdinalIgnoreCase)
                || s.Contains("dashboard.events", StringComparison.OrdinalIgnoreCase)
                || s.Contains("public.branding", StringComparison.OrdinalIgnoreCase)), Is.False);
        });

        var payload = DecodeJwtPayload(creds.Jwt);
        var nats = payload.GetProperty("nats");
        var subAllow = nats.GetProperty("sub").GetProperty("allow").EnumerateArray().Select(e => e.GetString()).ToArray();
        var hasPubAllow = nats.TryGetProperty("pub", out var pubEl)
            && pubEl.TryGetProperty("allow", out var allowEl)
            && allowEl.GetArrayLength() > 0;

        Assert.Multiple(() =>
        {
            Assert.That(subAllow, Is.EquivalentTo(new[] { expectedSub }));
            Assert.That(hasPubAllow, Is.False);
        });
    }

    [Test]
    public async Task IssueForClientUserAsync_TwoUsers_HaveDisjointSubjects_AndRejectsEmptyGuids()
    {
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var user1 = Guid.NewGuid();
        var user2 = Guid.NewGuid();
        var credsSvc = BuildCredentialsService();

        var c1 = await credsSvc.IssueForClientUserAsync(clientA, user1);
        var c2 = await credsSvc.IssueForClientUserAsync(clientA, user2);
        var c3 = await credsSvc.IssueForClientUserAsync(clientB, user1);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(c1.SubscribeSubjects.Intersect(c2.SubscribeSubjects), Is.Empty);
            Assert.That(c1.SubscribeSubjects.Intersect(c3.SubscribeSubjects), Is.Empty);
            await Assert.ThrowsAsync<ArgumentException>(() => credsSvc.IssueForClientUserAsync(Guid.Empty, user1));
            await Assert.ThrowsAsync<ArgumentException>(() => credsSvc.IssueForClientUserAsync(clientA, Guid.Empty));
        });
    }

    [Test]
    public async Task NatsAuthCallout_PortalOidcToken_IssuesRestrictedUserJwt_AndRejectsAdAgentAsserted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"nats-portal-jwt-{Guid.NewGuid():N}");
        var (jwtCfg, _, _) = CreateSharedRsaConfig(tempDir);
        try
        {
            await using var db = CreateDb();
            var env = CreateHostEnvironment("Development");
            var techJwtService = new JwtService(jwtCfg, env);
            var portalJwtService = new PortalJwtService(jwtCfg, env);
            var credsService = BuildCredentialsService();

            var client = new Client { Id = Guid.NewGuid(), Name = "Portal NATS Co", IsActive = true };
            var clientId = client.Id;
            var user = new ClientUser
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                Email = "portal@acme.test",
                NormalizedEmail = "portal@acme.test",
                FullName = "Portal User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            var oidcSession = new ClientUserSession
            {
                Id = Guid.NewGuid(),
                ClientUserId = user.Id,
                ClientId = clientId,
                AuthMethod = "oidc",
                RefreshTokenHash = "r-oidc",
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(7)
            };
            var oidcToken = portalJwtService.GeneratePortalAccessToken(user, oidcSession);
            oidcSession.AccessTokenHash = portalJwtService.ComputeTokenHash(oidcToken);

            db.Clients.Add(client);
            db.ClientUsers.Add(user);
            db.ClientUserSessions.Add(oidcSession);
            await db.SaveChangesAsync();

            var services = new ServiceCollection();
            services.AddSingleton<IClientUserRepository>(new ClientUserRepository(db));
            services.AddSingleton<IClientUserSessionRepository>(new ClientUserSessionRepository(db));
            await using var sp = services.BuildServiceProvider();

            var adSession = new ClientUserSession
            {
                Id = Guid.NewGuid(),
                ClientUserId = user.Id,
                ClientId = clientId,
                AgentId = Guid.NewGuid(),
                AuthMethod = "ad_agent_asserted",
                ExpiresAt = DateTime.UtcNow.AddHours(12)
            };
            var adToken = portalJwtService.GeneratePortalAccessToken(user, adSession, adSession.AgentId);

            var calloutConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Nats:AccountSeed"] = TestAccountSeed
                })
                .Build();
            var calloutService = new NatsAuthCalloutBackgroundService(
                natsConnection: null!,
                configuration: calloutConfig,
                scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
                reloadSignal: null!,
                logger: NullLogger<NatsAuthCalloutBackgroundService>.Instance);

            var handleMethod = typeof(NatsAuthCalloutBackgroundService)
                .GetMethod("HandleAuthRequestAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

            // 1. Valid OIDC portal token -> NATS auth response embeds restricted user JWT
            var oidcAuthReq = BuildSignedNatsAuthRequest(oidcToken);
            var oidcRespJwt = await (Task<string>)handleMethod.Invoke(calloutService,
            [
                oidcAuthReq,
                NoopProxy<IAgentAuthService>.Create(),
                techJwtService,
                NoopProxy<IPermissionService>.Create(),
                credsService,
                new StubConfigurationService(),
                portalJwtService,
                CancellationToken.None
            ])!;

            var oidcRespPayload = DecodeJwtPayload(oidcRespJwt);
            var natsAuthResp = oidcRespPayload.GetProperty("nats");
            var oidcHasError = natsAuthResp.TryGetProperty("error", out var errOnOidc)
                && errOnOidc.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(errOnOidc.GetString());
            Assert.That(oidcHasError, Is.False,
                $"Valid OIDC portal token must succeed in NATS auth callout. Actual: {natsAuthResp.GetRawText()}");

            var issuedUserJwt = natsAuthResp.GetProperty("jwt").GetString()!;
            var issuedUserNats = DecodeJwtPayload(issuedUserJwt).GetProperty("nats");
            var subAllow = issuedUserNats.GetProperty("sub").GetProperty("allow").EnumerateArray().Select(e => e.GetString()).ToArray();
            var hasPub = issuedUserNats.TryGetProperty("pub", out var pubProp)
                && pubProp.TryGetProperty("allow", out var allowProp)
                && allowProp.GetArrayLength() > 0;

            Assert.Multiple(() =>
            {
                Assert.That(subAllow, Is.EquivalentTo(new[] { NatsSubjectBuilder.PortalUserSubjectPrefix(clientId, user.Id) }));
                Assert.That(hasPub, Is.False);
            });

            // 2. ad_agent_asserted portal token MUST be rejected by NATS auth callout
            var adAuthReq = BuildSignedNatsAuthRequest(adToken);
            var adRespJwt = await (Task<string>)handleMethod.Invoke(calloutService,
            [
                adAuthReq,
                NoopProxy<IAgentAuthService>.Create(),
                techJwtService,
                NoopProxy<IPermissionService>.Create(),
                credsService,
                new StubConfigurationService(),
                portalJwtService,
                CancellationToken.None
            ])!;

            var adRespPayload = DecodeJwtPayload(adRespJwt);
            var adNatsResp = adRespPayload.GetProperty("nats");
            var adHasJwt = adNatsResp.TryGetProperty("jwt", out var adJwtProp)
                && adJwtProp.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(adJwtProp.GetString());
            Assert.Multiple(() =>
            {
                Assert.That(adNatsResp.TryGetProperty("error", out var errProp), Is.True);
                Assert.That(errProp.GetString(), Does.Contain("AD agent asserted"));
                Assert.That(adHasJwt, Is.False);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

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

    private static NatsCredentialsService BuildCredentialsService()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Nats:AccountSeed"] = TestAccountSeed
            })
            .Build();

        return new NatsCredentialsService(
            NoopProxy<IAgentRepository>.Create(),
            NoopProxy<ISiteRepository>.Create(),
            new StubConfigurationService(),
            config,
            NullLogger<NatsCredentialsService>.Instance);
    }

    private sealed class StubConfigurationService : IConfigurationService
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
