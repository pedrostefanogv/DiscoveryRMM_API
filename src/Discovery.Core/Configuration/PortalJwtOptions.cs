namespace Discovery.Core.Configuration;

public sealed class PortalJwtOptions
{
    public const string SectionName = "Authentication:PortalJwt";

    public string Issuer { get; set; } = "Discovery";
    public string Audience { get; set; } = "Discovery.Portal";
    public int AccessTokenExpirationMinutes { get; set; } = 15;
    public int WebRefreshTokenExpirationDays { get; set; } = 7;
    public int AgentRefreshTokenExpirationDays { get; set; } = 30;
    public int MaxSessionLifetimeDays { get; set; } = 90;
    public int AdAssertedRefreshHours { get; set; } = 12;
    public int RefreshGracePeriodSeconds { get; set; } = 30;
    public string? PrivateKeyPath { get; set; }
    public string? PublicKeyPath { get; set; }
}
