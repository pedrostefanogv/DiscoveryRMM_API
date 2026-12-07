using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Discovery.Core.Configuration;
using Discovery.Core.Interfaces.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services.Security;

/// <summary>
/// Implementação do verificador de Cloudflare Turnstile usando o endpoint oficial siteverify.
/// </summary>
public sealed class CloudflareTurnstileVerifier(
    HttpClient httpClient,
    IOptions<TurnstileOptions> options,
    ILogger<CloudflareTurnstileVerifier> logger) : ITurnstileVerifier
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly TurnstileOptions _options = options.Value;
    private readonly ILogger<CloudflareTurnstileVerifier> _logger = logger;

    public bool IsEnabled => _options.Enabled;

    public TurnstilePublicConfigDto GetPublicConfig()
    {
        if (_options.Enabled && !string.IsNullOrWhiteSpace(_options.SiteKey))
        {
            return new TurnstilePublicConfigDto(true, "turnstile", _options.SiteKey.Trim());
        }

        return new TurnstilePublicConfigDto(false, null, null);
    }

    public async Task<TurnstileVerificationResult> VerifyAsync(
        string? token,
        string? remoteIp,
        CancellationToken ct = default)
    {
        if (!_options.Enabled)
        {
            return TurnstileVerificationResult.Passed();
        }

        if (string.IsNullOrWhiteSpace(_options.SecretKey))
        {
            _logger.LogError("Cloudflare Turnstile está habilitado, mas Security:Turnstile:SecretKey não foi configurado.");
            return TurnstileVerificationResult.Failed(
                "Verificação de segurança mal configurada no servidor. Contate o administrador.");
        }

        var normalizedToken = token?.Trim();
        if (string.IsNullOrEmpty(normalizedToken) || normalizedToken.Length > 2048)
        {
            return TurnstileVerificationResult.Failed(
                "Complete a verificação de segurança (CAPTCHA) antes de continuar.");
        }

        var formFields = new Dictionary<string, string>
        {
            ["secret"] = _options.SecretKey.Trim(),
            ["response"] = normalizedToken
        };

        if (!string.IsNullOrWhiteSpace(remoteIp))
        {
            formFields["remoteip"] = remoteIp.Trim();
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 2, 30)));

        SiteVerifyResponse? payload;
        try
        {
            using var content = new FormUrlEncodedContent(formFields);
            using var response = await _httpClient.PostAsync(_options.VerifyUrl, content, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Cloudflare Turnstile siteverify retornou status HTTP {StatusCode}.",
                    (int)response.StatusCode);
                return TurnstileVerificationResult.Failed(
                    "Não foi possível validar a verificação de segurança. Recarregue o desafio e tente novamente.");
            }

            payload = await response.Content.ReadFromJsonAsync<SiteVerifyResponse>(cancellationToken: timeoutCts.Token);
            if (payload is null)
            {
                _logger.LogWarning("Cloudflare Turnstile siteverify retornou corpo vazio ou inválido.");
                return TurnstileVerificationResult.Failed(
                    "Não foi possível validar a verificação de segurança. Recarregue o desafio e tente novamente.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha de comunicação ao validar Cloudflare Turnstile siteverify.");
            return TurnstileVerificationResult.Failed(
                "Não foi possível validar a verificação de segurança. Recarregue o desafio e tente novamente.");
        }

        if (!payload.Success)
        {
            _logger.LogWarning(
                "Cloudflare Turnstile rejeitou o token. ErrorCodes={ErrorCodes}",
                payload.ErrorCodes is { Count: > 0 } ? string.Join(",", payload.ErrorCodes) : "none");
            return TurnstileVerificationResult.Failed(
                "Verificação de segurança inválida ou expirada. Tente novamente.",
                payload.ErrorCodes);
        }

        var expectedAction = _options.ExpectedAction?.Trim();
        if (!string.IsNullOrWhiteSpace(expectedAction) &&
            !string.Equals(payload.Action, expectedAction, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Cloudflare Turnstile action divergente. Esperado={ExpectedAction}, Recebido={ActualAction}",
                expectedAction,
                payload.Action ?? "<null>");
            return TurnstileVerificationResult.Failed(
                "Verificação de segurança inválida ou expirada. Tente novamente.",
                payload.ErrorCodes);
        }

        var allowedHostnames = (_options.AllowedHostnames ?? [])
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .ToArray();

        if (allowedHostnames.Length > 0 &&
            (string.IsNullOrWhiteSpace(payload.Hostname) ||
             !allowedHostnames.Contains(payload.Hostname.Trim(), StringComparer.OrdinalIgnoreCase)))
        {
            _logger.LogWarning(
                "Cloudflare Turnstile hostname não autorizado. Recebido={ActualHostname}",
                payload.Hostname ?? "<null>");
            return TurnstileVerificationResult.Failed(
                "Verificação de segurança inválida ou expirada. Tente novamente.",
                payload.ErrorCodes);
        }

        return TurnstileVerificationResult.Passed();
    }

    private sealed class SiteVerifyResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; init; }

        [JsonPropertyName("action")]
        public string? Action { get; init; }

        [JsonPropertyName("hostname")]
        public string? Hostname { get; init; }

        [JsonPropertyName("error-codes")]
        public List<string>? ErrorCodes { get; init; }
    }
}
