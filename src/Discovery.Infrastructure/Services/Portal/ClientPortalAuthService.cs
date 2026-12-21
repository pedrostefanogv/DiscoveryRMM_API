using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Entities.Security;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services.Sso;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services.Portal;

public sealed partial class ClientPortalAuthService(
    DiscoveryDbContext db,
    IClientIdentityProviderRepository providerRepo,
    IClientUserRepository clientUserRepo,
    IClientUserSessionRepository sessionRepo,
    IPortalJwtService portalJwtService,
    IOidcProtocolService oidcService,
    ISaml2ProtocolService saml2Service,
    ISecretProtector secretProtector,
    IConfigurationResolver configurationResolver,
    IRedisService redisService,
    IAuthAuditLogRepository auditLogRepo,
    IOptions<PortalOptions> portalOptions,
    IOptions<PortalJwtOptions> portalJwtOptions,
    IHostEnvironment environment,
    ILogger<ClientPortalAuthService> logger) : IClientPortalAuthService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int TransactionTtlSeconds = 300;
    private const int ExchangeCodeTtlSeconds = 60;

    private static readonly HashSet<string> AllowedAuthorizePrompts =
        new(StringComparer.Ordinal) { "none", "select_account", "login" };

    [GeneratedRegex(@"^S-1-\d+(?:-\d+)+$", RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsSidRegex();

    public async Task<PortalServiceResult<PortalDiscoverResponseDto>> DiscoverAsync(
        string? host,
        string? email,
        string? slug,
        CancellationToken ct = default)
    {
        var client = await ResolveClientForDiscoveryAsync(host, email, slug, ct);
        if (client is null)
            return PortalServiceResult<PortalDiscoverResponseDto>.Fail(404, "portal_not_found", "Organização não encontrada.");

        var resolved = await configurationResolver.ResolveForClientAsync(client.Id);
        var providers = resolved.ClientPortalEnabled
            ? await providerRepo.GetEnabledByClientAsync(client.Id, ct)
            : [];

        var dto = new PortalDiscoverResponseDto(
            ClientId: client.Id,
            Slug: client.PortalSlug,
            ClientName: client.Name,
            PortalEnabled: resolved.ClientPortalEnabled,
            Providers: providers.Select(p => new PortalDiscoveredProviderDto(
                p.Id,
                p.ProviderType,
                p.DisplayName,
                p.IsDefault)).ToList());

        return PortalServiceResult<PortalDiscoverResponseDto>.Ok(dto);
    }

    public async Task<PortalServiceResult<PortalSsoStartResponseDto>> StartWebSsoAsync(
        PortalSsoStartRequestDto request,
        string? requestHost,
        CancellationToken ct = default)
    {
        if (request.ProviderId == Guid.Empty)
            return PortalServiceResult<PortalSsoStartResponseDto>.Fail(400, "invalid_provider", "ProviderId obrigatório.");

        var provider = await providerRepo.GetByIdAsync(request.ProviderId, ct);
        if (provider is null || !provider.IsEnabled)
            return PortalServiceResult<PortalSsoStartResponseDto>.Fail(404, "provider_not_found", "Provedor SSO não encontrado ou desabilitado.");

        var client = await db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == provider.ClientId && c.IsActive, ct);
        if (client is null)
            return PortalServiceResult<PortalSsoStartResponseDto>.Fail(404, "client_not_found", "Organização não encontrada.");

        var resolved = await configurationResolver.ResolveForClientAsync(client.Id);
        if (!resolved.ClientPortalEnabled)
            return PortalServiceResult<PortalSsoStartResponseDto>.Fail(403, "portal_disabled", "O portal web está desabilitado para esta organização.");

        var returnOrigin = ResolveAndValidateReturnOrigin(client, request.ReturnOrigin, requestHost);
        if (returnOrigin is null)
            return PortalServiceResult<PortalSsoStartResponseDto>.Fail(400, "invalid_return_origin", "Origem de retorno não autorizada para esta organização.");

        var config = UnprotectConfig(provider.EncryptedConfiguration);
        var txId = GenerateRandomBase64Url(32);
        var nonce = GenerateRandomBase64Url(24);
        var pkceVerifier = GenerateRandomBase64Url(32);
        var pkceChallenge = ComputeS256CodeChallenge(pkceVerifier);

        var tx = new SsoTransactionState
        {
            TxId = txId,
            Flow = "web",
            ClientId = client.Id,
            ProviderId = provider.Id,
            ProviderType = provider.ProviderType,
            Nonce = nonce,
            PkceVerifier = pkceVerifier,
            PkceChallenge = pkceChallenge,
            ReturnOrigin = returnOrigin,
            LoginHint = string.IsNullOrWhiteSpace(request.LoginHint) ? null : request.LoginHint.Trim(),
            CreatedAtUtc = DateTime.UtcNow
        };

        if (string.Equals(provider.ProviderType, "oidc", StringComparison.OrdinalIgnoreCase))
        {
            var redirectUri = BuildCanonicalOidcCallbackUrl();
            OidcAuthorizationRequestResult authz;
            try
            {
                authz = await oidcService.BuildAuthorizationRequestAsync(
                    provider, config, txId, nonce, pkceChallenge, redirectUri, tx.LoginHint, prompt: null, ct: ct);
            }
            catch (Exception ex) when (ex is OidcProtocolException or SsoMetadataFetchException)
            {
                return PortalServiceResult<PortalSsoStartResponseDto>.Fail(400, "sso_start_failed", ex.Message);
            }

            await StoreTransactionAsync(tx);
            return PortalServiceResult<PortalSsoStartResponseDto>.Ok(new PortalSsoStartResponseDto(
                ProviderType: "oidc",
                AuthorizeUrl: authz.AuthorizeUrl));
        }

        if (string.Equals(provider.ProviderType, "saml2", StringComparison.OrdinalIgnoreCase))
        {
            SamlAuthnRequestPayload samlReq;
            try
            {
                samlReq = saml2Service.CreateAuthnRequest(provider, config, txId, tx.LoginHint);
            }
            catch (SamlSecurityException ex)
            {
                return PortalServiceResult<PortalSsoStartResponseDto>.Fail(400, ex.Code, ex.Message);
            }

            tx.SamlRequestId = samlReq.RequestId;
            await StoreTransactionAsync(tx);

            return PortalServiceResult<PortalSsoStartResponseDto>.Ok(new PortalSsoStartResponseDto(
                ProviderType: "saml2",
                AuthorizeUrl: samlReq.RedirectUrl,
                Binding: samlReq.Binding,
                SsoUrl: samlReq.SsoUrl,
                SamlRequest: samlReq.SamlRequestBase64,
                RelayState: samlReq.RelayState));
        }

        return PortalServiceResult<PortalSsoStartResponseDto>.Fail(400, "unsupported_provider", "Tipo de provedor não suportado.");
    }

    public async Task<PortalServiceResult<AgentAuthorizeDispatchResult>> BuildAgentAuthorizeDispatchAsync(
        string txId,
        string? prompt = null,
        string? cspNonce = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(txId))
            return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(400, "invalid_tx", "Parâmetro tx ausente.");

        string? validatedPrompt = null;
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            var trimmedPrompt = prompt.Trim();
            if (!AllowedAuthorizePrompts.Contains(trimmedPrompt))
            {
                return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(
                    400,
                    "invalid_prompt",
                    "Parâmetro prompt inválido. Valores permitidos: none, select_account, login.");
            }
            validatedPrompt = trimmedPrompt;
        }

        // Marca despacho único sem apagar a transação (o callback OIDC/ACS ainda vai consumi-la)
        var dispatchGuard = await redisService.SetIfNotExistsAsync($"portal:sso:agent-dispatched:{txId.Trim()}", "1", TransactionTtlSeconds);
        if (!dispatchGuard)
            return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(400, "tx_already_dispatched", "Transação de login já foi iniciada.");

        var txRaw = await redisService.GetAsync(GetTxKey(txId.Trim()));
        if (string.IsNullOrWhiteSpace(txRaw))
            return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(404, "tx_not_found", "Transação de autenticação expirada ou inexistente.");

        var tx = JsonSerializer.Deserialize<SsoTransactionState>(txRaw, JsonOptions);
        if (tx is null || !string.Equals(tx.Flow, "agent", StringComparison.Ordinal))
            return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(400, "invalid_tx_flow", "Transação inválida para fluxo de agente.");

        var provider = await providerRepo.GetByIdForClientAsync(tx.ProviderId, tx.ClientId, ct);
        if (provider is null || !provider.IsEnabled)
            return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(404, "provider_not_found", "Provedor SSO indisponível.");

        var config = UnprotectConfig(provider.EncryptedConfiguration);

        if (string.Equals(provider.ProviderType, "oidc", StringComparison.OrdinalIgnoreCase))
        {
            var redirectUri = BuildCanonicalOidcCallbackUrl();
            try
            {
                var authz = await oidcService.BuildAuthorizationRequestAsync(
                    provider, config, tx.TxId, tx.Nonce, tx.PkceChallenge, redirectUri, tx.LoginHint, validatedPrompt, ct);
                return PortalServiceResult<AgentAuthorizeDispatchResult>.Ok(
                    new AgentAuthorizeDispatchResult(true, authz.AuthorizeUrl, null, null));
            }
            catch (Exception ex) when (ex is OidcProtocolException or SsoMetadataFetchException)
            {
                return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(400, "sso_start_failed", ex.Message);
            }
        }

        if (string.Equals(provider.ProviderType, "saml2", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var samlReq = saml2Service.CreateAuthnRequest(provider, config, tx.TxId, tx.LoginHint);
                tx.SamlRequestId = samlReq.RequestId;
                await StoreTransactionAsync(tx);

                if (!string.Equals(samlReq.Binding, "HTTP-POST", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(samlReq.RedirectUrl))
                {
                    return PortalServiceResult<AgentAuthorizeDispatchResult>.Ok(
                        new AgentAuthorizeDispatchResult(true, samlReq.RedirectUrl, null, null));
                }

                var targetOrigin = Uri.TryCreate(samlReq.SsoUrl, UriKind.Absolute, out var ssoUri)
                    ? ssoUri.GetLeftPart(UriPartial.Authority)
                    : null;
                var html = BuildSamlAutoPostHtml(
                    samlReq.SsoUrl,
                    samlReq.SamlRequestBase64 ?? string.Empty,
                    samlReq.RelayState ?? string.Empty,
                    cspNonce);
                return PortalServiceResult<AgentAuthorizeDispatchResult>.Ok(
                    new AgentAuthorizeDispatchResult(false, null, html, targetOrigin));
            }
            catch (SamlSecurityException ex)
            {
                return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(400, ex.Code, ex.Message);
            }
        }

        return PortalServiceResult<AgentAuthorizeDispatchResult>.Fail(400, "unsupported_provider", "Tipo de provedor não suportado.");
    }

    public async Task<PortalCallbackOutcome> HandleOidcCallbackAsync(
        string? code,
        string? state,
        string? error,
        string? errorDescription,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var fallbackBase = NormalizeOrigin(portalOptions.Value.BaseUrl) ?? "http://localhost:5173";

        if (string.IsNullOrWhiteSpace(state))
        {
            return new PortalCallbackOutcome
            {
                Success = false,
                ErrorCode = "missing_state",
                ErrorMessage = "Parâmetro state ausente.",
                RedirectUrl = $"{fallbackBase}/portal/auth/callback#error=missing_state"
            };
        }

        var tx = await ConsumeTransactionAsync(state.Trim());
        if (tx is null || !string.Equals(tx.ProviderType, "oidc", StringComparison.OrdinalIgnoreCase))
        {
            return new PortalCallbackOutcome
            {
                Success = false,
                ErrorCode = "invalid_state",
                ErrorMessage = "Transação SSO inválida ou expirada.",
                RedirectUrl = $"{fallbackBase}/portal/auth/callback#error=invalid_state"
            };
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            await RecordAuditAsync(tx.ClientId, null, "portal.sso.login_failed", false,
                "ClientIdentityProvider", tx.ProviderId, errorDescription ?? error, error, ipAddress, userAgent);
            return BuildErrorRedirectOutcome(tx, error, errorDescription ?? error);
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return BuildErrorRedirectOutcome(tx, "missing_code", "Código de autorização ausente.");
        }

        var provider = await providerRepo.GetByIdForClientAsync(tx.ProviderId, tx.ClientId, ct);
        if (provider is null || !provider.IsEnabled)
        {
            return BuildErrorRedirectOutcome(tx, "provider_unavailable", "Provedor SSO indisponível.");
        }

        var config = UnprotectConfig(provider.EncryptedConfiguration);

        OidcResolvedUserClaims claims;
        try
        {
            claims = await oidcService.ExchangeCodeAndValidateIdTokenAsync(
                provider, config, code.Trim(), tx.PkceVerifier, tx.Nonce, BuildCanonicalOidcCallbackUrl(), ct);
        }
        catch (Exception ex) when (ex is OidcProtocolException or SsoMetadataFetchException)
        {
            var errCode = ex is OidcProtocolException oe ? oe.Code : ((SsoMetadataFetchException)ex).Code;
            await RecordAuditAsync(tx.ClientId, null, "portal.sso.login_failed", false,
                "ClientIdentityProvider", provider.Id, ex.Message, errCode, ipAddress, userAgent);
            return BuildErrorRedirectOutcome(tx, errCode, ex.Message);
        }

        return await CompleteExternalAuthenticationAsync(
            tx: tx,
            provider: provider,
            authMethod: "oidc",
            externalSubject: claims.Subject,
            email: claims.Email,
            emailVerified: claims.EmailVerified,
            fullName: claims.FullName,
            departmentName: claims.DepartmentName,
            issuer: claims.Issuer,
            rawClaimsJson: claims.RawClaimsJson,
            ipAddress: ipAddress,
            userAgent: userAgent,
            ct: ct);
    }

    public async Task<PortalCallbackOutcome> HandleSamlAcsAsync(
        string? samlResponseBase64,
        string? relayState,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var fallbackBase = NormalizeOrigin(portalOptions.Value.BaseUrl) ?? "http://localhost:5173";

        if (string.IsNullOrWhiteSpace(samlResponseBase64))
        {
            return new PortalCallbackOutcome
            {
                Success = false,
                ErrorCode = "saml_missing_response",
                ErrorMessage = "SAMLResponse ausente.",
                RedirectUrl = $"{fallbackBase}/portal/auth/callback#error=saml_missing_response"
            };
        }

        SsoTransactionState? tx = null;
        ClientIdentityProvider? provider = null;

        if (!string.IsNullOrWhiteSpace(relayState))
            tx = await ConsumeTransactionAsync(relayState.Trim());

        if (tx is not null)
        {
            if (!string.Equals(tx.ProviderType, "saml2", StringComparison.OrdinalIgnoreCase))
                return BuildErrorRedirectOutcome(tx, "saml_provider_mismatch", "Transação não corresponde a SAML 2.0.");

            provider = await providerRepo.GetByIdForClientAsync(tx.ProviderId, tx.ClientId, ct);
        }
        else
        {
            // IdP-initiated fallback: somente se houver provedor habilitado com AllowIdpInitiatedSaml = true e Issuer correspondente
            provider = await ResolveIdpInitiatedSamlProviderAsync(samlResponseBase64, ct);
            if (provider is null)
            {
                await RecordAuditAsync(null, null, "portal.saml.xml_rejected", false,
                    "ClientIdentityProvider", null, "Resposta SAML sem transação válida ou IdP-initiated desabilitado.",
                    "saml_idp_initiated_forbidden", ipAddress, userAgent);

                return new PortalCallbackOutcome
                {
                    Success = false,
                    ErrorCode = "saml_idp_initiated_forbidden",
                    ErrorMessage = "Transação SAML inválida ou login iniciado pelo IdP não permitido.",
                    RedirectUrl = $"{fallbackBase}/portal/auth/callback#error=saml_idp_initiated_forbidden"
                };
            }

            tx = new SsoTransactionState
            {
                TxId = GenerateRandomBase64Url(16),
                Flow = "web",
                ClientId = provider.ClientId,
                ProviderId = provider.Id,
                ProviderType = "saml2",
                ReturnOrigin = fallbackBase,
                CreatedAtUtc = DateTime.UtcNow
            };
        }

        if (provider is null || !provider.IsEnabled)
            return BuildErrorRedirectOutcome(tx, "provider_unavailable", "Provedor SAML indisponível.");

        var config = UnprotectConfig(provider.EncryptedConfiguration);

        Saml2ResolvedAssertion assertion;
        try
        {
            assertion = await saml2Service.ValidateSamlResponseAsync(
                provider, config, samlResponseBase64, tx.SamlRequestId, ct);
        }
        catch (SamlSecurityException ex)
        {
            var auditEvent = ex.Code == "saml_replay_rejected"
                ? "portal.saml.replay_rejected"
                : "portal.saml.xml_rejected";
            await RecordAuditAsync(tx.ClientId, null, auditEvent, false,
                "ClientIdentityProvider", provider.Id, ex.Message, ex.Code, ipAddress, userAgent);

            return BuildErrorRedirectOutcome(tx, ex.Code, ex.Message);
        }

        return await CompleteExternalAuthenticationAsync(
            tx: tx,
            provider: provider,
            authMethod: "saml2",
            externalSubject: assertion.Subject,
            email: assertion.Email,
            emailVerified: true, // SAML assertions assinadas pelo IdP atestam o e-mail
            fullName: assertion.FullName,
            departmentName: assertion.DepartmentName,
            issuer: assertion.Issuer,
            rawClaimsJson: assertion.RawClaimsJson,
            ipAddress: ipAddress,
            userAgent: userAgent,
            ct: ct);
    }

    public async Task<PortalServiceResult<PortalAuthTokensResponseDto>> ExchangeWebCodeAsync(
        string code,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(400, "invalid_code", "Código de troca ausente.");

        var key = $"portal:sso:code:{code.Trim()}";
        var lockOk = await redisService.SetIfNotExistsAsync($"portal:sso:code-lock:{code.Trim()}", "1", ExchangeCodeTtlSeconds);
        if (!lockOk)
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "code_already_used", "Código já utilizado ou inválido.");

        var payloadJson = await redisService.GetAsync(key);
        await redisService.DeleteAsync(key);

        if (string.IsNullOrWhiteSpace(payloadJson))
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "invalid_or_expired_code", "Código de autenticação inválido ou expirado.");

        var tokens = JsonSerializer.Deserialize<PortalAuthTokensResponseDto>(payloadJson, JsonOptions);
        if (tokens is null)
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "invalid_code_payload", "Código inválido.");

        return PortalServiceResult<PortalAuthTokensResponseDto>.Ok(tokens);
    }

    public async Task<PortalServiceResult<PortalAuthTokensResponseDto>> RefreshWebAsync(
        string refreshToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(400, "missing_refresh_token", "Refresh token ausente.");

        var hash = portalJwtService.ComputeTokenHash(refreshToken.Trim());

        // Verifica cache de idempotência na janela de graça (30s) particionado para canal Web
        var graceCached = await redisService.GetAsync(GetRefreshGraceCacheKey(expectedAgentId: null, hash));
        if (!string.IsNullOrWhiteSpace(graceCached))
        {
            var graceEntry = TryDeserializeGraceEntry(graceCached);
            if (graceEntry is not null)
            {
                if (string.Equals(graceEntry.AuthMethod, "ad_agent_asserted", StringComparison.OrdinalIgnoreCase)
                    || graceEntry.AgentId.HasValue)
                {
                    await RecordAuditAsync(graceEntry.ClientId, graceEntry.ClientUserId, "portal.sso.refresh_failed", false,
                        "ClientUserSession", null, "Tentativa de refresh web com sessão ad_agent_asserted ou vinculada a agente (cache de graça).",
                        "portal_web_refresh_forbidden", ipAddress, userAgent);
                    return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "portal_web_refresh_forbidden",
                        "Sessões assistidas pelo agente não podem ser renovadas no portal web.");
                }

                var user = await clientUserRepo.GetByIdAsync(graceEntry.ClientUserId, ct);
                var rotatedHash = portalJwtService.ComputeTokenHash(graceEntry.Tokens.RefreshToken);
                var rotatedSession = await sessionRepo.GetByRefreshTokenHashAsync(rotatedHash, ct);
                if (user is not null && user.IsActive && user.ClientId == graceEntry.ClientId
                    && rotatedSession is not null && rotatedSession.IsValid)
                {
                    return PortalServiceResult<PortalAuthTokensResponseDto>.Ok(graceEntry.Tokens);
                }
            }
        }

        var session = await sessionRepo.GetByRefreshTokenHashWithGracePeriodAsync(hash, ct);
        if (session is null || session.ExpiresAt <= DateTime.UtcNow)
        {
            await RecordAuditAsync(null, null, "portal.sso.refresh_failed", false,
                "ClientUserSession", null, "Refresh token inválido ou expirado.", "invalid_refresh_token", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "invalid_refresh_token", "Sessão expirada ou inválida.");
        }

        // Guarda 3: sessão ad_agent_asserted não pode ser renovada no Portal Web
        if (string.Equals(session.AuthMethod, "ad_agent_asserted", StringComparison.OrdinalIgnoreCase))
        {
            await RecordAuditAsync(session.ClientId, session.ClientUserId, "portal.sso.refresh_failed", false,
                "ClientUserSession", session.Id, "Tentativa de refresh web com sessão ad_agent_asserted.",
                "portal_web_refresh_forbidden", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "portal_web_refresh_forbidden",
                "Sessões assistidas pelo agente não podem ser renovadas no portal web.");
        }

        if (session.AgentId.HasValue)
        {
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "portal_web_refresh_forbidden",
                "Sessões vinculadas a um agente devem ser renovadas pelo canal do agente.");
        }

        return await RotateSessionAsync(session, expectedAgentId: null, refreshHash: hash, ipAddress, userAgent, ct);
    }

    public async Task<PortalServiceResult<bool>> LogoutWebAsync(
        Guid sessionId,
        Guid clientUserId,
        Guid clientId,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var session = await sessionRepo.GetByIdAsync(sessionId, ct);
        if (session is not null && session.ClientUserId == clientUserId)
        {
            await sessionRepo.RevokeAsync(sessionId, ct);
            await RecordAuditAsync(clientId, clientUserId, "portal.sso.logout", true,
                "ClientUserSession", sessionId, "Logout no portal web.", null, ipAddress, userAgent);
        }

        return PortalServiceResult<bool>.Ok(true);
    }

    public async Task<PortalServiceResult<PortalClientUserDto>> GetMeAsync(
        Guid clientUserId,
        string authMethod,
        string[] amr,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdAsync(clientUserId, ct);
        if (user is null || !user.IsActive)
            return PortalServiceResult<PortalClientUserDto>.Fail(401, "client_user_disabled", "Usuário do portal inativo ou inexistente.");

        return PortalServiceResult<PortalClientUserDto>.Ok(ToPortalClientUserDto(user, authMethod, amr));
    }

    // ── Agent Broker Endpoints ───────────────────────────────────────────────

    public async Task<PortalServiceResult<AgentPortalPolicyResponseDto>> GetAgentPolicyAsync(
        Guid agentId,
        CancellationToken ct = default)
    {
        var agentScope = await ResolveAgentScopeAsync(agentId, ct);
        if (agentScope is null)
            return PortalServiceResult<AgentPortalPolicyResponseDto>.Fail(404, "agent_not_found", "Agent não encontrado.");

        var resolved = await configurationResolver.ResolveForScopeAsync(agentScope.Value.ClientId, agentScope.Value.SiteId);
        var providers = await providerRepo.GetEnabledByClientAsync(agentScope.Value.ClientId, ct);

        return PortalServiceResult<AgentPortalPolicyResponseDto>.Ok(new AgentPortalPolicyResponseDto(
            ClientPortalEnabled: resolved.ClientPortalEnabled,
            AgentUserAuthMode: resolved.AgentUserAuthMode,
            AdAgentAssertionEnabled: resolved.AdAgentAssertionEnabled,
            AgentSilentSsoEnabled: resolved.AgentSilentSsoEnabled,
            RequireStrongSsoForApprovals: resolved.RequireStrongSsoForApprovals,
            Providers: providers.Select(p => new AgentPortalProviderSummaryDto(
                p.Id, p.ProviderType, p.DisplayName, p.IsDefault, p.Issuer)).ToList()));
    }

    public async Task<PortalServiceResult<AgentPortalStartResponseDto>> StartAgentBrokerAsync(
        Guid agentId,
        AgentPortalStartRequestDto request,
        CancellationToken ct = default)
    {
        var agentScope = await ResolveAgentScopeAsync(agentId, ct);
        if (agentScope is null)
            return PortalServiceResult<AgentPortalStartResponseDto>.Fail(404, "agent_not_found", "Agent não encontrado.");

        if (!IsValidLoopbackRedirectUri(request.RedirectUri))
        {
            return PortalServiceResult<AgentPortalStartResponseDto>.Fail(400, "invalid_redirect_uri",
                "RedirectUri deve ser estritamente http://127.0.0.1:<porta>/callback.");
        }

        if (!string.Equals(request.CodeChallengeMethod, "S256", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(request.CodeChallenge)
            || request.CodeChallenge.Trim().Length < 43)
        {
            return PortalServiceResult<AgentPortalStartResponseDto>.Fail(400, "invalid_pkce",
                "CodeChallenge PKCE (S256) inválido.");
        }

        var provider = await providerRepo.GetByIdAsync(request.ProviderId, ct);
        if (provider is null || !provider.IsEnabled)
            return PortalServiceResult<AgentPortalStartResponseDto>.Fail(404, "provider_not_found", "Provedor SSO não encontrado ou desabilitado.");

        if (provider.ClientId != agentScope.Value.ClientId)
        {
            await RecordAuditAsync(agentScope.Value.ClientId, null, "portal.agent.cross_tenant_rejected", false,
                "ClientIdentityProvider", provider.Id,
                $"Agent {agentId} tentou iniciar SSO em provedor do cliente {provider.ClientId}.",
                "cross_tenant_provider", null, null);
            return PortalServiceResult<AgentPortalStartResponseDto>.Fail(403, "cross_tenant_user_mismatch",
                "Provedor SSO não pertence ao cliente deste dispositivo.");
        }

        var txId = GenerateRandomBase64Url(32);
        var nonce = GenerateRandomBase64Url(24);
        var pkceVerifier = GenerateRandomBase64Url(32);
        var pkceChallenge = ComputeS256CodeChallenge(pkceVerifier);

        var tx = new SsoTransactionState
        {
            TxId = txId,
            Flow = "agent",
            ClientId = agentScope.Value.ClientId,
            ProviderId = provider.Id,
            ProviderType = provider.ProviderType,
            Nonce = nonce,
            PkceVerifier = pkceVerifier,
            PkceChallenge = pkceChallenge,
            LoginHint = string.IsNullOrWhiteSpace(request.LoginHint) ? null : request.LoginHint.Trim(),
            AgentId = agentId,
            AgentRedirectUri = request.RedirectUri.Trim(),
            AgentCodeChallenge = request.CodeChallenge.Trim(),
            AgentState = string.IsNullOrWhiteSpace(request.State) ? null : request.State.Trim(),
            CreatedAtUtc = DateTime.UtcNow
        };

        await StoreTransactionAsync(tx);

        var canonicalBase = (portalOptions.Value.CanonicalApiBaseUrl ?? "https://localhost:5001").Trim().TrimEnd('/');
        var brokerUrl = $"{canonicalBase}/api/v1/portal-auth/agent/authorize?tx={Uri.EscapeDataString(txId)}";

        return PortalServiceResult<AgentPortalStartResponseDto>.Ok(new AgentPortalStartResponseDto(brokerUrl, txId));
    }

    public async Task<PortalServiceResult<PortalAuthTokensResponseDto>> ExchangeAgentBrokerCodeAsync(
        Guid agentId,
        AgentPortalExchangeRequestDto request,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var agentScope = await ResolveAgentScopeAsync(agentId, ct);
        if (agentScope is null)
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(404, "agent_not_found", "Agent não encontrado.");

        if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.CodeVerifier))
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(400, "invalid_request", "Code e CodeVerifier são obrigatórios.");

        var codeTrimmed = request.Code.Trim();
        var lockOk = await redisService.SetIfNotExistsAsync($"portal:sso:agent-code-lock:{codeTrimmed}", "1", ExchangeCodeTtlSeconds);
        if (!lockOk)
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "code_already_used", "Código de broker já utilizado.");

        var key = $"portal:sso:agent-code:{codeTrimmed}";
        var raw = await redisService.GetAsync(key);
        await redisService.DeleteAsync(key);

        if (string.IsNullOrWhiteSpace(raw))
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "invalid_or_expired_code", "Código de broker inválido ou expirado.");

        var payload = JsonSerializer.Deserialize<AgentBrokerCodePayload>(raw, JsonOptions);
        if (payload is null || payload.AgentId != agentId)
        {
            await RecordAuditAsync(agentScope.Value.ClientId, payload?.ClientUserId, "portal.agent.cross_tenant_rejected", false,
                "Agent", agentId, "Código de broker pertence a outro agent.", "agent_mismatch", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "cross_tenant_user_mismatch",
                "Código de broker não pertence a este dispositivo.");
        }

        if (!VerifyPkceS256(request.CodeVerifier.Trim(), payload.CodeChallenge))
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "pkce_verification_failed", "Verificação PKCE falhou.");

        var clientUser = await clientUserRepo.GetByIdAsync(payload.ClientUserId, ct);
        if (clientUser is null || !clientUser.IsActive)
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "client_user_disabled", "Usuário do portal inativo ou inexistente.");

        if (clientUser.ClientId != agentScope.Value.ClientId)
        {
            await RecordAuditAsync(agentScope.Value.ClientId, clientUser.Id, "portal.agent.cross_tenant_rejected", false,
                "ClientUser", clientUser.Id, "Usuário pertence a outro cliente.", "cross_tenant_user_mismatch", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "cross_tenant_user_mismatch",
                "Usuário não pertence ao cliente deste dispositivo.");
        }

        var tokens = await CreateSessionAndTokensAsync(
            user: clientUser,
            authMethod: payload.AuthMethod,
            agentId: agentId,
            windowsSessionSid: null,
            ipAddress: ipAddress,
            userAgent: userAgent,
            ct: ct);

        await RecordAuditAsync(clientUser.ClientId, clientUser.Id, "portal.sso.login_succeeded", true,
            "ClientUser", clientUser.Id, $"Login SSO via Agent Broker ({payload.AuthMethod}).", null, ipAddress, userAgent);

        return PortalServiceResult<PortalAuthTokensResponseDto>.Ok(tokens);
    }

    public async Task<PortalServiceResult<PortalAuthTokensResponseDto>> RefreshAgentAsync(
        Guid agentId,
        string refreshToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var agentScope = await ResolveAgentScopeAsync(agentId, ct);
        if (agentScope is null)
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(404, "agent_not_found", "Agent não encontrado.");

        if (string.IsNullOrWhiteSpace(refreshToken))
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(400, "missing_refresh_token", "Refresh token ausente.");

        var hash = portalJwtService.ComputeTokenHash(refreshToken.Trim());

        var graceCached = await redisService.GetAsync(GetRefreshGraceCacheKey(agentId, hash));
        if (!string.IsNullOrWhiteSpace(graceCached))
        {
            var graceEntry = TryDeserializeGraceEntry(graceCached);
            if (graceEntry is not null
                && graceEntry.AgentId == agentId
                && graceEntry.ClientId == agentScope.Value.ClientId)
            {
                if (string.Equals(graceEntry.AuthMethod, "ad_agent_asserted", StringComparison.OrdinalIgnoreCase))
                {
                    var resolved = await configurationResolver.ResolveForScopeAsync(agentScope.Value.ClientId, agentScope.Value.SiteId);
                    if (!resolved.AdAgentAssertionEnabled)
                    {
                        var rotatedHash = portalJwtService.ComputeTokenHash(graceEntry.Tokens.RefreshToken);
                        var rotated = await sessionRepo.GetByRefreshTokenHashAsync(rotatedHash, ct);
                        if (rotated is not null)
                            await sessionRepo.RevokeAsync(rotated.Id, ct);
                        return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "ad_agent_assert_disabled",
                            "Asserção AD foi desabilitada pela política do cliente.");
                    }
                }

                var user = await clientUserRepo.GetByIdAsync(graceEntry.ClientUserId, ct);
                var currentHash = portalJwtService.ComputeTokenHash(graceEntry.Tokens.RefreshToken);
                var rotatedSession = await sessionRepo.GetByRefreshTokenHashAsync(currentHash, ct);
                if (user is not null && user.IsActive && user.ClientId == agentScope.Value.ClientId
                    && rotatedSession is not null && rotatedSession.IsValid)
                {
                    return PortalServiceResult<PortalAuthTokensResponseDto>.Ok(graceEntry.Tokens);
                }
            }
        }

        var session = await sessionRepo.GetByRefreshTokenHashWithGracePeriodAsync(hash, ct);
        if (session is null || session.ExpiresAt <= DateTime.UtcNow)
        {
            await RecordAuditAsync(agentScope.Value.ClientId, null, "portal.sso.refresh_failed", false,
                "ClientUserSession", null, "Refresh token inválido ou expirado (agent).", "invalid_refresh_token", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "invalid_refresh_token", "Sessão expirada ou inválida.");
        }

        if (!session.AgentId.HasValue || session.AgentId.Value != agentId || session.ClientId != agentScope.Value.ClientId)
        {
            await RecordAuditAsync(agentScope.Value.ClientId, session.ClientUserId, "portal.agent.cross_tenant_rejected", false,
                "ClientUserSession", session.Id, "Refresh token pertence a outro agent/cliente.", "cross_tenant_user_mismatch", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "cross_tenant_user_mismatch",
                "Sessão pertence a outro dispositivo ou cliente.");
        }

        if (string.Equals(session.AuthMethod, "ad_agent_asserted", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = await configurationResolver.ResolveForScopeAsync(agentScope.Value.ClientId, agentScope.Value.SiteId);
            if (!resolved.AdAgentAssertionEnabled)
            {
                await sessionRepo.RevokeAsync(session.Id, ct);
                return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "ad_agent_assert_disabled",
                    "Asserção AD foi desabilitada pela política do cliente.");
            }
        }

        return await RotateSessionAsync(session, expectedAgentId: agentId, refreshHash: hash, ipAddress, userAgent, ct);
    }

    public async Task<PortalServiceResult<bool>> LogoutAgentAsync(
        Guid agentId,
        Guid? sessionId,
        string? refreshToken,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        if (sessionId.HasValue && sessionId.Value != Guid.Empty)
        {
            var session = await sessionRepo.GetByIdAsync(sessionId.Value, ct);
            if (session is not null && session.AgentId == agentId)
            {
                await sessionRepo.RevokeAsync(session.Id, ct);
                await RecordAuditAsync(session.ClientId, session.ClientUserId, "portal.sso.logout", true,
                    "ClientUserSession", session.Id, "Logout via Agent.", null, ipAddress, userAgent);
            }
        }

        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            var hash = portalJwtService.ComputeTokenHash(refreshToken.Trim());
            var byRefresh = await sessionRepo.GetByRefreshTokenHashAsync(hash, ct);
            if (byRefresh is not null && byRefresh.AgentId == agentId)
            {
                await sessionRepo.RevokeAsync(byRefresh.Id, ct);
                await RecordAuditAsync(byRefresh.ClientId, byRefresh.ClientUserId, "portal.sso.logout", true,
                    "ClientUserSession", byRefresh.Id, "Logout via Agent (refresh token).", null, ipAddress, userAgent);
            }
        }

        return PortalServiceResult<bool>.Ok(true);
    }

    public async Task<PortalServiceResult<PortalAuthTokensResponseDto>> AssertAdUserAsync(
        Guid agentId,
        AgentAdAssertRequestDto request,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var agentScope = await ResolveAgentScopeAsync(agentId, ct);
        if (agentScope is null)
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(404, "agent_not_found", "Agent não encontrado.");

        var clientId = agentScope.Value.ClientId;
        var resolved = await configurationResolver.ResolveForScopeAsync(clientId, agentScope.Value.SiteId);

        // Guarda 1a: Opt-in explícito (default false)
        if (!resolved.AdAgentAssertionEnabled)
        {
            await RecordAuditAsync(clientId, null, "portal.ad_agent_assert_rejected", false,
                "Agent", agentId, "ad_agent_assertion_enabled=false.", "ad_agent_assert_disabled", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "ad_agent_assert_disabled",
                "Identificação automática via Active Directory está desabilitada para este cliente.");
        }

        // Guarda 1b: Allowlist explícita de domínios sem wildcard '*'
        var allowedDomains = (resolved.AdAllowedDomains ?? [])
            .Select(d => d?.Trim())
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d!)
            .ToArray();

        if (allowedDomains.Length == 0 || allowedDomains.Any(d => d == "*" || d.Contains('*', StringComparison.Ordinal)))
        {
            await RecordAuditAsync(clientId, null, "portal.ad_agent_assert_rejected", false,
                "Agent", agentId, "ad_allowed_domains vazio ou contém wildcard.", "ad_domains_not_configured", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "ad_domains_not_configured",
                "Domínios AD permitidos não configurados de forma explícita.");
        }

        // Guarda 1c: Validar SID e rejeitar WORKGROUP, contas locais e SIDs de sistema
        var sid = request.WindowsSid?.Trim() ?? string.Empty;
        if (!IsValidDomainUserSid(sid))
        {
            await RecordAuditAsync(clientId, null, "portal.ad_agent_assert_rejected", false,
                "Agent", agentId, $"SID rejeitado: '{sid}'.", "ad_invalid_or_system_sid", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "ad_invalid_or_system_sid",
                "SID de usuário Windows inválido ou de conta local/sistema.");
        }

        var domain = ExtractAdDomain(request.Domain, request.Upn);
        if (string.IsNullOrWhiteSpace(domain)
            || IsLocalOrWorkgroupDomain(domain, agentScope.Value.Hostname)
            || !allowedDomains.Any(d => string.Equals(d, domain, StringComparison.OrdinalIgnoreCase)))
        {
            await RecordAuditAsync(clientId, null, "portal.ad_agent_assert_rejected", false,
                "Agent", agentId, $"Domínio AD '{domain ?? "(vazio)"}' não autorizado.", "ad_domain_not_allowed", ipAddress, userAgent);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "ad_domain_not_allowed",
                "Domínio Active Directory do usuário não está na allowlist autorizada.");
        }

        var upn = NormalizeOptional(request.Upn);
        if (!string.IsNullOrWhiteSpace(upn))
        {
            var upnDomain = ExtractUpnDomainSuffix(upn);
            if (upn.Contains('@', StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(upnDomain)
                    || IsLocalOrWorkgroupDomain(upnDomain, agentScope.Value.Hostname)
                    || !allowedDomains.Any(d => string.Equals(d, upnDomain, StringComparison.OrdinalIgnoreCase))))
            {
                await RecordAuditAsync(clientId, null, "portal.ad_agent_assert_rejected", false,
                    "Agent", agentId, $"Sufixo de domínio do UPN '{upnDomain ?? "(inválido)"}' não autorizado.", "ad_domain_not_allowed", ipAddress, userAgent);
                return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "ad_domain_not_allowed",
                    "Domínio do UPN do usuário não está na allowlist autorizada.");
            }
        }
        var email = ResolveAdUserEmail(upn, domain, sid);
        var normalizedEmail = email.ToLowerInvariant();
        var fullName = NormalizeOptional(request.DisplayName) ?? upn ?? email;

        // Reconciliar ou criar ClientUser no tenant do agent
        var user = await clientUserRepo.GetByAdSidAsync(clientId, sid, ct);
        if (user is null && !string.IsNullOrWhiteSpace(upn))
            user = await clientUserRepo.GetByAdUpnAsync(clientId, upn, ct);
        if (user is null)
            user = await clientUserRepo.GetByEmailAsync(clientId, normalizedEmail, ct);

        if (user is not null)
        {
            if (!user.IsActive)
            {
                await RecordAuditAsync(clientId, user.Id, "portal.ad_agent_assert_rejected", false,
                    "ClientUser", user.Id, "ClientUser desativado.", "client_user_disabled", ipAddress, userAgent);
                return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(403, "client_user_disabled",
                    "Usuário do portal está desativado.");
            }

            user.AdSid = sid;
            if (!string.IsNullOrWhiteSpace(upn))
                user.AdUpn = upn;
            if (!string.IsNullOrWhiteSpace(request.DisplayName))
                user.FullName = request.DisplayName.Trim();
            user.LastLoginAt = DateTime.UtcNow;
            user = await clientUserRepo.UpdateAsync(user, ct);
        }
        else
        {
            user = await clientUserRepo.CreateAsync(new ClientUser
            {
                Id = IdGenerator.NewId(),
                ClientId = clientId,
                DefaultSiteId = agentScope.Value.SiteId,
                PortalRole = "member",
                Email = email,
                NormalizedEmail = normalizedEmail,
                FullName = fullName,
                AdSid = sid,
                AdUpn = upn,
                IsActive = true,
                LastLoginAt = DateTime.UtcNow
            }, ct);
        }

        var tokens = await CreateSessionAndTokensAsync(
            user: user,
            authMethod: "ad_agent_asserted",
            agentId: agentId,
            windowsSessionSid: sid,
            ipAddress: ipAddress,
            userAgent: userAgent,
            ct: ct);

        // Guarda 5: Auditoria explícita "portal.ad_agent_asserted"
        await RecordAuditAsync(clientId, user.Id, "portal.ad_agent_asserted", true,
            "ClientUser", user.Id, $"Sessão AD assistida pelo agente {agentId} (SID={sid}, Domain={domain}).",
            null, ipAddress, userAgent);

        return PortalServiceResult<PortalAuthTokensResponseDto>.Ok(tokens);
    }

    // ── Private Helpers ──────────────────────────────────────────────────────

    private async Task<PortalCallbackOutcome> CompleteExternalAuthenticationAsync(
        SsoTransactionState tx,
        ClientIdentityProvider provider,
        string authMethod,
        string externalSubject,
        string email,
        bool emailVerified,
        string fullName,
        string? departmentName,
        string issuer,
        string? rawClaimsJson,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();
        var emailDomain = normalizedEmail.Split('@').LastOrDefault() ?? string.Empty;

        var allowedDomains = ParseStringList(provider.AllowedEmailDomainsJson);
        if (allowedDomains.Count > 0 && !allowedDomains.Contains(emailDomain, StringComparer.OrdinalIgnoreCase))
        {
            await RecordAuditAsync(tx.ClientId, null, "portal.sso.login_failed", false,
                "ClientIdentityProvider", provider.Id, $"Domínio de e-mail '{emailDomain}' não permitido.",
                "email_domain_not_allowed", ipAddress, userAgent);
            return BuildErrorRedirectOutcome(tx, "email_domain_not_allowed", "Domínio de e-mail não autorizado para este provedor.");
        }

        var extIdentity = await clientUserRepo.GetExternalIdentityAsync(tx.ClientId, provider.Id, externalSubject, ct);
        ClientUser? user = null;
        var jitProvisioned = false;

        if (extIdentity is not null)
        {
            user = await clientUserRepo.GetByIdForClientAsync(extIdentity.ClientUserId, tx.ClientId, ct);
            if (user is null)
                return BuildErrorRedirectOutcome(tx, "user_not_found", "Usuário vinculado não encontrado.");
            if (!user.IsActive)
            {
                await RecordAuditAsync(tx.ClientId, user.Id, "portal.sso.login_failed", false,
                    "ClientUser", user.Id, "Usuário do portal desativado.", "client_user_disabled", ipAddress, userAgent);
                return BuildErrorRedirectOutcome(tx, "client_user_disabled", "Sua conta do portal está desativada.");
            }

            extIdentity.ExternalEmail = normalizedEmail;
            extIdentity.RawClaimsSnapshotJson = rawClaimsJson;
            await clientUserRepo.UpdateExternalIdentityAsync(extIdentity, ct);

            // Gap #5 (§3.3): sincroniza alteração de e-mail no IdP quando não há colisão no mesmo cliente
            if (!string.Equals(user.NormalizedEmail, normalizedEmail, StringComparison.Ordinal))
            {
                var emailOwner = await clientUserRepo.GetByEmailAsync(tx.ClientId, normalizedEmail, ct);
                if (emailOwner is null || emailOwner.Id == user.Id)
                {
                    user.Email = email.Trim();
                    user.NormalizedEmail = normalizedEmail;
                }
                else
                {
                    logger.LogWarning(
                        "ClientPortalAuthService: e-mail '{Email}' do IdP já pertence a outro ClientUser ({OtherUserId}) no cliente {ClientId}; mantendo e-mail atual de {UserId}.",
                        normalizedEmail, emailOwner.Id, tx.ClientId, user.Id);
                }
            }

            user.FullName = string.IsNullOrWhiteSpace(fullName) ? user.FullName : fullName.Trim();
            if (!string.IsNullOrWhiteSpace(departmentName))
                user.DepartmentName = departmentName;
            user.LastLoginAt = DateTime.UtcNow;
            user = await clientUserRepo.UpdateAsync(user, ct);
        }
        else
        {
            var existingByEmail = await clientUserRepo.GetByEmailAsync(tx.ClientId, normalizedEmail, ct);
            if (existingByEmail is not null)
            {
                if (!provider.AutoLinkByVerifiedEmail || !emailVerified)
                {
                    await RecordAuditAsync(tx.ClientId, existingByEmail.Id, "portal.sso.login_failed", false,
                        "ClientUser", existingByEmail.Id, "E-mail já cadastrado sem auto-link verificado habilitado.",
                        "auto_link_forbidden", ipAddress, userAgent);
                    return BuildErrorRedirectOutcome(tx, "auto_link_forbidden",
                        "Já existe um usuário com este e-mail. A vinculação automática exige e-mail verificado e permissão no provedor.");
                }

                if (!existingByEmail.IsActive)
                    return BuildErrorRedirectOutcome(tx, "client_user_disabled", "Sua conta do portal está desativada.");
            }
            else if (!provider.JitProvisioningEnabled)
            {
                await RecordAuditAsync(tx.ClientId, null, "portal.sso.login_failed", false,
                    "ClientIdentityProvider", provider.Id, $"Provisionamento JIT desabilitado para '{normalizedEmail}'.",
                    "jit_disabled", ipAddress, userAgent);
                return BuildErrorRedirectOutcome(tx, "jit_disabled",
                    "Provisionamento automático de novos usuários está desabilitado para esta organização.");
            }

            // Bug #2: criação JIT + vínculo externo devem ser atômicos para nunca deixar ClientUser órfão
            var useExplicitTx = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
            await using var dbTx = useExplicitTx ? await db.Database.BeginTransactionAsync(ct) : null;

            if (existingByEmail is not null)
            {
                user = existingByEmail;
                user.FullName = string.IsNullOrWhiteSpace(fullName) ? user.FullName : fullName.Trim();
                if (!string.IsNullOrWhiteSpace(departmentName))
                    user.DepartmentName = departmentName;
                user.LastLoginAt = DateTime.UtcNow;
                user = await clientUserRepo.UpdateAsync(user, ct);
            }
            else
            {
                user = await clientUserRepo.CreateAsync(new ClientUser
                {
                    Id = IdGenerator.NewId(),
                    ClientId = tx.ClientId,
                    PortalRole = "member",
                    Email = email.Trim(),
                    NormalizedEmail = normalizedEmail,
                    FullName = fullName.Trim(),
                    DepartmentName = departmentName,
                    IsActive = true,
                    LastLoginAt = DateTime.UtcNow
                }, ct);
                jitProvisioned = true;
            }

            await clientUserRepo.AddExternalIdentityAsync(new ClientUserExternalIdentity
            {
                Id = IdGenerator.NewId(),
                ClientId = tx.ClientId,
                ClientUserId = user.Id,
                ProviderId = provider.Id,
                Issuer = issuer,
                ExternalSubject = externalSubject,
                ExternalEmail = normalizedEmail,
                RawClaimsSnapshotJson = rawClaimsJson
            }, ct);

            if (dbTx is not null)
                await dbTx.CommitAsync(ct);
        }

        if (jitProvisioned)
        {
            await RecordAuditAsync(tx.ClientId, user.Id, "portal.sso.jit_provisioned", true,
                "ClientUser", user.Id, $"Usuário '{user.Email}' provisionado via JIT ({authMethod}).",
                null, ipAddress, userAgent);
        }

        // Agent flow -> issue short-lived brokerCode and redirect back to loopback listener
        if (string.Equals(tx.Flow, "agent", StringComparison.Ordinal) && tx.AgentId.HasValue)
        {
            var brokerCode = GenerateRandomBase64Url(32);
            var brokerPayload = new AgentBrokerCodePayload
            {
                ClientId = tx.ClientId,
                ClientUserId = user.Id,
                AgentId = tx.AgentId.Value,
                AuthMethod = authMethod,
                CodeChallenge = tx.AgentCodeChallenge ?? string.Empty
            };

            await redisService.SetAsync(
                $"portal:sso:agent-code:{brokerCode}",
                JsonSerializer.Serialize(brokerPayload, JsonOptions),
                ExchangeCodeTtlSeconds);

            var sep = tx.AgentRedirectUri!.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            var redirect = $"{tx.AgentRedirectUri}{sep}code={Uri.EscapeDataString(brokerCode)}";
            if (!string.IsNullOrWhiteSpace(tx.AgentState))
                redirect += $"&state={Uri.EscapeDataString(tx.AgentState)}";

            return new PortalCallbackOutcome { Success = true, RedirectUrl = redirect };
        }

        // Web flow -> verificar se o portal web segue habilitado antes de criar sessão
        var resolvedWebCfg = await configurationResolver.ResolveForClientAsync(tx.ClientId);
        if (!resolvedWebCfg.ClientPortalEnabled)
        {
            await RecordAuditAsync(tx.ClientId, user.Id, "portal.sso.login_failed", false,
                "ClientUser", user.Id, "Portal web desabilitado para este cliente.", "portal_disabled", ipAddress, userAgent);
            return BuildErrorRedirectOutcome(tx, "portal_disabled", "O portal web está desabilitado para esta organização.");
        }

        // Web flow -> create session + one-time exchangeCode and redirect to #code=...
        var tokens = await CreateSessionAndTokensAsync(
            user: user,
            authMethod: authMethod,
            agentId: null,
            windowsSessionSid: null,
            ipAddress: ipAddress,
            userAgent: userAgent,
            ct: ct);

        await RecordAuditAsync(tx.ClientId, user.Id, "portal.sso.login_succeeded", true,
            "ClientUser", user.Id, $"Login SSO no portal web ({authMethod}).", null, ipAddress, userAgent);

        var exchangeCode = GenerateRandomBase64Url(32);
        await redisService.SetAsync(
            $"portal:sso:code:{exchangeCode}",
            JsonSerializer.Serialize(tokens, JsonOptions),
            ExchangeCodeTtlSeconds);

        var origin = tx.ReturnOrigin ?? NormalizeOrigin(portalOptions.Value.BaseUrl) ?? "http://localhost:5173";
        return new PortalCallbackOutcome
        {
            Success = true,
            RedirectUrl = $"{origin}/portal/auth/callback#code={Uri.EscapeDataString(exchangeCode)}"
        };
    }

    private async Task<PortalServiceResult<PortalAuthTokensResponseDto>> RotateSessionAsync(
        ClientUserSession existingSession,
        Guid? expectedAgentId,
        string refreshHash,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct)
    {
        var user = await clientUserRepo.GetByIdAsync(existingSession.ClientUserId, ct);
        if (user is null || !user.IsActive || user.ClientId != existingSession.ClientId)
        {
            await sessionRepo.RevokeAsync(existingSession.Id, ct);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "client_user_disabled", "Usuário inativo ou inválido.");
        }

        var jwtOpts = portalJwtOptions.Value;
        var now = DateTime.UtcNow;
        var hardCap = existingSession.CreatedAt.AddDays(Math.Max(1, jwtOpts.MaxSessionLifetimeDays));
        if (now >= hardCap)
        {
            await sessionRepo.RevokeAsync(existingSession.Id, ct);
            return PortalServiceResult<PortalAuthTokensResponseDto>.Fail(401, "session_max_lifetime_reached",
                "Tempo máximo de vida da sessão atingido. Faça login novamente.");
        }

        var newSessionId = IdGenerator.NewId();
        var (_, refreshBase64, newRefreshHash) = portalJwtService.GenerateRefreshToken();
        var newExpiresAt = CalculateRefreshExpiry(existingSession.AuthMethod, expectedAgentId, existingSession.CreatedAt, now, jwtOpts);

        var newSession = new ClientUserSession
        {
            Id = newSessionId,
            ClientUserId = user.Id,
            ClientId = user.ClientId,
            AgentId = expectedAgentId,
            WindowsSessionSid = existingSession.WindowsSessionSid,
            AuthMethod = existingSession.AuthMethod,
            RefreshTokenHash = newRefreshHash,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            CreatedAt = existingSession.CreatedAt,
            ExpiresAt = newExpiresAt
        };

        var accessToken = portalJwtService.GeneratePortalAccessToken(user, newSession, expectedAgentId);
        newSession.AccessTokenHash = portalJwtService.ComputeTokenHash(accessToken);

        await sessionRepo.CreateAsync(newSession, ct);
        var graceSeconds = Math.Max(0, jwtOpts.RefreshGracePeriodSeconds);
        await sessionRepo.RevokeWithGracePeriodAsync(existingSession.Id, TimeSpan.FromSeconds(graceSeconds), ct);

        var response = BuildTokensResponse(user, newSession, accessToken, refreshBase64, jwtOpts.AccessTokenExpirationMinutes);
        if (graceSeconds > 0)
        {
            var graceEntry = new RefreshGraceCacheEntry(
                ClientId: user.ClientId,
                ClientUserId: user.Id,
                AgentId: expectedAgentId,
                AuthMethod: existingSession.AuthMethod,
                Tokens: response);
            await redisService.SetAsync(
                GetRefreshGraceCacheKey(expectedAgentId, refreshHash),
                JsonSerializer.Serialize(graceEntry, JsonOptions),
                graceSeconds);
        }

        return PortalServiceResult<PortalAuthTokensResponseDto>.Ok(response);
    }

    private static string GetRefreshGraceCacheKey(Guid? expectedAgentId, string refreshHash)
        => expectedAgentId.HasValue
            ? $"portal:refresh:grace:agent:{expectedAgentId.Value:N}:{refreshHash}"
            : $"portal:refresh:grace:web:{refreshHash}";

    private static RefreshGraceCacheEntry? TryDeserializeGraceEntry(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<RefreshGraceCacheEntry>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private sealed record RefreshGraceCacheEntry(
        Guid ClientId,
        Guid ClientUserId,
        Guid? AgentId,
        string AuthMethod,
        PortalAuthTokensResponseDto Tokens);

    private async Task<PortalAuthTokensResponseDto> CreateSessionAndTokensAsync(
        ClientUser user,
        string authMethod,
        Guid? agentId,
        string? windowsSessionSid,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct)
    {
        var jwtOpts = portalJwtOptions.Value;
        var now = DateTime.UtcNow;
        var (_, refreshBase64, refreshHash) = portalJwtService.GenerateRefreshToken();

        var session = new ClientUserSession
        {
            Id = IdGenerator.NewId(),
            ClientUserId = user.Id,
            ClientId = user.ClientId,
            AgentId = agentId,
            WindowsSessionSid = windowsSessionSid,
            AuthMethod = authMethod,
            RefreshTokenHash = refreshHash,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            CreatedAt = now,
            ExpiresAt = CalculateRefreshExpiry(authMethod, agentId, now, now, jwtOpts)
        };

        var accessToken = portalJwtService.GeneratePortalAccessToken(user, session, agentId);
        session.AccessTokenHash = portalJwtService.ComputeTokenHash(accessToken);

        await sessionRepo.CreateAsync(session, ct);
        return BuildTokensResponse(user, session, accessToken, refreshBase64, jwtOpts.AccessTokenExpirationMinutes);
    }

    private static DateTime CalculateRefreshExpiry(
        string authMethod,
        Guid? agentId,
        DateTime sessionCreatedAt,
        DateTime now,
        PortalJwtOptions jwtOpts)
    {
        var hardCap = sessionCreatedAt.AddDays(Math.Max(1, jwtOpts.MaxSessionLifetimeDays));
        DateTime candidate;

        if (string.Equals(authMethod, "ad_agent_asserted", StringComparison.OrdinalIgnoreCase))
        {
            candidate = now.AddHours(Math.Max(1, jwtOpts.AdAssertedRefreshHours));
        }
        else if (agentId.HasValue && agentId.Value != Guid.Empty)
        {
            candidate = now.AddDays(Math.Max(1, jwtOpts.AgentRefreshTokenExpirationDays));
        }
        else
        {
            candidate = now.AddDays(Math.Max(1, jwtOpts.WebRefreshTokenExpirationDays));
        }

        return candidate < hardCap ? candidate : hardCap;
    }

    private static PortalAuthTokensResponseDto BuildTokensResponse(
        ClientUser user,
        ClientUserSession session,
        string accessToken,
        string refreshToken,
        int accessMinutes)
    {
        var expMinutes = Math.Max(1, accessMinutes);
        var expiresAt = DateTime.UtcNow.AddMinutes(expMinutes);
        var amr = new[] { session.AuthMethod };

        return new PortalAuthTokensResponseDto(
            AccessToken: accessToken,
            RefreshToken: refreshToken,
            ExpiresAt: expiresAt,
            ExpiresInSeconds: expMinutes * 60,
            ClientUser: ToPortalClientUserDto(user, session.AuthMethod, amr));
    }

    private static PortalClientUserDto ToPortalClientUserDto(ClientUser user, string authMethod, string[] amr)
        => new(
            Id: user.Id,
            ClientId: user.ClientId,
            Email: user.Email,
            FullName: user.FullName,
            PortalRole: string.IsNullOrWhiteSpace(user.PortalRole) ? "member" : user.PortalRole,
            AuthMethod: authMethod,
            Amr: amr,
            LastLoginAt: user.LastLoginAt);

    private async Task<Client?> ResolveClientForDiscoveryAsync(
        string? host,
        string? email,
        string? slug,
        CancellationToken ct)
    {
        var opts = portalOptions.Value;

        if (!string.IsNullOrWhiteSpace(host))
        {
            var normalizedHost = host.Trim().TrimEnd('.').ToLowerInvariant();
            if (opts.SupportsMode("CustomDomain"))
            {
                var byDomain = await db.Clients.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.IsActive && c.PortalCustomDomainVerified && c.PortalCustomDomain == normalizedHost, ct);
                if (byDomain is not null)
                    return byDomain;
            }

            if (opts.SupportsMode("WildcardSubdomain") && !string.IsNullOrWhiteSpace(opts.WildcardSuffix))
            {
                var suffix = opts.WildcardSuffix.Trim().ToLowerInvariant();
                if (!suffix.StartsWith('.'))
                    suffix = "." + suffix;

                if (normalizedHost.EndsWith(suffix, StringComparison.Ordinal) && normalizedHost.Length > suffix.Length)
                {
                    var hostSlug = normalizedHost[..^suffix.Length];
                    if (!string.IsNullOrWhiteSpace(hostSlug) && !hostSlug.Contains('.', StringComparison.Ordinal))
                    {
                        var byHostSlug = await db.Clients.AsNoTracking()
                            .FirstOrDefaultAsync(c => c.IsActive && c.PortalSlug == hostSlug, ct);
                        if (byHostSlug is not null)
                            return byHostSlug;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(slug))
        {
            var normalizedSlug = slug.Trim().ToLowerInvariant();
            var bySlug = await db.Clients.AsNoTracking()
                .FirstOrDefaultAsync(c => c.IsActive && c.PortalSlug == normalizedSlug, ct);
            if (bySlug is not null)
                return bySlug;
        }

        if (!string.IsNullOrWhiteSpace(email) && email.Contains('@', StringComparison.Ordinal))
        {
            var domain = email.Trim().Split('@').Last().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(domain))
            {
                var providers = await providerRepo.FindEnabledByEmailDomainAsync(domain, ct);
                foreach (var p in providers)
                {
                    var candidate = await db.Clients.AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == p.ClientId && c.IsActive, ct);
                    if (candidate is null)
                        continue;

                    var resolved = await configurationResolver.ResolveForClientAsync(candidate.Id);
                    if (resolved.ClientPortalEnabled)
                        return candidate;
                }
            }
        }

        return null;
    }

    private string? ResolveAndValidateReturnOrigin(Client client, string? requestedOrigin, string? requestHost)
    {
        var opts = portalOptions.Value;
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (NormalizeOrigin(opts.BaseUrl) is { } baseOrigin)
            allowed.Add(baseOrigin);

        if (opts.SupportsMode("CustomDomain")
            && client.PortalCustomDomainVerified
            && !string.IsNullOrWhiteSpace(client.PortalCustomDomain))
        {
            allowed.Add($"https://{client.PortalCustomDomain.Trim().ToLowerInvariant()}");
            if (environment.IsDevelopment())
                allowed.Add($"http://{client.PortalCustomDomain.Trim().ToLowerInvariant()}");
        }

        if (opts.SupportsMode("WildcardSubdomain")
            && !string.IsNullOrWhiteSpace(client.PortalSlug)
            && !string.IsNullOrWhiteSpace(opts.WildcardSuffix))
        {
            var suffix = opts.WildcardSuffix.Trim().ToLowerInvariant();
            if (!suffix.StartsWith('.'))
                suffix = "." + suffix;
            allowed.Add($"https://{client.PortalSlug.Trim().ToLowerInvariant()}{suffix}");
        }

        if (string.IsNullOrWhiteSpace(requestedOrigin))
            return NormalizeOrigin(opts.BaseUrl) ?? allowed.FirstOrDefault();

        var normalizedReq = NormalizeOrigin(requestedOrigin);
        if (normalizedReq is null)
            return null;

        return allowed.Contains(normalizedReq) ? normalizedReq : null;
    }

    private string? NormalizeOrigin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
            return null;

        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !(environment.IsDevelopment() && isHttp))
            return null;

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    private string BuildCanonicalOidcCallbackUrl()
    {
        var canonical = (portalOptions.Value.CanonicalApiBaseUrl ?? "https://localhost:5001").Trim().TrimEnd('/');
        return $"{canonical}/api/v1/portal-auth/oidc/callback";
    }

    private async Task<ClientIdentityProvider?> ResolveIdpInitiatedSamlProviderAsync(string samlResponseBase64, CancellationToken ct)
    {
        try
        {
            var bytes = Convert.FromBase64String(samlResponseBase64.Trim());
            var xml = Encoding.UTF8.GetString(bytes);
            var doc = SamlXmlSecurityValidator.ParseXmlSafely(xml);
            var root = doc.DocumentElement;
            if (root is null)
                return null;

            string? issuer = null;
            foreach (XmlNode child in root.ChildNodes)
            {
                if (child is XmlElement el && el.LocalName == "Issuer")
                {
                    issuer = el.InnerText.Trim();
                    break;
                }
                if (child is XmlElement assertionEl && assertionEl.LocalName == "Assertion")
                {
                    foreach (XmlNode ac in assertionEl.ChildNodes)
                    {
                        if (ac is XmlElement aIssuer && aIssuer.LocalName == "Issuer")
                        {
                            issuer = aIssuer.InnerText.Trim();
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(issuer))
                return null;

            return await db.ClientIdentityProviders.AsNoTracking()
                .FirstOrDefaultAsync(p =>
                    p.ProviderType == "saml2"
                    && p.IsEnabled
                    && p.AllowIdpInitiatedSaml
                    && p.Issuer == issuer, ct);
        }
        catch
        {
            return null;
        }
    }

    private async Task<(Guid ClientId, Guid SiteId, string Hostname)?> ResolveAgentScopeAsync(Guid agentId, CancellationToken ct)
    {
        var row = await (
            from a in db.Agents.AsNoTracking()
            join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
            where a.Id == agentId && a.DeletedAt == null
            select new { s.ClientId, a.SiteId, a.Hostname })
            .FirstOrDefaultAsync(ct);

        return row is null ? null : (row.ClientId, row.SiteId, row.Hostname);
    }

    private ClientIdentityProviderConfigDto UnprotectConfig(string? encrypted)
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

    private Task StoreTransactionAsync(SsoTransactionState tx)
        => redisService.SetAsync(GetTxKey(tx.TxId), JsonSerializer.Serialize(tx, JsonOptions), TransactionTtlSeconds);

    private async Task<SsoTransactionState?> ConsumeTransactionAsync(string txId)
    {
        var lockOk = await redisService.SetIfNotExistsAsync($"portal:sso:tx-lock:{txId}", "1", TransactionTtlSeconds);
        if (!lockOk)
            return null;

        var key = GetTxKey(txId);
        var raw = await redisService.GetAsync(key);
        await redisService.DeleteAsync(key);

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            return JsonSerializer.Deserialize<SsoTransactionState>(raw, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static string GetTxKey(string txId) => $"portal:sso:tx:{txId}";

    private PortalCallbackOutcome BuildErrorRedirectOutcome(SsoTransactionState tx, string errorCode, string message)
    {
        if (string.Equals(tx.Flow, "agent", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(tx.AgentRedirectUri))
        {
            var sep = tx.AgentRedirectUri.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            var url = $"{tx.AgentRedirectUri}{sep}error={Uri.EscapeDataString(errorCode)}&error_description={Uri.EscapeDataString(message)}";
            if (!string.IsNullOrWhiteSpace(tx.AgentState))
                url += $"&state={Uri.EscapeDataString(tx.AgentState)}";

            return new PortalCallbackOutcome
            {
                Success = false,
                ErrorCode = errorCode,
                ErrorMessage = message,
                RedirectUrl = url
            };
        }

        var origin = tx.ReturnOrigin ?? NormalizeOrigin(portalOptions.Value.BaseUrl) ?? "http://localhost:5173";
        return new PortalCallbackOutcome
        {
            Success = false,
            ErrorCode = errorCode,
            ErrorMessage = message,
            RedirectUrl = $"{origin}/portal/auth/callback#error={Uri.EscapeDataString(errorCode)}&error_description={Uri.EscapeDataString(message)}"
        };
    }

    private static bool IsValidLoopbackRedirectUri(string? redirectUri)
    {
        if (string.IsNullOrWhiteSpace(redirectUri))
            return false;

        if (!Uri.TryCreate(redirectUri.Trim(), UriKind.Absolute, out var uri))
            return false;

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal)
            && uri.Port is >= 1 and <= 65535
            && string.Equals(uri.AbsolutePath, "/callback", StringComparison.Ordinal);
    }

    private static bool VerifyPkceS256(string verifier, string expectedChallenge)
    {
        if (string.IsNullOrWhiteSpace(verifier) || string.IsNullOrWhiteSpace(expectedChallenge))
            return false;

        var computed = ComputeS256CodeChallenge(verifier);
        var a = Encoding.ASCII.GetBytes(computed);
        var b = Encoding.ASCII.GetBytes(expectedChallenge);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string ComputeS256CodeChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    private static string GenerateRandomBase64Url(int numBytes)
    {
        var bytes = new byte[numBytes];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool IsValidDomainUserSid(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid) || !WindowsSidRegex().IsMatch(sid))
            return false;

        // Rejeita well-known system/built-in/capability SIDs
        if (sid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20" or "S-1-5-113" or "S-1-5-114"
            || sid.StartsWith("S-1-5-32-", StringComparison.Ordinal)
            || sid.StartsWith("S-1-1-", StringComparison.Ordinal)
            || sid.StartsWith("S-1-2-", StringComparison.Ordinal)
            || sid.StartsWith("S-1-5-80-", StringComparison.Ordinal)
            || sid.StartsWith("S-1-5-90-", StringComparison.Ordinal))
        {
            return false;
        }

        // SIDs de usuário de domínio AD seguem S-1-5-21-<d1>-<d2>-<d3>-<rid>
        return sid.StartsWith("S-1-5-21-", StringComparison.Ordinal);
    }

    private static bool IsLocalOrWorkgroupDomain(string domain, string? agentHostname)
    {
        var d = domain.Trim();
        if (string.Equals(d, "WORKGROUP", StringComparison.OrdinalIgnoreCase)
            || string.Equals(d, "NT AUTHORITY", StringComparison.OrdinalIgnoreCase)
            || string.Equals(d, "BUILTIN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(d, ".", StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(agentHostname)
            && string.Equals(d, agentHostname.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string? ExtractAdDomain(string? domain, string? upn)
    {
        if (!string.IsNullOrWhiteSpace(domain))
            return domain.Trim();

        if (!string.IsNullOrWhiteSpace(upn))
        {
            var trimmed = upn.Trim();
            var atIdx = trimmed.IndexOf('@');
            if (atIdx > 0 && atIdx < trimmed.Length - 1)
                return trimmed[(atIdx + 1)..];

            var slashIdx = trimmed.IndexOf('\\');
            if (slashIdx > 0)
                return trimmed[..slashIdx];
        }

        return null;
    }

    private static string ResolveAdUserEmail(string? upn, string domain, string sid)
    {
        if (!string.IsNullOrWhiteSpace(upn) && upn.Contains('@', StringComparison.Ordinal))
            return upn.Trim();

        if (!string.IsNullOrWhiteSpace(upn) && upn.Contains('\\', StringComparison.Ordinal))
        {
            var sam = upn.Split('\\').Last().Trim();
            if (!string.IsNullOrWhiteSpace(sam))
                return $"{sam}@{domain.ToLowerInvariant()}";
        }

        return $"{sid.ToLowerInvariant()}@{domain.ToLowerInvariant()}";
    }

    private static List<string> ParseStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ExtractUpnDomainSuffix(string upn)
    {
        var trimmed = upn.Trim();
        var atIdx = trimmed.IndexOf('@');
        if (atIdx <= 0 || atIdx >= trimmed.Length - 1)
            return null;

        // Rejeita múltiplos '@' no UPN
        if (trimmed.IndexOf('@', atIdx + 1) >= 0)
            return null;

        return trimmed[(atIdx + 1)..].Trim();
    }

    private static string BuildSamlAutoPostHtml(string ssoUrl, string samlRequest, string relayState, string? cspNonce = null)
    {
        var encUrl = WebUtility.HtmlEncode(ssoUrl);
        var encReq = WebUtility.HtmlEncode(samlRequest);
        var encRelay = WebUtility.HtmlEncode(relayState);
        var nonceAttr = string.IsNullOrWhiteSpace(cspNonce)
            ? string.Empty
            : $" nonce=\"{WebUtility.HtmlEncode(cspNonce)}\"";
        return $"<!DOCTYPE html><html><body><form method=\"POST\" action=\"{encUrl}\"><input type=\"hidden\" name=\"SAMLRequest\" value=\"{encReq}\" /><input type=\"hidden\" name=\"RelayState\" value=\"{encRelay}\" /><noscript><button type=\"submit\">Continuar</button></noscript></form><script{nonceAttr}>document.forms[0].submit();</script></body></html>";
    }

    private async Task RecordAuditAsync(
        Guid? clientId,
        Guid? clientUserId,
        string eventType,
        bool success,
        string targetType,
        Guid? targetId,
        string? detail,
        string? failureReason,
        string? ipAddress,
        string? userAgent)
    {
        try
        {
            await auditLogRepo.AddAsync(new AuthAuditLog
            {
                Id = IdGenerator.NewId(),
                UserId = null, // NUNCA gravar ClientUserId em UserId (FK users(id))
                ClientUserId = clientUserId,
                ClientId = clientId,
                ActorLogin = clientUserId?.ToString() ?? "portal-anonymous",
                TargetType = targetType,
                TargetId = targetId,
                EventType = eventType.Length <= 50 ? eventType : eventType[..50],
                Success = success,
                FailureReason = failureReason,
                IpAddress = ipAddress,
                UserAgent = userAgent,
                Detail = detail,
                OccurredAt = DateTime.UtcNow
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao gravar AuthAuditLog para evento {EventType}.", eventType);
        }
    }
}
