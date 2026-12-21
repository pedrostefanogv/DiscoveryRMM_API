namespace Discovery.Core.Entities.Portal;

public class ClientUserSession
{
    public Guid Id { get; set; }
    public Guid ClientUserId { get; set; }
    public Guid ClientId { get; set; }
    public Guid? AgentId { get; set; }
    public string? WindowsSessionSid { get; set; }

    /// <summary>"oidc" | "saml2" | "ad_agent_asserted"</summary>
    public string AuthMethod { get; set; } = string.Empty;

    public string AccessTokenHash { get; set; } = string.Empty;
    public string RefreshTokenHash { get; set; } = string.Empty;
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? RefreshTokenGracePeriodUntil { get; set; }

    public bool IsRevoked => RevokedAt.HasValue;
    public bool IsExpired => DateTime.UtcNow > ExpiresAt;
    public bool IsValid => !IsRevoked && !IsExpired;
    public bool IsWithinRefreshGracePeriod =>
        RefreshTokenGracePeriodUntil.HasValue && DateTime.UtcNow < RefreshTokenGracePeriodUntil.Value;
}
