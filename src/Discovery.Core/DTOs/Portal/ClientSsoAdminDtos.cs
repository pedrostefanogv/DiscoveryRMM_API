namespace Discovery.Core.DTOs.Portal;

public sealed class ClientIdentityProviderConfigDto
{
    // OIDC fields
    public string? Authority { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? AuthorizationEndpoint { get; set; }
    public string? TokenEndpoint { get; set; }
    public string? UserInfoEndpoint { get; set; }
    public string? JwksUri { get; set; }
    public string? EndSessionEndpoint { get; set; }
    public string[]? Scopes { get; set; }
    public string? TenantId { get; set; }

    // SAML 2.0 fields
    public string? SamlEntityId { get; set; }
    public string? SamlSsoUrl { get; set; }
    public string? SamlSloUrl { get; set; }
    public string? SamlBinding { get; set; }
    public string[]? SamlSigningCertificatesPem { get; set; }
    public bool SignAuthnRequests { get; set; }
    public string? SpSigningCertificatePem { get; set; }
    public string? SpSigningPrivateKeyPem { get; set; }

    // Claim mappings
    public string? EmailClaim { get; set; }
    public string? NameClaim { get; set; }
    public string? SubjectClaim { get; set; }
    public string? DepartmentClaim { get; set; }
}

public sealed record ClientSsoProviderConfigViewDto(
    string? Authority,
    string? ClientId,
    bool HasClientSecret,
    string? ClientSecretMasked,
    string? AuthorizationEndpoint,
    string? TokenEndpoint,
    string? UserInfoEndpoint,
    string? JwksUri,
    string? EndSessionEndpoint,
    string[] Scopes,
    string? TenantId,
    string? SamlEntityId,
    string? SamlSsoUrl,
    string? SamlSloUrl,
    string? SamlBinding,
    string[] SamlSigningCertificatesPem,
    bool SignAuthnRequests,
    bool HasSpSigningPrivateKey,
    string? EmailClaim,
    string? NameClaim,
    string? SubjectClaim,
    string? DepartmentClaim);

public sealed record ClientSsoProviderDto(
    Guid Id,
    Guid ClientId,
    string ProviderType,
    string DisplayName,
    bool IsEnabled,
    bool IsDefault,
    bool AllowIdpInitiatedSaml,
    bool JitProvisioningEnabled,
    IReadOnlyList<string> AllowedEmailDomains,
    bool AutoLinkByVerifiedEmail,
    string? Issuer,
    string? MetadataUrl,
    IReadOnlyList<string> CertificateThumbprints,
    ClientSsoProviderConfigViewDto Configuration,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record UpsertClientSsoProviderRequestDto(
    string ProviderType,
    string DisplayName,
    bool IsEnabled = true,
    bool IsDefault = false,
    bool AllowIdpInitiatedSaml = false,
    bool JitProvisioningEnabled = true,
    IReadOnlyList<string>? AllowedEmailDomains = null,
    bool AutoLinkByVerifiedEmail = false,
    string? Issuer = null,
    string? MetadataUrl = null,
    IReadOnlyList<string>? CertificateThumbprints = null,
    ClientIdentityProviderConfigDto? Configuration = null,
    bool ClearClientSecret = false,
    bool ClearSpSigningPrivateKey = false);

public sealed record SsoDiscoveryTestResultDto(
    bool Success,
    string ProviderType,
    string TestedUrl,
    string? Issuer,
    string? AuthorizationEndpoint,
    string? TokenEndpoint,
    string? UserInfoEndpoint,
    string? JwksUri,
    string? SamlSsoUrl,
    string? SamlSloUrl,
    IReadOnlyList<string> CertificateThumbprints,
    IReadOnlyList<string> Warnings,
    string? Error = null);

public sealed record ClientPortalSettingsDto(
    Guid ClientId,
    string ClientName,
    string? PortalSlug,
    string? PortalCustomDomain,
    bool PortalCustomDomainVerified,
    bool? ClientPortalEnabled,
    string? AgentUserAuthMode,
    bool? AdAgentAssertionEnabled,
    IReadOnlyList<string>? AdAllowedDomains,
    bool? RequireStrongSsoForApprovals,
    bool? AgentSilentSsoEnabled,
    bool EffectiveClientPortalEnabled,
    string EffectiveAgentUserAuthMode,
    bool EffectiveAdAgentAssertionEnabled,
    IReadOnlyList<string> EffectiveAdAllowedDomains,
    bool EffectiveRequireStrongSsoForApprovals,
    bool EffectiveAgentSilentSsoEnabled,
    string[] AllowedModes,
    string BaseUrl,
    string WildcardSuffix,
    string CanonicalApiBaseUrl);

public sealed record UpdateClientPortalSettingsRequestDto(
    string? PortalSlug = null,
    string? PortalCustomDomain = null,
    bool? PortalCustomDomainVerified = null,
    bool? ClientPortalEnabled = null,
    string? AgentUserAuthMode = null,
    bool? AdAgentAssertionEnabled = null,
    IReadOnlyList<string>? AdAllowedDomains = null,
    bool? RequireStrongSsoForApprovals = null,
    bool? AgentSilentSsoEnabled = null);

public sealed record ClientUserAdminDto(
    Guid Id,
    Guid ClientId,
    Guid? DefaultSiteId,
    string PortalRole,
    string Email,
    string FullName,
    string? DepartmentName,
    string? Phone,
    string? JobTitle,
    string? AdSid,
    string? AdUpn,
    bool IsActive,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? LastLoginAt);

public sealed record UpdateClientUserStatusRequestDto(bool IsActive);

public sealed record PagedClientUsersResponseDto(
    IReadOnlyList<ClientUserAdminDto> Items,
    int TotalCount,
    int Page,
    int PageSize);
