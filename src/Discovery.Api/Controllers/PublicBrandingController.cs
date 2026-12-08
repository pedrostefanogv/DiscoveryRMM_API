using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Asp.Versioning;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Discovery.Api.Controllers;

/// <summary>
/// Endpoints públicos (sem autenticação) para leitura das configurações
/// globais de branding (white-label) e entrega dos ativos visuais (logos e favicon).
/// </summary>
[ApiController]
[AllowAnonymous]
[ApiVersion(1.0)]
[Route("api/v{version:apiVersion}/public/branding")]
public class PublicBrandingController(
    IConfigurationResolver configurationResolver,
    IBrandingAssetService brandingAssetService) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> GetBranding()
    {
        var settings = await configurationResolver.GetBrandingSettingsAsync();
        var json = BrandingSettingsValidator.ToCanonicalJson(settings);
        var sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        var etag = new EntityTagHeaderValue($"\"{sha256}\"");

        Response.Headers.CacheControl = "public, max-age=60";
        Response.GetTypedHeaders().ETag = etag;

        if (IsIfNoneMatchSatisfied(Request.GetTypedHeaders().IfNoneMatch, etag))
            return StatusCode(StatusCodes.Status304NotModified);

        return Content(json, "application/json; charset=utf-8");
    }

    [HttpGet("assets/{slot}")]
    public async Task<IActionResult> GetBrandingAsset(string slot, CancellationToken ct)
    {
        if (!brandingAssetService.IsValidSlot(slot))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = $"Slot de branding inválido: '{slot}'." } } });

        var asset = await brandingAssetService.GetAsync(slot, ct);
        if (asset is null)
            return NotFound();

        var etag = new EntityTagHeaderValue($"\"{asset.Sha256}\"");
        var hasVersion = Request.Query.TryGetValue("v", out var versionValues)
            && !string.IsNullOrWhiteSpace(versionValues.ToString());

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = hasVersion ? "public, max-age=31536000, immutable" : "public, max-age=60";
        Response.GetTypedHeaders().ETag = etag;

        if (IsIfNoneMatchSatisfied(Request.GetTypedHeaders().IfNoneMatch, etag))
            return StatusCode(StatusCodes.Status304NotModified);

        return File(asset.Content, asset.ContentType);
    }

    [HttpGet("manifest.webmanifest")]
    public async Task<IActionResult> GetWebManifest()
    {
        var settings = await configurationResolver.GetBrandingSettingsAsync();
        var appName = string.IsNullOrWhiteSpace(settings.ApplicationName)
            ? "Discovery RMM"
            : settings.ApplicationName.Trim();
        var shortName = BuildShortName(appName);
        var description = string.IsNullOrWhiteSpace(settings.LoginSubtitle)
            ? "Remote Monitoring & Management"
            : settings.LoginSubtitle.Trim();
        var themeColor = BrandingSettingsValidator.NormalizeHexOrNull(settings.PrimaryColor) ?? "#6366f1";
        var backgroundColor = BrandingSettingsValidator.NormalizeHexOrNull(settings.SidebarColor) ?? "#0f172a";

        var icons = new List<object>();
        if (!string.IsNullOrWhiteSpace(settings.FaviconUrl))
        {
            var faviconUrl = settings.FaviconUrl.Trim();
            icons.Add(new
            {
                src = faviconUrl,
                sizes = "any",
                type = InferImageMimeType(faviconUrl),
            });
        }
        icons.Add(new { src = "/pwa-192x192.png", sizes = "192x192", type = "image/png" });
        icons.Add(new { src = "/pwa-512x512.png", sizes = "512x512", type = "image/png" });

        var manifest = new
        {
            name = appName,
            short_name = shortName,
            description,
            theme_color = themeColor,
            background_color = backgroundColor,
            display = "standalone",
            lang = "pt-BR",
            start_url = "/",
            icons,
        };

        var json = JsonSerializer.Serialize(manifest);
        var sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        var etag = new EntityTagHeaderValue($"\"{sha256}\"");

        Response.Headers.CacheControl = "public, max-age=60";
        Response.GetTypedHeaders().ETag = etag;

        if (IsIfNoneMatchSatisfied(Request.GetTypedHeaders().IfNoneMatch, etag))
            return StatusCode(StatusCodes.Status304NotModified);

        return Content(json, "application/manifest+json; charset=utf-8");
    }

    private static string BuildShortName(string appName)
    {
        if (appName.Length <= 16)
            return appName;

        var firstSegment = appName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(firstSegment) && firstSegment.Length <= 16)
            return firstSegment;

        return appName[..16].TrimEnd();
    }

    private static string InferImageMimeType(string url)
    {
        var pathOnly = url.Split('?', '#')[0];
        if (pathOnly.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return "image/png";
        if (pathOnly.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) return "image/webp";
        if (pathOnly.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
            pathOnly.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)) return "image/jpeg";
        if (pathOnly.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)) return "image/x-icon";
        return "image/png";
    }

    private static bool IsIfNoneMatchSatisfied(IList<EntityTagHeaderValue>? ifNoneMatch, EntityTagHeaderValue currentEtag)
    {
        if (ifNoneMatch is null || ifNoneMatch.Count == 0)
            return false;

        foreach (var candidate in ifNoneMatch)
        {
            if (candidate.Equals(EntityTagHeaderValue.Any) || candidate.Tag.Value == "*")
                return true;

            if (string.Equals(candidate.Tag.Value, currentEtag.Tag.Value, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
