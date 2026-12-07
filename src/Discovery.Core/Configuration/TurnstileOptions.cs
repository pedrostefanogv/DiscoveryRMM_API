namespace Discovery.Core.Configuration;

/// <summary>
/// Opções de configuração para validação de Cloudflare Turnstile no login.
/// </summary>
public sealed class TurnstileOptions
{
    public const string SectionName = "Security:Turnstile";

    public bool Enabled { get; set; } = false;
    public string SiteKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string ExpectedAction { get; set; } = "login";
    public string[] AllowedHostnames { get; set; } = [];
    public int TimeoutSeconds { get; set; } = 10;
    public string VerifyUrl { get; set; } = "https://challenges.cloudflare.com/turnstile/v0/siteverify";
}
