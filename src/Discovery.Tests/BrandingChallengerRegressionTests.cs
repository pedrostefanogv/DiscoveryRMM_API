using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Api.Controllers;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.AgentAuth.Configuration;
using Discovery.Core.Cqrs.Configurations.Commands;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.AgentAuth.Handlers;
using Discovery.Infrastructure.Cqrs.Configurations;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Email;
using Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

[TestFixture]
public class BrandingChallengerRegressionTests
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] WebpMagic = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B', (byte)'P'];
    private static readonly byte[] IcoMagic = [0x00, 0x00, 0x01, 0x00, 0x01, 0x00];

    private string _tempDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "branding-challenger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ── 1. Magic-byte, size boundary & HTTP lifecycle ─────────────────────────

    [Test]
    public async Task AssetUpload_ExactMaxSizePasses_AndPlusOneByteRejects()
    {
        var state = new FakeBrandingConfigState();
        var service = new BrandingAssetService(
            new UnconfiguredStorageFactory(),
            state,
            state,
            new FakeHostEnv(_tempDir));

        // Logo: exact 1 MiB passes, 1 MiB + 1 rejects
        var exactLogo = new byte[BrandingAssetService.MaxLogoSizeBytes];
        Array.Copy(PngMagic, exactLogo, PngMagic.Length);
        await using (var exactLogoStream = new MemoryStream(exactLogo))
        {
            var res = await service.UploadAsync("logo-light", exactLogoStream, "challenger");
            Assert.That(res.SizeBytes, Is.EqualTo(BrandingAssetService.MaxLogoSizeBytes));
            Assert.That(res.ContentType, Is.EqualTo("image/png"));
        }

        var overLogo = new byte[BrandingAssetService.MaxLogoSizeBytes + 1];
        Array.Copy(PngMagic, overLogo, PngMagic.Length);
        await using (var overLogoStream = new MemoryStream(overLogo))
        {
            _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await service.UploadAsync("logo-light", overLogoStream, "challenger"));
        }

        // Favicon: exact 256 KiB passes, 256 KiB + 1 rejects
        var exactFavicon = new byte[BrandingAssetService.MaxFaviconSizeBytes];
        Array.Copy(IcoMagic, exactFavicon, IcoMagic.Length);
        await using (var exactFavStream = new MemoryStream(exactFavicon))
        {
            var res = await service.UploadAsync("favicon", exactFavStream, "challenger");
            Assert.That(res.SizeBytes, Is.EqualTo(BrandingAssetService.MaxFaviconSizeBytes));
            Assert.That(res.ContentType, Is.EqualTo("image/x-icon"));
        }

        var overFavicon = new byte[BrandingAssetService.MaxFaviconSizeBytes + 1];
        Array.Copy(IcoMagic, overFavicon, IcoMagic.Length);
        await using (var overFavStream = new MemoryStream(overFavicon))
        {
            _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await service.UploadAsync("favicon", overFavStream, "challenger"));
        }
    }

    [Test]
    public async Task AssetUpload_RejectsRiffWaveSpoof_TruncatedMagic_AndSvgVariants()
    {
        var state = new FakeBrandingConfigState();
        var service = new BrandingAssetService(
            new UnconfiguredStorageFactory(),
            state,
            state,
            new FakeHostEnv(_tempDir));

        var maliciousPayloads = new (string Label, byte[] Bytes)[]
        {
            ("RIFF/WAVE spoofed as WebP", [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00, (byte)'W', (byte)'A', (byte)'V', (byte)'E', 0x66, 0x6D, 0x74, 0x20]),
            ("UTF-8 BOM + <svg", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>")]),
            ("UTF-16 LE BOM + <svg", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>")]),
            ("UTF-16 BE BOM + <svg", [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>")]),
            ("Leading XML comment + <svg", Encoding.UTF8.GetBytes("<!-- benign comment --><svg onload=\"alert(1)\"/>")),
            ("UTF-8 BOM + whitespace + comment + <svg", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("  \r\n<!-- x --><svg/>")]),
            ("Truncated PNG (7 bytes)", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A]),
            ("Truncated JPEG (2 bytes)", [0xFF, 0xD8]),
            ("Truncated WebP (11 bytes)", [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B']),
            ("Truncated ICO (4 bytes)", [0x00, 0x00, 0x01, 0x00]),
        };

        foreach (var (label, bytes) in maliciousPayloads)
        {
            await using var stream = new MemoryStream(bytes);
            _ = await Assert.ThrowsAsync<ArgumentException>(
                async () => await service.UploadAsync("logo-light", stream, "challenger"),
                $"Expected '{label}' to be rejected.");
        }

        // Magic bytes take precedence over spoofed filename/Content-Type on controller upload
        var controller = CreateConfigurationsController(state);
        await using var pngStream = new MemoryStream(PngMagic);
        var spoofedFormFile = new FormFile(pngStream, 0, PngMagic.Length, "file", "evil.svg")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/svg+xml"
        };

        var uploadAction = await controller.UploadBrandingAsset("logo-dark", spoofedFormFile, service, CancellationToken.None);
        Assert.That(uploadAction, Is.InstanceOf<OkObjectResult>());
        var uploadResult = (BrandingAssetUploadResult)((OkObjectResult)uploadAction).Value!;
        Assert.That(uploadResult.ContentType, Is.EqualTo("image/png"));
    }

    [Test]
    public async Task AssetLifecycle_PostThenGetThenDeleteThenGet404()
    {
        var host = new FullConfigHost(_tempDir);

        // 1. POST upload
        string uploadedSha256;
        using (var scope1 = host.CreateScope())
        {
            var configController = CreateConfigurationsController(scope1.Resolver, scope1.Db);
            await using var webpStream = new MemoryStream(WebpMagic);
            var formFile = new FormFile(webpStream, 0, WebpMagic.Length, "file", "brand.webp")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/webp"
            };

            var postResult = await configController.UploadBrandingAsset("logo-light", formFile, scope1.AssetService, CancellationToken.None);
            Assert.That(postResult, Is.InstanceOf<OkObjectResult>());
            var uploaded = (BrandingAssetUploadResult)((OkObjectResult)postResult).Value!;
            Assert.That(uploaded.Slot, Is.EqualTo("logo-light"));
            Assert.That(uploaded.Settings.LogoLightUrl, Is.EqualTo(uploaded.Url));
            uploadedSha256 = uploaded.Sha256;
        }

        // 2. GET asset (200 OK with expected Content-Type, nosniff, ETag, Cache-Control)
        using (var scope2 = host.CreateScope())
        {
            var getCtx = new DefaultHttpContext();
            getCtx.Request.QueryString = new QueryString($"?v={uploadedSha256[..16]}");
            var publicController = new PublicBrandingController(scope2.Resolver, scope2.AssetService)
            {
                ControllerContext = new ControllerContext { HttpContext = getCtx }
            };
            var getResult = await publicController.GetBrandingAsset("logo-light", CancellationToken.None);
            Assert.That(getResult, Is.InstanceOf<FileContentResult>());
            var fileResult = (FileContentResult)getResult;
            Assert.Multiple(() =>
            {
                Assert.That(fileResult.ContentType, Is.EqualTo("image/webp"));
                Assert.That(fileResult.FileContents, Is.EqualTo(WebpMagic));
                Assert.That(publicController.Response.Headers["X-Content-Type-Options"].ToString(), Is.EqualTo("nosniff"));
                Assert.That(publicController.Response.Headers.ETag.ToString(), Is.EqualTo($"\"{uploadedSha256}\""));
                Assert.That(publicController.Response.Headers.CacheControl.ToString(), Is.EqualTo("public, max-age=31536000, immutable"));
            });
        }

        // 3. DELETE asset
        using (var scope3 = host.CreateScope())
        {
            var configController = CreateConfigurationsController(scope3.Resolver, scope3.Db);
            var deleteResult = await configController.DeleteBrandingAsset("logo-light", scope3.AssetService, CancellationToken.None);
            Assert.That(deleteResult, Is.InstanceOf<OkObjectResult>());
            var deleted = (BrandingAssetDeleteResult)((OkObjectResult)deleteResult).Value!;
            Assert.That(deleted.Settings.LogoLightUrl, Is.Null);
        }

        // 4. GET after DELETE -> 404
        using (var scope4 = host.CreateScope())
        {
            var publicController = new PublicBrandingController(scope4.Resolver, scope4.AssetService)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            var afterDelete = await publicController.GetBrandingAsset("logo-light", CancellationToken.None);
            Assert.That(afterDelete, Is.InstanceOf<NotFoundResult>());
        }
    }

    [Test]
    public async Task ConcurrentSameSlotUploadAndDelete_KeepStoredAssetAndBrandingUrlConsistent()
    {
        var storage = new YieldingObjectStorage();
        var state = new FakeBrandingConfigState();
        var service = new BrandingAssetService(
            new ConfiguredStorageFactory(storage),
            state,
            state,
            new FakeHostEnv(_tempDir));

        var pngPayload = PngMagic.Concat(Enumerable.Repeat((byte)0x11, 64)).ToArray();

        for (var round = 0; round < 30; round++)
        {
            var uploadTask = Task.Run(async () =>
            {
                await using var s = new MemoryStream(pngPayload);
                await service.UploadAsync("logo-light", s, "user-a");
            });
            var deleteTask = Task.Run(async () =>
            {
                await Task.Yield();
                await service.DeleteAsync("logo-light", "user-b");
            });

            await Task.WhenAll(uploadTask, deleteTask);

            var current = await state.GetBrandingSettingsAsync();
            var stored = await service.GetAsync("logo-light");
            if (stored is null)
            {
                Assert.That(current.LogoLightUrl, Is.Null,
                    $"Round {round}: asset is absent (404) but LogoLightUrl is still '{current.LogoLightUrl}'.");
            }
            else
            {
                Assert.That(current.LogoLightUrl, Is.EqualTo($"/api/v1/public/branding/assets/logo-light?v={stored.Sha256[..16]}"),
                    $"Round {round}: LogoLightUrl ({current.LogoLightUrl}) does not match stored asset sha256 ({stored.Sha256[..16]}).");
            }
        }
    }

    // ── 2. ETag / If-None-Match & cache invalidation ──────────────────────────

    [Test]
    public async Task ETag_WeakMultiTagWildcard_AndInvalidationAfterPatchAndReset()
    {
        var host = new FullConfigHost(_tempDir);

        // Initial GET branding -> ETag 1
        string etag1;
        using (var s1 = host.CreateScope())
        {
            var publicController = new PublicBrandingController(s1.Resolver, s1.AssetService)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            var initialRes = await publicController.GetBranding();
            Assert.That(initialRes, Is.InstanceOf<ContentResult>());
            etag1 = publicController.Response.Headers.ETag.ToString();
            Assert.That(etag1, Does.StartWith("\""));

            // Weak ETag & multi-tag If-None-Match -> 304
            var ctxWeakMulti = new DefaultHttpContext();
            ctxWeakMulti.Request.Headers.IfNoneMatch = $"\"stale-a\", W/{etag1}, \"stale-b\"";
            publicController.ControllerContext = new ControllerContext { HttpContext = ctxWeakMulti };
            var weak304 = await publicController.GetBranding();
            Assert.That(((StatusCodeResult)weak304).StatusCode, Is.EqualTo(StatusCodes.Status304NotModified));

            // Wildcard * -> 304
            var ctxWildcard = new DefaultHttpContext();
            ctxWildcard.Request.Headers.IfNoneMatch = "*";
            publicController.ControllerContext = new ControllerContext { HttpContext = ctxWildcard };
            var wildcard304 = await publicController.GetBranding();
            Assert.That(((StatusCodeResult)wildcard304).StatusCode, Is.EqualTo(StatusCodes.Status304NotModified));
        }

        // PatchServerAsync -> ETag changes & old ETag does NOT return 304
        using (var s2 = host.CreateScope())
        {
            await s2.ConfigService.PatchServerAsync(new Dictionary<string, object>
            {
                ["brandingSettingsJson"] = "{\"applicationName\":\"Challenger Brand\",\"primaryColor\":\"#123\"}"
            }, "challenger");
        }

        string etag2;
        using (var s3 = host.CreateScope())
        {
            var ctxAfterPatchWithOldEtag = new DefaultHttpContext();
            ctxAfterPatchWithOldEtag.Request.Headers.IfNoneMatch = etag1;
            var publicController = new PublicBrandingController(s3.Resolver, s3.AssetService)
            {
                ControllerContext = new ControllerContext { HttpContext = ctxAfterPatchWithOldEtag }
            };
            var afterPatch = await publicController.GetBranding();
            Assert.That(afterPatch, Is.InstanceOf<ContentResult>());
            etag2 = publicController.Response.Headers.ETag.ToString();
            Assert.That(etag2, Is.Not.EqualTo(etag1));

            // New ETag returns 304
            var ctxAfterPatchWithNewEtag = new DefaultHttpContext();
            ctxAfterPatchWithNewEtag.Request.Headers.IfNoneMatch = $"W/{etag2}";
            publicController.ControllerContext = new ControllerContext { HttpContext = ctxAfterPatchWithNewEtag };
            var patch304 = await publicController.GetBranding();
            Assert.That(((StatusCodeResult)patch304).StatusCode, Is.EqualTo(StatusCodes.Status304NotModified));
        }

        // ResetServerAsync -> ETag reverts & etag2 returns 200 (not 304)
        using (var s4 = host.CreateScope())
        {
            await s4.ConfigService.ResetServerAsync("challenger");
        }

        using (var s5 = host.CreateScope())
        {
            var ctxAfterReset = new DefaultHttpContext();
            ctxAfterReset.Request.Headers.IfNoneMatch = etag2;
            var publicController = new PublicBrandingController(s5.Resolver, s5.AssetService)
            {
                ControllerContext = new ControllerContext { HttpContext = ctxAfterReset }
            };
            var afterReset = await publicController.GetBranding();
            Assert.That(afterReset, Is.InstanceOf<ContentResult>());
            var etag3 = publicController.Response.Headers.ETag.ToString();
            Assert.That(etag3, Is.EqualTo(etag1));
            Assert.That(etag3, Is.Not.EqualTo(etag2));
        }
    }

    // ── 3. Validator, PutServer, Import, PatchServer & XSS edge cases ─────────

    [Test]
    public async Task Validator_AndHandlers_NormalizeHex_AndBlockXssSchemesAndControlChars()
    {
        using var stack = CreateFullConfigStack(_tempDir);
        var patchHandler = new PatchServerConfigCommandHandler(stack.ConfigService);
        var importHandler = new ImportServerConfigurationCommandHandler(stack.ConfigService);

        // PutServer controller delegates through PatchServerConfigCommand; verify #RGB normalization via JsonElement object
        var jsonObjElement = JsonSerializer.Deserialize<JsonElement>(
            """
            {
              "applicationName": "  Acme Suite  ",
              "primaryColor": " #F0A ",
              "secondaryColor": "#0b5",
              "sidebarColor": "#123",
              "headerColor": "#abc",
              "companyWebsite": "https://acme.example.com"
            }
            """);

        var controller = new ConfigurationsController(
            new InlinePatchMediator(patchHandler),
            CreateProxy<IAiModelCatalogService>(),
            stack.Resolver,
            CreateProxy<IBackgroundProcessingScheduleService>(),
            stack.Db,
            NullLogger<ConfigurationsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var putOk = await controller.UpdateServer(new Dictionary<string, object>
        {
            ["brandingSettingsJson"] = jsonObjElement
        });
        Assert.That(putOk, Is.InstanceOf<OkObjectResult>());
        var updatedServer = (ServerConfiguration)((OkObjectResult)putOk).Value!;
        var savedBranding = JsonDocument.Parse(updatedServer.BrandingSettingsJson).RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(savedBranding.GetProperty("applicationName").GetString(), Is.EqualTo("Acme Suite"));
            Assert.That(savedBranding.GetProperty("primaryColor").GetString(), Is.EqualTo("#ff00aa"));
            Assert.That(savedBranding.GetProperty("secondaryColor").GetString(), Is.EqualTo("#00bb55"));
            Assert.That(savedBranding.GetProperty("sidebarColor").GetString(), Is.EqualTo("#112233"));
            Assert.That(savedBranding.GetProperty("headerColor").GetString(), Is.EqualTo("#aabbcc"));
        });

        // Edge-case URL bypass attempts (javascript:, data:, //, :, etc.)
        var unsafeUrls = new[]
        {
            "javascript:alert(1)",
            "JaVaScRiPt:alert(1)",
            "data:text/html,<script>alert(1)</script>",
            "data:image/png;base64,iVBORw0KGgo=",
            "//evil.example.com/logo.png",
            "///evil.example.com/logo.png",
            "https:evil.com",
            "http:evil.com",
            "blob:https://acme.com/123",
            "mailto:ops@acme.com",
            "tel:+551199999999",
            "about:blank",
            "https://cdn.acme.com/logo.png\u0000",
            "https://cdn.acme.com/logo\r\n.png",
            "https://cdn.acme.com/logo\n.png",
        };

        foreach (var badUrl in unsafeUrls)
        {
            var payload = JsonSerializer.Serialize(new { applicationName = "Acme", logoUrl = badUrl });

            var putBad = await controller.UpdateServer(new Dictionary<string, object>
            {
                ["brandingSettingsJson"] = payload
            });
            Assert.That(putBad, Is.InstanceOf<BadRequestObjectResult>(), $"PutServer should reject '{badUrl}'");

            var importBad = await importHandler.Handle(
                new ImportServerConfigurationCommand(
                    new Dictionary<string, object> { ["brandingSettingsJson"] = payload },
                    DryRun: false,
                    ChangedBy: "challenger"),
                CancellationToken.None);
            Assert.That(importBad.IsFailure, Is.True, $"Import should reject '{badUrl}'");

            _ = await Assert.ThrowsAsync<ArgumentException>(
                async () => await stack.ConfigService.PatchServerAsync(
                    new Dictionary<string, object> { ["brandingSettingsJson"] = payload }, "challenger"),
                $"PatchServerAsync should reject '{badUrl}'");
        }

        // Control chars (\u0000, \r, \n) in text fields
        var controlCharPayloads = new[]
        {
            JsonSerializer.Serialize(new { applicationName = "Acme\u0000App" }),
            JsonSerializer.Serialize(new { applicationName = "Acme\rApp" }),
            JsonSerializer.Serialize(new { applicationName = "Acme\nApp" }),
            JsonSerializer.Serialize(new { applicationName = "Acme", companyName = "Corp\u0000Ltd" }),
            JsonSerializer.Serialize(new { applicationName = "Acme", companyName = "Corp\r\nLtd" }),
            JsonSerializer.Serialize(new { applicationName = "Acme", loginSubtitle = "Sub\u0000Title" }),
            JsonSerializer.Serialize(new { applicationName = "Acme", loginFooterText = "Foot\nText" }),
        };

        foreach (var payload in controlCharPayloads)
        {
            var patchFail = await patchHandler.Handle(
                new PatchServerConfigCommand(
                    new Dictionary<string, object> { ["brandingSettingsJson"] = payload }, "challenger"),
                CancellationToken.None);
            Assert.That(patchFail.IsFailure, Is.True, $"Expected control chars payload to fail: {payload}");
        }

        // CompanyWebsite MUST reject internal asset paths and protocol-relative paths
        foreach (var badWebsite in new[]
        {
            "/api/v1/public/branding/assets/logo-light",
            "/api/v1/public/branding/assets/logo-light?v=abc123",
            "//acme.example.com",
            "https://acme.example.com/a\u0000b",
            "javascript:alert(1)"
        })
        {
            var payload = JsonSerializer.Serialize(new { applicationName = "Acme", companyWebsite = badWebsite });
            var importWebsiteFail = await importHandler.Handle(
                new ImportServerConfigurationCommand(
                    new Dictionary<string, object> { ["brandingSettingsJson"] = payload },
                    DryRun: false,
                    ChangedBy: "challenger"),
                CancellationToken.None);
            Assert.That(importWebsiteFail.IsFailure, Is.True, $"CompanyWebsite should reject '{badWebsite}'");
        }
    }

    // ── 4. Fallback & Agent/Portal/E-mail/Report parity ──────────────────────

    [Test]
    public async Task PublicDownloadPortal_EmptyStringLogoLightUrlFallsBackToLegacyLogoUrl()
    {
        var branding = new BrandingSettings
        {
            ApplicationName = "",
            CompanyName = "Fallback Corp",
            LogoUrl = "https://cdn.fallback.io/legacy-logo.png",
            LogoLightUrl = "",
            LogoDarkUrl = "   ",
            PrimaryColor = "#112233",
            SecondaryColor = "#445566"
        };

        var dbOptions = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase("portal-fallback-" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new DiscoveryDbContext(dbOptions);

        var controller = new PublicDownloadController(
            CreateProxy<IManagedFileService>(),
            CreateProxy<IFileLinkService>(),
            new StubBrandingResolver(branding, portalEnabled: false),
            CreateProxy<IAgentPackageService>(),
            CreateProxy<IObjectStorageProviderFactory>(),
            db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var res = await controller.GetPortal(null, null);
        Assert.That(res, Is.InstanceOf<OkObjectResult>());
        var dto = (PublicPortalDto)((OkObjectResult)res).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(dto.Enabled, Is.False);
            Assert.That(dto.BrandName, Is.EqualTo("Fallback Corp"));
            Assert.That(dto.LogoUrl, Is.EqualTo("https://cdn.fallback.io/legacy-logo.png"));
            Assert.That(dto.LogoLightUrl, Is.EqualTo("https://cdn.fallback.io/legacy-logo.png"));
            Assert.That(dto.LogoDarkUrl, Is.EqualTo("https://cdn.fallback.io/legacy-logo.png"));
        });

        // Enabled == true branch parity
        var fileServiceProxy = DispatchProxy.Create<IManagedFileService, EmptyManagedFileProxy>()!;
        var enabledController = new PublicDownloadController(
            fileServiceProxy,
            CreateProxy<IFileLinkService>(),
            new StubBrandingResolver(branding, portalEnabled: true),
            CreateProxy<IAgentPackageService>(),
            CreateProxy<IObjectStorageProviderFactory>(),
            db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var enabledRes = await enabledController.GetPortal(null, null);
        Assert.That(enabledRes, Is.InstanceOf<OkObjectResult>());
        var enabledDto = (PublicPortalDto)((OkObjectResult)enabledRes).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(enabledDto.Enabled, Is.True);
            Assert.That(enabledDto.BrandName, Is.EqualTo("Fallback Corp"));
            Assert.That(enabledDto.LogoUrl, Is.EqualTo("https://cdn.fallback.io/legacy-logo.png"));
            Assert.That(enabledDto.LogoLightUrl, Is.EqualTo("https://cdn.fallback.io/legacy-logo.png"));
            Assert.That(enabledDto.LogoDarkUrl, Is.EqualTo("https://cdn.fallback.io/legacy-logo.png"));
        });
    }

    [Test]
    public async Task AgentConfigurationHandler_NormalizesLegacyUnnormalizedBrandingJson()
    {
        var agentId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var clientId = Guid.NewGuid();

        var agentRepo = DispatchProxy.Create<IAgentRepository, SingleAgentRepoProxy>()!;
        ((SingleAgentRepoProxy)(object)agentRepo).Agent = new Agent { Id = agentId, SiteId = siteId, Hostname = "PC-LEGACY" };

        var siteRepo = DispatchProxy.Create<ISiteRepository, SingleSiteRepoProxy>()!;
        ((SingleSiteRepoProxy)(object)siteRepo).Site = new Site { Id = siteId, ClientId = clientId, Name = "HQ" };

        var legacyServer = new ServerConfiguration
        {
            BrandingSettingsJson = """
            {
              "applicationName": "  Legacy Ops  ",
              "primaryColor": " #F0A ",
              "secondaryColor": "invalid-color",
              "sidebarColor": "#123",
              "logoUrl": "javascript:alert(1)",
              "logoLightUrl": "https://cdn.legacy.io/light.png",
              "companyName": "   ",
              "companyWebsite": "/api/v1/public/branding/assets/logo-light",
              "supportEmail": "not-an-email"
            }
            """
        };

        var handler = new GetAgentConfigurationHandler(
            agentRepo,
            siteRepo,
            new SingleServerConfigService(legacyServer),
            CreateProxy<IAgentTlsCertificateProbe>(),
            CreateProxy<IMcpToolPolicyRepository>(),
            CreateProxy<IPatchRepository>(),
            NullLogger<GetAgentConfigurationHandler>.Instance);

        var result = await handler.Handle(new GetAgentConfigurationQuery(agentId), CancellationToken.None);
        Assert.That(result.IsSuccess, Is.True);

        var dict = (IDictionary<string, object?>)result.Value!;
        var branding = (BrandingSettings)dict["brandingSettings"]!;

        Assert.Multiple(() =>
        {
            Assert.That(branding.ApplicationName, Is.EqualTo("Legacy Ops"));
            Assert.That(branding.PrimaryColor, Is.EqualTo("#ff00aa"));
            Assert.That(branding.SecondaryColor, Is.EqualTo(BrandingSettings.DefaultSecondaryColor));
            Assert.That(branding.SidebarColor, Is.EqualTo("#112233"));
            Assert.That(branding.LogoUrl, Is.Null);
            Assert.That(branding.LogoLightUrl, Is.EqualTo("https://cdn.legacy.io/light.png"));
            Assert.That(branding.CompanyName, Is.Null);
            Assert.That(branding.CompanyWebsite, Is.Null);
            Assert.That(branding.SupportEmail, Is.Null);
            Assert.That(branding.ShowLoginFeatureCards, Is.True);
        });
    }

    [Test]
    public void EmailAndReportRenderers_EscapeAdversarialCompanyNameAndPrimaryColor_AndNeverMutateCallerDictionary()
    {
        var adversarialBrand = new BrandingSettings
        {
            ApplicationName = "   ",
            CompanyName = "Evil\"</style><script>alert(1)</script>\\;{}url(javascript:alert(1))",
            PrimaryColor = "#123456; } body { background:url(javascript:alert(1)) } <script>",
            SecondaryColor = "red;}</style><script>alert(2)</script>",
            LogoLightUrl = "javascript:alert(3)",
            CompanyWebsite = "javascript:alert(4)",
            SupportEmail = "xss\"<script>@evil.com"
        };

        // 1. EmailTemplateRenderer with truly read-only dictionary + adversarial brand
        var callerDict = new Dictionary<string, object?> { ["ticket"] = "TCK-1" };
        IReadOnlyDictionary<string, object?> readOnlyData = new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(callerDict);

        var emailRenderer = new EmailTemplateRenderer();
        var (emailHtml, _) = emailRenderer.RenderAsync(
            new EmailTemplate("Alert {{brand.companyName}}", "<p>{{ticket}} - {{brand.companyName}}</p>", "{{ticket}}"),
            readOnlyData,
            adversarialBrand,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(callerDict.ContainsKey("brand.companyName"), Is.False);
            Assert.That(callerDict, Has.Count.EqualTo(1));
            Assert.That(emailHtml, Does.Not.Contain("<script>"));
            Assert.That(emailHtml, Does.Not.Contain("href=\"javascript:"));
            Assert.That(emailHtml, Does.Not.Contain("src=\"javascript:"));
            Assert.That(emailHtml, Does.Not.Contain("<img"));
            Assert.That(emailHtml, Does.Not.Contain("mailto:xss"));
            Assert.That(emailHtml, Does.Contain("#1f6feb")); // safe fallback primary color
            Assert.That(emailHtml, Does.Contain("&lt;script&gt;alert(1)&lt;/script&gt;"));
        });

        // 2. ReportHtmlComposer with adversarial CompanyName & PrimaryColor
        var composer = new ReportHtmlComposer();
        var reportHtml = composer.Compose(
            new ReportRenderContext
            {
                TemplateName = "Security Report",
                LayoutJson = """{"coverPage":{"enabled":true,"showParameters":true}}""",
                Branding = adversarialBrand
            },
            new ReportQueryResult
            {
                Columns = ["host"],
                Rows = [new Dictionary<string, object?> { ["host"] = "WEB-01" }]
            });

        Assert.Multiple(() =>
        {
            Assert.That(reportHtml, Does.Not.Contain("<script>"));
            Assert.That(reportHtml, Does.Not.Contain("background:url("));
            Assert.That(reportHtml, Does.Not.Contain("src=\"javascript:"));
            Assert.That(reportHtml, Does.Contain("--report-primary: #0f4c81;"));
            Assert.That(reportHtml, Does.Contain("--report-muted: #52606d;"));
            Assert.That(reportHtml, Does.Contain("&lt;script&gt;alert(1)&lt;/script&gt;"));
        });

        // Also test CompanyName without url() so @bottom-center CSS string literal escaping is exercised directly
        var reportHtmlCssString = composer.Compose(
            new ReportRenderContext
            {
                TemplateName = "Security Report",
                Branding = new BrandingSettings
                {
                    ApplicationName = "",
                    CompanyName = "Acme\"</style><script>alert(1)</script>\\;{}",
                    PrimaryColor = "#1a2"
                }
            },
            new ReportQueryResult
            {
                Columns = ["host"],
                Rows = [new Dictionary<string, object?> { ["host"] = "WEB-01" }]
            });

        var styleStart = reportHtmlCssString.IndexOf("<style>", StringComparison.Ordinal);
        var styleEnd = reportHtmlCssString.IndexOf("</style>", StringComparison.Ordinal);
        Assert.That(styleStart, Is.GreaterThanOrEqualTo(0));
        Assert.That(styleEnd, Is.GreaterThan(styleStart));
        var styleBlock = reportHtmlCssString[styleStart..styleEnd];
        Assert.Multiple(() =>
        {
            Assert.That(styleBlock, Does.Contain("--report-primary: #11aa22;"));
            Assert.That(styleBlock, Does.Contain("@bottom-center { content: \"Gerado por Acme\\\"/stylescriptalert(1)/script\\\\"));
            Assert.That(styleBlock, Does.Not.Contain("<script>"));
        });
    }

    // ── Test doubles / full stack helpers ─────────────────────────────────────

    private sealed class FullConfigHost
    {
        private readonly DbContextOptions<DiscoveryDbContext> _dbOpts;
        private readonly InMemoryRedisService _redis = new();
        private readonly IConfiguration _config = new ConfigurationBuilder().Build();
        private readonly IClientConfigurationRepository _clientRepo = CreateProxy<IClientConfigurationRepository>();
        private readonly ISiteConfigurationRepository _siteRepo = CreateProxy<ISiteConfigurationRepository>();
        private readonly ISiteRepository _siteEntityRepo = CreateProxy<ISiteRepository>();
        private readonly IConfigurationAuditService _audit = CreateProxy<IConfigurationAuditService>();
        private readonly ISecretProtector _secretProtector = new NoopSecretProtector();
        private readonly INatsConnectionValidator _natsValidator = new NoopNatsValidator();
        private readonly IHostEnvironment _hostEnv;
        private readonly IObjectStorageProviderFactory _storageFactory = new UnconfiguredStorageFactory();

        public FullConfigHost(string contentRoot)
        {
            _dbOpts = new DbContextOptionsBuilder<DiscoveryDbContext>()
                .UseInMemoryDatabase("branding-challenger-" + Guid.NewGuid().ToString("N"))
                .Options;
            _hostEnv = new FakeHostEnv(contentRoot);

            using var seedDb = new BrandingConfigTestDb(_dbOpts);
            seedDb.ServerConfigurations.Add(new ServerConfiguration { Id = IdGenerator.NewId() });
            seedDb.SaveChanges();
        }

        public FullConfigStack CreateScope()
        {
            var db = new BrandingConfigTestDb(_dbOpts);
            var serverRepo = new ServerConfigurationRepository(db, _redis, _config);
            var resolver = new ConfigurationResolver(
                serverRepo,
                _clientRepo,
                _siteRepo,
                _siteEntityRepo,
                _redis,
                _secretProtector);

            var configService = new ConfigurationService(
                serverRepo,
                _clientRepo,
                _siteRepo,
                _siteEntityRepo,
                _audit,
                resolver,
                _secretProtector,
                _redis,
                _natsValidator,
                objectStorageFactory: _storageFactory,
                objectStorageHealth: null,
                hostEnvironment: _hostEnv);

            var assetService = new BrandingAssetService(
                _storageFactory,
                configService,
                resolver,
                _hostEnv);

            return new FullConfigStack(db, configService, resolver, assetService);
        }
    }

    private static FullConfigStack CreateFullConfigStack(string contentRoot)
        => new FullConfigHost(contentRoot).CreateScope();

    private sealed class ConfiguredStorageFactory(IObjectStorageService storage) : IObjectStorageProviderFactory
    {
        public IObjectStorageService CreateObjectStorageService() => storage;
        public Task<IObjectStorageService> CreateObjectStorageServiceAsync(CancellationToken cancellationToken = default) => Task.FromResult(storage);
        public Task<List<string>> ValidateConfigurationAsync() => Task.FromResult(new List<string>());
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ObjectStorageEffectiveSettings> ResolveEffectiveSettingsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ObjectStorageEffectiveSettings(new ObjectStorageSettings { BucketName = "b", Endpoint = "https://s3", AccessKey = "a", SecretKey = "s" }, false, true));
    }

    private sealed class YieldingObjectStorage : IObjectStorageService
    {
        private readonly Dictionary<string, (byte[] Data, string ContentType)> _objects = new(StringComparer.Ordinal);
        private readonly object _lock = new();

        public async Task<StorageObject> UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            lock (_lock)
                _objects[objectKey] = (bytes, contentType);
            return new StorageObject { ObjectKey = objectKey, ContentType = contentType, SizeBytes = bytes.Length };
        }

        public async Task<Stream> DownloadAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            lock (_lock)
            {
                return _objects.TryGetValue(objectKey, out var entry)
                    ? new MemoryStream(entry.Data, writable: false)
                    : throw new FileNotFoundException(objectKey);
            }
        }

        public Task DownloadToAsync(string objectKey, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            lock (_lock)
                return Task.FromResult(_objects.ContainsKey(objectKey));
        }

        public async Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            lock (_lock)
                _objects.Remove(objectKey);
        }

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> GetPresignedDownloadUrlAsync(string objectKey, int ttlHours, CancellationToken cancellationToken = default) => Task.FromResult("https://signed");
        public Task<string> GetPresignedUploadUrlAsync(string objectKey, int ttlMinutes, string contentType, CancellationToken cancellationToken = default) => Task.FromResult("https://upload");
        public Task<StorageObject?> GetMetadataAsync(string objectKey, CancellationToken cancellationToken = default) => Task.FromResult<StorageObject?>(null);
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static ConfigurationsController CreateConfigurationsController(IConfigurationResolver resolver, DiscoveryDbContext? db = null)
    {
        db ??= new BrandingConfigTestDb(new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase("ctrl-" + Guid.NewGuid().ToString("N"))
            .Options);

        return new ConfigurationsController(
            CreateProxy<IMediator>(),
            CreateProxy<IAiModelCatalogService>(),
            resolver,
            CreateProxy<IBackgroundProcessingScheduleService>(),
            db,
            NullLogger<ConfigurationsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private sealed class FullConfigStack(
        DiscoveryDbContext db,
        ConfigurationService configService,
        ConfigurationResolver resolver,
        BrandingAssetService assetService) : IDisposable
    {
        public DiscoveryDbContext Db { get; } = db;
        public ConfigurationService ConfigService { get; } = configService;
        public ConfigurationResolver Resolver { get; } = resolver;
        public BrandingAssetService AssetService { get; } = assetService;

        public void Dispose() => Db.Dispose();
    }

    private sealed class BrandingConfigTestDb(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            var keep = new HashSet<Type>
            {
                typeof(ServerConfiguration),
                typeof(ClientConfiguration),
                typeof(SiteConfiguration),
                typeof(Site)
            };
            foreach (var t in typeof(ServerConfiguration).Assembly.GetTypes()
                .Where(x => x.IsClass && x.Namespace != null && x.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal) && !keep.Contains(x)))
            {
                mb.Ignore(t);
            }
            mb.Entity<ServerConfiguration>(e => e.HasKey(x => x.Id));
            mb.Entity<ClientConfiguration>(e => e.HasKey(x => x.Id));
            mb.Entity<SiteConfiguration>(e => e.HasKey(x => x.Id));
            mb.Entity<Site>(e => e.HasKey(x => x.Id));
        }
    }

    private sealed class InMemoryRedisService : IRedisService
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
        public bool IsConnected => true;

        public Task<string?> GetAsync(string key)
            => Task.FromResult(_store.TryGetValue(key, out var val) ? val : null);

        public Task<long> IncrementAsync(string key) => Task.FromResult(0L);
        public Task<long> IncrementByAsync(string key, long amount) => Task.FromResult(0L);

        public Task SetAsync(string key, string value, int expirySeconds = 3600)
        {
            _store[key] = value;
            return Task.CompletedTask;
        }

        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(true);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(3600);

        public Task DeleteAsync(string key)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }

        public Task DeleteByPrefixAsync(string prefix)
        {
            foreach (var key in _store.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                _store.Remove(key);
            return Task.CompletedTask;
        }

        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
            => Task.FromResult<IReadOnlyList<string>>(_store.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Take(maxResults).ToArray());
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds)
        {
            if (_store.ContainsKey(key)) return Task.FromResult(false);
            _store[key] = value;
            return Task.FromResult(true);
        }
    }

    private sealed class InlinePatchMediator(PatchServerConfigCommandHandler patchHandler) : IMediator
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
        {
            if (request is PatchServerConfigCommand cmd)
            {
                var result = await patchHandler.Handle(cmd, cancellationToken);
                return (TResponse)(object)result;
            }
            throw new NotSupportedException(request.GetType().Name);
        }

        public ValueTask Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
            => throw new NotSupportedException();
        public ValueTask<object?> Send(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask Publish(object notification, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => ValueTask.CompletedTask;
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
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ObjectStorageEffectiveSettings> ResolveEffectiveSettingsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ObjectStorageEffectiveSettings(new ObjectStorageSettings(), false, false));
    }

    private class EmptyManagedFileProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IManagedFileService.ListPublicFilesAsync))
            {
                return Task.FromResult<(IReadOnlyList<ManagedFileSummaryDto>, IReadOnlyList<string>, IReadOnlyList<PublicFolderDto>)>(
                    ([], [], []));
            }
            return null;
        }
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
        public Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => Task.FromResult(new BackgroundProcessingSettings());
        public Task ValidateInheritanceAsync() => Task.CompletedTask;
        public void ClearCache() { }
    }

    private sealed class StubBrandingResolver(BrandingSettings branding, bool portalEnabled) : IConfigurationResolver
    {
        public Task<ServerConfiguration> GetServerAsync() => Task.FromResult(new ServerConfiguration { PublicDownloadPageEnabled = portalEnabled });
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => Task.FromResult<ClientConfiguration?>(null);
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => Task.FromResult<SiteConfiguration?>(null);
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null) => Task.FromResult<T?>(default);
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => Task.FromResult<T?>(null);
        public Task<BrandingSettings> GetBrandingSettingsAsync() => Task.FromResult(branding);
        public Task<AIIntegrationSettings> GetAISettingsAsync() => Task.FromResult(new AIIntegrationSettings());
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => Task.FromResult(new ResolvedConfiguration());
        public Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => Task.FromResult(new BackgroundProcessingSettings());
        public Task ValidateInheritanceAsync() => Task.CompletedTask;
        public void ClearCache() { }
    }

    private sealed class SingleServerConfigService(ServerConfiguration server) : IConfigurationService
    {
        public Task<ServerConfiguration> GetServerConfigAsync() => Task.FromResult(server);
        public Task<ServerConfiguration> PatchServerAsync(Dictionary<string, object> updates, string? updatedBy = null) => Task.FromResult(server);
        public Task<ServerConfiguration> ResetServerAsync(string? resetBy = null) => Task.FromResult(server);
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

    private sealed class NoopSecretProtector : ISecretProtector
    {
        public bool IsEnabled => true;
        public bool IsProtected(string? value) => false;
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string protectedText) => protectedText;
        public string UnprotectOrSelf(string? value) => value ?? string.Empty;
    }

    private sealed class NoopNatsValidator : INatsConnectionValidator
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

    private class SingleAgentRepoProxy : DispatchProxy
    {
        public Agent? Agent { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IAgentRepository.GetByIdAsync))
                return Task.FromResult(Agent);
            return null;
        }
    }

    private class SingleSiteRepoProxy : DispatchProxy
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
