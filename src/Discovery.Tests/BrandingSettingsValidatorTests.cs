using System.Reflection;
using System.Text.Json;
using Discovery.Core.Cqrs.Configurations.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.AgentAuth.Handlers;
using Discovery.Infrastructure.Cqrs.Configurations;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

[TestFixture]
public class BrandingSettingsValidatorTests
{
    [Test]
    public void Defaults_MatchCanonicalContract()
    {
        var defaults = new BrandingSettings();
        Assert.Multiple(() =>
        {
            Assert.That(defaults.ApplicationName, Is.EqualTo("Discovery"));
            Assert.That(defaults.PrimaryColor, Is.EqualTo("#6366f1"));
            Assert.That(defaults.SecondaryColor, Is.EqualTo("#ec4899"));
            Assert.That(defaults.ShowLoginFeatureCards, Is.True);
            Assert.That(defaults.LogoUrl, Is.Null);
            Assert.That(defaults.LogoLightUrl, Is.Null);
            Assert.That(defaults.LogoDarkUrl, Is.Null);
            Assert.That(defaults.FaviconUrl, Is.Null);
            Assert.That(defaults.SidebarColor, Is.Null);
            Assert.That(defaults.HeaderColor, Is.Null);
            Assert.That(defaults.CompanyName, Is.Null);
            Assert.That(defaults.CompanyWebsite, Is.Null);
            Assert.That(defaults.SupportEmail, Is.Null);
            Assert.That(defaults.LoginSubtitle, Is.Null);
            Assert.That(defaults.LoginFooterText, Is.Null);
        });
    }

    [Test]
    public void HexNormalization_ExpandsShortHexAndRejectsInvalidValues()
    {
        var json = """
        {
          "applicationName": "Acme RMM",
          "primaryColor": " #ABC ",
          "secondaryColor": "#Ff00Aa",
          "sidebarColor": " #123 ",
          "headerColor": "   "
        }
        """;

        var ok = BrandingSettingsValidator.TryParseAndNormalize(json, out var normalized, out var errors);

        Assert.That(ok, Is.True);
        Assert.That(errors, Is.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(normalized.PrimaryColor, Is.EqualTo("#aabbcc"));
            Assert.That(normalized.SecondaryColor, Is.EqualTo("#ff00aa"));
            Assert.That(normalized.SidebarColor, Is.EqualTo("#112233"));
            Assert.That(normalized.HeaderColor, Is.Null);
        });

        foreach (var badHex in new[] { "#GGGGGG", "red", "rgb(1,2,3)", "#1234", "#12345678", "#112233;color:red", "" })
        {
            var invalid = BrandingSettingsValidator.TryParseAndNormalize(
                JsonSerializer.Serialize(new { applicationName = "Acme", primaryColor = badHex, secondaryColor = "#ec4899" }),
                out _,
                out var hexErrors);
            Assert.That(invalid, Is.False, $"Expected '{badHex}' to fail hex validation.");
            Assert.That(hexErrors, Is.Not.Empty);
        }
    }

    [Test]
    public void Urls_AllowSafeHttpHttpsAndInternalAssets_AndBlockDangerousSchemes()
    {
        var validJson = """
        {
          "applicationName": "Acme",
          "logoUrl": "https://cdn.acme.com/logo.png",
          "logoLightUrl": "/api/v1/public/branding/assets/logo-light?v=0123456789abcdef",
          "logoDarkUrl": "/api/v1/public/branding/assets/logo-dark",
          "faviconUrl": "http://localhost:8080/favicon.ico",
          "companyWebsite": "https://acme.example.com/support"
        }
        """;

        var ok = BrandingSettingsValidator.TryParseAndNormalize(validJson, out var normalized, out var errors);
        Assert.That(ok, Is.True, string.Join("; ", errors));
        Assert.That(normalized.LogoLightUrl, Is.EqualTo("/api/v1/public/branding/assets/logo-light?v=0123456789abcdef"));
        Assert.That(normalized.CompanyWebsite, Is.EqualTo("https://acme.example.com/support"));

        var dangerousLogoUrls = new[]
        {
            "javascript:alert(1)",
            "data:image/svg+xml,<svg></svg>",
            "vbscript:msgbox(1)",
            "file:///etc/passwd",
            "//evil.example.com/logo.png",
            "https://evil.com\\path",
            "https://cdn.acme.com/logo with space.png",
            "https://cdn.acme.com/logo\"onclick=alert(1)",
            "https://cdn.acme.com/logo'onerror=alert(1)",
            "https://cdn.acme.com/<script>",
            "/api/v1/other/endpoint",
            "/api/v1/public/branding/assets/other",
            "https://cdn.acme.com/logo.png\r\nX-Inject: 1",
            "https://cdn.acme.com/" + new string('a', 500)
        };

        foreach (var badUrl in dangerousLogoUrls)
        {
            var bad = BrandingSettingsValidator.TryParseAndNormalize(
                JsonSerializer.Serialize(new { applicationName = "Acme", logoLightUrl = badUrl }),
                out _,
                out var urlErrors);
            Assert.That(bad, Is.False, $"Expected logoLightUrl '{badUrl}' to be rejected.");
            Assert.That(urlErrors, Is.Not.Empty);
        }

        foreach (var badSite in new[]
        {
            "/api/v1/public/branding/assets/logo-light",
            "javascript:alert(1)",
            "data:text/html,hi",
            "https://example.com/a b",
            "https://example.com/\"quote",
            "https://example.com/<tag>",
            "https://example.com/" + new string('x', 260)
        })
        {
            var bad = BrandingSettingsValidator.TryParseAndNormalize(
                JsonSerializer.Serialize(new { applicationName = "Acme", companyWebsite = badSite }),
                out _,
                out _);
            Assert.That(bad, Is.False, $"Expected companyWebsite '{badSite}' to be rejected.");
        }
    }

    [Test]
    public void SupportEmailAndTextLimits_EnforceSyntaxLengthAndNoControlChars()
    {
        var valid = new BrandingSettings
        {
            ApplicationName = "  Acme RMM  ",
            CompanyName = "  Acme Corp  ",
            SupportEmail = "  support@acme.com  ",
            LoginSubtitle = "  Welcome  ",
            LoginFooterText = "  Copyright Acme  ",
            ShowLoginFeatureCards = false,
        };

        var (ok, normalized, errors) = BrandingSettingsValidator.ValidateAndNormalize(valid);
        Assert.That(ok, Is.True, string.Join("; ", errors));
        Assert.Multiple(() =>
        {
            Assert.That(normalized.ApplicationName, Is.EqualTo("Acme RMM"));
            Assert.That(normalized.CompanyName, Is.EqualTo("Acme Corp"));
            Assert.That(normalized.SupportEmail, Is.EqualTo("support@acme.com"));
            Assert.That(normalized.LoginSubtitle, Is.EqualTo("Welcome"));
            Assert.That(normalized.LoginFooterText, Is.EqualTo("Copyright Acme"));
            Assert.That(normalized.ShowLoginFeatureCards, Is.False);
        });

        Assert.That(BrandingSettingsValidator.TryParseAndNormalize("{\"applicationName\":\"   \"}", out _, out _), Is.False);
        Assert.That(BrandingSettingsValidator.TryParseAndNormalize("{\"applicationName\":null,\"showLoginFeatureCards\":null}", out var nulled, out _), Is.True);
        Assert.That(nulled.ApplicationName, Is.EqualTo("Discovery"));
        Assert.That(nulled.ShowLoginFeatureCards, Is.True);

        Assert.That(BrandingSettingsValidator.ValidateAndNormalize(new BrandingSettings { ApplicationName = "Bad\r\nName" }).IsValid, Is.False);
        Assert.That(BrandingSettingsValidator.ValidateAndNormalize(new BrandingSettings { ApplicationName = new string('A', 81) }).IsValid, Is.False);
        Assert.That(BrandingSettingsValidator.ValidateAndNormalize(new BrandingSettings { CompanyName = new string('A', 121) }).IsValid, Is.False);
        Assert.That(BrandingSettingsValidator.ValidateAndNormalize(new BrandingSettings { LoginSubtitle = new string('A', 161) }).IsValid, Is.False);
        Assert.That(BrandingSettingsValidator.ValidateAndNormalize(new BrandingSettings { LoginFooterText = new string('A', 201) }).IsValid, Is.False);
        Assert.That(BrandingSettingsValidator.ValidateAndNormalize(new BrandingSettings { SupportEmail = "invalid-email" }).IsValid, Is.False);
        Assert.That(BrandingSettingsValidator.ValidateAndNormalize(new BrandingSettings { SupportEmail = "a@b" }).IsValid, Is.False);
        Assert.That(BrandingSettingsValidator.ValidateAndNormalize(new BrandingSettings { SupportEmail = "a b@acme.com" }).IsValid, Is.False);
    }

    [Test]
    public void DeserializeNormalized_RecoverGracefullyFromCorruptOrLegacyInput()
    {
        var corrupt = BrandingSettingsValidator.DeserializeNormalized("{bad json");
        Assert.That(corrupt.ApplicationName, Is.EqualTo("Discovery"));
        Assert.That(corrupt.PrimaryColor, Is.EqualTo("#6366f1"));
        Assert.That(corrupt.ShowLoginFeatureCards, Is.True);

        var partial = BrandingSettingsValidator.DeserializeNormalized("""
        {
          "applicationName": "MyBrand",
          "primaryColor": "#0f0",
          "logoLightUrl": "javascript:alert(1)",
          "companyName": ""
        }
        """);
        Assert.Multiple(() =>
        {
            Assert.That(partial.ApplicationName, Is.EqualTo("MyBrand"));
            Assert.That(partial.PrimaryColor, Is.EqualTo("#00ff00"));
            Assert.That(partial.LogoLightUrl, Is.Null);
            Assert.That(partial.CompanyName, Is.Null);
        });
    }

    [Test]
    public async Task ConfigurationService_AndHandlers_ValidateCanonicalizeAndResetBranding()
    {
        var serverRepo = new InMemoryServerConfigRepo();
        var resolver = new StubConfigResolver(serverRepo);
        var service = new ConfigurationService(
            serverRepo,
            CreateProxy<IClientConfigurationRepository>(),
            CreateProxy<ISiteConfigurationRepository>(),
            CreateProxy<ISiteRepository>(),
            CreateProxy<IConfigurationAuditService>(),
            resolver,
            new StubSecretProtector(),
            new StubRedisService(),
            new StubNatsValidator());

        Assert.That(async () =>
            await service.PatchServerAsync(new Dictionary<string, object>
            {
                ["brandingSettingsJson"] = "{\"primaryColor\":\"not-hex\"}"
            }, "tester"), Throws.TypeOf<ArgumentException>());

        var patchHandler = new PatchServerConfigCommandHandler(service);
        var badPatchResult = await patchHandler.Handle(
            new PatchServerConfigCommand(new Dictionary<string, object>
            {
                ["brandingSettingsJson"] = "{\"logoUrl\":\"javascript:alert(1)\"}"
            }, "tester"),
            CancellationToken.None);
        Assert.That(badPatchResult.IsFailure, Is.True);

        var importHandler = new ImportServerConfigurationCommandHandler(service);
        var badImportDryRun = await importHandler.Handle(
            new ImportServerConfigurationCommand(
                new Dictionary<string, object> { ["brandingSettingsJson"] = "{\"primaryColor\":\"bad\"}" },
                DryRun: true,
                ChangedBy: "tester"),
            CancellationToken.None);
        Assert.That(badImportDryRun.IsFailure, Is.True);

        var okImportDryRun = await importHandler.Handle(
            new ImportServerConfigurationCommand(
                new Dictionary<string, object> { ["brandingSettingsJson"] = "{\"primaryColor\":\"#ABC\"}" },
                DryRun: true,
                ChangedBy: "tester"),
            CancellationToken.None);
        Assert.That(okImportDryRun.IsSuccess, Is.True);

        var badImportResult = await importHandler.Handle(
            new ImportServerConfigurationCommand(
                new Dictionary<string, object> { ["brandingSettingsJson"] = "{invalid" },
                DryRun: false,
                ChangedBy: "tester"),
            CancellationToken.None);
        Assert.That(badImportResult.IsFailure, Is.True);

        var updated = await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["brandingSettingsJson"] = "{\"applicationName\":\"  Contoso  \",\"primaryColor\":\"#ABC\",\"companyName\":\"   \"}"
        }, "tester");

        var parsed = JsonDocument.Parse(updated.BrandingSettingsJson).RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(parsed.GetProperty("applicationName").GetString(), Is.EqualTo("Contoso"));
            Assert.That(parsed.GetProperty("primaryColor").GetString(), Is.EqualTo("#aabbcc"));
            Assert.That(parsed.GetProperty("companyName").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(parsed.GetProperty("showLoginFeatureCards").GetBoolean(), Is.True);
        });

        var (isValid, valErrors) = await service.ValidateAsync(new ServerConfiguration
        {
            BrandingSettingsJson = "{\"primaryColor\":\"invalid\"}"
        });
        Assert.That(isValid, Is.False);
        Assert.That(valErrors.Any(e => e.StartsWith("BrandingSettingsJson:", StringComparison.Ordinal)), Is.True);

        var reset = await service.ResetServerAsync("tester");
        Assert.That(reset.BrandingSettingsJson, Is.EqualTo(string.Empty));
        Assert.That(resolver.ClearCacheCalls, Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public async Task AgentConfigurationHandler_AlwaysReturnsNormalizedBrandingSettings()
    {
        var serverRepo = new InMemoryServerConfigRepo();
        var agentId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var clientId = Guid.NewGuid();

        var agentProxy = DispatchProxy.Create<IAgentRepository, AgentRepoProxy>()!;
        ((AgentRepoProxy)(object)agentProxy).Agent = new Agent { Id = agentId, SiteId = siteId, Hostname = "PC-1" };

        var siteProxy = DispatchProxy.Create<ISiteRepository, SiteRepoProxy>()!;
        ((SiteRepoProxy)(object)siteProxy).Site = new Site { Id = siteId, ClientId = clientId, Name = "Main" };

        var handler = new GetAgentConfigurationHandler(
            agentProxy,
            siteProxy,
            new StubConfigService(serverRepo),
            CreateProxy<IAgentTlsCertificateProbe>(),
            CreateProxy<IMcpToolPolicyRepository>(),
            CreateProxy<IPatchRepository>(),
            NullLogger<GetAgentConfigurationHandler>.Instance);

        var result = await handler.Handle(new Discovery.Core.Cqrs.AgentAuth.Configuration.GetAgentConfigurationQuery(agentId), CancellationToken.None);
        Assert.That(result.IsSuccess, Is.True);

        var dict = (IDictionary<string, object?>)result.Value!;
        Assert.That(dict["brandingSettings"], Is.InstanceOf<BrandingSettings>());
        var branding = (BrandingSettings)dict["brandingSettings"]!;
        Assert.That(branding.ApplicationName, Is.EqualTo("Discovery"));
        Assert.That(branding.PrimaryColor, Is.EqualTo("#6366f1"));
        Assert.That(branding.ShowLoginFeatureCards, Is.True);
    }

    private sealed class InMemoryServerConfigRepo : IServerConfigurationRepository
    {
        public ServerConfiguration Config { get; set; } = new() { Id = Guid.NewGuid() };
        public Task<ServerConfiguration?> GetAsync() => Task.FromResult<ServerConfiguration?>(Config);
        public Task<ServerConfiguration> GetOrCreateDefaultAsync() => Task.FromResult(Config);
        public Task UpdateAsync(ServerConfiguration config) { Config = config; return Task.CompletedTask; }
        public Task<bool> ExistsAsync() => Task.FromResult(true);
    }

    private sealed class StubConfigResolver(InMemoryServerConfigRepo repo) : IConfigurationResolver
    {
        public int ClearCacheCalls { get; private set; }
        public Task<ServerConfiguration> GetServerAsync() => Task.FromResult(repo.Config);
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => Task.FromResult<ClientConfiguration?>(null);
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => Task.FromResult<SiteConfiguration?>(null);
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null) => Task.FromResult<T?>(default);
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => Task.FromResult<T?>(null);
        public Task<BrandingSettings> GetBrandingSettingsAsync() => Task.FromResult(BrandingSettingsValidator.DeserializeNormalized(repo.Config.BrandingSettingsJson));
        public Task<AIIntegrationSettings> GetAISettingsAsync() => Task.FromResult(new AIIntegrationSettings());
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => Task.FromResult(new ResolvedConfiguration());
        public Task<Discovery.Core.Configuration.BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => Task.FromResult(new Discovery.Core.Configuration.BackgroundProcessingSettings());
        public Task ValidateInheritanceAsync() => Task.CompletedTask;
        public void ClearCache() => ClearCacheCalls++;
    }

    private sealed class StubConfigService(InMemoryServerConfigRepo repo) : IConfigurationService
    {
        public Task<ServerConfiguration> GetServerConfigAsync() => Task.FromResult(repo.Config);
        public Task<ServerConfiguration> PatchServerAsync(Dictionary<string, object> updates, string? updatedBy = null) => Task.FromResult(repo.Config);
        public Task<ServerConfiguration> ResetServerAsync(string? resetBy = null) => Task.FromResult(repo.Config);
        public Task<ClientConfiguration?> GetClientConfigAsync(Guid clientId) => Task.FromResult<ClientConfiguration?>(null);
        public Task<ClientConfiguration> CreateClientConfigAsync(Guid clientId, ClientConfiguration config, string? createdBy = null) => throw new NotSupportedException();
        public Task<ClientConfiguration> UpdateClientAsync(Guid clientId, ClientConfiguration config, string? updatedBy = null) => throw new NotSupportedException();
        public Task<ClientConfiguration> PatchClientAsync(Guid clientId, Dictionary<string, object> updates, string? updatedBy = null) => throw new NotSupportedException();
        public Task DeleteClientConfigAsync(Guid clientId, string? deletedBy = null) => Task.CompletedTask;
        public Task ResetClientPropertyAsync(Guid clientId, string propertyName, string? resetBy = null) => Task.CompletedTask;
        public Task<SiteConfiguration?> GetSiteConfigAsync(Guid siteId) => Task.FromResult<SiteConfiguration?>(null);
        public Task<SiteConfiguration> CreateSiteConfigAsync(Guid siteId, SiteConfiguration config, string? createdBy = null) => throw new NotSupportedException();
        public Task<SiteConfiguration> UpdateSiteAsync(Guid siteId, SiteConfiguration config, string? updatedBy = null) => throw new NotSupportedException();
        public Task<SiteConfiguration> PatchSiteAsync(Guid siteId, Dictionary<string, object> updates, string? updatedBy = null) => throw new NotSupportedException();
        public Task DeleteSiteConfigAsync(Guid siteId, string? deletedBy = null) => Task.CompletedTask;
        public Task ResetSitePropertyAsync(Guid siteId, string propertyName, string? resetBy = null) => Task.CompletedTask;
        public Task<(bool IsValid, string[] Errors)> ValidateAsync(object config) => Task.FromResult((true, Array.Empty<string>()));
        public Task<(bool IsValid, string[] Errors)> ValidateJsonAsync(string objectType, string json) => Task.FromResult((true, Array.Empty<string>()));
    }

    private sealed class StubSecretProtector : ISecretProtector
    {
        public bool IsEnabled => true;
        public bool IsProtected(string? value) => false;
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string protectedText) => protectedText;
        public string UnprotectOrSelf(string? value) => value ?? string.Empty;
    }

    private sealed class StubRedisService : IRedisService
    {
        public bool IsConnected => false;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);
        public Task<long> IncrementAsync(string key) => Task.FromResult(0L);
        public Task<long> IncrementByAsync(string key, long amount) => Task.FromResult(0L);
        public Task SetAsync(string key, string value, int expirySeconds = 3600) => Task.CompletedTask;
        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(false);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(-1);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task DeleteByPrefixAsync(string prefix) => Task.CompletedTask;
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds) => Task.FromResult(true);
    }

    private sealed class StubNatsValidator : INatsConnectionValidator
    {
        public Task<(bool IsValid, string[] Errors)> ValidateConnectionAsync(string natsUrl, string? user = null, string? password = null, CancellationToken ct = default)
            => Task.FromResult((true, Array.Empty<string>()));
    }

    private static T CreateProxy<T>() where T : class => DispatchProxy.Create<T, AsyncNoopProxy>()!;

    private class AsyncNoopProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var rt = targetMethod?.ReturnType;
            if (rt == typeof(Task)) return Task.CompletedTask;
            if (rt is not null && rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = rt.GetGenericArguments()[0];
                var defaultVal = inner.IsValueType ? Activator.CreateInstance(inner) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [defaultVal]);
            }
            return null;
        }
    }

    private class AgentRepoProxy : DispatchProxy
    {
        public Agent? Agent { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IAgentRepository.GetByIdAsync))
                return Task.FromResult(Agent);
            return null;
        }
    }

    private class SiteRepoProxy : DispatchProxy
    {
        public Site? Site { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISiteRepository.GetByIdAsync))
                return Task.FromResult(Site);
            return null;
        }
    }
}
