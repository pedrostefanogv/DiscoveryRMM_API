using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Services.Portal;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Discovery.Infrastructure.Services.Sso;

public sealed class OidcProtocolException(string code, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public string Code { get; } = code;
}

public sealed class OidcProtocolService : IOidcProtocolService
{
    private const int MaxTokenResponseBytes = 512 * 1024;
    private static readonly TimeSpan TokenTimeout = TimeSpan.FromSeconds(5);

    private static readonly HttpClient SharedBackchannelHttpClient =
        new(SsoMetadataHttpClient.CreateValidatedSocketsHttpHandler())
        {
            Timeout = TokenTimeout
        };

    private readonly ISsoMetadataHttpClient _metadataHttpClient;
    private readonly HttpClient _backchannelHttpClient;
    private readonly ILogger<OidcProtocolService> _logger;

    public OidcProtocolService(
        ISsoMetadataHttpClient metadataHttpClient,
        ILogger<OidcProtocolService> logger)
    {
        _metadataHttpClient = metadataHttpClient;
        _backchannelHttpClient = SharedBackchannelHttpClient;
        _logger = logger;
    }

    internal OidcProtocolService(
        ISsoMetadataHttpClient metadataHttpClient,
        HttpMessageHandler backchannelHandler,
        ILogger<OidcProtocolService> logger)
    {
        _metadataHttpClient = metadataHttpClient;
        _backchannelHttpClient = new HttpClient(backchannelHandler, disposeHandler: false)
        {
            Timeout = TokenTimeout
        };
        _logger = logger;
    }

    private static readonly HashSet<string> AllowedAuthorizePrompts =
        new(StringComparer.Ordinal) { "none", "select_account", "login" };

    public async Task<OidcAuthorizationRequestResult> BuildAuthorizationRequestAsync(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string state,
        string nonce,
        string codeChallenge,
        string redirectUri,
        string? loginHint = null,
        string? prompt = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.ClientId))
            throw new OidcProtocolException("oidc_misconfigured", "ClientId OIDC não configurado para este provedor.");

        var endpoints = await ResolveEndpointsAsync(provider, config, ct);
        if (string.IsNullOrWhiteSpace(endpoints.AuthorizationEndpoint))
            throw new OidcProtocolException("oidc_misconfigured", "AuthorizationEndpoint OIDC não configurado ou ausente na descoberta.");

        await _metadataHttpClient.ValidateUrlAsync(endpoints.AuthorizationEndpoint, ct);

        var scopes = config.Scopes is { Length: > 0 }
            ? string.Join(' ', config.Scopes.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()))
            : "openid profile email";
        if (!scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("openid", StringComparer.Ordinal))
            scopes = "openid " + scopes;

        var query = new List<string>
        {
            $"client_id={Uri.EscapeDataString(config.ClientId.Trim())}",
            "response_type=code",
            $"scope={Uri.EscapeDataString(scopes)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            $"state={Uri.EscapeDataString(state)}",
            $"nonce={Uri.EscapeDataString(nonce)}",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            "code_challenge_method=S256"
        };

        if (!string.IsNullOrWhiteSpace(loginHint))
            query.Add($"login_hint={Uri.EscapeDataString(loginHint.Trim())}");

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            var trimmedPrompt = prompt.Trim();
            if (AllowedAuthorizePrompts.Contains(trimmedPrompt))
                query.Add($"prompt={Uri.EscapeDataString(trimmedPrompt)}");
        }

        var separator = endpoints.AuthorizationEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var authorizeUrl = endpoints.AuthorizationEndpoint + separator + string.Join("&", query);

        return new OidcAuthorizationRequestResult(authorizeUrl);
    }

    public async Task<OidcResolvedUserClaims> ExchangeCodeAndValidateIdTokenAsync(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string code,
        string codeVerifier,
        string expectedNonce,
        string redirectUri,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.ClientId))
            throw new OidcProtocolException("oidc_misconfigured", "ClientId OIDC não configurado.");

        var endpoints = await ResolveEndpointsAsync(provider, config, ct);
        if (string.IsNullOrWhiteSpace(endpoints.TokenEndpoint))
            throw new OidcProtocolException("oidc_misconfigured", "TokenEndpoint OIDC não configurado.");
        if (string.IsNullOrWhiteSpace(endpoints.JwksUri))
            throw new OidcProtocolException("oidc_misconfigured", "JwksUri OIDC não configurado.");

        await _metadataHttpClient.ValidateUrlAsync(endpoints.TokenEndpoint, ct);

        // 1. Exchange authorization code for tokens (with PKCE code_verifier)
        var formParams = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", redirectUri),
            new("client_id", config.ClientId.Trim()),
            new("code_verifier", codeVerifier)
        };
        if (!string.IsNullOrWhiteSpace(config.ClientSecret))
            formParams.Add(new("client_secret", config.ClientSecret.Trim()));

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, endpoints.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(formParams)
        };
        tokenRequest.Headers.Accept.ParseAdd("application/json");

        string tokenBody;
        using (var tokenTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            tokenTimeoutCts.CancelAfter(TokenTimeout);
            HttpResponseMessage tokenResponse;
            try
            {
                tokenResponse = await _backchannelHttpClient.SendAsync(
                    tokenRequest, HttpCompletionOption.ResponseHeadersRead, tokenTimeoutCts.Token);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new OidcProtocolException("oidc_token_timeout", "Timeout ao trocar código no token_endpoint OIDC.", ex);
            }

            using (tokenResponse)
            {
                tokenBody = await ReadLimitedBodyAsync(tokenResponse.Content, tokenTimeoutCts.Token);
                if (!tokenResponse.IsSuccessStatusCode)
                {
                    _logger.LogWarning("OIDC token endpoint returned HTTP {Status} for provider {ProviderId}",
                        (int)tokenResponse.StatusCode, provider.Id);
                    throw new OidcProtocolException("oidc_token_exchange_failed",
                        $"Token endpoint OIDC retornou HTTP {(int)tokenResponse.StatusCode}.");
                }
            }
        }

        string? idToken;
        string? accessToken;
        try
        {
            using var tokenJson = JsonDocument.Parse(tokenBody);
            if (tokenJson.RootElement.ValueKind != JsonValueKind.Object)
                throw new OidcProtocolException("oidc_invalid_token_response", "Resposta do token_endpoint inválida.");

            idToken = tokenJson.RootElement.TryGetProperty("id_token", out var idTokEl) && idTokEl.ValueKind == JsonValueKind.String
                ? idTokEl.GetString()
                : null;
            accessToken = tokenJson.RootElement.TryGetProperty("access_token", out var accTokEl) && accTokEl.ValueKind == JsonValueKind.String
                ? accTokEl.GetString()
                : null;
        }
        catch (JsonException ex)
        {
            throw new OidcProtocolException("oidc_invalid_token_response", "JSON inválido retornado pelo token_endpoint OIDC.", ex);
        }

        if (string.IsNullOrWhiteSpace(idToken))
            throw new OidcProtocolException("oidc_missing_id_token", "Resposta do provedor OIDC não contém id_token.");

        // 2. Fetch JWKS strictly via SSRF-hardened ISsoMetadataHttpClient
        var jwksResult = await _metadataHttpClient.FetchAsync(endpoints.JwksUri, ct);
        JsonWebKeySet jwks;
        try
        {
            jwks = new JsonWebKeySet(jwksResult.Body);
        }
        catch (Exception ex)
        {
            throw new OidcProtocolException("oidc_invalid_jwks", $"JWKS inválido retornado pelo provedor: {ex.Message}", ex);
        }

        var signingKeys = jwks.GetSigningKeys();
        if (signingKeys is null || signingKeys.Count == 0)
            throw new OidcProtocolException("oidc_empty_jwks", "Nenhuma chave pública de assinatura encontrada no JWKS.");

        var expectedIssuer = !string.IsNullOrWhiteSpace(provider.Issuer)
            ? provider.Issuer.Trim()
            : (!string.IsNullOrWhiteSpace(endpoints.Issuer)
                ? endpoints.Issuer.Trim()
                : config.Authority?.Trim());

        if (string.IsNullOrWhiteSpace(expectedIssuer))
            throw new OidcProtocolException("oidc_misconfigured", "Issuer OIDC não configurado nem descoberto.");

        var validIssuers = new[]
        {
            expectedIssuer,
            expectedIssuer.TrimEnd('/'),
            expectedIssuer.TrimEnd('/') + "/"
        }.Distinct(StringComparer.Ordinal).ToArray();

        var handler = new JwtSecurityTokenHandler
        {
            MapInboundClaims = false
        };

        var validationParams = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = validIssuers,
            ValidateAudience = true,
            ValidAudience = config.ClientId.Trim(),
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = signingKeys,
            ValidateLifetime = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromMinutes(2)
        };

        ClaimsPrincipal principal;
        SecurityToken validatedToken;
        try
        {
            principal = handler.ValidateToken(idToken, validationParams, out validatedToken);
        }
        catch (SecurityTokenException ex)
        {
            _logger.LogWarning(ex, "OIDC id_token validation failed for provider {ProviderId}", provider.Id);
            throw new OidcProtocolException("oidc_invalid_id_token", $"Falha ao validar id_token OIDC: {ex.Message}", ex);
        }

        // 3. Verify nonce
        var tokenNonce = principal.FindFirst("nonce")?.Value;
        if (string.IsNullOrWhiteSpace(tokenNonce) || !string.Equals(tokenNonce, expectedNonce, StringComparison.Ordinal))
            throw new OidcProtocolException("oidc_nonce_mismatch", "Nonce do id_token OIDC inválido ou divergente.");

        var subject = GetClaimValue(principal, config.SubjectClaim)
            ?? principal.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(subject))
            throw new OidcProtocolException("oidc_missing_subject", "Claim 'sub' ausente no id_token OIDC.");

        var email = GetClaimValue(principal, config.EmailClaim)
            ?? principal.FindFirst("email")?.Value
            ?? principal.FindFirst("preferred_username")?.Value
            ?? principal.FindFirst("upn")?.Value;

        var emailVerifiedRaw = principal.FindFirst("email_verified")?.Value;
        var edovRaw = principal.FindFirst("xms_edov")?.Value;
        var emailVerified = string.Equals(emailVerifiedRaw, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(emailVerifiedRaw, "1", StringComparison.Ordinal)
            || string.Equals(edovRaw, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(edovRaw, "1", StringComparison.Ordinal);

        // Fallback to UserInfo if email missing and endpoint + access_token available
        if (string.IsNullOrWhiteSpace(email)
            && !string.IsNullOrWhiteSpace(endpoints.UserInfoEndpoint)
            && !string.IsNullOrWhiteSpace(accessToken))
        {
            var userInfo = await TryFetchUserInfoAsync(endpoints.UserInfoEndpoint, accessToken, ct);
            if (userInfo.HasValue)
            {
                email ??= GetJsonString(userInfo.Value, config.EmailClaim ?? "email")
                    ?? GetJsonString(userInfo.Value, "email")
                    ?? GetJsonString(userInfo.Value, "preferred_username");
                if (!emailVerified && userInfo.Value.TryGetProperty("email_verified", out var evEl) && evEl.ValueKind == JsonValueKind.True)
                    emailVerified = true;
            }
        }

        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@', StringComparison.Ordinal))
            throw new OidcProtocolException("oidc_missing_email", "E-mail do usuário não encontrado nas claims OIDC.");

        var fullName = GetClaimValue(principal, config.NameClaim)
            ?? principal.FindFirst("name")?.Value;
        if (string.IsNullOrWhiteSpace(fullName))
        {
            var given = principal.FindFirst("given_name")?.Value;
            var family = principal.FindFirst("family_name")?.Value;
            fullName = $"{given} {family}".Trim();
        }
        if (string.IsNullOrWhiteSpace(fullName))
            fullName = email.Split('@')[0];

        var department = GetClaimValue(principal, config.DepartmentClaim)
            ?? principal.FindFirst("department")?.Value;

        var claimsSnapshot = JsonSerializer.Serialize(
            principal.Claims
                .GroupBy(c => c.Type)
                .ToDictionary(g => g.Key, g => g.Count() == 1 ? (object)g.First().Value : g.Select(c => c.Value).ToArray()));

        var resolvedIssuer = (validatedToken as JwtSecurityToken)?.Issuer ?? expectedIssuer;

        return new OidcResolvedUserClaims(
            Subject: subject.Trim(),
            Email: email.Trim(),
            EmailVerified: emailVerified,
            FullName: fullName.Trim(),
            DepartmentName: string.IsNullOrWhiteSpace(department) ? null : department.Trim(),
            Issuer: resolvedIssuer,
            RawClaimsJson: claimsSnapshot);
    }

    private async Task<ResolvedOidcEndpoints> ResolveEndpointsAsync(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        CancellationToken ct)
    {
        var authz = NormalizeUrl(config.AuthorizationEndpoint);
        var token = NormalizeUrl(config.TokenEndpoint);
        var jwks = NormalizeUrl(config.JwksUri);
        var userInfo = NormalizeUrl(config.UserInfoEndpoint);
        var issuer = NormalizeUrl(provider.Issuer) ?? NormalizeUrl(config.Authority);

        if (!string.IsNullOrWhiteSpace(authz)
            && !string.IsNullOrWhiteSpace(token)
            && !string.IsNullOrWhiteSpace(jwks)
            && !string.IsNullOrWhiteSpace(issuer))
        {
            return new ResolvedOidcEndpoints(issuer, authz, token, jwks, userInfo);
        }

        string? discoveryUrl = null;
        if (!string.IsNullOrWhiteSpace(provider.MetadataUrl))
        {
            discoveryUrl = provider.MetadataUrl.Trim();
        }
        else
        {
            var baseAuth = NormalizeUrl(config.Authority) ?? NormalizeUrl(provider.Issuer);
            if (!string.IsNullOrWhiteSpace(baseAuth))
                discoveryUrl = baseAuth.TrimEnd('/') + "/.well-known/openid-configuration";
        }

        if (string.IsNullOrWhiteSpace(discoveryUrl))
            throw new OidcProtocolException("oidc_misconfigured", "MetadataUrl ou Authority/Issuer OIDC não configurado.");

        var discoveryFetch = await _metadataHttpClient.FetchAsync(discoveryUrl, ct);
        OpenIdConnectConfiguration oidcConfig;
        try
        {
            oidcConfig = OpenIdConnectConfiguration.Create(discoveryFetch.Body);
        }
        catch (Exception ex)
        {
            throw new OidcProtocolException("oidc_invalid_discovery", $"Documento de descoberta OIDC inválido: {ex.Message}", ex);
        }

        return new ResolvedOidcEndpoints(
            Issuer: issuer ?? NormalizeUrl(oidcConfig.Issuer),
            AuthorizationEndpoint: authz ?? NormalizeUrl(oidcConfig.AuthorizationEndpoint),
            TokenEndpoint: token ?? NormalizeUrl(oidcConfig.TokenEndpoint),
            JwksUri: jwks ?? NormalizeUrl(oidcConfig.JwksUri),
            UserInfoEndpoint: userInfo ?? NormalizeUrl(oidcConfig.UserInfoEndpoint));
    }

    private async Task<JsonElement?> TryFetchUserInfoAsync(string userInfoUrl, string accessToken, CancellationToken ct)
    {
        try
        {
            await _metadataHttpClient.ValidateUrlAsync(userInfoUrl, ct);
            using var req = new HttpRequestMessage(HttpMethod.Get, userInfoUrl);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.Accept.ParseAdd("application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TokenTimeout);
            using var res = await _backchannelHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode)
                return null;

            var body = await ReadLimitedBodyAsync(res.Content, cts.Token);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ReadLimitedBodyAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read == 0) break;

            total += read;
            if (total > MaxTokenResponseBytes)
                throw new OidcProtocolException("oidc_response_too_large", "Resposta do provedor OIDC excede 512 KB.");

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string? GetClaimValue(ClaimsPrincipal principal, string? claimType)
        => string.IsNullOrWhiteSpace(claimType) ? null : principal.FindFirst(claimType.Trim())?.Value;

    private static string? GetJsonString(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string? NormalizeUrl(string? url)
        => string.IsNullOrWhiteSpace(url) ? null : url.Trim();

    private sealed record ResolvedOidcEndpoints(
        string? Issuer,
        string? AuthorizationEndpoint,
        string? TokenEndpoint,
        string? JwksUri,
        string? UserInfoEndpoint);
}
