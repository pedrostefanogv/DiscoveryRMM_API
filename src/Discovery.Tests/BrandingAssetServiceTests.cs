using System.Text;
using Discovery.Api.DependencyInjection;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Discovery.Tests;

[TestFixture]
public class BrandingAssetServiceTests
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] WebpMagic = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B', (byte)'P'];
    private static readonly byte[] IcoMagic = [0x00, 0x00, 0x01, 0x00, 0x01, 0x00];

    private string _tempDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "branding-asset-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Test]
    public async Task UploadAndDelete_LocalFallback_StoresSniffedAssetsAndUpdatesBrandingJson()
    {
        var configState = new FakeBrandingConfigState();
        var service = new BrandingAssetService(
            new UnconfiguredStorageFactory(),
            configState,
            configState,
            new FakeHostEnv(_tempDir));

        await using var pngStream = new MemoryStream(PngMagic);
        var upload = await service.UploadAsync("logo-light", pngStream, "admin");

        Assert.Multiple(() =>
        {
            Assert.That(upload.Slot, Is.EqualTo("logo-light"));
            Assert.That(upload.ContentType, Is.EqualTo("image/png"));
            Assert.That(upload.SizeBytes, Is.EqualTo(PngMagic.Length));
            Assert.That(upload.Url, Does.StartWith("/api/v1/public/branding/assets/logo-light?v="));
            Assert.That(upload.Settings.LogoLightUrl, Is.EqualTo(upload.Url));
        });

        var fetched = await service.GetAsync("logo-light");
        Assert.That(fetched, Is.Not.Null);
        Assert.That(fetched!.ContentType, Is.EqualTo("image/png"));
        Assert.That(fetched.Content, Is.EqualTo(PngMagic));

        // Replacing with WebP removes previous PNG file on disk
        await using var webpStream = new MemoryStream(WebpMagic);
        var replaced = await service.UploadAsync("logo-light", webpStream, "admin");
        Assert.That(replaced.ContentType, Is.EqualTo("image/webp"));
        Assert.That(File.Exists(Path.Combine(_tempDir, "App_Data", "branding", "logo-light.png")), Is.False);
        Assert.That(File.Exists(Path.Combine(_tempDir, "App_Data", "branding", "logo-light.webp")), Is.True);

        // Delete is idempotent and clears BrandingSettingsJson slot URL
        var deleted = await service.DeleteAsync("logo-light", "admin");
        Assert.That(deleted.Settings.LogoLightUrl, Is.Null);
        Assert.That(await service.GetAsync("logo-light"), Is.Null);

        var deletedAgain = await service.DeleteAsync("logo-light", "admin");
        Assert.That(deletedAgain.Settings.LogoLightUrl, Is.Null);
    }

    [Test]
    public async Task Upload_WhenObjectStorageConfigured_UsesObjectStorageAndCleansStaleExtensions()
    {
        var storage = new InMemoryObjectStorage();
        var configState = new FakeBrandingConfigState();
        var service = new BrandingAssetService(
            new ConfiguredStorageFactory(storage),
            configState,
            configState,
            new FakeHostEnv(_tempDir));

        await using var png = new MemoryStream(PngMagic);
        await service.UploadAsync("logo-dark", png, "admin");
        Assert.That(storage.Objects.ContainsKey("branding/logo-dark/logo-dark.png"), Is.True);

        await using var jpg = new MemoryStream(JpegMagic);
        var uploadedJpg = await service.UploadAsync("logo-dark", jpg, "admin");
        Assert.That(uploadedJpg.ContentType, Is.EqualTo("image/jpeg"));
        Assert.That(storage.Objects.ContainsKey("branding/logo-dark/logo-dark.png"), Is.False);
        Assert.That(storage.Objects.ContainsKey("branding/logo-dark/logo-dark.jpg"), Is.True);

        var fetched = await service.GetAsync("logo-dark");
        Assert.That(fetched, Is.Not.Null);
        Assert.That(fetched!.ContentType, Is.EqualTo("image/jpeg"));

        await service.DeleteAsync("logo-dark", "admin");
        Assert.That(storage.Objects.ContainsKey("branding/logo-dark/logo-dark.jpg"), Is.False);
    }

    [Test]
    public async Task Upload_AllowsIcoOnlyForFavicon_AndBlocksSvgAndOversizedPayloads()
    {
        var configState = new FakeBrandingConfigState();
        var service = new BrandingAssetService(
            new UnconfiguredStorageFactory(),
            configState,
            configState,
            new FakeHostEnv(_tempDir));

        // ICO allowed on favicon
        await using var ico = new MemoryStream(IcoMagic);
        var favResult = await service.UploadAsync("favicon", ico, "admin");
        Assert.That(favResult.ContentType, Is.EqualTo("image/x-icon"));

        // ICO rejected on logo slots
        await using var icoForLogo = new MemoryStream(IcoMagic);
        Assert.Throws<ArgumentException>(() =>
            service.UploadAsync("logo-light", icoForLogo, "admin").GetAwaiter().GetResult());

        // SVG / XML / HTML rejected (including BOM + whitespace)
        var svgPayloads = new[]
        {
            Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"),
            [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("  \n<?xml version=\"1.0\"?><svg/>")],
            Encoding.UTF8.GetBytes("<!DOCTYPE html><html></html>"),
            [0x01, 0x02, 0x03, 0x04]
        };

        foreach (var payload in svgPayloads)
        {
            await using var s = new MemoryStream(payload);
            _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await service.UploadAsync("logo-light", s, "admin"));
        }

        // Size limits: 1 MiB for logos, 256 KiB for favicon
        var overLogo = new byte[BrandingAssetService.MaxLogoSizeBytes + 1];
        Array.Copy(PngMagic, overLogo, PngMagic.Length);
        await using var overLogoStream = new MemoryStream(overLogo);
        _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.UploadAsync("logo-dark", overLogoStream, "admin"));

        var overFavicon = new byte[BrandingAssetService.MaxFaviconSizeBytes + 1];
        Array.Copy(PngMagic, overFavicon, PngMagic.Length);
        await using var overFaviconStream = new MemoryStream(overFavicon);
        _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.UploadAsync("favicon", overFaviconStream, "admin"));

        // Invalid slot rejected
        await using var validPng = new MemoryStream(PngMagic);
        _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.UploadAsync("../evil", validPng, "admin"));
    }

    [Test]
    public void AutoRegistration_RegistersIBrandingAssetServiceToBrandingAssetService()
    {
        var services = new ServiceCollection();
        var registrations = services.AddDiscoveryAutoRegisteredServices();
        Assert.That(
            registrations.Any(r => r.InterfaceType == typeof(IBrandingAssetService) && r.ImplementationType == typeof(BrandingAssetService)),
            Is.True);
    }

    [Test]
    public async Task UploadConcurrent_DoesNotOverwriteOtherSlotUrlsInBrandingSettingsJson()
    {
        var configState = new FakeBrandingConfigState();
        var service = new BrandingAssetService(
            new UnconfiguredStorageFactory(),
            configState,
            configState,
            new FakeHostEnv(_tempDir));

        await Task.WhenAll(
            Task.Run(async () =>
            {
                await using var s1 = new MemoryStream(PngMagic);
                await service.UploadAsync("logo-light", s1, "admin");
            }),
            Task.Run(async () =>
            {
                await using var s2 = new MemoryStream(WebpMagic);
                await service.UploadAsync("logo-dark", s2, "admin");
            }));

        var current = await configState.GetBrandingSettingsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(current.LogoLightUrl, Does.StartWith("/api/v1/public/branding/assets/logo-light?v="));
            Assert.That(current.LogoDarkUrl, Does.StartWith("/api/v1/public/branding/assets/logo-dark?v="));
        });
    }

    [Test]
    public async Task ResetServerAsync_DeletesOrphanedBrandingAssetsFromDiskAndObjectStorage()
    {
        var storage = new InMemoryObjectStorage();
        var factory = new ConfiguredStorageFactory(storage);
        var hostEnv = new FakeHostEnv(_tempDir);

        // Seed orphaned local files and object storage objects across all 3 slots
        var localDir = Path.Combine(_tempDir, "App_Data", "branding");
        Directory.CreateDirectory(localDir);
        await File.WriteAllBytesAsync(Path.Combine(localDir, "logo-light.png"), PngMagic);
        await File.WriteAllBytesAsync(Path.Combine(localDir, "favicon.ico"), IcoMagic);
        storage.Objects["branding/logo-dark/logo-dark.webp"] = (WebpMagic, "image/webp");
        storage.Objects["branding/favicon/favicon.png"] = (PngMagic, "image/png");

        var configService = new ConfigurationService(
            new InMemoryServerRepo(),
            CreateProxy<IClientConfigurationRepository>(),
            CreateProxy<ISiteConfigurationRepository>(),
            CreateProxy<ISiteRepository>(),
            CreateProxy<IConfigurationAuditService>(),
            CreateProxy<IConfigurationResolver>(),
            new NoopSecretProtector(),
            CreateProxy<IRedisService>(),
            CreateProxy<INatsConnectionValidator>(),
            objectStorageFactory: factory,
            objectStorageHealth: null,
            hostEnvironment: hostEnv);

        var reset = await configService.ResetServerAsync("admin");

        Assert.Multiple(() =>
        {
            Assert.That(reset.BrandingSettingsJson, Is.EqualTo(string.Empty));
            Assert.That(File.Exists(Path.Combine(localDir, "logo-light.png")), Is.False);
            Assert.That(File.Exists(Path.Combine(localDir, "favicon.ico")), Is.False);
            Assert.That(storage.Objects, Is.Empty);
        });
    }

    [Test]
    public void DependencyInjection_ResolvesConfigurationServiceAndBrandingAssetServiceWithoutCycle()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton<IHostEnvironment>(new FakeHostEnv(_tempDir));
        services.AddSingleton<ISecretProtector, NoopSecretProtector>();
        services.AddScoped(_ => CreateProxy<IRedisService>());
        services.AddScoped(_ => CreateProxy<IServerConfigurationRepository>());
        services.AddScoped(_ => CreateProxy<IClientConfigurationRepository>());
        services.AddScoped(_ => CreateProxy<ISiteConfigurationRepository>());
        services.AddScoped(_ => CreateProxy<ISiteRepository>());
        services.AddScoped(_ => CreateProxy<IConfigurationAuditService>());
        services.AddScoped(_ => CreateProxy<INatsConnectionValidator>());
        services.AddScoped(_ => CreateProxy<IObjectStorageProviderFactory>());
        services.AddScoped<IConfigurationResolver>(_ => CreateProxy<IConfigurationResolver>());
        services.AddScoped<IConfigurationService, ConfigurationService>();
        services.AddScoped<IBrandingAssetService, BrandingAssetService>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        using var scope = provider.CreateScope();

        Assert.Multiple(() =>
        {
            Assert.That(scope.ServiceProvider.GetRequiredService<IConfigurationService>(), Is.Not.Null);
            Assert.That(scope.ServiceProvider.GetRequiredService<IBrandingAssetService>(), Is.Not.Null);
        });
    }

    private sealed class FakeHostEnv(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Discovery.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class UnconfiguredStorageFactory : IObjectStorageProviderFactory
    {
        public IObjectStorageService CreateObjectStorageService() => throw new ObjectStorageNotConfiguredException("not configured");
        public Task<IObjectStorageService> CreateObjectStorageServiceAsync(CancellationToken cancellationToken = default) => throw new ObjectStorageNotConfiguredException("not configured");
        public Task<List<string>> ValidateConfigurationAsync() => Task.FromResult(new List<string>());
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<ObjectStorageEffectiveSettings> ResolveEffectiveSettingsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ObjectStorageEffectiveSettings(new ObjectStorageSettings(), false, false));
    }

    private sealed class ConfiguredStorageFactory(IObjectStorageService storage) : IObjectStorageProviderFactory
    {
        public IObjectStorageService CreateObjectStorageService() => storage;
        public Task<IObjectStorageService> CreateObjectStorageServiceAsync(CancellationToken cancellationToken = default) => Task.FromResult(storage);
        public Task<List<string>> ValidateConfigurationAsync() => Task.FromResult(new List<string>());
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<ObjectStorageEffectiveSettings> ResolveEffectiveSettingsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ObjectStorageEffectiveSettings(new ObjectStorageSettings { BucketName = "b", Endpoint = "https://s3", AccessKey = "a", SecretKey = "s" }, false, true));
    }

    private sealed class InMemoryObjectStorage : IObjectStorageService
    {
        public Dictionary<string, (byte[] Data, string ContentType)> Objects { get; } = new(StringComparer.Ordinal);

        public async Task<StorageObject> UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            Objects[objectKey] = (bytes, contentType);
            return new StorageObject { ObjectKey = objectKey, ContentType = contentType, SizeBytes = bytes.Length };
        }

        public Task<Stream> DownloadAsync(string objectKey, CancellationToken cancellationToken = default)
            => Objects.TryGetValue(objectKey, out var entry)
                ? Task.FromResult<Stream>(new MemoryStream(entry.Data, writable: false))
                : throw new FileNotFoundException(objectKey);

        public Task DownloadToAsync(string objectKey, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default) => Task.FromResult(Objects.ContainsKey(objectKey));
        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default) { Objects.Remove(objectKey); return Task.CompletedTask; }
        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> GetPresignedDownloadUrlAsync(string objectKey, int ttlHours, CancellationToken cancellationToken = default) => Task.FromResult("https://signed");
        public Task<string> GetPresignedUploadUrlAsync(string objectKey, int ttlMinutes, string contentType, CancellationToken cancellationToken = default) => Task.FromResult("https://upload");
        public Task<StorageObject?> GetMetadataAsync(string objectKey, CancellationToken cancellationToken = default) => Task.FromResult<StorageObject?>(null);
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeBrandingConfigState : IConfigurationService, IConfigurationResolver
    {
        public ServerConfiguration Server { get; } = new() { Id = Guid.NewGuid() };

        public Task<ServerConfiguration> GetServerConfigAsync() => Task.FromResult(Server);
        public Task<ServerConfiguration> GetServerAsync() => Task.FromResult(Server);

        public Task<ServerConfiguration> PatchServerAsync(Dictionary<string, object> updates, string? updatedBy = null)
        {
            if (updates.TryGetValue(nameof(ServerConfiguration.BrandingSettingsJson), out var value))
                Server.BrandingSettingsJson = value?.ToString() ?? string.Empty;
            return Task.FromResult(Server);
        }

        public Task<BrandingSettings> GetBrandingSettingsAsync()
            => Task.FromResult(BrandingSettingsValidator.DeserializeNormalized(Server.BrandingSettingsJson));

        public Task<ServerConfiguration> ResetServerAsync(string? resetBy = null) => Task.FromResult(Server);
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
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => Task.FromResult<ClientConfiguration?>(null);
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => Task.FromResult<SiteConfiguration?>(null);
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null) => Task.FromResult<T?>(default);
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => Task.FromResult<T?>(null);
        public Task<AIIntegrationSettings> GetAISettingsAsync() => Task.FromResult(new AIIntegrationSettings());
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => Task.FromResult(new ResolvedConfiguration());
        public Task<Discovery.Core.Configuration.BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => Task.FromResult(new Discovery.Core.Configuration.BackgroundProcessingSettings());
        public Task ValidateInheritanceAsync() => Task.CompletedTask;
        public void ClearCache() { }
    }

    private sealed class InMemoryServerRepo : IServerConfigurationRepository
    {
        public ServerConfiguration Config { get; set; } = new() { Id = Guid.NewGuid(), BrandingSettingsJson = "{\"applicationName\":\"Old\"}" };
        public Task<ServerConfiguration?> GetAsync() => Task.FromResult<ServerConfiguration?>(Config);
        public Task<ServerConfiguration> GetOrCreateDefaultAsync() => Task.FromResult(Config);
        public Task UpdateAsync(ServerConfiguration config) { Config = config; return Task.CompletedTask; }
        public Task<bool> ExistsAsync() => Task.FromResult(true);
    }

    private sealed class NoopSecretProtector : ISecretProtector
    {
        public bool IsEnabled => true;
        public bool IsProtected(string? value) => false;
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string protectedText) => protectedText;
        public string UnprotectOrSelf(string? value) => value ?? string.Empty;
    }

    private static T CreateProxy<T>() where T : class => System.Reflection.DispatchProxy.Create<T, AsyncNoopProxy>()!;

    private class AsyncNoopProxy : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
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
}
