namespace Discovery.Core.Interfaces.Security;

/// <summary>
/// Configuração pública de CAPTCHA exposta ao frontend no carregamento da tela de login.
/// </summary>
public sealed record TurnstilePublicConfigDto(bool Enabled, string? Provider, string? SiteKey);

/// <summary>
/// Resultado da verificação server-side de token Cloudflare Turnstile.
/// </summary>
public sealed record TurnstileVerificationResult(
    bool Succeeded,
    string? ErrorMessage = null,
    IReadOnlyList<string>? ErrorCodes = null)
{
    public static TurnstileVerificationResult Passed() => new(true);

    public static TurnstileVerificationResult Failed(
        string errorMessage,
        IReadOnlyList<string>? errorCodes = null) => new(false, errorMessage, errorCodes);
}

/// <summary>
/// Validador server-side de tokens Cloudflare Turnstile via endpoint siteverify.
/// </summary>
public interface ITurnstileVerifier
{
    bool IsEnabled { get; }
    TurnstilePublicConfigDto GetPublicConfig();
    Task<TurnstileVerificationResult> VerifyAsync(string? token, string? remoteIp, CancellationToken ct = default);
}
