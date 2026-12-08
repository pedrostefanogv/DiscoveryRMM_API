using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

public sealed record BrandingAssetUploadResult(
    string Slot,
    string Url,
    string ContentType,
    long SizeBytes,
    string Sha256,
    BrandingSettings Settings);

public sealed record BrandingAssetDeleteResult(
    string Slot,
    BrandingSettings Settings);

public sealed record BrandingAssetContent(
    byte[] Content,
    string ContentType,
    string Sha256);

/// <summary>
/// Serviço de upload, leitura e remoção de ativos visuais de branding
/// (logo claro, logo escuro e favicon) com validação por magic bytes,
/// storage S3-compatível e fallback automático para disco local.
/// </summary>
public interface IBrandingAssetService
{
    bool IsValidSlot(string? slot);

    Task<BrandingAssetUploadResult> UploadAsync(
        string slot,
        Stream content,
        string? updatedBy = null,
        CancellationToken ct = default);

    Task<BrandingAssetDeleteResult> DeleteAsync(
        string slot,
        string? updatedBy = null,
        CancellationToken ct = default);

    Task<BrandingAssetContent?> GetAsync(
        string slot,
        CancellationToken ct = default);
}
