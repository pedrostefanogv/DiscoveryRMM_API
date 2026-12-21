using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities.Portal;

namespace Discovery.Core.Interfaces.Portal;

public interface IOidcProtocolService
{
    Task<OidcAuthorizationRequestResult> BuildAuthorizationRequestAsync(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string state,
        string nonce,
        string codeChallenge,
        string redirectUri,
        string? loginHint = null,
        string? prompt = null,
        CancellationToken ct = default);

    Task<OidcResolvedUserClaims> ExchangeCodeAndValidateIdTokenAsync(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string code,
        string codeVerifier,
        string expectedNonce,
        string redirectUri,
        CancellationToken ct = default);
}
