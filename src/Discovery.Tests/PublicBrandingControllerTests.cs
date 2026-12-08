using System.Reflection;
using System.Text.Json;
using Discovery.Api.Controllers;
using Discovery.Api.Filters;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Tests;

[TestFixture]
public class PublicBrandingControllerTests
{
    [Test]
    public async Task GetBranding_ReturnsCanonicalJsonWithCacheAndSupports304Etag()
    {
        var branding = new BrandingSettings
        {
            ApplicationName = "Acme Cloud",
            PrimaryColor = "#112233",
            SecondaryColor = "#445566",
            LogoLightUrl = "/api/v1/public/branding/assets/logo-light?v=abc123",
            ShowLoginFeatureCards = false,
        };

        var controller = new PublicBrandingController(
            new StubConfigResolver(branding),
            new StubBrandingAssetService(null))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // AllowAnonymous attribute verified
        Assert.That(typeof(PublicBrandingController).GetCustomAttribute<AllowAnonymousAttribute>(), Is.Not.Null);

        var result = await controller.GetBranding();
        Assert.That(result, Is.InstanceOf<ContentResult>());
        var contentResult = (ContentResult)result;
        Assert.That(contentResult.ContentType, Is.EqualTo("application/json; charset=utf-8"));
        Assert.That(controller.Response.Headers.CacheControl.ToString(), Is.EqualTo("public, max-age=60"));

        var etag = controller.Response.Headers.ETag.ToString();
        Assert.That(etag, Does.StartWith("\""));

        var json = JsonDocument.Parse(contentResult.Content!).RootElement;
        Assert.That(json.GetProperty("applicationName").GetString(), Is.EqualTo("Acme Cloud"));
        Assert.That(json.GetProperty("showLoginFeatureCards").GetBoolean(), Is.False);

        // Matching quoted ETag -> 304
        var ctx304 = new DefaultHttpContext();
        ctx304.Request.Headers.IfNoneMatch = etag;
        controller.ControllerContext = new ControllerContext { HttpContext = ctx304 };
        var notModified = await controller.GetBranding();
        Assert.That(notModified, Is.InstanceOf<StatusCodeResult>());
        Assert.That(((StatusCodeResult)notModified).StatusCode, Is.EqualTo(StatusCodes.Status304NotModified));

        // Weak ETag W/"..." -> 304
        var ctxWeak = new DefaultHttpContext();
        ctxWeak.Request.Headers.IfNoneMatch = $"\"other\", W/{etag}";
        controller.ControllerContext = new ControllerContext { HttpContext = ctxWeak };
        var weak304 = await controller.GetBranding();
        Assert.That(((StatusCodeResult)weak304).StatusCode, Is.EqualTo(StatusCodes.Status304NotModified));

        // Non-matching ETag -> 200
        var ctxMiss = new DefaultHttpContext();
        ctxMiss.Request.Headers.IfNoneMatch = "\"mismatch\"";
        controller.ControllerContext = new ControllerContext { HttpContext = ctxMiss };
        var missResult = await controller.GetBranding();
        Assert.That(missResult, Is.InstanceOf<ContentResult>());
    }

    [Test]
    public async Task GetBrandingAsset_HandlesSlotValidationHeadersCacheAnd304()
    {
        var asset = new BrandingAssetContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], "image/png", "deadbeef01234567");
        var controller = new PublicBrandingController(
            new StubConfigResolver(new BrandingSettings()),
            new StubBrandingAssetService(asset))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var invalid = await controller.GetBrandingAsset("bad-slot", CancellationToken.None);
        Assert.That(invalid, Is.InstanceOf<BadRequestObjectResult>());

        // With ?v= -> immutable 1-year cache + nosniff
        controller.HttpContext.Request.QueryString = new QueryString("?v=deadbeef");
        var okVersioned = await controller.GetBrandingAsset("logo-light", CancellationToken.None);
        Assert.That(okVersioned, Is.InstanceOf<FileContentResult>());
        Assert.Multiple(() =>
        {
            Assert.That(controller.Response.Headers["X-Content-Type-Options"].ToString(), Is.EqualTo("nosniff"));
            Assert.That(controller.Response.Headers.CacheControl.ToString(), Is.EqualTo("public, max-age=31536000, immutable"));
            Assert.That(controller.Response.Headers.ETag.ToString(), Is.EqualTo("\"deadbeef01234567\""));
        });

        // Without ?v= -> short cache
        var ctxNoVersion = new DefaultHttpContext();
        controller.ControllerContext = new ControllerContext { HttpContext = ctxNoVersion };
        await controller.GetBrandingAsset("logo-light", CancellationToken.None);
        Assert.That(controller.Response.Headers.CacheControl.ToString(), Is.EqualTo("public, max-age=60"));

        // Matching ETag -> 304
        var ctx304 = new DefaultHttpContext();
        ctx304.Request.Headers.IfNoneMatch = "\"deadbeef01234567\"";
        controller.ControllerContext = new ControllerContext { HttpContext = ctx304 };
        var res304 = await controller.GetBrandingAsset("logo-light", CancellationToken.None);
        Assert.That(((StatusCodeResult)res304).StatusCode, Is.EqualTo(StatusCodes.Status304NotModified));

        // Missing asset -> 404
        var missingController = new PublicBrandingController(
            new StubConfigResolver(new BrandingSettings()),
            new StubBrandingAssetService(null))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var notFound = await missingController.GetBrandingAsset("favicon", CancellationToken.None);
        Assert.That(notFound, Is.InstanceOf<NotFoundResult>());
    }

    [Test]
    public async Task GetWebManifest_ReturnsDynamicManifestWithCacheAndSupports304Etag()
    {
        var branding = new BrandingSettings
        {
            ApplicationName = "Acme Enterprise Monitor",
            LoginSubtitle = "Portal de TI gerenciado",
            PrimaryColor = "#2563eb",
            SidebarColor = "#111827",
            FaviconUrl = "/api/v1/public/branding/assets/favicon?v=cafebabe",
        };

        var controller = new PublicBrandingController(
            new StubConfigResolver(branding),
            new StubBrandingAssetService(null))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.GetWebManifest();
        Assert.That(result, Is.InstanceOf<ContentResult>());
        var content = (ContentResult)result;
        Assert.That(content.ContentType, Is.EqualTo("application/manifest+json; charset=utf-8"));
        Assert.That(controller.Response.Headers.CacheControl.ToString(), Is.EqualTo("public, max-age=60"));

        var etag = controller.Response.Headers.ETag.ToString();
        Assert.That(etag, Does.StartWith("\""));

        var doc = JsonDocument.Parse(content.Content!).RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(doc.GetProperty("name").GetString(), Is.EqualTo("Acme Enterprise Monitor"));
            Assert.That(doc.GetProperty("short_name").GetString(), Is.EqualTo("Acme"));
            Assert.That(doc.GetProperty("description").GetString(), Is.EqualTo("Portal de TI gerenciado"));
            Assert.That(doc.GetProperty("theme_color").GetString(), Is.EqualTo("#2563eb"));
            Assert.That(doc.GetProperty("background_color").GetString(), Is.EqualTo("#111827"));
            Assert.That(doc.GetProperty("icons").GetArrayLength(), Is.EqualTo(3));
            Assert.That(doc.GetProperty("icons")[0].GetProperty("src").GetString(),
                Is.EqualTo("/api/v1/public/branding/assets/favicon?v=cafebabe"));
        });

        var ctx304 = new DefaultHttpContext();
        ctx304.Request.Headers.IfNoneMatch = etag;
        controller.ControllerContext = new ControllerContext { HttpContext = ctx304 };
        var notModified = await controller.GetWebManifest();
        Assert.That(((StatusCodeResult)notModified).StatusCode, Is.EqualTo(StatusCodes.Status304NotModified));
    }

    [Test]
    public void ProgramCs_RegistersIBrandingAssetServiceExplicitly()
    {
        var programPath = Path.GetFullPath(Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "Discovery.Api", "Program.cs"));
        Assert.That(File.Exists(programPath), Is.True, $"Program.cs não encontrado em {programPath}");
        var content = File.ReadAllText(programPath);
        Assert.That(content, Does.Contain("AddScoped<IBrandingAssetService, BrandingAssetService>()"));
    }

    [Test]
    public async Task ConfigurationService_PatchServerBranding_PublishesGlobalConfigurationSyncInvalidation()
    {
        var serverConfig = new ServerConfiguration();
        var serverRepo = new StubServerConfigRepo(serverConfig);
        var syncPublisher = new RecordingSyncInvalidationPublisher();

        var service = new ConfigurationService(
            serverRepo,
            CreateProxy<IClientConfigurationRepository>(),
            CreateProxy<ISiteConfigurationRepository>(),
            CreateProxy<ISiteRepository>(),
            CreateProxy<IConfigurationAuditService>(),
            new StubConfigResolver(new BrandingSettings()),
            CreateProxy<ISecretProtector>(),
            CreateProxy<IRedisService>(),
            CreateProxy<INatsConnectionValidator>(),
            syncInvalidationPublisher: syncPublisher);

        var payload = BrandingSettingsValidator.ToCanonicalJson(new BrandingSettings
        {
            ApplicationName = "Acme RMM",
            PrimaryColor = "#2563eb",
        });

        await service.PatchServerAsync(
            new Dictionary<string, object>
            {
                [nameof(ServerConfiguration.BrandingSettingsJson)] = payload,
            },
            updatedBy: "admin@acme.test");

        Assert.That(syncPublisher.Calls, Has.Count.EqualTo(1));
        Assert.That(syncPublisher.Calls[0].Resource, Is.EqualTo(SyncResourceType.Configuration));
        Assert.That(syncPublisher.Calls[0].Reason, Is.EqualTo("branding_updated"));
    }

    [Test]
    public void ConfigurationsController_BrandingAssetEndpoints_HaveServerConfigEditGlobalPermission()
    {
        var uploadData = typeof(ConfigurationsController)
            .GetMethod(nameof(ConfigurationsController.UploadBrandingAsset))!
            .CustomAttributes
            .FirstOrDefault(a => a.AttributeType == typeof(RequirePermissionAttribute));
        var deleteData = typeof(ConfigurationsController)
            .GetMethod(nameof(ConfigurationsController.DeleteBrandingAsset))!
            .CustomAttributes
            .FirstOrDefault(a => a.AttributeType == typeof(RequirePermissionAttribute));

        Assert.Multiple(() =>
        {
            Assert.That(uploadData, Is.Not.Null);
            Assert.That(uploadData!.ConstructorArguments, Has.Count.EqualTo(3));
            Assert.That((ResourceType)uploadData.ConstructorArguments[0].Value!, Is.EqualTo(ResourceType.ServerConfig));
            Assert.That((ActionType)uploadData.ConstructorArguments[1].Value!, Is.EqualTo(ActionType.Edit));
            Assert.That((ScopeSource)uploadData.ConstructorArguments[2].Value!, Is.EqualTo(ScopeSource.Global));

            Assert.That(deleteData, Is.Not.Null);
            Assert.That(deleteData!.ConstructorArguments, Has.Count.EqualTo(3));
            Assert.That((ResourceType)deleteData.ConstructorArguments[0].Value!, Is.EqualTo(ResourceType.ServerConfig));
            Assert.That((ActionType)deleteData.ConstructorArguments[1].Value!, Is.EqualTo(ActionType.Edit));
            Assert.That((ScopeSource)deleteData.ConstructorArguments[2].Value!, Is.EqualTo(ScopeSource.Global));
        });
    }

    [Test]
    public async Task PublicDownloadController_GetPortal_ExposesBrandingFieldsWithFallbacks()
    {
        var branding = new BrandingSettings
        {
            ApplicationName = "Acme Portal",
            CompanyName = "Acme Corp",
            LogoUrl = "",
            LogoLightUrl = "https://cdn.acme.com/light.png",
            LogoDarkUrl = "https://cdn.acme.com/dark.png",
            PrimaryColor = "#123456",
            SecondaryColor = "#654321",
        };

        var dbOptions = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase("portal-branding-" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new DiscoveryDbContext(dbOptions);

        var controller = new PublicDownloadController(
            CreateProxy<IManagedFileService>(),
            CreateProxy<IFileLinkService>(),
            new StubConfigResolver(branding, portalEnabled: false),
            CreateProxy<IAgentPackageService>(),
            CreateProxy<IObjectStorageProviderFactory>(),
            db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.GetPortal(null, null);
        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = (PublicPortalDto)((OkObjectResult)result).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(dto.Enabled, Is.False);
            Assert.That(dto.BrandName, Is.EqualTo("Acme Portal"));
            Assert.That(dto.LogoUrl, Is.EqualTo("https://cdn.acme.com/light.png"));
            Assert.That(dto.LogoLightUrl, Is.EqualTo("https://cdn.acme.com/light.png"));
            Assert.That(dto.LogoDarkUrl, Is.EqualTo("https://cdn.acme.com/dark.png"));
            Assert.That(dto.PrimaryColor, Is.EqualTo("#123456"));
            Assert.That(dto.SecondaryColor, Is.EqualTo("#654321"));
        });
    }

    private sealed class RecordingSyncInvalidationPublisher : ISyncInvalidationPublisher
    {
        public List<(SyncResourceType Resource, string Reason)> Calls { get; } = [];

        public Task PublishGlobalAsync(
            SyncResourceType resource,
            string reason,
            AppInstallationType? installationType = null,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((resource, reason));
            return Task.CompletedTask;
        }

        public Task PublishByScopeAsync(
            SyncResourceType resource,
            AppApprovalScopeType scopeType,
            Guid? scopeId,
            string reason,
            AppInstallationType? installationType = null,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class StubServerConfigRepo(ServerConfiguration config) : IServerConfigurationRepository
    {
        public Task<ServerConfiguration?> GetAsync() => Task.FromResult<ServerConfiguration?>(config);
        public Task<ServerConfiguration> GetOrCreateDefaultAsync() => Task.FromResult(config);
        public Task UpdateAsync(ServerConfiguration updated) => Task.CompletedTask;
        public Task<bool> ExistsAsync() => Task.FromResult(true);
    }

    private sealed class StubBrandingAssetService(BrandingAssetContent? asset) : IBrandingAssetService
    {
        public bool IsValidSlot(string? slot) => slot is "logo-light" or "logo-dark" or "favicon";
        public Task<BrandingAssetUploadResult> UploadAsync(string slot, Stream content, string? updatedBy = null, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<BrandingAssetDeleteResult> DeleteAsync(string slot, string? updatedBy = null, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<BrandingAssetContent?> GetAsync(string slot, CancellationToken ct = default)
            => Task.FromResult(asset);
    }

    private sealed class StubConfigResolver(BrandingSettings branding, bool portalEnabled = true) : IConfigurationResolver
    {
        public Task<ServerConfiguration> GetServerAsync() => Task.FromResult(new ServerConfiguration
        {
            PublicDownloadPageEnabled = portalEnabled,
            PublicDownloadZeroTouchEnabled = false,
        });
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => Task.FromResult<ClientConfiguration?>(null);
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => Task.FromResult<SiteConfiguration?>(null);
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null) => Task.FromResult<T?>(default);
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => Task.FromResult<T?>(null);
        public Task<BrandingSettings> GetBrandingSettingsAsync() => Task.FromResult(branding);
        public Task<AIIntegrationSettings> GetAISettingsAsync() => Task.FromResult(new AIIntegrationSettings());
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => Task.FromResult(new ResolvedConfiguration());
        public Task<Discovery.Core.Configuration.BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => Task.FromResult(new Discovery.Core.Configuration.BackgroundProcessingSettings());
        public Task ValidateInheritanceAsync() => Task.CompletedTask;
        public void ClearCache() { }
    }

    private static T CreateProxy<T>() where T : class => DispatchProxy.Create<T, NoopProxy>()!;

    private class NoopProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var rt = targetMethod?.ReturnType;
            if (rt == typeof(Task)) return Task.CompletedTask;
            if (rt == typeof(Task<bool>)) return Task.FromResult(false);
            if (rt == typeof(Task<string?>)) return Task.FromResult<string?>(null);
            if (rt is not null && rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = rt.GetGenericArguments()[0];
                var defaultVal = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(resultType).Invoke(null, [defaultVal]);
            }
            return null;
        }
    }
}
