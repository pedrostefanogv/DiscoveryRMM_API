namespace Discovery.Core.Entities.Portal;

public class ClientIdentityProvider
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }

    /// <summary>"oidc" | "saml2"</summary>
    public string ProviderType { get; set; } = "oidc";

    public string DisplayName { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public bool IsDefault { get; set; }
    public bool AllowIdpInitiatedSaml { get; set; }
    public bool JitProvisioningEnabled { get; set; } = true;

    /// <summary>JSON array de domínios de e-mail em lowercase permitidos no JIT/discover.</summary>
    public string AllowedEmailDomainsJson { get; set; } = "[]";

    public bool AutoLinkByVerifiedEmail { get; set; }
    public string? Issuer { get; set; }
    public string? MetadataUrl { get; set; }

    /// <summary>JSON de configuração do provedor cifrado com ISecretProtector ("enc:v1:").</summary>
    public string EncryptedConfiguration { get; set; } = "{}";

    /// <summary>JSON array de thumbprints SHA-256 dos certificados do IdP.</summary>
    public string CertificateThumbprintsJson { get; set; } = "[]";

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
