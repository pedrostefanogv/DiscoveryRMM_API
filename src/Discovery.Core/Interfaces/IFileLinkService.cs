using Discovery.Core.DTOs;

namespace Discovery.Core.Interfaces;

public interface IFileLinkService
{
    // ── Admin: Share Links (Download) ──
    Task<IReadOnlyList<FileShareLinkDto>> ListShareLinksAsync(
        Guid? clientId = null,
        Guid? siteId = null,
        CancellationToken ct = default);

    Task<FileShareLinkDto> CreateShareLinkAsync(
        CreateShareLinkRequest request,
        string? actor,
        CancellationToken ct = default,
        string? publicBaseUrl = null);

    Task RevokeShareLinkAsync(Guid id, string? actor, CancellationToken ct = default);

    /// <summary>Edita campos do link. Null = nao alterar. Nao toca em ShortCode/CreatedAt/contadores.</summary>
    Task<FileShareLinkDto> UpdateShareLinkAsync(
        Guid id,
        UpdateShareLinkRequest request,
        string? actor,
        CancellationToken ct = default);

    /// <summary>Desativa (temporario, reversivel). Link desativado NAO e acessivel publicamente.</summary>
    Task<FileShareLinkDto> SetShareLinkDisabledAsync(
        Guid id,
        bool disabled,
        string? actor,
        CancellationToken ct = default);

    Task<(Guid? ClientId, Guid? SiteId)?> GetShareLinkScopeAsync(Guid id, CancellationToken ct = default);

    // ── Admin: Upload Links (File Drop) ──
    Task<IReadOnlyList<FileUploadLinkDto>> ListUploadLinksAsync(
        Guid? clientId = null,
        Guid? siteId = null,
        Guid? ticketId = null,
        CancellationToken ct = default);

    Task<FileUploadLinkDto> CreateUploadLinkAsync(
        CreateUploadLinkRequest request,
        string? actor,
        CancellationToken ct = default,
        string? publicBaseUrl = null);

    Task RevokeUploadLinkAsync(Guid id, string? actor, CancellationToken ct = default);

    /// <summary>Edita campos do link. Null = nao alterar. Nao toca em ShortCode/CreatedAt/contadores.</summary>
    Task<FileUploadLinkDto> UpdateUploadLinkAsync(
        Guid id,
        UpdateUploadLinkRequest request,
        string? actor,
        CancellationToken ct = default);

    /// <summary>Desativa (temporario, reversivel). Link desativado NAO e acessivel publicamente.</summary>
    Task<FileUploadLinkDto> SetUploadLinkDisabledAsync(
        Guid id,
        bool disabled,
        string? actor,
        CancellationToken ct = default);

    Task<SendUploadLinkEmailResponse> SendUploadLinkEmailAsync(
        Guid id,
        string? recipientEmailOverride,
        string? actor,
        string? publicBaseUrl = null,
        CancellationToken ct = default);

    Task<(Guid? ClientId, Guid? SiteId)?> GetUploadLinkScopeAsync(Guid id, CancellationToken ct = default);

    // ── Public: Share Links ──
    Task<PublicShareInfoDto> GetPublicShareInfoAsync(
        string shortCode,
        string? sessionToken,
        CancellationToken ct = default);

    Task<RequestLinkOtpResponse> RequestShareOtpAsync(
        string shortCode,
        string email,
        string? ip,
        string? userAgent,
        CancellationToken ct = default);

    Task<VerifyPasscodeResponse> VerifySharePasscodeAsync(
        string shortCode,
        string passcode,
        string? ip,
        string? userAgent,
        CancellationToken ct = default,
        string? email = null);

    Task<PresignedDownloadResponse> DownloadShareFileAsync(
        string shortCode,
        Guid fileId,
        string? sessionToken,
        string? ip,
        string? userAgent,
        CancellationToken ct = default);

    // ── Public: Upload Links (File Drop) ──
    Task<PublicUploadInfoDto> GetPublicUploadInfoAsync(
        string shortCode,
        string? sessionToken,
        CancellationToken ct = default);

    Task<RequestLinkOtpResponse> RequestUploadOtpAsync(
        string shortCode,
        string email,
        string? ip,
        string? userAgent,
        CancellationToken ct = default);

    Task<VerifyPasscodeResponse> VerifyUploadPasscodeAsync(
        string shortCode,
        string passcode,
        string? ip,
        string? userAgent,
        CancellationToken ct = default,
        string? email = null);

    Task<InitiatePublicUploadResponse> InitiatePublicUploadAsync(
        string shortCode,
        InitiatePublicUploadRequest request,
        string? sessionToken,
        CancellationToken ct = default);

    Task<MultipartUploadPartUrlDto> GetPublicUploadPartUrlAsync(
        string shortCode,
        string objectKey,
        string uploadId,
        int partNumber,
        string? sessionToken,
        CancellationToken ct = default);

    Task<ManagedFileSummaryDto> CompletePublicUploadAsync(
        string shortCode,
        CompletePublicUploadRequest request,
        string? sessionToken,
        string? ip,
        string? userAgent,
        CancellationToken ct = default);

    Task AbortPublicUploadAsync(
        string shortCode,
        string objectKey,
        string uploadId,
        string? sessionToken,
        CancellationToken ct = default);
}
