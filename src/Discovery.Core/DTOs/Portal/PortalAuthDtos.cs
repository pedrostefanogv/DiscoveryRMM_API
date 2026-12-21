namespace Discovery.Core.DTOs.Portal;

public sealed record PortalDiscoveredProviderDto(
    Guid Id,
    string ProviderType,
    string DisplayName,
    bool IsDefault = false);

public sealed record PortalDiscoverResponseDto(
    Guid ClientId,
    string? Slug,
    string ClientName,
    bool PortalEnabled,
    IReadOnlyList<PortalDiscoveredProviderDto> Providers);

public sealed record PortalSsoStartRequestDto(
    Guid ProviderId,
    string? ReturnOrigin = null,
    string? LoginHint = null);

public sealed record PortalSsoStartResponseDto(
    string ProviderType,
    string? AuthorizeUrl = null,
    string? Binding = null,
    string? SsoUrl = null,
    string? SamlRequest = null,
    string? RelayState = null);

public sealed record PortalClientUserDto(
    Guid Id,
    Guid ClientId,
    string Email,
    string FullName,
    string PortalRole,
    string AuthMethod,
    string[] Amr,
    DateTime? LastLoginAt);

public sealed record PortalAuthTokensResponseDto(
    string AccessToken,
    string RefreshToken,
    DateTime ExpiresAt,
    int ExpiresInSeconds,
    PortalClientUserDto ClientUser);

public sealed record PortalExchangeRequestDto(string Code);

public sealed record PortalRefreshRequestDto(string RefreshToken);

public sealed record PortalLogoutRequestDto(string? RefreshToken = null);

// ── Agent Broker DTOs ────────────────────────────────────────────────────────

public sealed record AgentPortalProviderSummaryDto(
    Guid Id,
    string ProviderType,
    string DisplayName,
    bool IsDefault,
    string? Issuer);

public sealed record AgentPortalPolicyResponseDto(
    bool ClientPortalEnabled,
    string AgentUserAuthMode,
    bool AdAgentAssertionEnabled,
    bool AgentSilentSsoEnabled,
    bool RequireStrongSsoForApprovals,
    IReadOnlyList<AgentPortalProviderSummaryDto> Providers);

public sealed record AgentPortalStartRequestDto(
    Guid ProviderId,
    string RedirectUri,
    string CodeChallenge,
    string CodeChallengeMethod = "S256",
    string? State = null,
    string? LoginHint = null);

public sealed record AgentPortalStartResponseDto(
    string BrokerAuthorizeUrl,
    string TxId);

public sealed record AgentPortalExchangeRequestDto(
    string Code,
    string CodeVerifier);

public sealed record AgentPortalRefreshRequestDto(string RefreshToken);

public sealed record AgentPortalLogoutRequestDto(string? RefreshToken = null);

public sealed record AgentAdAssertRequestDto(
    string WindowsSid,
    string? Upn = null,
    string? Domain = null,
    string? DisplayName = null);

// ── Protocol & Transaction Internal DTOs ─────────────────────────────────────

public sealed record OidcAuthorizationRequestResult(
    string AuthorizeUrl);

public sealed record OidcResolvedUserClaims(
    string Subject,
    string Email,
    bool EmailVerified,
    string FullName,
    string? DepartmentName,
    string Issuer,
    string? RawClaimsJson);

public sealed record SamlAuthnRequestPayload(
    string RequestId,
    string Binding,
    string SsoUrl,
    string? RedirectUrl,
    string? SamlRequestBase64,
    string? RelayState);

public sealed record Saml2ResolvedAssertion(
    string AssertionId,
    string Subject,
    string Email,
    string FullName,
    string? DepartmentName,
    string Issuer,
    string? InResponseTo,
    DateTime NotBefore,
    DateTime NotOnOrAfter,
    string? RawClaimsJson);

public sealed class SsoTransactionState
{
    public string TxId { get; set; } = string.Empty;
    public string Flow { get; set; } = "web"; // "web" | "agent"
    public Guid ClientId { get; set; }
    public Guid ProviderId { get; set; }
    public string ProviderType { get; set; } = "oidc";
    public string Nonce { get; set; } = string.Empty;
    public string PkceVerifier { get; set; } = string.Empty;
    public string PkceChallenge { get; set; } = string.Empty;
    public string? SamlRequestId { get; set; }
    public string? ReturnOrigin { get; set; }
    public string? LoginHint { get; set; }
    public Guid? AgentId { get; set; }
    public string? AgentRedirectUri { get; set; }
    public string? AgentCodeChallenge { get; set; }
    public string? AgentState { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class AgentBrokerCodePayload
{
    public Guid ClientId { get; set; }
    public Guid ClientUserId { get; set; }
    public Guid AgentId { get; set; }
    public string AuthMethod { get; set; } = "oidc";
    public string CodeChallenge { get; set; } = string.Empty;
}

public sealed class PortalCallbackOutcome
{
    public bool Success { get; init; }
    public string RedirectUrl { get; init; } = string.Empty;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class PortalServiceResult<T>
{
    public bool IsSuccess { get; init; }
    public int StatusCode { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public T? Value { get; init; }

    public static PortalServiceResult<T> Ok(T value)
        => new() { IsSuccess = true, StatusCode = 200, Value = value };

    public static PortalServiceResult<T> Fail(int statusCode, string errorCode, string message)
        => new() { IsSuccess = false, StatusCode = statusCode, ErrorCode = errorCode, ErrorMessage = message };
}

public sealed record AgentAuthorizeDispatchResult(
    bool IsRedirect,
    string? RedirectUrl,
    string? PostHtmlBody,
    string? TargetOrigin);
