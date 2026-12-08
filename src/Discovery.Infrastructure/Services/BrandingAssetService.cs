using System.Collections.Concurrent;
using System.Security.Cryptography;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Gerencia upload, leitura e exclusão dos ativos visuais globais de branding
/// (logo-light, logo-dark, favicon) com validação estrita por magic bytes,
/// storage S3-compatível e fallback automático para disco local (App_Data/branding).
/// </summary>
public sealed class BrandingAssetService : IBrandingAssetService
{
    public const string SlotLogoLight = "logo-light";
    public const string SlotLogoDark = "logo-dark";
    public const string SlotFavicon = "favicon";

    public const long MaxLogoSizeBytes = 1_048_576; // 1 MiB
    public const long MaxFaviconSizeBytes = 262_144; // 256 KiB

    private static readonly string[] AllSlots = [SlotLogoLight, SlotLogoDark, SlotFavicon];
    private static readonly string[] AllExtensions = [".png", ".jpg", ".webp", ".ico"];
    private static readonly string[] LogoExtensions = [".png", ".jpg", ".webp"];
    private static readonly string[] FaviconExtensions = [".png", ".jpg", ".webp", ".ico"];

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SlotLocks = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim BrandingSettingsUpdateLock = new(1, 1);

    private readonly IObjectStorageProviderFactory _objectStorageFactory;
    private readonly IConfigurationService _configurationService;
    private readonly IConfigurationResolver _configurationResolver;
    private readonly string _localBrandingDirectory;
    private readonly ILogger<BrandingAssetService> _logger;

    public BrandingAssetService(
        IObjectStorageProviderFactory objectStorageFactory,
        IConfigurationService configurationService,
        IConfigurationResolver configurationResolver,
        IHostEnvironment? hostEnvironment = null,
        ILogger<BrandingAssetService>? logger = null)
    {
        _objectStorageFactory = objectStorageFactory ?? throw new ArgumentNullException(nameof(objectStorageFactory));
        _configurationService = configurationService ?? throw new ArgumentNullException(nameof(configurationService));
        _configurationResolver = configurationResolver ?? throw new ArgumentNullException(nameof(configurationResolver));

        var contentRoot = !string.IsNullOrWhiteSpace(hostEnvironment?.ContentRootPath)
            ? hostEnvironment.ContentRootPath
            : AppContext.BaseDirectory;

        _localBrandingDirectory = Path.Combine(contentRoot, "App_Data", "branding");
        _logger = logger ?? NullLogger<BrandingAssetService>.Instance;
    }

    public bool IsValidSlot(string? slot) => TryNormalizeSlot(slot, out _);

    public async Task<BrandingAssetUploadResult> UploadAsync(
        string slot,
        Stream content,
        string? updatedBy = null,
        CancellationToken ct = default)
    {
        var normalizedSlot = RequireValidSlot(slot);
        ArgumentNullException.ThrowIfNull(content);

        var maxBytes = GetMaxSizeBytes(normalizedSlot);
        var bytes = await ReadBoundedBytesAsync(content, maxBytes, normalizedSlot, ct);
        var (contentType, extension) = SniffAndValidateImage(bytes, normalizedSlot);

        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var sha256Short = sha256[..16];
        var publicUrl = $"/api/v1/public/branding/assets/{normalizedSlot}?v={sha256Short}";

        BrandingSettings updatedSettings;
        var slotLock = SlotLocks.GetOrAdd(normalizedSlot, _ => new SemaphoreSlim(1, 1));
        await slotLock.WaitAsync(ct);
        try
        {
            var storage = await TryGetConfiguredStorageAsync(ct);
            if (storage is not null)
            {
                var targetKey = ComposeObjectKey(normalizedSlot, extension);
                await using var uploadStream = new MemoryStream(bytes, writable: false);
                await storage.UploadAsync(targetKey, uploadStream, contentType, ct);

                await DeleteStaleObjectKeysAsync(storage, normalizedSlot, keepExtension: extension, ct);
                DeleteLocalSlotFiles(_localBrandingDirectory, normalizedSlot, keepExtension: null);
            }
            else
            {
                Directory.CreateDirectory(_localBrandingDirectory);
                var targetPath = Path.Combine(_localBrandingDirectory, $"{normalizedSlot}{extension}");
                var tempPath = Path.Combine(_localBrandingDirectory, $"{normalizedSlot}.{Guid.NewGuid():N}.tmp");
                await File.WriteAllBytesAsync(tempPath, bytes, ct);
                File.Move(tempPath, targetPath, overwrite: true);

                DeleteLocalSlotFiles(_localBrandingDirectory, normalizedSlot, keepExtension: extension);
            }

            // Strict lock order: slotLock -> BrandingSettingsUpdateLock so file + BrandingSettingsJson never diverge.
            updatedSettings = await UpdateBrandingSlotUrlAsync(normalizedSlot, publicUrl, updatedBy, ct);
        }
        finally
        {
            slotLock.Release();
        }

        return new BrandingAssetUploadResult(
            normalizedSlot,
            publicUrl,
            contentType,
            bytes.LongLength,
            sha256,
            updatedSettings);
    }

    public async Task<BrandingAssetDeleteResult> DeleteAsync(
        string slot,
        string? updatedBy = null,
        CancellationToken ct = default)
    {
        var normalizedSlot = RequireValidSlot(slot);

        BrandingSettings updatedSettings;
        var slotLock = SlotLocks.GetOrAdd(normalizedSlot, _ => new SemaphoreSlim(1, 1));
        await slotLock.WaitAsync(ct);
        try
        {
            var storage = await TryGetConfiguredStorageAsync(ct);
            if (storage is not null)
                await DeleteStaleObjectKeysAsync(storage, normalizedSlot, keepExtension: null, ct);

            DeleteLocalSlotFiles(_localBrandingDirectory, normalizedSlot, keepExtension: null);

            // Strict lock order: slotLock -> BrandingSettingsUpdateLock so file + BrandingSettingsJson never diverge.
            updatedSettings = await UpdateBrandingSlotUrlAsync(normalizedSlot, null, updatedBy, ct);
        }
        finally
        {
            slotLock.Release();
        }

        return new BrandingAssetDeleteResult(normalizedSlot, updatedSettings);
    }

    internal static async Task DeleteAllSlotFilesAsync(
        IObjectStorageProviderFactory? objectStorageFactory,
        string? contentRootPath,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        var resolvedRoot = !string.IsNullOrWhiteSpace(contentRootPath)
            ? contentRootPath
            : AppContext.BaseDirectory;
        var localDir = Path.Combine(resolvedRoot, "App_Data", "branding");

        IObjectStorageService? storage = null;
        if (objectStorageFactory is not null)
        {
            try
            {
                var effective = await objectStorageFactory.ResolveEffectiveSettingsAsync(ct);
                if (effective.Configured)
                    storage = await objectStorageFactory.CreateObjectStorageServiceAsync(ct);
            }
            catch (ObjectStorageNotConfiguredException)
            {
                storage = null;
            }
            catch (InvalidOperationException ex)
            {
                logger?.LogDebug(ex, "Object storage indisponível ao limpar ativos de branding.");
            }
        }

        foreach (var slot in AllSlots)
        {
            var slotLock = SlotLocks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
            await slotLock.WaitAsync(ct);
            try
            {
                if (storage is not null)
                {
                    foreach (var ext in AllExtensions)
                    {
                        var key = ComposeObjectKey(slot, ext);
                        try
                        {
                            await storage.DeleteAsync(key, ct);
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException)
                        {
                            logger?.LogDebug(ex, "Ignorando remoção de chave ausente {ObjectKey}.", key);
                        }
                    }
                }

                DeleteLocalSlotFiles(localDir, slot, keepExtension: null);
            }
            finally
            {
                slotLock.Release();
            }
        }
    }

    public async Task<BrandingAssetContent?> GetAsync(
        string slot,
        CancellationToken ct = default)
    {
        var normalizedSlot = RequireValidSlot(slot);
        var allowedExtensions = GetAllowedExtensions(normalizedSlot);

        var storage = await TryGetConfiguredStorageAsync(ct);
        if (storage is not null)
        {
            foreach (var ext in allowedExtensions)
            {
                var key = ComposeObjectKey(normalizedSlot, ext);
                try
                {
                    if (!await storage.ExistsAsync(key, ct))
                        continue;

                    await using var stream = await storage.DownloadAsync(key, ct);
                    var bytes = await ReadBoundedBytesAsync(stream, GetMaxSizeBytes(normalizedSlot), normalizedSlot, ct);
                    var (contentType, _) = SniffAndValidateImage(bytes, normalizedSlot);
                    var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    return new BrandingAssetContent(bytes, contentType, sha256);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }
            }
        }

        foreach (var ext in allowedExtensions)
        {
            var localPath = Path.Combine(_localBrandingDirectory, $"{normalizedSlot}{ext}");
            if (!File.Exists(localPath))
                continue;

            var bytes = await File.ReadAllBytesAsync(localPath, ct);
            if (bytes.Length == 0 || bytes.Length > GetMaxSizeBytes(normalizedSlot))
                continue;

            var (contentType, _) = SniffAndValidateImage(bytes, normalizedSlot);
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return new BrandingAssetContent(bytes, contentType, sha256);
        }

        return null;
    }

    private async Task<BrandingSettings> UpdateBrandingSlotUrlAsync(
        string slot,
        string? url,
        string? updatedBy,
        CancellationToken ct)
    {
        await BrandingSettingsUpdateLock.WaitAsync(ct);
        try
        {
            var current = await _configurationResolver.GetBrandingSettingsAsync();
            switch (slot)
            {
                case SlotLogoLight:
                    current.LogoLightUrl = url;
                    break;
                case SlotLogoDark:
                    current.LogoDarkUrl = url;
                    break;
                case SlotFavicon:
                    current.FaviconUrl = url;
                    break;
            }

            var canonicalJson = BrandingSettingsValidator.ToCanonicalJson(current);
            await _configurationService.PatchServerAsync(
                new Dictionary<string, object>
                {
                    [nameof(ServerConfiguration.BrandingSettingsJson)] = canonicalJson
                },
                updatedBy);

            return BrandingSettingsValidator.DeserializeNormalized(canonicalJson);
        }
        finally
        {
            BrandingSettingsUpdateLock.Release();
        }
    }

    private async Task<IObjectStorageService?> TryGetConfiguredStorageAsync(CancellationToken ct)
    {
        try
        {
            var effective = await _objectStorageFactory.ResolveEffectiveSettingsAsync(ct);
            if (!effective.Configured)
                return null;

            return await _objectStorageFactory.CreateObjectStorageServiceAsync(ct);
        }
        catch (ObjectStorageNotConfiguredException)
        {
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            _logger.LogDebug(ex, "Object storage indisponível para branding; usando disco local.");
            return null;
        }
    }

    private async Task DeleteStaleObjectKeysAsync(
        IObjectStorageService storage,
        string slot,
        string? keepExtension,
        CancellationToken ct)
    {
        foreach (var ext in AllExtensions)
        {
            if (keepExtension is not null && string.Equals(ext, keepExtension, StringComparison.OrdinalIgnoreCase))
                continue;

            var key = ComposeObjectKey(slot, ext);
            try
            {
                await storage.DeleteAsync(key, ct);
            }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "Ignorando remoção de chave ausente {ObjectKey}.", key);
            }
        }
    }

    private static void DeleteLocalSlotFiles(string localDir, string slot, string? keepExtension)
    {
        if (!Directory.Exists(localDir))
            return;

        foreach (var ext in AllExtensions)
        {
            if (keepExtension is not null && string.Equals(ext, keepExtension, StringComparison.OrdinalIgnoreCase))
                continue;

            var path = Path.Combine(localDir, $"{slot}{ext}");
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(
        Stream content,
        long maxBytes,
        string slot,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;

        while (true)
        {
            var read = await content.ReadAsync(buffer, ct);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
            {
                throw new ArgumentException(
                    $"Arquivo excede o tamanho máximo permitido de {maxBytes} bytes para o slot '{slot}'.");
            }

            ms.Write(buffer, 0, read);
        }

        if (ms.Length == 0)
            throw new ArgumentException("Arquivo de branding não pode estar vazio.");

        return ms.ToArray();
    }

    private static (string ContentType, string Extension) SniffAndValidateImage(byte[] bytes, string slot)
    {
        if (LooksLikeSvgOrXmlMarkup(bytes))
        {
            throw new ArgumentException(
                "Arquivos SVG, XML ou HTML não são permitidos como ativos de branding por segurança.");
        }

        if (IsPng(bytes))
            return ("image/png", ".png");

        if (IsJpeg(bytes))
            return ("image/jpeg", ".jpg");

        if (IsWebP(bytes))
            return ("image/webp", ".webp");

        if (slot == SlotFavicon && IsIco(bytes))
            return ("image/x-icon", ".ico");

        throw new ArgumentException(
            slot == SlotFavicon
                ? "Formato de imagem inválido para favicon. Use PNG, JPEG, WebP ou ICO."
                : "Formato de imagem inválido. Use PNG, JPEG ou WebP.");
    }

    private static bool LooksLikeSvgOrXmlMarkup(byte[] bytes)
    {
        var index = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            index = 3;

        while (index < bytes.Length && (bytes[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            index++;

        return index < bytes.Length && bytes[index] == (byte)'<';
    }

    private static bool IsPng(byte[] b) =>
        b.Length >= 8 &&
        b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
        b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;

    private static bool IsJpeg(byte[] b) =>
        b.Length >= 3 &&
        b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    private static bool IsWebP(byte[] b) =>
        b.Length >= 12 &&
        b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F' &&
        b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P';

    private static bool IsIco(byte[] b) =>
        b.Length >= 6 &&
        b[0] == 0x00 && b[1] == 0x00 && b[2] == 0x01 && b[3] == 0x00;

    private static string ComposeObjectKey(string slot, string extension)
        => $"branding/{slot}/{slot}{extension}";

    private static long GetMaxSizeBytes(string slot)
        => slot == SlotFavicon ? MaxFaviconSizeBytes : MaxLogoSizeBytes;

    private static string[] GetAllowedExtensions(string slot)
        => slot == SlotFavicon ? FaviconExtensions : LogoExtensions;

    private static string RequireValidSlot(string? slot)
    {
        if (!TryNormalizeSlot(slot, out var normalized))
            throw new ArgumentException($"Slot de branding inválido: '{slot}'. Use logo-light, logo-dark ou favicon.");
        return normalized;
    }

    private static bool TryNormalizeSlot(string? slot, out string normalized)
    {
        normalized = (slot ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is SlotLogoLight or SlotLogoDark or SlotFavicon;
    }
}
