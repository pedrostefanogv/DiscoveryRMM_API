namespace Discovery.Core.Entities;

public sealed class DisplayDevice
{
    public const string StatusActive = "active";
    public const string StatusRevoked = "revoked";
    public const string StatusExpired = "expired";

    public const string ExpirationModeFixedDays = "fixed_days";
    public const string ExpirationModeOfflineTimeout = "offline_timeout";

    public const string RevokeReasonManual = "manual";
    public const string RevokeReasonOfflineTimeout = "offline_timeout";

    public const string ThemeDarkNoc = "dark_noc";
    public const string ThemeLight = "light";

    public const int MinRefreshSeconds = 30;
    public const int DefaultRefreshSeconds = 60;
    public const int MaxRefreshSeconds = 3600;
    public const int MaxValidDays = 30;
    public const int DefaultValidDays = 30;
    public const int MinOfflineRevokeMinutes = 5;
    public const int DefaultOfflineRevokeMinutes = 1440; // 24h
    public const int MaxOfflineRevokeMinutes = 43200; // 30 dias

    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? LocationLabel { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string TokenPrefix { get; set; } = string.Empty;
    public string Status { get; set; } = StatusActive;
    public string ExpirationMode { get; set; } = ExpirationModeFixedDays;
    public int? OfflineRevokeMinutes { get; set; }
    public string? RevokeReason { get; set; }
    public Guid AuthorizedByUserId { get; set; }
    public string AuthorizedScopeJson { get; set; } = "{}";
    public Guid? ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public Guid? PrimaryExplorerId { get; set; }
    public string PlaylistJson { get; set; } = "[]";
    public int RefreshIntervalSeconds { get; set; } = DefaultRefreshSeconds;
    public string Theme { get; set; } = ThemeDarkNoc;
    public bool MaskSensitiveFields { get; set; } = true;
    public int ConfigVersion { get; set; } = 1;
    public DateTime ExpiresAt { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public DateTime? LastPairedAt { get; set; }
    public DateTime? LastIpChangedAt { get; set; }
    public string? LastIp { get; set; }
    public string? UserAgent { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAt { get; set; }
    public Guid? RevokedByUserId { get; set; }
    public DateTime? ArchivedAt { get; set; }
}

public sealed class DisplayPairingCode
{
    public const string StatusPending = "pending";
    public const string StatusApproved = "approved";
    public const string StatusConsumed = "consumed";
    public const string StatusExpired = "expired";
    public const string StatusCancelled = "cancelled";

    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan CodeTtl = TimeSpan.FromMinutes(10);

    public Guid Id { get; set; }
    public string UserCode { get; set; } = string.Empty;
    public string DeviceSecretHash { get; set; } = string.Empty;
    public string Status { get; set; } = StatusPending;
    public int FailedAttempts { get; set; }
    public Guid? DisplayDeviceId { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string? ClientIp { get; set; }
    public string? UserAgent { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
