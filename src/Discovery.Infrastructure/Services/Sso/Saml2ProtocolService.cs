using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services.Sso;

public sealed class Saml2ProtocolService(
    IRedisService redisService,
    IOptions<PortalOptions> portalOptions) : ISaml2ProtocolService
{
    public SamlAuthnRequestPayload CreateAuthnRequest(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string relayState,
        string? loginHint = null)
    {
        if (string.IsNullOrWhiteSpace(config.SamlSsoUrl)
            || !Uri.TryCreate(config.SamlSsoUrl.Trim(), UriKind.Absolute, out var ssoUri)
            || !string.Equals(ssoUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new SamlSecurityException("saml_misconfigured", "SamlSsoUrl HTTPS não configurado para o provedor SAML.");
        }

        var canonicalBase = (portalOptions.Value.CanonicalApiBaseUrl ?? "https://localhost:5001").Trim().TrimEnd('/');
        var spEntityId = $"{canonicalBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";
        var acsUrl = $"{canonicalBase}/api/v1/portal-auth/saml/acs";

        var saml2Config = new Saml2Configuration
        {
            Issuer = spEntityId,
            SingleSignOnDestination = ssoUri
        };

        var authnRequest = new Saml2AuthnRequest(saml2Config)
        {
            AssertionConsumerServiceUrl = new Uri(acsUrl),
            ForceAuthn = false,
            NameIdPolicy = new NameIdPolicy
            {
                AllowCreate = true,
                Format = NameIdentifierFormats.Email.OriginalString
            }
        };

        var requestId = authnRequest.IdAsString;
        var bindingType = string.Equals(config.SamlBinding?.Trim(), "HTTP-POST", StringComparison.OrdinalIgnoreCase)
            ? "HTTP-POST"
            : "HTTP-Redirect";

        if (bindingType == "HTTP-POST")
        {
            var postBinding = new Saml2PostBinding
            {
                RelayState = relayState
            };
            postBinding.Bind(authnRequest);
            var samlRequestB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(postBinding.XmlDocument.OuterXml));
            return new SamlAuthnRequestPayload(
                RequestId: requestId,
                Binding: "HTTP-POST",
                SsoUrl: ssoUri.ToString(),
                RedirectUrl: null,
                SamlRequestBase64: samlRequestB64,
                RelayState: relayState);
        }

        var redirectBinding = new Saml2RedirectBinding
        {
            RelayState = relayState
        };
        redirectBinding.Bind(authnRequest);

        var redirectUrl = redirectBinding.RedirectLocation.ToString();
        if (!string.IsNullOrWhiteSpace(loginHint))
        {
            var sep = redirectUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            redirectUrl += $"{sep}login_hint={Uri.EscapeDataString(loginHint.Trim())}";
        }

        return new SamlAuthnRequestPayload(
            RequestId: requestId,
            Binding: "HTTP-Redirect",
            SsoUrl: ssoUri.ToString(),
            RedirectUrl: redirectUrl,
            SamlRequestBase64: null,
            RelayState: relayState);
    }

    public async Task<Saml2ResolvedAssertion> ValidateSamlResponseAsync(
        ClientIdentityProvider provider,
        ClientIdentityProviderConfigDto config,
        string samlResponseBase64,
        string? expectedInResponseTo,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(samlResponseBase64))
            throw new SamlSecurityException("saml_missing_response", "SAMLResponse ausente.");

        string xml;
        try
        {
            var bytes = Convert.FromBase64String(samlResponseBase64.Trim());
            xml = Encoding.UTF8.GetString(bytes);
        }
        catch (FormatException ex)
        {
            throw new SamlSecurityException("saml_invalid_base64", "SAMLResponse não é Base64 válido.", ex);
        }

        var canonicalBase = (portalOptions.Value.CanonicalApiBaseUrl ?? "https://localhost:5001").Trim().TrimEnd('/');
        var spEntityId = $"{canonicalBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";
        var acsUrl = $"{canonicalBase}/api/v1/portal-auth/saml/acs";

        return await SamlXmlSecurityValidator.ValidateAndExtractAsync(
            samlXml: xml,
            provider: provider,
            config: config,
            expectedAcsUrl: acsUrl,
            expectedSpEntityId: spEntityId,
            expectedInResponseTo: expectedInResponseTo,
            redisService: redisService,
            ct: ct);
    }
}
