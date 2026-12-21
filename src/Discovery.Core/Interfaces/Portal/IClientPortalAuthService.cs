using Discovery.Core.DTOs.Portal;

namespace Discovery.Core.Interfaces.Portal;

public interface IClientPortalAuthService
{
    Task<PortalServiceResult<PortalDiscoverResponseDto>> DiscoverAsync(
        string? host,
        string? email,
        string? slug,
        CancellationToken ct = default);

    Task<PortalServiceResult<PortalSsoStartResponseDto>> StartWebSsoAsync(
        PortalSsoStartRequestDto request,
        string? requestHost,
        CancellationToken ct = default);

    Task<PortalServiceResult<AgentAuthorizeDispatchResult>> BuildAgentAuthorizeDispatchAsync(
        string txId,
        string? prompt = null,
        string? cspNonce = null,
        CancellationToken ct = default);

    Task<PortalCallbackOutcome> HandleOidcCallbackAsync(
        string? code,
        string? state,
        string? error,
        string? errorDescription,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);

    Task<PortalCallbackOutcome> HandleSamlAcsAsync(
        string? samlResponseBase64,
        string? relayState,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);

    Task<PortalServiceResult<PortalAuthTokensResponseDto>> ExchangeWebCodeAsync(
        string code,
        CancellationToken ct = default);

    Task<PortalServiceResult<PortalAuthTokensResponseDto>> RefreshWebAsync(
        string refreshToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);

    Task<PortalServiceResult<bool>> LogoutWebAsync(
        Guid sessionId,
        Guid clientUserId,
        Guid clientId,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);

    Task<PortalServiceResult<PortalClientUserDto>> GetMeAsync(
        Guid clientUserId,
        string authMethod,
        string[] amr,
        CancellationToken ct = default);

    Task<PortalServiceResult<AgentPortalPolicyResponseDto>> GetAgentPolicyAsync(
        Guid agentId,
        CancellationToken ct = default);

    Task<PortalServiceResult<AgentPortalStartResponseDto>> StartAgentBrokerAsync(
        Guid agentId,
        AgentPortalStartRequestDto request,
        CancellationToken ct = default);

    Task<PortalServiceResult<PortalAuthTokensResponseDto>> ExchangeAgentBrokerCodeAsync(
        Guid agentId,
        AgentPortalExchangeRequestDto request,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);

    Task<PortalServiceResult<PortalAuthTokensResponseDto>> RefreshAgentAsync(
        Guid agentId,
        string refreshToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);

    Task<PortalServiceResult<bool>> LogoutAgentAsync(
        Guid agentId,
        Guid? sessionId,
        string? refreshToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);

    Task<PortalServiceResult<PortalAuthTokensResponseDto>> AssertAdUserAsync(
        Guid agentId,
        AgentAdAssertRequestDto request,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);
}
