namespace Discovery.Core.ValueObjects;

/// <summary>
/// Configurações globais de branding (white-label) da aplicação.
/// Escopo estritamente global (ServerConfiguration.BrandingSettingsJson).
/// </summary>
public class BrandingSettings
{
    public const string DefaultApplicationName = "Discovery";
    public const string DefaultPrimaryColor = "#6366f1";
    public const string DefaultSecondaryColor = "#ec4899";

    public string ApplicationName { get; set; } = DefaultApplicationName;
    public string? LogoUrl { get; set; }
    public string? LogoLightUrl { get; set; }
    public string? LogoDarkUrl { get; set; }
    public string? FaviconUrl { get; set; }
    public string PrimaryColor { get; set; } = DefaultPrimaryColor;
    public string SecondaryColor { get; set; } = DefaultSecondaryColor;
    public string? SidebarColor { get; set; }
    public string? HeaderColor { get; set; }
    public string? CompanyName { get; set; }
    public string? CompanyWebsite { get; set; }
    public string? SupportEmail { get; set; }
    public string? LoginSubtitle { get; set; }
    public string? LoginFooterText { get; set; }
    public bool ShowLoginFeatureCards { get; set; } = true;
}
