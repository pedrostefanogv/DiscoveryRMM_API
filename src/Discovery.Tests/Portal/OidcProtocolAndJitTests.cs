using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Discovery.Api.Controllers;
using Discovery.Api.Middleware;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Discovery.Infrastructure.Services.Sso;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class OidcProtocolAndJitTests
{
    private RSA _idpRsa = null!;
    private RsaSecurityKey _idpKey = null!;
    private string _jwksJson = null!;

    [SetUp]
    public void SetUp()
    {
        _idpRsa = RSA.Create(2048);
        _idpKey = new RsaSecurityKey(_idpRsa) { KeyId = "idp-key-1" };
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(_idpKey);
        jwk.Use = "sig";
        jwk.Alg = SecurityAlgorithms.RsaSha256;
        _jwksJson = JsonSerializer.Serialize(new { keys = new[] { jwk } });
    }

    [TearDown]
    public void TearDown()
    {
        _idpRsa.Dispose();
    }

    [Test]
    public async Task OidcProtocolService_DiscoveryAndJwks_ValidatesSignedIdToken_AndSendsPkceVerifier()
    {
        const string issuer = "https://idp.example.com";
        const string clientId = "discovery-portal-client";
        const string redirectUri = "https://api.example.com/api/v1/portal-auth/oidc/callback";
        const string nonce = "nonce-abc-123";
        const string verifier = "verifier-xyz-456-super-long-pkce-string-0001";
        var challenge = ComputeS256(verifier);

        var idToken = SignIdToken(
            issuer: issuer,
            audience: clientId,
            nonce: nonce,
            sub: "sub-001",
            email: "alice@acme.test",
            emailVerified: true,
            name: "Alice Smith",
            expires: DateTime.UtcNow.AddMinutes(10));

        string? capturedTokenForm = null;
        var metadataClient = new FakeMetadataClient(new Dictionary<string, string>
        {
            [$"{issuer}/.well-known/openid-configuration"] = JsonSerializer.Serialize(new
            {
                issuer,
                authorization_endpoint = $"{issuer}/oauth2/authorize",
                token_endpoint = $"{issuer}/oauth2/token",
                jwks_uri = $"{issuer}/oauth2/jwks"
            }),
            [$"{issuer}/oauth2/jwks"] = _jwksJson
        });

        var backchannel = new StubHttpMessageHandler(async req =>
        {
            capturedTokenForm = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    token_type = "Bearer",
                    id_token = idToken,
                    access_token = "at-123"
                }), Encoding.UTF8, "application/json")
            };
        });

        var svc = new OidcProtocolService(metadataClient, backchannel, NullLogger<OidcProtocolService>.Instance);
        var provider = new ClientIdentityProvider
        {
            Id = Guid.NewGuid(),
            ClientId = Guid.NewGuid(),
            ProviderType = "oidc",
            Issuer = issuer
        };
        var config = new ClientIdentityProviderConfigDto
        {
            Authority = issuer,
            ClientId = clientId,
            ClientSecret = "sec-123"
        };

        var authReq = await svc.BuildAuthorizationRequestAsync(provider, config, "state-1", nonce, challenge, redirectUri, "alice@acme.test");
        Assert.Multiple(() =>
        {
            Assert.That(authReq.AuthorizeUrl, Does.Contain("code_challenge_method=S256"));
            Assert.That(authReq.AuthorizeUrl, Does.Contain($"code_challenge={Uri.EscapeDataString(challenge)}"));
            Assert.That(authReq.AuthorizeUrl, Does.Contain($"redirect_uri={Uri.EscapeDataString(redirectUri)}"));
            Assert.That(authReq.AuthorizeUrl, Does.Contain("state=state-1"));
            Assert.That(authReq.AuthorizeUrl, Does.Contain($"nonce={nonce}"));
        });

        var claims = await svc.ExchangeCodeAndValidateIdTokenAsync(provider, config, "auth-code-99", verifier, nonce, redirectUri);
        Assert.Multiple(() =>
        {
            Assert.That(claims.Subject, Is.EqualTo("sub-001"));
            Assert.That(claims.Email, Is.EqualTo("alice@acme.test"));
            Assert.That(claims.EmailVerified, Is.True);
            Assert.That(claims.FullName, Is.EqualTo("Alice Smith"));
            Assert.That(capturedTokenForm, Does.Contain($"code_verifier={Uri.EscapeDataString(verifier)}"));
            Assert.That(capturedTokenForm, Does.Contain("grant_type=authorization_code"));
        });
    }

    [TestCase("wrong-nonce", "https://idp.example.com", "cid", 10, "oidc_nonce_mismatch")]
    [TestCase("good-nonce", "https://evil-issuer.example.com", "cid", 10, "oidc_invalid_id_token")]
    [TestCase("good-nonce", "https://idp.example.com", "other-client-id", 10, "oidc_invalid_id_token")]
    [TestCase("good-nonce", "https://idp.example.com", "cid", -15, "oidc_invalid_id_token")]
    public async Task OidcProtocolService_RejectsInvalidNonceIssuerAudienceOrExpiredToken(
        string tokenNonce,
        string tokenIssuer,
        string tokenAudience,
        int expOffsetMinutes,
        string expectedCode)
    {
        const string configuredIssuer = "https://idp.example.com";
        const string configuredClientId = "cid";
        var idToken = SignIdToken(
            issuer: tokenIssuer,
            audience: tokenAudience,
            nonce: tokenNonce,
            sub: "sub-1",
            email: "alice@acme.test",
            emailVerified: true,
            name: "Alice",
            expires: DateTime.UtcNow.AddMinutes(expOffsetMinutes));

        var metadataClient = new FakeMetadataClient(new Dictionary<string, string>
        {
            [$"{configuredIssuer}/jwks"] = _jwksJson
        });
        var backchannel = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { id_token = idToken }), Encoding.UTF8, "application/json")
        }));

        var svc = new OidcProtocolService(metadataClient, backchannel, NullLogger<OidcProtocolService>.Instance);
        var provider = new ClientIdentityProvider { Id = Guid.NewGuid(), ClientId = Guid.NewGuid(), ProviderType = "oidc", Issuer = configuredIssuer };
        var config = new ClientIdentityProviderConfigDto
        {
            Authority = configuredIssuer,
            ClientId = configuredClientId,
            AuthorizationEndpoint = $"{configuredIssuer}/auth",
            TokenEndpoint = $"{configuredIssuer}/token",
            JwksUri = $"{configuredIssuer}/jwks"
        };

        var ex = await Assert.ThrowsAsync<OidcProtocolException>(() =>
            svc.ExchangeCodeAndValidateIdTokenAsync(provider, config, "code", "verifier", "good-nonce", "https://api.example.com/api/v1/portal-auth/oidc/callback"));
        Assert.That(ex!.Code, Is.EqualTo(expectedCode));
    }

    [Test]
    public async Task OidcJitFlow_DomainFiltering_JitIdempotency_StateSingleUse_AndInactiveRejection()
    {
        await using var db = CreateDb();
        var (client, provider) = await SeedClientAndOidcProviderAsync(db, allowedDomains: ["acme.test"], jitEnabled: true, autoLink: false);
        var stubOidc = new StubOidcProtocolService();
        var service = BuildPortalAuthService(db, stubOidc);

        // 1. Denied email domain rejected
        var startDenied = await service.StartWebSsoAsync(new PortalSsoStartRequestDto(provider.Id), "portal.example.com");
        Assert.That(startDenied.IsSuccess, Is.True);
        var stateDenied = ExtractQueryParam(startDenied.Value!.AuthorizeUrl!, "state");

        stubOidc.NextClaims = new OidcResolvedUserClaims("sub-evil", "attacker@other.test", true, "Evil", null, "https://idp.acme.test", null);
        var deniedOutcome = await service.HandleOidcCallbackAsync("code-1", stateDenied, null, null, "1.2.3.4", "ua");
        Assert.Multiple(() =>
        {
            Assert.That(deniedOutcome.Success, Is.False);
            Assert.That(deniedOutcome.ErrorCode, Is.EqualTo("email_domain_not_allowed"));
            Assert.That(deniedOutcome.RedirectUrl, Does.Contain("#error=email_domain_not_allowed"));
        });

        // Reusing the same state MUST fail with invalid_state
        var replayStateOutcome = await service.HandleOidcCallbackAsync("code-1", stateDenied, null, null, "1.2.3.4", "ua");
        Assert.That(replayStateOutcome.ErrorCode, Is.EqualTo("invalid_state"));

        // 2. Allowed email domain -> JIT creates ClientUser + ExternalIdentity + tokens via one-time code
        var start1 = await service.StartWebSsoAsync(new PortalSsoStartRequestDto(provider.Id), "portal.example.com");
        var state1 = ExtractQueryParam(start1.Value!.AuthorizeUrl!, "state");
        stubOidc.NextClaims = new OidcResolvedUserClaims("sub-alice", "alice@acme.test", true, "Alice One", "IT", "https://idp.acme.test", null);

        var ok1 = await service.HandleOidcCallbackAsync("code-2", state1, null, null, "1.2.3.4", "ua");
        Assert.That(ok1.Success, Is.True);
        var exCode = ExtractFragmentParam(ok1.RedirectUrl, "code");
        Assert.That(exCode, Is.Not.Null.And.Not.Empty);

        var exchange1 = await service.ExchangeWebCodeAsync(exCode!);
        Assert.That(exchange1.IsSuccess, Is.True);
        var firstUserId = exchange1.Value!.ClientUser.Id;

        // Exchange code is single-use
        var exchangeReplay = await service.ExchangeWebCodeAsync(exCode!);
        Assert.That(exchangeReplay.IsSuccess, Is.False);

        // Simulate new HTTP request scope before second login
        db.ChangeTracker.Clear();

        // 3. Second login with same sub -> JIT idempotency (same ClientUser, no duplicate)
        var start2 = await service.StartWebSsoAsync(new PortalSsoStartRequestDto(provider.Id), "portal.example.com");
        var state2 = ExtractQueryParam(start2.Value!.AuthorizeUrl!, "state");
        stubOidc.NextClaims = new OidcResolvedUserClaims("sub-alice", "alice@acme.test", true, "Alice Updated", "IT", "https://idp.acme.test", null);

        var ok2 = await service.HandleOidcCallbackAsync("code-3", state2, null, null, "1.2.3.4", "ua");
        Assert.That(ok2.Success, Is.True);
        var exchange2 = await service.ExchangeWebCodeAsync(ExtractFragmentParam(ok2.RedirectUrl, "code")!);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(exchange2.Value!.ClientUser.Id, Is.EqualTo(firstUserId));
            Assert.That(await db.ClientUsers.CountAsync(u => u.ClientId == client.Id), Is.EqualTo(1));
            Assert.That(await db.ClientUserExternalIdentities.CountAsync(e => e.ClientId == client.Id), Is.EqualTo(1));
        });

        // 4. Deactivate ClientUser -> next SSO login rejected with client_user_disabled
        var entity = await db.ClientUsers.SingleAsync(u => u.Id == firstUserId);
        entity.IsActive = false;
        await db.SaveChangesAsync();

        var start3 = await service.StartWebSsoAsync(new PortalSsoStartRequestDto(provider.Id), "portal.example.com");
        var state3 = ExtractQueryParam(start3.Value!.AuthorizeUrl!, "state");
        var disabledOutcome = await service.HandleOidcCallbackAsync("code-4", state3, null, null, "1.2.3.4", "ua");
        Assert.Multiple(() =>
        {
            Assert.That(disabledOutcome.Success, Is.False);
            Assert.That(disabledOutcome.ErrorCode, Is.EqualTo("client_user_disabled"));
        });
    }

    [TestCase(false, true, false, Description = "auto_link_by_verified_email=false prevents linking existing email")]
    [TestCase(true, false, false, Description = "email_verified=false prevents linking even when auto_link=true")]
    [TestCase(true, true, true, Description = "auto_link=true and email_verified=true safely links existing user")]
    public async Task AccountTakeoverPrevention_AutoLinkRequiresFlagAndVerifiedEmail(
        bool autoLink,
        bool emailVerified,
        bool shouldSucceed)
    {
        await using var db = CreateDb();
        var (client, provider) = await SeedClientAndOidcProviderAsync(db, allowedDomains: ["acme.test"], jitEnabled: true, autoLink: autoLink);
        var existing = new ClientUser
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            Email = "victim@acme.test",
            NormalizedEmail = "victim@acme.test",
            FullName = "Existing User",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.ClientUsers.Add(existing);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stubOidc = new StubOidcProtocolService
        {
            NextClaims = new OidcResolvedUserClaims("new-sub-999", "victim@acme.test", emailVerified, "New Login", null, "https://idp.acme.test", null)
        };
        var service = BuildPortalAuthService(db, stubOidc);

        var start = await service.StartWebSsoAsync(new PortalSsoStartRequestDto(provider.Id), "portal.example.com");
        var state = ExtractQueryParam(start.Value!.AuthorizeUrl!, "state");
        var outcome = await service.HandleOidcCallbackAsync("code-x", state, null, null, null, null);

        if (shouldSucceed)
        {
            Assert.That(outcome.Success, Is.True);
        }
        else
        {
            Assert.Multiple(() =>
            {
                Assert.That(outcome.Success, Is.False);
                Assert.That(outcome.ErrorCode, Is.EqualTo("auto_link_forbidden"));
            });
        }
    }

    [Test]
    public async Task UrlModes_CanonicalCallback_And_ReturnOriginValidation_BlocksOpenRedirects()
    {
        await using var db = CreateDb();
        var (client, provider) = await SeedClientAndOidcProviderAsync(
            db,
            allowedDomains: ["acme.test"],
            jitEnabled: true,
            autoLink: false,
            slug: "acme",
            customDomain: "suporte.acme.com",
            customDomainVerified: true);

        var portalOpts = new PortalOptions
        {
            CanonicalApiBaseUrl = "https://api.discovery.example.com",
            BaseUrl = "https://app.discovery.example.com",
            AllowedModes = ["PathSlug", "WildcardSubdomain", "CustomDomain"],
            WildcardSuffix = ".portal.discovery.example.com"
        };

        var stubOidc = new StubOidcProtocolService
        {
            NextClaims = new OidcResolvedUserClaims("sub-u1", "u1@acme.test", true, "U1", null, "https://idp.acme.test", null)
        };
        var service = BuildPortalAuthService(db, stubOidc, portalOpts, envName: "Production");

        // Canonical redirect_uri always points to CanonicalApiBaseUrl
        var startSlug = await service.StartWebSsoAsync(
            new PortalSsoStartRequestDto(provider.Id, ReturnOrigin: "https://acme.portal.discovery.example.com"),
            "acme.portal.discovery.example.com");
        Assert.That(startSlug.IsSuccess, Is.True);
        Assert.That(stubOidc.LastRedirectUri, Is.EqualTo("https://api.discovery.example.com/api/v1/portal-auth/oidc/callback"));

        // Wildcard origin redirect works
        var stateWildcard = ExtractQueryParam(startSlug.Value!.AuthorizeUrl!, "state");
        var wildcardOutcome = await service.HandleOidcCallbackAsync("c1", stateWildcard, null, null, null, null);
        Assert.That(wildcardOutcome.RedirectUrl, Does.StartWith("https://acme.portal.discovery.example.com/portal/auth/callback#code="));

        // Verified CustomDomain origin works
        var startCustom = await service.StartWebSsoAsync(
            new PortalSsoStartRequestDto(provider.Id, ReturnOrigin: "https://suporte.acme.com"),
            "suporte.acme.com");
        Assert.That(startCustom.IsSuccess, Is.True);

        // Open redirect to arbitrary external origin MUST be blocked
        var evilRedirect = await service.StartWebSsoAsync(
            new PortalSsoStartRequestDto(provider.Id, ReturnOrigin: "https://evil-phishing.example.net"),
            "app.discovery.example.com");
        Assert.Multiple(() =>
        {
            Assert.That(evilRedirect.IsSuccess, Is.False);
            Assert.That(evilRedirect.StatusCode, Is.EqualTo(400));
            Assert.That(evilRedirect.ErrorCode, Is.EqualTo("invalid_return_origin"));
        });

        // Unverified CustomDomain MUST be blocked
        client.PortalCustomDomainVerified = false;
        await db.SaveChangesAsync();
        var unverifiedCustom = await service.StartWebSsoAsync(
            new PortalSsoStartRequestDto(provider.Id, ReturnOrigin: "https://suporte.acme.com"),
            "suporte.acme.com");
        Assert.That(unverifiedCustom.ErrorCode, Is.EqualTo("invalid_return_origin"));
    }

    private string SignIdToken(
        string issuer,
        string audience,
        string nonce,
        string sub,
        string email,
        bool emailVerified,
        string name,
        DateTime expires)
    {
        var creds = new SigningCredentials(_idpKey, SecurityAlgorithms.RsaSha256);
        var now = DateTime.UtcNow;
        var notBefore = expires < now ? expires.AddMinutes(-5) : now.AddMinutes(-1);

        var claims = new List<Claim>
        {
            new("sub", sub),
            new("email", email),
            new("email_verified", emailVerified ? "true" : "false"),
            new("name", name),
            new("nonce", nonce)
        };

        var jwt = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            notBefore: notBefore,
            expires: expires,
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private static string ComputeS256(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string? ExtractQueryParam(string url, string name)
        => HttpUtility.ParseQueryString(new Uri(url).Query)[name];

    private static string? ExtractFragmentParam(string url, string name)
    {
        var idx = url.IndexOf('#');
        if (idx < 0) return null;
        return HttpUtility.ParseQueryString(url[(idx + 1)..])[name];
    }

    private static async Task<(Client Client, ClientIdentityProvider Provider)> SeedClientAndOidcProviderAsync(
        DiscoveryDbContext db,
        string[] allowedDomains,
        bool jitEnabled,
        bool autoLink,
        string slug = "acme",
        string? customDomain = null,
        bool customDomainVerified = false)
    {
        var client = new Client
        {
            Id = Guid.NewGuid(),
            Name = "Acme",
            PortalSlug = slug,
            PortalCustomDomain = customDomain,
            PortalCustomDomainVerified = customDomainVerified,
            IsActive = true
        };
        var cfg = new ClientConfiguration
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ClientPortalEnabled = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var protector = CreateSecretProtector(true);
        var providerConfigJson = JsonSerializer.Serialize(new ClientIdentityProviderConfigDto
        {
            Authority = "https://idp.acme.test",
            ClientId = "cid",
            ClientSecret = "sec"
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var provider = new ClientIdentityProvider
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ProviderType = "oidc",
            DisplayName = "OIDC",
            IsEnabled = true,
            IsDefault = true,
            JitProvisioningEnabled = jitEnabled,
            AutoLinkByVerifiedEmail = autoLink,
            AllowedEmailDomainsJson = JsonSerializer.Serialize(allowedDomains),
            Issuer = "https://idp.acme.test",
            EncryptedConfiguration = protector.Protect(providerConfigJson),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        db.Clients.Add(client);
        db.ClientConfigurations.Add(cfg);
        db.ClientIdentityProviders.Add(provider);
        await db.SaveChangesAsync();
        return (client, provider);
    }

    private static ClientPortalAuthService BuildPortalAuthService(
        DiscoveryDbContext db,
        IOidcProtocolService oidcService,
        PortalOptions? portalOptions = null,
        string envName = "Development")
    {
        var redis = new InMemoryRedisService();
        var protector = CreateSecretProtector(true);
        var (config, tempDir) = CreateTempJwtConfig();
        var portalJwt = new PortalJwtService(config, CreateHostEnvironment(envName));
        try { Directory.Delete(tempDir, true); } catch { /* ignore */ }

        return new ClientPortalAuthService(
            db,
            new ClientIdentityProviderRepository(db),
            new ClientUserRepository(db),
            new ClientUserSessionRepository(db),
            portalJwt,
            oidcService,
            NoopProxy<ISaml2ProtocolService>.Create(),
            protector,
            CreateConfigurationResolver(db, redis, protector),
            redis,
            new RecordingAuthAuditLogRepository(db),
            Options.Create(portalOptions ?? DefaultPortalOptions()),
            Options.Create(DefaultPortalJwtOptions()),
            CreateHostEnvironment(envName),
            NullLogger<ClientPortalAuthService>.Instance);
    }

    private static (Microsoft.Extensions.Configuration.IConfiguration Config, string Dir) CreateTempJwtConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"oidc-jit-jwt-{Guid.NewGuid():N}");
        var (cfg, _, _) = CreateSharedRsaConfig(dir);
        return (cfg, dir);
    }

    private sealed class FakeMetadataClient(Dictionary<string, string> responses) : ISsoMetadataHttpClient
    {
        public Task ValidateUrlAsync(string url, CancellationToken ct = default) => Task.CompletedTask;

        public Task<SsoMetadataFetchResult> FetchAsync(string url, CancellationToken ct = default)
        {
            if (!responses.TryGetValue(url, out var body))
                throw new SsoMetadataFetchException("upstream_http_error", $"Not found: {url}");
            return Task.FromResult(new SsoMetadataFetchResult(url, url, "application/json", body, 200));
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private sealed class StubOidcProtocolService : IOidcProtocolService
    {
        public OidcResolvedUserClaims NextClaims { get; set; } =
            new("sub", "user@acme.test", true, "User", null, "https://idp.acme.test", null);

        public string? LastRedirectUri { get; private set; }
        public string? LastPrompt { get; private set; }

        public Task<OidcAuthorizationRequestResult> BuildAuthorizationRequestAsync(
            ClientIdentityProvider provider,
            ClientIdentityProviderConfigDto config,
            string state,
            string nonce,
            string codeChallenge,
            string redirectUri,
            string? loginHint = null,
            string? prompt = null,
            CancellationToken ct = default)
        {
            LastRedirectUri = redirectUri;
            LastPrompt = prompt;
            var promptParam = string.IsNullOrWhiteSpace(prompt) ? string.Empty : $"&prompt={Uri.EscapeDataString(prompt)}";
            return Task.FromResult(new OidcAuthorizationRequestResult(
                $"https://idp.acme.test/auth?state={Uri.EscapeDataString(state)}&nonce={Uri.EscapeDataString(nonce)}&redirect_uri={Uri.EscapeDataString(redirectUri)}{promptParam}"));
        }

        public Task<OidcResolvedUserClaims> ExchangeCodeAndValidateIdTokenAsync(
            ClientIdentityProvider provider,
            ClientIdentityProviderConfigDto config,
            string code,
            string codeVerifier,
            string expectedNonce,
            string redirectUri,
            CancellationToken ct = default)
        {
            LastRedirectUri = redirectUri;
            return Task.FromResult(NextClaims);
        }
    }

    [TestCase("none")]
    [TestCase("select_account")]
    [TestCase("login")]
    public async Task AgentAuthorize_ForwardsAllowlistedPromptToOidcIdp_AndRejectsInvalidPrompt(string prompt)
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "HQ", IsActive = true };
        var agent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "PC-01" };
        var provider = new ClientIdentityProvider
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ProviderType = "oidc",
            DisplayName = "Entra ID",
            IsEnabled = true,
            IsDefault = true,
            Issuer = "https://idp.acme.test",
            EncryptedConfiguration = CreateSecretProtector(true).Protect(JsonSerializer.Serialize(
                new ClientIdentityProviderConfigDto { Authority = "https://idp.acme.test", ClientId = "cid-1" },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)))
        };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.ClientIdentityProviders.Add(provider);
        await db.SaveChangesAsync();

        var redis = new InMemoryRedisService();
        var stubOidc = new StubOidcProtocolService();
        var protector = CreateSecretProtector(true);
        var (jwtCfg, privPath, _) = CreateSharedRsaConfig();
        var jwtDir = Path.GetDirectoryName(privPath)!;
        try
        {
            var portalAuth = new ClientPortalAuthService(
                db,
                new ClientIdentityProviderRepository(db),
                new ClientUserRepository(db),
                new ClientUserSessionRepository(db),
                new PortalJwtService(jwtCfg, CreateHostEnvironment("Development")),
                stubOidc,
                NoopProxy<ISaml2ProtocolService>.Create(),
                protector,
                CreateConfigurationResolver(db, redis, protector),
                redis,
                new RecordingAuthAuditLogRepository(db),
                Options.Create(DefaultPortalOptions()),
                Options.Create(DefaultPortalJwtOptions()),
                CreateHostEnvironment("Development"),
                NullLogger<ClientPortalAuthService>.Instance);

            var start = await portalAuth.StartAgentBrokerAsync(agent.Id, new AgentPortalStartRequestDto(
                provider.Id,
                "http://127.0.0.1:49152/callback",
                ComputeS256("pkce-verifier-agent-prompt-test-1234567890"),
                "S256",
                "st-1",
                "alice@acme.test"));
            Assert.That(start.IsSuccess, Is.True);

            var controller = new ClientPortalAuthController(portalAuth)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var res = await controller.AgentAuthorize(start.Value!.TxId, prompt) as RedirectResult;
            Assert.That(res, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(stubOidc.LastPrompt, Is.EqualTo(prompt));
                Assert.That(res!.Url, Does.Contain($"prompt={Uri.EscapeDataString(prompt)}"));
            });

            var invalidRes = await controller.AgentAuthorize("any-tx", "evil_prompt") as BadRequestObjectResult;
            Assert.That(invalidRes, Is.Not.Null);
        }
        finally
        {
            if (Directory.Exists(jwtDir))
                Directory.Delete(jwtDir, recursive: true);
        }
    }

    [Test]
    public async Task AgentAuthorize_SamlHttpPost_UsesCspNonceScriptAndRelaxesFormActionToIdpOrigin()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Saml Corp", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "HQ", IsActive = true };
        var agent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "PC-SAML" };
        var protector = CreateSecretProtector(true);
        var provider = new ClientIdentityProvider
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ProviderType = "saml2",
            DisplayName = "SAML Post",
            IsEnabled = true,
            IsDefault = true,
            Issuer = "https://idp.example.com/saml",
            EncryptedConfiguration = protector.Protect(JsonSerializer.Serialize(new ClientIdentityProviderConfigDto
            {
                SamlEntityId = "https://idp.example.com/saml",
                SamlSsoUrl = "https://idp.example.com/saml/post",
                SamlBinding = "HTTP-POST"
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)))
        };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.ClientIdentityProviders.Add(provider);
        await db.SaveChangesAsync();

        var redis = new InMemoryRedisService();
        var (jwtCfg, privPath, _) = CreateSharedRsaConfig();
        var jwtDir = Path.GetDirectoryName(privPath)!;
        try
        {
            var portalAuth = new ClientPortalAuthService(
                db,
                new ClientIdentityProviderRepository(db),
                new ClientUserRepository(db),
                new ClientUserSessionRepository(db),
                new PortalJwtService(jwtCfg, CreateHostEnvironment("Development")),
                NoopProxy<IOidcProtocolService>.Create(),
                new Saml2ProtocolService(redis, Options.Create(DefaultPortalOptions())),
                protector,
                CreateConfigurationResolver(db, redis, protector),
                redis,
                new RecordingAuthAuditLogRepository(db),
                Options.Create(DefaultPortalOptions()),
                Options.Create(DefaultPortalJwtOptions()),
                CreateHostEnvironment("Development"),
                NullLogger<ClientPortalAuthService>.Instance);

            var start = await portalAuth.StartAgentBrokerAsync(agent.Id, new AgentPortalStartRequestDto(
                provider.Id,
                "http://127.0.0.1:49153/callback",
                ComputeS256("pkce-verifier-agent-saml-post-1234567890"),
                "S256"));
            Assert.That(start.IsSuccess, Is.True);

            var httpCtx = new DefaultHttpContext();
            var responseFeature = new CapturingHttpResponseFeature();
            httpCtx.Features.Set<IHttpResponseFeature>(responseFeature);
            httpCtx.Request.Path = "/api/v1/portal-auth/agent/authorize";
            httpCtx.Response.Body = new MemoryStream();

            var controller = new ClientPortalAuthController(portalAuth)
            {
                ControllerContext = new ControllerContext { HttpContext = httpCtx }
            };

            string? capturedHtml = null;
            string? capturedCsp = null;
            string? capturedNonce = null;

            var secHeaders = new SecurityHeadersMiddleware(async ctx =>
            {
                capturedNonce = ctx.Items["CspNonce"] as string;
                var actionRes = await controller.AgentAuthorize(start.Value!.TxId) as ContentResult;
                Assert.That(actionRes, Is.Not.Null);
                Assert.That(actionRes!.ContentType, Does.StartWith("text/html"));
                capturedHtml = actionRes.Content;
                ctx.Response.ContentType = actionRes.ContentType;
                await ctx.Response.WriteAsync(actionRes.Content ?? string.Empty);
                await responseFeature.FireOnStartingAsync();
            });

            var appCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:Headers:EnableCsp"] = "true" })
                .Build();
            await secHeaders.InvokeAsync(httpCtx, appCfg);
            capturedCsp = httpCtx.Response.Headers["Content-Security-Policy"].ToString();

            Assert.Multiple(() =>
            {
                Assert.That(capturedNonce, Is.Not.Null.And.Not.Empty);
                Assert.That(capturedHtml, Does.Not.Contain("onload="));
                Assert.That(capturedHtml, Does.Contain($"<script nonce=\"{WebUtility.HtmlEncode(capturedNonce!)}\">document.forms[0].submit();</script>"));
                Assert.That(capturedHtml, Does.Contain("<noscript>"));
                Assert.That(capturedCsp, Does.Contain($"script-src 'nonce-{capturedNonce}'"));
                Assert.That(capturedCsp, Does.Contain("form-action https://idp.example.com;"));
            });
        }
        finally
        {
            if (Directory.Exists(jwtDir))
                Directory.Delete(jwtDir, recursive: true);
        }
    }

    private sealed class CapturingHttpResponseFeature : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];

        public override void OnStarting(Func<object, Task> callback, object state)
            => _onStarting.Add((callback, state));

        public async Task FireOnStartingAsync()
        {
            for (var i = _onStarting.Count - 1; i >= 0; i--)
                await _onStarting[i].Callback(_onStarting[i].State);
        }
    }
}
