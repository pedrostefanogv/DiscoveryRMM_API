using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Discovery.Api.Filters;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Entities.Security;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/clients/{clientId:guid}/sso-providers")]
public partial class ClientSsoProvidersController(
    IClientIdentityProviderRepository providerRepo,
    ISecretProtector secretProtector,
    ISsoMetadataHttpClient metadataHttpClient,
    IPortalCorsOriginCache corsOriginCache,
    IConfigurationResolver configurationResolver,
    IAuthAuditLogRepository auditLogRepo,
    IOptions<PortalOptions> portalOptions,
    IHostEnvironment environment,
    DiscoveryDbContext db) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$", RegexOptions.Compiled)]
    private static partial Regex PortalSlugRegex();

    private Guid? CurrentUserId => HttpContext.Items["UserId"] as Guid?;
    private string Username => HttpContext.Items["Username"] as string ?? "api";
    private string? RemoteIp => HttpContext.Connection.RemoteIpAddress?.ToString();
    private string? UserAgent => Request.Headers.UserAgent.FirstOrDefault();

    [HttpGet]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> List(Guid clientId, CancellationToken ct = default)
    {
        if (!await ClientExistsAsync(clientId, ct))
            return NotFound(new { error = "Cliente não encontrado." });

        var providers = await providerRepo.GetByClientAsync(clientId, ct);
        var result = providers.Select(ToViewDto).ToList();
        return Ok(result);
    }

    [HttpPost]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> Create(
        Guid clientId,
        [FromBody] UpsertClientSsoProviderRequestDto request,
        CancellationToken ct = default)
    {
        if (!await ClientExistsAsync(clientId, ct))
            return NotFound(new { error = "Cliente não encontrado." });

        if (!environment.IsDevelopment() && !secretProtector.IsEnabled)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                code = "secret_encryption_disabled",
                message = "Criptografia persistente de segredos (ISecretProtector) está desabilitada em produção."
            });
        }

        var validationError = ValidateProviderRequest(request);
        if (validationError is not null)
            return BadRequest(new { error = validationError });

        var normalizedType = request.ProviderType.Trim().ToLowerInvariant();
        var config = SanitizeConfigForSave(request.Configuration, existing: null, request.ClearClientSecret, request.ClearSpSigningPrivateKey);
        var encryptedConfig = ProtectConfig(config);

        var provider = new ClientIdentityProvider
        {
            Id = IdGenerator.NewId(),
            ClientId = clientId,
            ProviderType = normalizedType,
            DisplayName = request.DisplayName.Trim(),
            IsEnabled = request.IsEnabled,
            IsDefault = request.IsDefault,
            AllowIdpInitiatedSaml = normalizedType == "saml2" && request.AllowIdpInitiatedSaml,
            JitProvisioningEnabled = request.JitProvisioningEnabled,
            AllowedEmailDomainsJson = SerializeNormalizedStringList(request.AllowedEmailDomains, lowercase: true),
            AutoLinkByVerifiedEmail = request.AutoLinkByVerifiedEmail,
            Issuer = NormalizeOptional(request.Issuer),
            MetadataUrl = NormalizeOptional(request.MetadataUrl),
            EncryptedConfiguration = encryptedConfig,
            CertificateThumbprintsJson = SerializeNormalizedStringList(request.CertificateThumbprints, lowercase: true)
        };

        await providerRepo.CreateAsync(provider, ct);

        if (provider.IsDefault)
            await providerRepo.ClearDefaultExceptAsync(clientId, provider.Id, ct);

        await RecordAuditAsync(
            clientId,
            "portal.sso_provider.created",
            success: true,
            targetType: "ClientIdentityProvider",
            targetId: provider.Id,
            detail: $"Provedor {provider.ProviderType} '{provider.DisplayName}' criado.",
            failureReason: null);

        return CreatedAtAction(nameof(List), new { clientId }, ToViewDto(provider));
    }

    [HttpPut("{providerId:guid}")]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> Update(
        Guid clientId,
        Guid providerId,
        [FromBody] UpsertClientSsoProviderRequestDto request,
        CancellationToken ct = default)
    {
        var existing = await providerRepo.GetByIdForClientAsync(providerId, clientId, ct);
        if (existing is null)
            return NotFound(new { error = "Provedor SSO não encontrado." });

        if (!environment.IsDevelopment() && !secretProtector.IsEnabled)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                code = "secret_encryption_disabled",
                message = "Criptografia persistente de segredos (ISecretProtector) está desabilitada em produção."
            });
        }

        var validationError = ValidateProviderRequest(request);
        if (validationError is not null)
            return BadRequest(new { error = validationError });

        var existingConfig = UnprotectConfigOrNull(existing.EncryptedConfiguration);
        var normalizedType = request.ProviderType.Trim().ToLowerInvariant();
        var mergedConfig = SanitizeConfigForSave(request.Configuration, existingConfig, request.ClearClientSecret, request.ClearSpSigningPrivateKey);

        existing.ProviderType = normalizedType;
        existing.DisplayName = request.DisplayName.Trim();
        existing.IsEnabled = request.IsEnabled;
        existing.IsDefault = request.IsDefault;
        existing.AllowIdpInitiatedSaml = normalizedType == "saml2" && request.AllowIdpInitiatedSaml;
        existing.JitProvisioningEnabled = request.JitProvisioningEnabled;
        existing.AllowedEmailDomainsJson = SerializeNormalizedStringList(request.AllowedEmailDomains, lowercase: true);
        existing.AutoLinkByVerifiedEmail = request.AutoLinkByVerifiedEmail;
        existing.Issuer = NormalizeOptional(request.Issuer);
        existing.MetadataUrl = NormalizeOptional(request.MetadataUrl);
        existing.EncryptedConfiguration = ProtectConfig(mergedConfig);
        existing.CertificateThumbprintsJson = SerializeNormalizedStringList(request.CertificateThumbprints, lowercase: true);

        await providerRepo.UpdateAsync(existing, ct);

        if (existing.IsDefault)
            await providerRepo.ClearDefaultExceptAsync(clientId, existing.Id, ct);

        await RecordAuditAsync(
            clientId,
            "portal.sso_provider.updated",
            success: true,
            targetType: "ClientIdentityProvider",
            targetId: existing.Id,
            detail: $"Provedor {existing.ProviderType} '{existing.DisplayName}' atualizado.",
            failureReason: null);

        return Ok(ToViewDto(existing));
    }

    [HttpDelete("{providerId:guid}")]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> Delete(
        Guid clientId,
        Guid providerId,
        [FromQuery] bool force = false,
        CancellationToken ct = default)
    {
        var existing = await providerRepo.GetByIdForClientAsync(providerId, clientId, ct);
        if (existing is null)
            return NotFound(new { error = "Provedor SSO não encontrado." });

        var linkedCount = await providerRepo.CountLinkedIdentitiesAsync(providerId, ct);
        if (linkedCount > 0 && !force)
        {
            return Conflict(new
            {
                code = "provider_has_linked_identities",
                linkedIdentitiesCount = linkedCount,
                message = $"Este provedor possui {linkedCount} identidade(s) externa(s) vinculada(s). Confirme com ?force=true para excluir."
            });
        }

        await providerRepo.DeleteAsync(providerId, force, ct);

        await RecordAuditAsync(
            clientId,
            "portal.sso_provider.deleted",
            success: true,
            targetType: "ClientIdentityProvider",
            targetId: providerId,
            detail: $"Provedor '{existing.DisplayName}' removido (force={force}).",
            failureReason: null);

        return NoContent();
    }

    [HttpPost("{providerId:guid}/test-discovery")]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> TestDiscovery(
        Guid clientId,
        Guid providerId,
        CancellationToken ct = default)
    {
        var provider = await providerRepo.GetByIdForClientAsync(providerId, clientId, ct);
        if (provider is null)
            return NotFound(new { error = "Provedor SSO não encontrado." });

        var config = UnprotectConfigOrNull(provider.EncryptedConfiguration);
        string? targetUrl;
        if (string.Equals(provider.ProviderType, "oidc", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(provider.MetadataUrl))
            {
                targetUrl = provider.MetadataUrl.Trim();
            }
            else
            {
                var baseAuthority = NormalizeOptional(provider.Issuer) ?? NormalizeOptional(config?.Authority);
                if (string.IsNullOrWhiteSpace(baseAuthority))
                    return BadRequest(new { error = "Informe MetadataUrl ou Issuer/Authority para testar a descoberta OIDC." });

                targetUrl = baseAuthority.TrimEnd('/') + "/.well-known/openid-configuration";
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(provider.MetadataUrl))
                return BadRequest(new { error = "Informe MetadataUrl para testar metadados SAML 2.0." });

            targetUrl = provider.MetadataUrl.Trim();
        }

        SsoMetadataFetchResult fetchResult;
        try
        {
            fetchResult = await metadataHttpClient.FetchAsync(targetUrl, ct);
        }
        catch (SsoMetadataFetchException ex) when (ex.Code is "ssrf_blocked" or "insecure_scheme" or "invalid_url")
        {
            await RecordAuditAsync(
                clientId,
                "portal.sso_provider.tested",
                success: false,
                targetType: "ClientIdentityProvider",
                targetId: provider.Id,
                detail: $"Teste de discovery bloqueado ({targetUrl}).",
                failureReason: ex.Code);

            return BadRequest(new { code = ex.Code, error = ex.Message });
        }
        catch (SsoMetadataFetchException ex)
        {
            await RecordAuditAsync(
                clientId,
                "portal.sso_provider.tested",
                success: false,
                targetType: "ClientIdentityProvider",
                targetId: provider.Id,
                detail: $"Falha ao consultar metadados ({targetUrl}).",
                failureReason: ex.Code);

            return Ok(new SsoDiscoveryTestResultDto(
                Success: false,
                ProviderType: provider.ProviderType,
                TestedUrl: targetUrl,
                Issuer: null,
                AuthorizationEndpoint: null,
                TokenEndpoint: null,
                UserInfoEndpoint: null,
                JwksUri: null,
                SamlSsoUrl: null,
                SamlSloUrl: null,
                CertificateThumbprints: [],
                Warnings: [],
                Error: ex.Message));
        }

        var parsed = string.Equals(provider.ProviderType, "oidc", StringComparison.OrdinalIgnoreCase)
            ? ParseOidcDiscovery(fetchResult.Body, targetUrl, provider.Issuer)
            : ParseSamlMetadata(fetchResult.Body, targetUrl, provider.Issuer);

        await RecordAuditAsync(
            clientId,
            "portal.sso_provider.tested",
            success: parsed.Success,
            targetType: "ClientIdentityProvider",
            targetId: provider.Id,
            detail: $"Teste de discovery executado ({targetUrl}).",
            failureReason: parsed.Error);

        return Ok(parsed);
    }

    [HttpGet("{providerId:guid}/saml-metadata")]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetSamlSpMetadata(
        Guid clientId,
        Guid providerId,
        CancellationToken ct = default)
    {
        var provider = await providerRepo.GetByIdForClientAsync(providerId, clientId, ct);
        if (provider is null)
            return NotFound(new { error = "Provedor SSO não encontrado." });

        var canonicalBase = (portalOptions.Value.CanonicalApiBaseUrl ?? "https://localhost:5001").Trim().TrimEnd('/');
        var entityId = $"{canonicalBase}/api/v1/portal-auth/saml/metadata/{provider.Id}";
        var acsUrl = $"{canonicalBase}/api/v1/portal-auth/saml/acs";
        var config = UnprotectConfigOrNull(provider.EncryptedConfiguration);
        var signRequests = config?.SignAuthnRequests == true ? "true" : "false";

        XNamespace md = "urn:oasis:names:tc:SAML:2.0:metadata";
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(md + "EntityDescriptor",
                new XAttribute(XNamespace.Xmlns + "md", md.NamespaceName),
                new XAttribute("entityID", entityId),
                new XElement(md + "SPSSODescriptor",
                    new XAttribute("AuthnRequestsSigned", signRequests),
                    new XAttribute("WantAssertionsSigned", "true"),
                    new XAttribute("protocolSupportEnumeration", "urn:oasis:names:tc:SAML:2.0:protocol"),
                    new XElement(md + "NameIDFormat", "urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress"),
                    new XElement(md + "AssertionConsumerService",
                        new XAttribute("Binding", "urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST"),
                        new XAttribute("Location", acsUrl),
                        new XAttribute("index", "0"),
                        new XAttribute("isDefault", "true")))));

        return Content(doc.ToString(SaveOptions.DisableFormatting), "application/samlmetadata+xml; charset=utf-8");
    }

    [HttpGet("portal-settings")]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetPortalSettings(Guid clientId, CancellationToken ct = default)
    {
        var client = await db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == clientId, ct);
        if (client is null)
            return NotFound(new { error = "Cliente não encontrado." });

        var clientConfig = await db.ClientConfigurations.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClientId == clientId, ct);
        var resolved = await configurationResolver.ResolveForClientAsync(clientId);
        var opts = portalOptions.Value;

        return Ok(new ClientPortalSettingsDto(
            ClientId: client.Id,
            ClientName: client.Name,
            PortalSlug: client.PortalSlug,
            PortalCustomDomain: client.PortalCustomDomain,
            PortalCustomDomainVerified: client.PortalCustomDomainVerified,
            ClientPortalEnabled: clientConfig?.ClientPortalEnabled,
            AgentUserAuthMode: clientConfig?.AgentUserAuthMode,
            AdAgentAssertionEnabled: clientConfig?.AdAgentAssertionEnabled,
            AdAllowedDomains: ParseStringArray(clientConfig?.AdAllowedDomains),
            RequireStrongSsoForApprovals: clientConfig?.RequireStrongSsoForApprovals,
            AgentSilentSsoEnabled: clientConfig?.AgentSilentSsoEnabled,
            EffectiveClientPortalEnabled: resolved.ClientPortalEnabled,
            EffectiveAgentUserAuthMode: resolved.AgentUserAuthMode,
            EffectiveAdAgentAssertionEnabled: resolved.AdAgentAssertionEnabled,
            EffectiveAdAllowedDomains: resolved.AdAllowedDomains,
            EffectiveRequireStrongSsoForApprovals: resolved.RequireStrongSsoForApprovals,
            EffectiveAgentSilentSsoEnabled: resolved.AgentSilentSsoEnabled,
            AllowedModes: opts.AllowedModes,
            BaseUrl: opts.BaseUrl,
            WildcardSuffix: opts.WildcardSuffix,
            CanonicalApiBaseUrl: opts.CanonicalApiBaseUrl));
    }

    [HttpPut("portal-settings")]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> UpdatePortalSettings(
        Guid clientId,
        [FromBody] UpdateClientPortalSettingsRequestDto request,
        CancellationToken ct = default)
    {
        var client = await db.Clients.FirstOrDefaultAsync(c => c.Id == clientId, ct);
        if (client is null)
            return NotFound(new { error = "Cliente não encontrado." });

        string? normalizedSlug = null;
        if (!string.IsNullOrWhiteSpace(request.PortalSlug))
        {
            normalizedSlug = request.PortalSlug.Trim().ToLowerInvariant();
            if (!PortalSlugRegex().IsMatch(normalizedSlug))
                return BadRequest(new { error = "PortalSlug inválido. Use apenas letras minúsculas, números e hífens (1-64 caracteres)." });

            var slugTaken = await db.Clients.AsNoTracking()
                .AnyAsync(c => c.Id != clientId && c.PortalSlug == normalizedSlug, ct);
            if (slugTaken)
                return Conflict(new { code = "portal_slug_taken", error = "Este slug de portal já está em uso por outro cliente." });
        }

        string? normalizedDomain = null;
        if (!string.IsNullOrWhiteSpace(request.PortalCustomDomain))
        {
            normalizedDomain = request.PortalCustomDomain.Trim().TrimEnd('.').ToLowerInvariant();
            if (normalizedDomain.Length > 253
                || normalizedDomain.Contains("://", StringComparison.Ordinal)
                || normalizedDomain.Contains('/', StringComparison.Ordinal)
                || normalizedDomain.Contains(':', StringComparison.Ordinal)
                || Uri.CheckHostName(normalizedDomain) != UriHostNameType.Dns)
            {
                return BadRequest(new { error = "PortalCustomDomain deve ser um hostname DNS válido sem esquema ou porta." });
            }

            var domainTaken = await db.Clients.AsNoTracking()
                .AnyAsync(c => c.Id != clientId && c.PortalCustomDomain == normalizedDomain, ct);
            if (domainTaken)
                return Conflict(new { code = "portal_custom_domain_taken", error = "Este domínio customizado já está vinculado a outro cliente." });
        }

        string? normalizedAuthMode = null;
        if (!string.IsNullOrWhiteSpace(request.AgentUserAuthMode))
        {
            normalizedAuthMode = request.AgentUserAuthMode.Trim().ToLowerInvariant();
            if (normalizedAuthMode is not ("optional" or "encouraged" or "required"))
                return BadRequest(new { error = "AgentUserAuthMode deve ser 'optional', 'encouraged' ou 'required'." });
        }

        if (request.AdAllowedDomains is not null &&
            request.AdAllowedDomains.Any(d => d?.Trim() == "*"))
        {
            return BadRequest(new { error = "Wildcard '*' não é permitido em AdAllowedDomains." });
        }

        var domainChanged = !string.Equals(client.PortalCustomDomain, normalizedDomain, StringComparison.OrdinalIgnoreCase);
        client.PortalSlug = normalizedSlug;
        client.PortalCustomDomain = normalizedDomain;
        client.PortalCustomDomainVerified = normalizedDomain is null
            ? false
            : request.PortalCustomDomainVerified ?? (!domainChanged && client.PortalCustomDomainVerified);
        client.UpdatedAt = DateTime.UtcNow;

        var config = await db.ClientConfigurations.FirstOrDefaultAsync(c => c.ClientId == clientId, ct);
        if (config is null)
        {
            config = new ClientConfiguration
            {
                Id = IdGenerator.NewId(),
                ClientId = clientId,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = Username
            };
            db.ClientConfigurations.Add(config);
        }

        config.ClientPortalEnabled = request.ClientPortalEnabled;
        config.AgentUserAuthMode = normalizedAuthMode;
        config.AdAgentAssertionEnabled = request.AdAgentAssertionEnabled;
        config.AdAllowedDomains = request.AdAllowedDomains is null
            ? null
            : SerializeNormalizedStringList(request.AdAllowedDomains, lowercase: false);
        config.RequireStrongSsoForApprovals = request.RequireStrongSsoForApprovals;
        config.AgentSilentSsoEnabled = request.AgentSilentSsoEnabled;
        config.UpdatedAt = DateTime.UtcNow;
        config.UpdatedBy = Username;
        config.Version += 1;

        await db.SaveChangesAsync(ct);
        configurationResolver.ClearCache();
        await corsOriginCache.InvalidateAsync(ct);

        return await GetPortalSettings(clientId, ct);
    }

    private Task<bool> ClientExistsAsync(Guid clientId, CancellationToken ct)
        => db.Clients.AsNoTracking().AnyAsync(c => c.Id == clientId, ct);

    private string? ValidateProviderRequest(UpsertClientSsoProviderRequestDto request)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderType))
            return "ProviderType é obrigatório ('oidc' ou 'saml2').";

        var normalizedType = request.ProviderType.Trim().ToLowerInvariant();
        if (normalizedType is not ("oidc" or "saml2"))
            return "ProviderType deve ser 'oidc' ou 'saml2'.";

        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Trim().Length > 200)
            return "DisplayName é obrigatório e deve ter no máximo 200 caracteres.";

        if (!string.IsNullOrWhiteSpace(request.MetadataUrl))
        {
            if (!Uri.TryCreate(request.MetadataUrl.Trim(), UriKind.Absolute, out var metaUri)
                || !string.Equals(metaUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return "MetadataUrl deve ser uma URL HTTPS válida.";
            }
        }

        if (request.AllowedEmailDomains is not null &&
            request.AllowedEmailDomains.Any(d => d?.Trim() == "*"))
        {
            return "Wildcard '*' não é permitido em AllowedEmailDomains.";
        }

        return null;
    }

    private ClientSsoProviderDto ToViewDto(ClientIdentityProvider provider)
    {
        var config = UnprotectConfigOrNull(provider.EncryptedConfiguration) ?? new ClientIdentityProviderConfigDto();
        var hasSecret = !string.IsNullOrWhiteSpace(config.ClientSecret);
        var hasSpPrivateKey = !string.IsNullOrWhiteSpace(config.SpSigningPrivateKeyPem);

        return new ClientSsoProviderDto(
            Id: provider.Id,
            ClientId: provider.ClientId,
            ProviderType: provider.ProviderType,
            DisplayName: provider.DisplayName,
            IsEnabled: provider.IsEnabled,
            IsDefault: provider.IsDefault,
            AllowIdpInitiatedSaml: provider.AllowIdpInitiatedSaml,
            JitProvisioningEnabled: provider.JitProvisioningEnabled,
            AllowedEmailDomains: ParseStringArray(provider.AllowedEmailDomainsJson) ?? [],
            AutoLinkByVerifiedEmail: provider.AutoLinkByVerifiedEmail,
            Issuer: provider.Issuer,
            MetadataUrl: provider.MetadataUrl,
            CertificateThumbprints: ParseStringArray(provider.CertificateThumbprintsJson) ?? [],
            Configuration: new ClientSsoProviderConfigViewDto(
                Authority: config.Authority,
                ClientId: config.ClientId,
                HasClientSecret: hasSecret,
                ClientSecretMasked: hasSecret ? "********" : null,
                AuthorizationEndpoint: config.AuthorizationEndpoint,
                TokenEndpoint: config.TokenEndpoint,
                UserInfoEndpoint: config.UserInfoEndpoint,
                JwksUri: config.JwksUri,
                EndSessionEndpoint: config.EndSessionEndpoint,
                Scopes: config.Scopes ?? ["openid", "profile", "email"],
                TenantId: config.TenantId,
                SamlEntityId: config.SamlEntityId,
                SamlSsoUrl: config.SamlSsoUrl,
                SamlSloUrl: config.SamlSloUrl,
                SamlBinding: config.SamlBinding,
                SamlSigningCertificatesPem: config.SamlSigningCertificatesPem ?? [],
                SignAuthnRequests: config.SignAuthnRequests,
                HasSpSigningPrivateKey: hasSpPrivatePrivateKey(hasSpPrivateKey),
                EmailClaim: config.EmailClaim,
                NameClaim: config.NameClaim,
                SubjectClaim: config.SubjectClaim,
                DepartmentClaim: config.DepartmentClaim),
            CreatedAt: provider.CreatedAt,
            UpdatedAt: provider.UpdatedAt);
    }

    private static bool hasSpPrivatePrivateKey(bool has) => has;

    private ClientIdentityProviderConfigDto? UnprotectConfigOrNull(string? encrypted)
    {
        if (string.IsNullOrWhiteSpace(encrypted))
            return new ClientIdentityProviderConfigDto();

        var json = secretProtector.IsProtected(encrypted)
            ? secretProtector.UnprotectOrSelf(encrypted)
            : encrypted;

        if (string.IsNullOrWhiteSpace(json))
            return new ClientIdentityProviderConfigDto();

        try
        {
            return JsonSerializer.Deserialize<ClientIdentityProviderConfigDto>(json, JsonOptions)
                ?? new ClientIdentityProviderConfigDto();
        }
        catch
        {
            return new ClientIdentityProviderConfigDto();
        }
    }

    private string ProtectConfig(ClientIdentityProviderConfigDto config)
    {
        var json = JsonSerializer.Serialize(config, JsonOptions);
        if (!environment.IsDevelopment() && !secretProtector.IsEnabled)
            throw new InvalidOperationException("SecretProtector must be enabled in non-Development environments.");

        return secretProtector.Protect(json);
    }

    private static ClientIdentityProviderConfigDto SanitizeConfigForSave(
        ClientIdentityProviderConfigDto? incoming,
        ClientIdentityProviderConfigDto? existing,
        bool clearClientSecret,
        bool clearSpSigningPrivateKey)
    {
        var src = incoming ?? new ClientIdentityProviderConfigDto();
        var prev = existing ?? new ClientIdentityProviderConfigDto();

        var resolvedSecret = clearClientSecret
            ? null
            : (!string.IsNullOrWhiteSpace(src.ClientSecret) && src.ClientSecret != "********"
                ? src.ClientSecret.Trim()
                : prev.ClientSecret);

        var resolvedSpKey = clearSpSigningPrivateKey
            ? null
            : (!string.IsNullOrWhiteSpace(src.SpSigningPrivateKeyPem)
                ? src.SpSigningPrivateKeyPem.Trim()
                : prev.SpSigningPrivateKeyPem);

        return new ClientIdentityProviderConfigDto
        {
            Authority = NormalizeOptional(src.Authority),
            ClientId = NormalizeOptional(src.ClientId),
            ClientSecret = resolvedSecret,
            AuthorizationEndpoint = NormalizeOptional(src.AuthorizationEndpoint),
            TokenEndpoint = NormalizeOptional(src.TokenEndpoint),
            UserInfoEndpoint = NormalizeOptional(src.UserInfoEndpoint),
            JwksUri = NormalizeOptional(src.JwksUri),
            EndSessionEndpoint = NormalizeOptional(src.EndSessionEndpoint),
            Scopes = src.Scopes?
                .Select(s => s?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .Distinct(StringComparer.Ordinal)
                .ToArray() ?? ["openid", "profile", "email"],
            TenantId = NormalizeOptional(src.TenantId),
            SamlEntityId = NormalizeOptional(src.SamlEntityId),
            SamlSsoUrl = NormalizeOptional(src.SamlSsoUrl),
            SamlSloUrl = NormalizeOptional(src.SamlSloUrl),
            SamlBinding = NormalizeOptional(src.SamlBinding) ?? "HTTP-Redirect",
            SamlSigningCertificatesPem = src.SamlSigningCertificatesPem?
                .Select(c => c?.Trim())
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c!)
                .ToArray() ?? [],
            SignAuthnRequests = src.SignAuthnRequests,
            SpSigningCertificatePem = NormalizeOptional(src.SpSigningCertificatePem),
            SpSigningPrivateKeyPem = resolvedSpKey,
            EmailClaim = NormalizeOptional(src.EmailClaim),
            NameClaim = NormalizeOptional(src.NameClaim),
            SubjectClaim = NormalizeOptional(src.SubjectClaim),
            DepartmentClaim = NormalizeOptional(src.DepartmentClaim)
        };
    }

    private static SsoDiscoveryTestResultDto ParseOidcDiscovery(string body, string testedUrl, string? expectedIssuer)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new SsoDiscoveryTestResultDto(false, "oidc", testedUrl, null, null, null, null, null, null, null, [], [], "Documento OIDC inválido.");
            }

            var issuer = GetJsonString(root, "issuer");
            var authz = GetJsonString(root, "authorization_endpoint");
            var token = GetJsonString(root, "token_endpoint");
            var userInfo = GetJsonString(root, "userinfo_endpoint");
            var jwks = GetJsonString(root, "jwks_uri");

            var warnings = new List<string>();
            if (!string.IsNullOrWhiteSpace(expectedIssuer)
                && !string.IsNullOrWhiteSpace(issuer)
                && !string.Equals(expectedIssuer.Trim().TrimEnd('/'), issuer.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Issuer retornado ('{issuer}') difere do configurado ('{expectedIssuer}').");
            }

            if (string.IsNullOrWhiteSpace(authz) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(jwks))
                warnings.Add("Documento OIDC incompleto: authorization_endpoint, token_endpoint ou jwks_uri ausente.");

            return new SsoDiscoveryTestResultDto(
                Success: !string.IsNullOrWhiteSpace(authz) && !string.IsNullOrWhiteSpace(token),
                ProviderType: "oidc",
                TestedUrl: testedUrl,
                Issuer: issuer,
                AuthorizationEndpoint: authz,
                TokenEndpoint: token,
                UserInfoEndpoint: userInfo,
                JwksUri: jwks,
                SamlSsoUrl: null,
                SamlSloUrl: null,
                CertificateThumbprints: [],
                Warnings: warnings);
        }
        catch (JsonException ex)
        {
            return new SsoDiscoveryTestResultDto(false, "oidc", testedUrl, null, null, null, null, null, null, null, [], [], $"JSON OIDC inválido: {ex.Message}");
        }
    }

    private static SsoDiscoveryTestResultDto ParseSamlMetadata(string body, string testedUrl, string? expectedIssuer)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var sr = new StringReader(body);
            using var xr = XmlReader.Create(sr, settings);
            var doc = XDocument.Load(xr, LoadOptions.None);

            XNamespace md = "urn:oasis:names:tc:SAML:2.0:metadata";
            XNamespace ds = "http://www.w3.org/2000/09/xmldsig#";

            var entityDescriptor = doc.Root?.Name == md + "EntityDescriptor"
                ? doc.Root
                : doc.Descendants(md + "EntityDescriptor").FirstOrDefault();

            if (entityDescriptor is null)
            {
                return new SsoDiscoveryTestResultDto(false, "saml2", testedUrl, null, null, null, null, null, null, null, [], [], "EntityDescriptor SAML não encontrado.");
            }

            var entityId = entityDescriptor.Attribute("entityID")?.Value?.Trim();
            var idpDescriptor = entityDescriptor.Element(md + "IDPSSODescriptor");
            var ssoUrl = idpDescriptor?.Elements(md + "SingleSignOnService")
                .FirstOrDefault(e => e.Attribute("Binding")?.Value?.Contains("HTTP-Redirect", StringComparison.OrdinalIgnoreCase) == true)
                ?.Attribute("Location")?.Value?.Trim()
                ?? idpDescriptor?.Elements(md + "SingleSignOnService").FirstOrDefault()?.Attribute("Location")?.Value?.Trim();

            var sloUrl = idpDescriptor?.Elements(md + "SingleLogoutService")
                .FirstOrDefault()?.Attribute("Location")?.Value?.Trim();

            var warnings = new List<string>();
            if (!string.IsNullOrWhiteSpace(expectedIssuer)
                && !string.IsNullOrWhiteSpace(entityId)
                && !string.Equals(expectedIssuer.Trim(), entityId, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"entityID retornado ('{entityId}') difere do Issuer configurado ('{expectedIssuer}').");
            }

            var thumbprints = new List<string>();
            if (idpDescriptor is not null)
            {
                var certNodes = idpDescriptor.Descendants(ds + "X509Certificate");
                foreach (var certNode in certNodes)
                {
                    var rawB64 = Regex.Replace(certNode.Value ?? string.Empty, "\\s+", string.Empty);
                    if (string.IsNullOrWhiteSpace(rawB64))
                        continue;

                    try
                    {
                        var certBytes = Convert.FromBase64String(rawB64);
                        using var cert = X509CertificateLoader.LoadCertificate(certBytes);
                        var sha256 = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256)).ToLowerInvariant();
                        thumbprints.Add(sha256);

                        if (cert.NotAfter.ToUniversalTime() < DateTime.UtcNow)
                            warnings.Add($"Certificado X.509 ({sha256[..12]}...) expirado em {cert.NotAfter:yyyy-MM-dd}.");
                        else if (cert.NotAfter.ToUniversalTime() < DateTime.UtcNow.AddDays(30))
                            warnings.Add($"Certificado X.509 ({sha256[..12]}...) expira em breve ({cert.NotAfter:yyyy-MM-dd}).");
                    }
                    catch
                    {
                        warnings.Add("Certificado X.509 inválido encontrado nos metadados SAML.");
                    }
                }
            }

            return new SsoDiscoveryTestResultDto(
                Success: !string.IsNullOrWhiteSpace(ssoUrl),
                ProviderType: "saml2",
                TestedUrl: testedUrl,
                Issuer: entityId,
                AuthorizationEndpoint: null,
                TokenEndpoint: null,
                UserInfoEndpoint: null,
                JwksUri: null,
                SamlSsoUrl: ssoUrl,
                SamlSloUrl: sloUrl,
                CertificateThumbprints: thumbprints.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Warnings: warnings);
        }
        catch (Exception ex)
        {
            return new SsoDiscoveryTestResultDto(false, "saml2", testedUrl, null, null, null, null, null, null, null, [], [], $"XML SAML inválido: {ex.Message}");
        }
    }

    private async Task RecordAuditAsync(
        Guid clientId,
        string eventType,
        bool success,
        string targetType,
        Guid targetId,
        string? detail,
        string? failureReason)
    {
        await auditLogRepo.AddAsync(new AuthAuditLog
        {
            Id = IdGenerator.NewId(),
            UserId = null,
            ClientUserId = null,
            ClientId = clientId,
            ActorUserId = CurrentUserId,
            ActorLogin = Username,
            TargetType = targetType,
            TargetId = targetId,
            EventType = eventType.Length <= 50 ? eventType : eventType[..50],
            Success = success,
            FailureReason = failureReason,
            IpAddress = RemoteIp,
            UserAgent = UserAgent,
            Detail = detail,
            OccurredAt = DateTime.UtcNow
        });
    }

    private static string? GetJsonString(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string SerializeNormalizedStringList(IReadOnlyList<string>? values, bool lowercase)
    {
        if (values is null || values.Count == 0)
            return "[]";

        var normalized = values
            .Select(v => v?.Trim())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => lowercase ? v!.ToLowerInvariant() : v!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return JsonSerializer.Serialize(normalized, JsonOptions);
    }

    private static string[]? ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<string[]>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
