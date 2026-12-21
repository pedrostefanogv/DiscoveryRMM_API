namespace Discovery.Core.Configuration;

public sealed class PortalOptions
{
    public const string SectionName = "Portal";

    public string CanonicalApiBaseUrl { get; set; } = "https://localhost:5001";
    public string BaseUrl { get; set; } = "http://localhost:5173";
    public string[] AllowedModes { get; set; } = ["PathSlug"];
    public string WildcardSuffix { get; set; } = string.Empty;

    public bool SupportsMode(string mode) =>
        AllowedModes.Any(m => string.Equals(m?.Trim(), mode, StringComparison.OrdinalIgnoreCase));
}
