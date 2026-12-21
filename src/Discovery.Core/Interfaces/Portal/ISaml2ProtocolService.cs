using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities.Portal;

namespace Discovery.Core.Interfaces.Portal;

public interface ISaml2ProtocolService
{
    SamlAuthnRequestPayload CreateAuthnRequest(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string relayState,
        string? loginHint = null);

    Task<Saml2ResolvedAssertion> ValidateSamlResponseAsync(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string samlResponseBase64,
        string? expectedInResponseTo,
        CancellationToken ct = default);
}
