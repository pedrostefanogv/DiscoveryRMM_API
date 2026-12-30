namespace Discovery.Core.DTOs;

public sealed record DisplayPlaylistItemDto(
    Guid ExplorerId,
    int DurationSeconds = 60,
    string? TitleOverride = null);

public sealed record DisplayScopeSnapshotDto(
    bool IsGlobal,
    Guid? ClientId,
    Guid? SiteId,
    IReadOnlyList<Guid> AllowedClientIds);

// ── Public Pairing & Display DTOs ────────────────────────────────────────────

public sealed record StartDisplayPairingResponse(
    Guid PairingId,
    string UserCode,
    string DeviceSecret,
    string QrUrl,
    DateTime ExpiresAt,
    int PollIntervalSeconds = 3);

public sealed record PollDisplayPairingRequest(
    Guid PairingId,
    string DeviceSecret);

public sealed record PollDisplayPairingResponse(
    string Status,
    string? DisplayToken = null,
    Guid? DisplayId = null,
    DisplayPublicConfigDto? Config = null,
    string? Message = null);

public sealed record DisplayPublicPlaylistEntryDto(
    Guid ExplorerId,
    string Title,
    int DurationSeconds);

public sealed record DisplayPublicConfigDto(
    Guid DisplayId,
    string Name,
    string? LocationLabel,
    string Theme,
    int RefreshIntervalSeconds,
    bool MaskSensitiveFields,
    int ConfigVersion,
    DateTime ExpiresAt,
    Guid? ClientId,
    Guid? SiteId,
    Guid? PrimaryExplorerId,
    IReadOnlyList<DisplayPublicPlaylistEntryDto> Playlist);

// ── Admin / Management DTOs ──────────────────────────────────────────────────

public sealed record DisplayPairingPreviewDto(
    Guid PairingId,
    string UserCode,
    string Status,
    string? ClientIp,
    string? UserAgent,
    DateTime ExpiresAt,
    DateTime CreatedAt);

public sealed record ApproveDisplayPairingRequest(
    string UserCode,
    string Name,
    string? LocationLabel = null,
    Guid? ClientId = null,
    Guid? SiteId = null,
    Guid? PrimaryExplorerId = null,
    List<DisplayPlaylistItemDto>? Playlist = null,
    int RefreshIntervalSeconds = 60,
    string Theme = "dark_noc",
    bool MaskSensitiveFields = true,
    int ValidDays = 30,
    string ExpirationMode = "fixed_days",
    int? OfflineRevokeMinutes = null);

public sealed record UpdateDisplayDeviceRequest(
    string? Name = null,
    string? LocationLabel = null,
    Guid? ClientId = null,
    Guid? SiteId = null,
    Guid? PrimaryExplorerId = null,
    List<DisplayPlaylistItemDto>? Playlist = null,
    int? RefreshIntervalSeconds = null,
    string? Theme = null,
    bool? MaskSensitiveFields = null,
    string? ExpirationMode = null,
    int? OfflineRevokeMinutes = null);

public sealed record RenewDisplayRequest(
    int ValidDays = 30,
    string? ExpirationMode = null,
    int? OfflineRevokeMinutes = null);

public sealed record RepairDisplayRequest(
    string UserCode,
    string? ExpirationMode = null,
    int? ValidDays = null,
    int? OfflineRevokeMinutes = null);

public sealed record DisplayDeviceDto(
    Guid Id,
    string Name,
    string? LocationLabel,
    string TokenPrefix,
    string Status,
    string EffectiveStatus,
    string ExpirationMode,
    int? OfflineRevokeMinutes,
    string? RevokeReason,
    Guid AuthorizedByUserId,
    string? AuthorizedByName,
    Guid? RevokedByUserId,
    string? RevokedByName,
    Guid? ClientId,
    string? ClientName,
    Guid? SiteId,
    string? SiteName,
    Guid? PrimaryExplorerId,
    string? PrimaryExplorerName,
    IReadOnlyList<DisplayPlaylistItemDto> Playlist,
    int RefreshIntervalSeconds,
    string Theme,
    bool MaskSensitiveFields,
    int ConfigVersion,
    DateTime ExpiresAt,
    DateTime? LastSeenAt,
    DateTime? LastPairedAt,
    DateTime? LastIpChangedAt,
    string? LastIp,
    string? UserAgent,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? RevokedAt,
    DateTime? ArchivedAt);
