using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Core.Configuration;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Resolve configurações com herança hierárquica: Server → Client → Site.
/// Valores null em Client/Site são preenchidos pelo nível superior.
/// Usa Redis com TTL curto para performance no hot path dos agents.
/// </summary>
public class ConfigurationResolver : IConfigurationResolver, IEmailSettingsResolver
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string ResolvedSiteCachePrefix = "config:resolved:site:";

    private readonly IServerConfigurationRepository _serverRepo;
    private readonly IClientConfigurationRepository _clientRepo;
    private readonly ISiteConfigurationRepository _siteRepo;
    private readonly ISiteRepository _siteRepository;
    private readonly IRedisService _redisService;
    private readonly ISecretProtector _secretProtector;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    public ConfigurationResolver(
        IServerConfigurationRepository serverRepo,
        IClientConfigurationRepository clientRepo,
        ISiteConfigurationRepository siteRepo,
        ISiteRepository siteRepository,
        IRedisService redisService,
        ISecretProtector secretProtector)
    {
        _serverRepo = serverRepo;
        _clientRepo = clientRepo;
        _siteRepo = siteRepo;
        _siteRepository = siteRepository;
        _redisService = redisService;
        _secretProtector = secretProtector;
    }

    public async Task<ServerConfiguration> GetServerAsync()
        => await _serverRepo.GetOrCreateDefaultAsync();

    public async Task<ClientConfiguration?> GetClientAsync(Guid clientId)
        => await _clientRepo.GetByClientIdAsync(clientId);

    public async Task<SiteConfiguration?> GetSiteAsync(Guid siteId)
        => await _siteRepo.GetBySiteIdAsync(siteId);

    public async Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null)
    {
        var server = await GetServerAsync();
        var serverProp = typeof(ServerConfiguration).GetProperty(key,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
        var serverValue = serverProp?.GetValue(server);

        if (level.Equals("Server", StringComparison.OrdinalIgnoreCase) || targetId is null)
            return serverValue is T sv ? sv : default;

        if (level.Equals("Client", StringComparison.OrdinalIgnoreCase))
        {
            var client = await _clientRepo.GetByClientIdAsync(targetId.Value);
            if (client is not null)
            {
                var clientProp = typeof(ClientConfiguration).GetProperty(key,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
                var clientValue = clientProp?.GetValue(client);
                if (clientValue is not null) return clientValue is T cv ? cv : default;
            }
            return serverValue is T sv2 ? sv2 : default;
        }

        if (level.Equals("Site", StringComparison.OrdinalIgnoreCase))
        {
            var siteConfig = await _siteRepo.GetBySiteIdAsync(targetId.Value);
            var siteEntity = await _siteRepository.GetByIdAsync(targetId.Value);
            var clientId = siteConfig?.ClientId ?? siteEntity?.ClientId;

            if (siteConfig is not null)
            {
                var siteProp = typeof(SiteConfiguration).GetProperty(key,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
                var siteValue = siteProp?.GetValue(siteConfig);
                if (siteValue is not null) return siteValue is T sv3 ? sv3 : default;
            }

            if (clientId.HasValue)
            {
                var client = await _clientRepo.GetByClientIdAsync(clientId.Value);
                if (client is not null)
                {
                    var clientProp = typeof(ClientConfiguration).GetProperty(key,
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
                    var clientValue = clientProp?.GetValue(client);
                    if (clientValue is not null) return clientValue is T cv2 ? cv2 : default;
                }
            }
            return serverValue is T sv4 ? sv4 : default;
        }

        return default;
    }

    public async Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class
    {
        var server = await GetServerAsync();
        var normalizedType = objectType.ToLowerInvariant();
        if (normalizedType is "branding" or "brandingsettings" && typeof(T) == typeof(BrandingSettings))
            return (T)(object)BrandingSettingsValidator.DeserializeNormalized(server.BrandingSettingsJson);

        var json = normalizedType switch
        {
            "branding" or "brandingsettings" => server.BrandingSettingsJson,
            "ai" or "aiintegration" or "aiintegrationsettings" => server.AIIntegrationSettingsJson,
            "agentupdate" or "agentupdatepolicy" => server.AgentUpdatePolicyJson,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(json)) return Activator.CreateInstance<T>();
        try
        {
            var value = JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web);
            if (value is AIIntegrationSettings ai)
            {
                ai.ApiKey = _secretProtector.UnprotectOrSelf(ai.ApiKey);
                ai.EmbeddingApiKey = _secretProtector.UnprotectOrSelf(ai.EmbeddingApiKey);
            }

            return value;
        }
        catch { return Activator.CreateInstance<T>(); }
    }

    public async Task<BrandingSettings> GetBrandingSettingsAsync()
    {
        var server = await GetServerAsync();
        return BrandingSettingsValidator.DeserializeNormalized(server.BrandingSettingsJson);
    }

    public async Task<AIIntegrationSettings> GetAISettingsAsync()
    {
        var server = await GetServerAsync();
        var settings = DeserializeOrDefault<AIIntegrationSettings>(server.AIIntegrationSettingsJson);
        settings.ApiKey = _secretProtector.UnprotectOrSelf(settings.ApiKey);
        settings.EmbeddingApiKey = _secretProtector.UnprotectOrSelf(settings.EmbeddingApiKey);
        return settings;
    }

    /// <summary>
    /// Resolve configuração completa para um site/agent, sem nenhum null.
    /// Cacheada por 5 minutos para performance no hot path.
    /// </summary>
    public async Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId)
    {
        var cacheKey = GetResolvedSiteCacheKey(siteId);
        var cached = await TryGetCachedResolvedConfigurationAsync(cacheKey);
        if (cached is not null)
            return cached;

        var server = await _serverRepo.GetOrCreateDefaultAsync();
        var siteEntity = await _siteRepository.GetByIdAsync(siteId)
            ?? throw new InvalidOperationException($"Site '{siteId}' not found.");

        var site = await _siteRepo.GetBySiteIdAsync(siteId);
        var client = await _clientRepo.GetByClientIdAsync(siteEntity.ClientId);
        var resolved = BuildResolved(server, client, site, siteEntity.ClientId, siteId);

        var payload = JsonSerializer.Serialize(resolved, JsonOptions);
        await _redisService.SetAsync(cacheKey, payload, (int)CacheTtl.TotalSeconds);
        return resolved;
    }

    /// <summary>
    /// Resolve a configuração efetiva para um cliente (server → client), sem nível de site.
    /// </summary>
    public async Task<ResolvedConfiguration> ResolveForClientAsync(Guid clientId)
    {
        var server = await _serverRepo.GetOrCreateDefaultAsync();
        var client = await _clientRepo.GetByClientIdAsync(clientId);
        return BuildResolved(server, client, null, clientId, null);
    }

    /// <summary>
    /// Resolve apenas o escopo global (servidor). Usado, por exemplo, pelo gate
    /// de chamadas para validar a política antes de existir cliente/site.
    /// </summary>
    public async Task<ResolvedConfiguration> ResolveForServerAsync()
    {
        var server = await _serverRepo.GetOrCreateDefaultAsync();
        return BuildResolved(server, null, null, null, null);
    }

    private ResolvedConfiguration BuildResolved(
        ServerConfiguration server,
        ClientConfiguration? client,
        SiteConfiguration? site,
        Guid? clientId,
        Guid? siteId)
    {
        var globalLocks = GetBlockedFields(server.LockedFieldsJson);
        var clientLocks = GetBlockedFields(client?.LockedFieldsJson);
        var siteLocks = GetBlockedFields(site?.LockedFieldsJson);

        var blocked = new HashSet<string>(globalLocks, StringComparer.OrdinalIgnoreCase);
        blocked.UnionWith(clientLocks);
        blocked.UnionWith(siteLocks);

        var recovery = ResolveValue("RecoveryEnabled", blocked, site?.RecoveryEnabled, client?.RecoveryEnabled, server.RecoveryEnabled);
        var discovery = ResolveValue("DiscoveryEnabled", blocked, site?.DiscoveryEnabled, client?.DiscoveryEnabled, server.DiscoveryEnabled);
        var p2p = ResolveValue("P2PFilesEnabled", blocked, site?.P2PFilesEnabled, client?.P2PFilesEnabled, server.P2PFilesEnabled);
        var tpmRecovery = ResolveValue("TpmRecoveryEnabled", blocked, site?.TpmRecoveryEnabled, client?.TpmRecoveryEnabled, server.TpmRecoveryEnabled);
        var cloudBootstrap = ResolveValue("CloudBootstrapEnabled", blocked, (bool?)null, client?.CloudBootstrapEnabled, server.CloudBootstrapEnabled);
        var support = ResolveValue("SupportEnabled", blocked, site?.SupportEnabled, client?.SupportEnabled, server.SupportEnabled);
        // Ativação herdável das chamadas de voz/vídeo. O escopo filho pode
        // ativar mesmo com o global desligado e desativar com o global ligado;
        // null/ausente herda. A contenção emergencial é global e vence tudo.
        var supportCallsEnabled = ResolveValue("SupportCallsEnabled", blocked, site?.SupportCallsEnabled, client?.SupportCallsEnabled, server.SupportCallsEnabled);
        var supportCallsEmergencyDisabled = server.SupportCallsEmergencyDisabled;
        var supportCallsAvailable = supportCallsEnabled.Value && !supportCallsEmergencyDisabled;
        var chatAi = ResolveValue("ChatAIEnabled", blocked, site?.ChatAIEnabled, client?.ChatAIEnabled, server.ChatAIEnabled);
        var knowledge = ResolveValue("KnowledgeBaseEnabled", blocked, site?.KnowledgeBaseEnabled, client?.KnowledgeBaseEnabled, server.KnowledgeBaseEnabled);
        var updatesTab = ResolveValue("UpdatesTabEnabled", blocked, site?.UpdatesTabEnabled, client?.UpdatesTabEnabled, server.UpdatesTabEnabled);
        var filesTab = ResolveValue("FilesTabEnabled", blocked, site?.FilesTabEnabled, client?.FilesTabEnabled, server.FilesTabEnabled);
        var maintenanceBannerEnabled = ResolveValue("MaintenanceBannerEnabled", blocked, site?.MaintenanceBannerEnabled, client?.MaintenanceBannerEnabled, server.MaintenanceBannerEnabled);
        var maintenanceBannerMessage = ResolveStringValue("MaintenanceBannerMessage", blocked, site?.MaintenanceBannerMessage, client?.MaintenanceBannerMessage, server.MaintenanceBannerMessage ?? string.Empty);
        var zeroTouch = ResolveValue("ZeroTouchEnabled", blocked, site?.ZeroTouchEnabled, client?.ZeroTouchEnabled, server.ZeroTouchEnabled);
        var knowledgeEmbedding = ResolveValue("KnowledgeEmbeddingEnabled", blocked, site?.KnowledgeEmbeddingEnabled, client?.KnowledgeEmbeddingEnabled, server.KnowledgeEmbeddingEnabled);

        // Kill switches de feature (CFG-A) — herdáveis servidor → cliente → site.
        var departmentAuthShadow = ResolveValue("DepartmentAuthShadowMode", blocked, site?.DepartmentAuthShadowMode, client?.DepartmentAuthShadowMode, server.DepartmentAuthShadowMode);
        var push = ResolveValue("PushEnabled", blocked, site?.PushEnabled, client?.PushEnabled, server.PushEnabled);
        var wingetCatalog = ResolveValue("WingetCatalogEnabled", blocked, site?.WingetCatalogEnabled, client?.WingetCatalogEnabled, server.WingetCatalogEnabled);
        var remoteAccess = ResolveValue("RemoteAccessEnabled", blocked, site?.RemoteAccessEnabled, client?.RemoteAccessEnabled, server.RemoteAccessEnabled);
        var remoteAccessRecording = ResolveValue("RemoteAccessRecordingEnabled", blocked, site?.RemoteAccessRecordingEnabled, client?.RemoteAccessRecordingEnabled, server.RemoteAccessRecordingEnabled);
        var remoteAccessRecordingAutoDelete = ResolveValue("RemoteAccessRecordingAutoDeleteExpired", blocked, site?.RemoteAccessRecordingAutoDeleteExpired, client?.RemoteAccessRecordingAutoDeleteExpired, server.RemoteAccessRecordingAutoDeleteExpired);
        var automaticLogging = ResolveValue("AutomaticLoggingEnabled", blocked, site?.AutomaticLoggingEnabled, client?.AutomaticLoggingEnabled, server.AutomaticLoggingEnabled);
        // Teto global de chamadas de tools MCP (servidor → cliente → site),
        // sanitizado pelo McpToolRateLimitCatalog: 1..600 = limite explícito do
        // operador; 0/ausente/inválido = SEM LIMITE (default desde 2026-11-28).
        // É um PISO sobre o limite por tool das políticas — quando não há teto
        // configurado, vale integralmente o limite da própria tool.
        var mcpToolCalls = ResolveValue("McpToolCallsPerMinute", blocked, site?.McpToolCallsPerMinute, client?.McpToolCallsPerMinute, server.McpToolCallsPerMinute);

        // Kill switches do SERVIDOR INTEIRO (CFG-A): sem override por cliente/site
        // (pipeline de telemetria do processo, schema do banco e contrato global do
        // dashboard). Passam por ResolveValue com site/client nulos para que o
        // bloqueio (lockedFieldsJson) continue sendo reportado em Inheritance.
        var openTelemetry = ResolveValue("OpenTelemetryEnabled", blocked, (bool?)null, (bool?)null, server.OpenTelemetryEnabled);
        var migrationsRunOnStartup = ResolveValue("MigrationsRunOnStartup", blocked, (bool?)null, (bool?)null, server.MigrationsRunOnStartup);
        var realtimeContractModeRaw = ResolveStringValue("RealtimeContractMode", blocked, null, null, server.RealtimeContractMode);
        var realtimeContractMode = (RealtimeContractModes.Normalize(realtimeContractModeRaw.Value), realtimeContractModeRaw.Source);
        var homeTab = ResolveStringValue("AgentHomeTab", blocked, site?.AgentHomeTab, client?.AgentHomeTab, server.AgentHomeTab);
        var assetQrPublicMode = ResolveStringValue("AssetQrPublicMode", blocked, null, client?.AssetQrPublicMode, server.AssetQrPublicMode);
        var appStore = ResolveValue("AppStorePolicy", blocked, site?.AppStorePolicy, client?.AppStorePolicy, server.AppStorePolicy);
        var inventory = ResolveValue("InventoryIntervalHours", blocked, site?.InventoryIntervalHours, client?.InventoryIntervalHours, server.InventoryIntervalHours);
        var heartbeat = ResolveValue("AgentHeartbeatIntervalSeconds", blocked, (int?)null, client?.AgentHeartbeatIntervalSeconds, server.AgentHeartbeatIntervalSeconds);
        var onlineGrace = ResolveValue("AgentOnlineGraceSeconds", blocked, site?.AgentOnlineGraceSeconds, client?.AgentOnlineGraceSeconds, server.AgentOnlineGraceSeconds);

        var consentMode = ResolveValue("RemoteConsentMode", blocked, site?.RemoteConsentMode, client?.RemoteConsentMode, server.RemoteConsentMode);
        var consentTimeout = ResolveValue("RemoteConsentTimeoutSeconds", blocked, site?.RemoteConsentTimeoutSeconds, client?.RemoteConsentTimeoutSeconds, server.RemoteConsentTimeoutSeconds);
        var consentAction = ResolveValue("RemoteConsentTimeoutAction", blocked, site?.RemoteConsentTimeoutAction, client?.RemoteConsentTimeoutAction, server.RemoteConsentTimeoutAction);
        var consentBanner = ResolveValue("RemoteConsentShowBanner", blocked, site?.RemoteConsentShowBanner, client?.RemoteConsentShowBanner, server.RemoteConsentShowBanner);
        var consentMessage = ResolveStringValue("RemoteConsentMessage", blocked, site?.RemoteConsentMessage, client?.RemoteConsentMessage, server.RemoteConsentMessage);
        var consentBannerText = ResolveStringValue("RemoteConsentBannerText", blocked, site?.RemoteConsentBannerText, client?.RemoteConsentBannerText, server.RemoteConsentBannerText);

        var clientPortalEnabled = ResolveValue("ClientPortalEnabled", blocked, site?.ClientPortalEnabled, client?.ClientPortalEnabled, false);
        var agentUserAuthModeRaw = ResolveStringValue("AgentUserAuthMode", blocked, site?.AgentUserAuthMode, client?.AgentUserAuthMode, "optional");
        var agentUserAuthMode = NormalizeAgentUserAuthMode(agentUserAuthModeRaw.Value);
        var adAgentAssertionEnabled = ResolveValue("AdAgentAssertionEnabled", blocked, site?.AdAgentAssertionEnabled, client?.AdAgentAssertionEnabled, false);
        var adAllowedDomainsRaw = ResolveStringValue("AdAllowedDomains", blocked, site?.AdAllowedDomains, client?.AdAllowedDomains, "[]");
        var adAllowedDomains = ParseAdAllowedDomains(adAllowedDomainsRaw.Value);
        var requireStrongSsoForApprovals = ResolveValue("RequireStrongSsoForApprovals", blocked, site?.RequireStrongSsoForApprovals, client?.RequireStrongSsoForApprovals, true);
        var agentSilentSsoEnabled = ResolveValue("AgentSilentSsoEnabled", blocked, site?.AgentSilentSsoEnabled, client?.AgentSilentSsoEnabled, true);

        // Allowlist de proxy/túnel do acesso remoto (servidor → cliente → site).
        // O escopo mais específico que DEFINIR o campo substitui o de cima por
        // inteiro; ausente em todos cai em allowlist vazia (bloqueio total), que é
        // o default de hoje no appsettings (zero surpresa no rollout).
        //
        // A flag global é resolvida separadamente e SÓ afeta o escopo servidor:
        // com ela desligada, as entradas globais ficam inertes e a política do
        // servidor é zerada, mas Cliente/Site continuam valendo.
        var proxyGlobalEntriesEnabled = ResolveValue(
            "RemoteProxyGlobalEntriesEnabled", blocked, (bool?)null, (bool?)null, server.RemoteProxyGlobalEntriesEnabled);
        var proxy = ResolveRemoteProxyPolicy(
            site?.RemoteProxyPolicyJson, client?.RemoteProxyPolicyJson, server.RemoteProxyPolicyJson,
            proxyGlobalEntriesEnabled.Value);
        var proxySource = ResolveObjectSource("RemoteProxyPolicyJson", blocked, site?.RemoteProxyPolicyJson, client?.RemoteProxyPolicyJson);

        // WebRTC do acesso remoto (servidor → cliente → site). Kill switch
        // resolvido SEPARADAMENTE do blob: desligar o WebRTC num site não apaga
        // a configuração de STUN/TURN que ele já tinha, e o booleano reusa o
        // formato de RemoteAccessEnabled (a UI de locks/herança já o exibe).
        // Efetivo = os DOIS ligados (blob.Enabled && flag) — fail-closed duplo.
        var webRtcEnabledFlag = ResolveValue(
            "RemoteAccessWebRtcEnabled", blocked, site?.RemoteAccessWebRtcEnabled, client?.RemoteAccessWebRtcEnabled, server.RemoteAccessWebRtcEnabled);
        var webRtcPolicy = ResolveWebRtcPolicy(
            site?.RemoteAccessWebRtcPolicyJson, client?.RemoteAccessWebRtcPolicyJson, server.RemoteAccessWebRtcPolicyJson, blocked);
        var webRtcSource = ResolveObjectSource("RemoteAccessWebRtcPolicyJson", blocked, site?.RemoteAccessWebRtcPolicyJson, client?.RemoteAccessWebRtcPolicyJson);
        var webRtcEffective = webRtcPolicy.Enabled && webRtcEnabledFlag.Value;

        var agentUpdate = ResolveAgentUpdate(site?.AgentUpdatePolicyJson, client?.AgentUpdatePolicyJson, server.AgentUpdatePolicyJson);
        var agentUpdateSource = ResolveObjectSource("AgentUpdatePolicyJson", blocked, site?.AgentUpdatePolicyJson, client?.AgentUpdatePolicyJson);

        var ai = ResolveAI(site?.AIIntegrationSettingsJson, client?.AIIntegrationSettingsJson, server.AIIntegrationSettingsJson);
        var aiSource = ResolveObjectSource("AIIntegrationSettingsJson", blocked, site?.AIIntegrationSettingsJson, client?.AIIntegrationSettingsJson);

        // FONTE UNICA dos kill switches de IA (incidente 28/11/2026): "Chat IA" e
        // "Base de Conhecimento" tem DUAS representacoes — as colunas resolvidas por
        // escopo (server -> client -> site), que e o que o console mostra em
        // "Funcionalidades do Sistema", e os campos de mesmo nome dentro do JSON de
        // integracao de IA. As telas nunca as sincronizavam: o card aparecia LIGADO
        // (coluna true) e a API respondia 400 "Chat IA esta desabilitado para este
        // escopo" (JSON false). O valor da coluna e a verdade; o JSON carrega apenas a
        // configuracao de provedor/modelos.
        ai.ChatAIEnabled = chatAi.Value;
        ai.KnowledgeBaseEnabled = knowledge.Value;

        // Processamentos em segundo plano: Global -> Cliente (site NÃO participa por
        // decisão de produto). O campo pode ser bloqueado como qualquer outro.
        var backgroundProcessing = ResolveBackgroundProcessing(
            client?.BackgroundProcessingSettingsJson, server.BackgroundProcessingSettingsJson);
        var backgroundSource = ResolveObjectSource(
            "BackgroundProcessingSettingsJson", blocked, null, client?.BackgroundProcessingSettingsJson);

        // Envio de e-mail (servidor → cliente → site). Duas peças SEPARADAS, de
        // propósito:
        //   1) o BLOB (EmailSettingsJson) é mesclado CAMPO A CAMPO — um site que
        //      só quer trocar a porta não precisa redeclarar host/usuário/from;
        //   2) os escalares herdáveis (kill switch, test-mode, rate limit,
        //      allow-insecure, from padrão) seguem a herança dura do produto
        //      (site ?? cliente ?? servidor), como qualquer outro booleano.
        //
        // O kill switch é resolvido à parte do blob porque são fontes diferentes:
        // desligar o e-mail num site não deve apagar a configuração de SMTP que ele
        // já tinha (a UI de locks/herança já exibe os dois).
        var emailBlob = ResolveEmailBlob(
            site?.EmailSettingsJson, client?.EmailSettingsJson, server.EmailSettingsJson);
        var emailBlobSource = ResolveObjectSource("EmailSettingsJson", blocked, site?.EmailSettingsJson, client?.EmailSettingsJson);
        var emailEnabledFlag = ResolveValue(
            "EmailEnabled", blocked, site?.EmailEnabled, client?.EmailEnabled, server.EmailEnabled);
        var emailTestMode = ResolveValue(
            "EmailTestModeEnabled", blocked, site?.EmailTestModeEnabled, client?.EmailTestModeEnabled, server.EmailTestModeEnabled);
        var emailTestRecipients = ResolveStringValue(
            "EmailTestRecipients", blocked, site?.EmailTestRecipients, client?.EmailTestRecipients, server.EmailTestRecipients);
        var emailDefaultFrom = ResolveStringValue(
            "EmailDefaultFromAddress", blocked, site?.EmailDefaultFromAddress, client?.EmailDefaultFromAddress, server.EmailDefaultFromAddress);
        var emailRateLimit = ResolveValue(
            "EmailRateLimitPerMinute", blocked,
            site?.EmailRateLimitPerMinute, client?.EmailRateLimitPerMinute, server.EmailRateLimitPerMinute);
        var emailAllowInsecure = ResolveValue(
            "EmailAllowInsecureTransport", blocked,
            site?.EmailAllowInsecureTransport, client?.EmailAllowInsecureTransport, server.EmailAllowInsecureTransport);

        // Segredos: cada nível tem os seus; o mais específico que TIVER valor vence
        // (não é merge campo a campo — a credencial é uma unidade, como no WebRTC).
        var emailSecrets = ResolveEmailSecrets(site, client, server);

        // FromAddress padrão do escopo entra como fallback SÓ quando o blob não
        // define um: é o "from" que o operador preencheu no campo simples da tela.
        var email = emailBlob with
        {
            // A COLUNA herdável (EmailEnabled) é a fonte de verdade do kill switch.
            // O "enabled" dentro do JSONB é detalhe do blob e NÃO entra em AND com
            // ela: quem liga/desliga na tela mexe na coluna, e AND-ar com um blob
            // que nunca declarou "enabled" deixaria o envio eternamente desligado —
            // o operador ligaria, salvaria e nada mudaria. Mesmo padrão já adotado
            // para ChatAIEnabled/KnowledgeBaseEnabled vs. o JSON de IA (incidente
            // 28/11/2026): a coluna é a verdade, o JSON carrega o resto.
            Enabled = emailEnabledFlag.Value,
            AllowInsecureTransport = emailAllowInsecure.Value || emailBlob.AllowInsecureTransport,
            Username = string.IsNullOrWhiteSpace(emailSecrets.Username) ? emailBlob.Username : emailSecrets.Username,
            Password = emailSecrets.Password ?? emailBlob.Password,
            ApiToken = emailSecrets.ApiToken ?? emailBlob.ApiToken,
            FromAddress = string.IsNullOrWhiteSpace(emailBlob.FromAddress) && !string.IsNullOrWhiteSpace(emailDefaultFrom.Value)
                ? emailDefaultFrom.Value.ToLowerInvariant()
                : emailBlob.FromAddress,
        };
        // O BLOB guardado não traz segredo (contrato: coluna própria, cifrada) —
        // se trouxer, é lixo de import legado e o valor da coluna é a verdade.
        var emailSource = emailEnabledFlag.Source != ConfigurationPriorityType.Global || emailBlobSource != ConfigurationPriorityType.Global
            ? (emailEnabledFlag.Source == ConfigurationPriorityType.Block ? ConfigurationPriorityType.Block : emailBlobSource)
            : ConfigurationPriorityType.Global;

        var resolved = new ResolvedConfiguration
        {
            SiteId = siteId,
            ClientId = clientId,
            RecoveryEnabled = recovery.Value,
            DiscoveryEnabled = discovery.Value,
            P2PFilesEnabled = p2p.Value,
            TpmRecoveryEnabled = tpmRecovery.Value,
            CloudBootstrapEnabled = cloudBootstrap.Value,
            SupportEnabled = support.Value,
            SupportCallsEnabled = supportCallsEnabled.Value,
            SupportCallsEmergencyDisabled = supportCallsEmergencyDisabled,
            SupportCallsAvailable = supportCallsAvailable,
            ChatAIEnabled = chatAi.Value,
            KnowledgeBaseEnabled = knowledge.Value,
            UpdatesTabEnabled = updatesTab.Value,
            FilesTabEnabled = filesTab.Value,
            MaintenanceBannerEnabled = maintenanceBannerEnabled.Value,
            MaintenanceBannerMessage = maintenanceBannerMessage.Value,
            ZeroTouchEnabled = zeroTouch.Value,
            KnowledgeEmbeddingEnabled = knowledgeEmbedding.Value,
            DepartmentAuthShadowMode = departmentAuthShadow.Value,
            PushEnabled = push.Value,
            WingetCatalogEnabled = wingetCatalog.Value,
            RemoteAccessEnabled = remoteAccess.Value,
            RemoteAccessRecordingEnabled = remoteAccessRecording.Value,
            RemoteAccessRecordingAutoDeleteExpired = remoteAccessRecordingAutoDelete.Value,
            RemoteProxy = proxy,
            RemoteProxyGlobalEntriesEnabled = proxyGlobalEntriesEnabled.Value,
            RemoteAccessWebRtc = webRtcPolicy,
            RemoteAccessWebRtcEnabled = webRtcEffective,
            AutomaticLoggingEnabled = automaticLogging.Value,
            McpToolCallsPerMinute = ResolveMcpToolCallsPerMinute(site?.McpToolCallsPerMinute, client?.McpToolCallsPerMinute, server.McpToolCallsPerMinute),
            OpenTelemetryEnabled = openTelemetry.Value,
            MigrationsRunOnStartup = migrationsRunOnStartup.Value,
            RealtimeContractMode = realtimeContractMode.Item1,
            AgentHomeTab = AgentHomeTabCatalog.Normalize(homeTab.Value),
            AssetQrPublicMode = AssetQrPublicModes.ResolveEffective(assetQrPublicMode.Value, server.AssetQrPublicMode),
            AppStorePolicy = appStore.Value,
            InventoryIntervalHours = inventory.Value,
            AgentHeartbeatIntervalSeconds = heartbeat.Value,
            AgentOnlineGraceSeconds = onlineGrace.Value,
            RemoteConsentMode = consentMode.Value,
            RemoteConsentTimeoutSeconds = consentTimeout.Value,
            RemoteConsentTimeoutAction = consentAction.Value,
            RemoteConsentShowBanner = consentBanner.Value,
            RemoteConsentMessage = consentMessage.Value,
            RemoteConsentBannerText = consentBannerText.Value,
            ClientPortalEnabled = clientPortalEnabled.Value,
            AgentUserAuthMode = agentUserAuthMode,
            AdAgentAssertionEnabled = adAgentAssertionEnabled.Value,
            AdAllowedDomains = adAllowedDomains,
            RequireStrongSsoForApprovals = requireStrongSsoForApprovals.Value,
            AgentSilentSsoEnabled = agentSilentSsoEnabled.Value,
            AgentUpdate = agentUpdate,
            AIIntegration = ai,
            BackgroundProcessing = backgroundProcessing,
            Email = email,
            EmailEnabled = email.Enabled,
            BlockedFields = blocked.OrderBy(x => x).ToArray(),
        };

        resolved.Inheritance["RecoveryEnabled"] = (int)recovery.Source;
        resolved.Inheritance["DiscoveryEnabled"] = (int)discovery.Source;
        resolved.Inheritance["P2PFilesEnabled"] = (int)p2p.Source;
        resolved.Inheritance["TpmRecoveryEnabled"] = (int)tpmRecovery.Source;
        resolved.Inheritance["CloudBootstrapEnabled"] = (int)cloudBootstrap.Source;
        resolved.Inheritance["SupportEnabled"] = (int)support.Source;
        resolved.Inheritance["SupportCallsEnabled"] = (int)supportCallsEnabled.Source;
        resolved.Inheritance["SupportCallsEmergencyDisabled"] = (int)ConfigurationPriorityType.Global;
        resolved.Inheritance["ChatAIEnabled"] = (int)chatAi.Source;
        resolved.Inheritance["KnowledgeBaseEnabled"] = (int)knowledge.Source;
        resolved.Inheritance["UpdatesTabEnabled"] = (int)updatesTab.Source;
        resolved.Inheritance["FilesTabEnabled"] = (int)filesTab.Source;
        resolved.Inheritance["MaintenanceBannerEnabled"] = (int)maintenanceBannerEnabled.Source;
        resolved.Inheritance["MaintenanceBannerMessage"] = (int)maintenanceBannerMessage.Source;
        resolved.Inheritance["ZeroTouchEnabled"] = (int)zeroTouch.Source;
        resolved.Inheritance["KnowledgeEmbeddingEnabled"] = (int)knowledgeEmbedding.Source;
        resolved.Inheritance["DepartmentAuthShadowMode"] = (int)departmentAuthShadow.Source;
        resolved.Inheritance["PushEnabled"] = (int)push.Source;
        resolved.Inheritance["WingetCatalogEnabled"] = (int)wingetCatalog.Source;
        resolved.Inheritance["RemoteAccessEnabled"] = (int)remoteAccess.Source;
        resolved.Inheritance["RemoteAccessRecordingEnabled"] = (int)remoteAccessRecording.Source;
        resolved.Inheritance["RemoteAccessRecordingAutoDeleteExpired"] = (int)remoteAccessRecordingAutoDelete.Source;
        resolved.Inheritance["RemoteProxyPolicyJson"] = (int)proxySource;
        resolved.Inheritance["RemoteProxyGlobalEntriesEnabled"] = (int)proxyGlobalEntriesEnabled.Source;
        resolved.Inheritance["RemoteAccessWebRtcPolicyJson"] = (int)webRtcSource;
        resolved.Inheritance["RemoteAccessWebRtcEnabled"] = (int)webRtcEnabledFlag.Source;
        resolved.Inheritance["AutomaticLoggingEnabled"] = (int)automaticLogging.Source;
        resolved.Inheritance["McpToolCallsPerMinute"] = (int)mcpToolCalls.Source;
        resolved.Inheritance["OpenTelemetryEnabled"] = (int)openTelemetry.Source;
        resolved.Inheritance["MigrationsRunOnStartup"] = (int)migrationsRunOnStartup.Source;
        resolved.Inheritance["RealtimeContractMode"] = (int)realtimeContractMode.Item2;
        resolved.Inheritance["AgentHomeTab"] = (int)homeTab.Source;
        resolved.Inheritance["AssetQrPublicMode"] = (int)assetQrPublicMode.Source;
        resolved.Inheritance["AppStorePolicy"] = (int)appStore.Source;
        resolved.Inheritance["InventoryIntervalHours"] = (int)inventory.Source;
        resolved.Inheritance["AgentHeartbeatIntervalSeconds"] = (int)heartbeat.Source;
        resolved.Inheritance["AgentOnlineGraceSeconds"] = (int)onlineGrace.Source;
        resolved.Inheritance["RemoteConsentMode"] = (int)consentMode.Source;
        resolved.Inheritance["RemoteConsentTimeoutSeconds"] = (int)consentTimeout.Source;
        resolved.Inheritance["RemoteConsentTimeoutAction"] = (int)consentAction.Source;
        resolved.Inheritance["RemoteConsentShowBanner"] = (int)consentBanner.Source;
        resolved.Inheritance["RemoteConsentMessage"] = (int)consentMessage.Source;
        resolved.Inheritance["RemoteConsentBannerText"] = (int)consentBannerText.Source;
        resolved.Inheritance["ClientPortalEnabled"] = (int)clientPortalEnabled.Source;
        resolved.Inheritance["AgentUserAuthMode"] = (int)agentUserAuthModeRaw.Source;
        resolved.Inheritance["AdAgentAssertionEnabled"] = (int)adAgentAssertionEnabled.Source;
        resolved.Inheritance["AdAllowedDomains"] = (int)adAllowedDomainsRaw.Source;
        resolved.Inheritance["RequireStrongSsoForApprovals"] = (int)requireStrongSsoForApprovals.Source;
        resolved.Inheritance["AgentSilentSsoEnabled"] = (int)agentSilentSsoEnabled.Source;
        resolved.Inheritance["AgentUpdate"] = (int)agentUpdateSource;
        resolved.Inheritance["AIIntegration"] = (int)aiSource;
        resolved.Inheritance["BackgroundProcessing"] = (int)backgroundSource;
        // Origem do bloco de e-mail: o mais específico que DEFINIU o blob vence.
        // O kill switch tem a própria entrada logo abaixo porque é coluna
        // separada do blob — é comum um site desligar o envio sem tocar no SMTP.
        resolved.Inheritance["EmailSettings"] = (int)emailSource;
        resolved.Inheritance["EmailSettingsJson"] = (int)emailBlobSource;
        resolved.Inheritance["EmailEnabled"] = (int)emailEnabledFlag.Source;
        resolved.Inheritance["EmailTestModeEnabled"] = (int)emailTestMode.Source;
        resolved.Inheritance["EmailTestRecipients"] = (int)emailTestRecipients.Source;
        resolved.Inheritance["EmailDefaultFromAddress"] = (int)emailDefaultFrom.Source;
        resolved.Inheritance["EmailRateLimitPerMinute"] = (int)emailRateLimit.Source;
        resolved.Inheritance["EmailAllowInsecureTransport"] = (int)emailAllowInsecure.Source;

        return resolved;
    }

    /// <summary>
    /// Resolve o BLOB de e-mail por MERGE CAMPO A CAMPO (servidor → cliente → site).
    ///
    /// Diferente da allowlist de proxy e da política de WebRTC — que são
    /// substituídas por INTEIRO porque são unidades de política impossíveis de
    /// auditar em pedaços — aqui o merge é o comportamento esperado: um site que
    /// quer só trocar a porta do SMTP não deveria precisar redeclarar host,
    /// usuário e remetente (e, ao redeclarar, ficaria congelado se o servidor
    /// mudasse o host depois).
    ///
    /// Os segredos NÃO participam do merge: o JSONB nunca os contém (moram em
    /// coluna cifrada própria), então o merge deles é feito em separado por
    /// <see cref="ResolveEmailSecrets"/>.
    /// </summary>
    private static EmailSettings ResolveEmailBlob(string? siteJson, string? clientJson, string serverJson)
    {
        // Base = servidor (blob completo, campos não informados ficam nulos).
        var merged = EmailSettingsMerger.Merge(
            EmailSettingsCatalog.FromPersistedJson(serverJson), (EmailSettingsOverride?)null);

        // Cada override é mesclado sobre o resultado do nível anterior, para que
        // um campo definido só no cliente continue valendo quando o site declara
        // um override parcial.
        var clientOverride = EmailSettingsCatalog.OverrideFromPersistedJson(clientJson);
        if (clientOverride is not null)
            merged = EmailSettingsMerger.Merge(merged, clientOverride);

        var siteOverride = EmailSettingsCatalog.OverrideFromPersistedJson(siteJson);
        if (siteOverride is not null)
            merged = EmailSettingsMerger.Merge(merged, siteOverride);

        return merged;
    }

    /// <summary>
    /// Resolve os SEGREDOS de e-mail do escopo mais específico que os TIVER.
    ///
    /// Regra "do mais específico para o mais genérico", por campo: um site que
    /// definiu senha própria usa a dele; se não, cai na do cliente; se não, na do
    /// servidor. É a mesma semântica da credencial de TURN — a credencial é uma
    /// unidade, e ninguém espera que a senha venha de um nível e o usuário de
    /// outro (isso produziria AUTH recusado sem pista do motivo).
    ///
    /// Devolve os valores JÁ DESCRIPTOGRAFADOS: quem consome isto é o envio.
    /// </summary>
    private EmailSecrets ResolveEmailSecrets(
        SiteConfiguration? site, ClientConfiguration? client, ServerConfiguration server)
    {
        // Primeiro nível (site → cliente → servidor) que tem a senha ou o token
        // decide o PAR usuário+senha; o usuário acompanha para não desalinhar.
        foreach (var candidate in new[]
        {
            (Username: site?.EmailUsernameEncrypted, Password: site?.EmailPasswordEncrypted, Token: site?.EmailApiTokenEncrypted),
            (Username: client?.EmailUsernameEncrypted, Password: client?.EmailPasswordEncrypted, Token: client?.EmailApiTokenEncrypted),
            (Username: server.EmailUsernameEncrypted, Password: server.EmailPasswordEncrypted, Token: server.EmailApiTokenEncrypted),
        })
        {
            var password = _secretProtector.UnprotectOrSelf(candidate.Password);
            var token = _secretProtector.UnprotectOrSelf(candidate.Token);
            if (string.IsNullOrWhiteSpace(password) && string.IsNullOrWhiteSpace(token))
                continue;

            return new EmailSecrets(_secretProtector.UnprotectOrSelf(candidate.Username), password, token);
        }

        // Nenhum nível tem senha/token: ainda assim devolvemos o usuário, porque
        // servidores internos podem autenticar por IP/rede sem credencial.
        var fallbackUser = _secretProtector.UnprotectOrSelf(server.EmailUsernameEncrypted);
        return new EmailSecrets(fallbackUser, null, null);
    }

    /// <summary>Segredos de e-mail já descriptografados (nunca serializar/logar).</summary>
    private sealed record EmailSecrets(string? Username, string? Password, string? ApiToken);

    /// <summary>
    /// Sanitiza o teto global herdável de chamadas de tools MCP
    /// (site ?? cliente ?? servidor): 1..600 = limite EXPLÍCITO configurado pelo
    /// operador; 0/ausente/inválido =
    /// <see cref="McpToolRateLimitCatalog.UnlimitedCallsPerMinute"/> (SEM LIMITE,
    /// default da instalação desde 2026-11-28 — antes caía em 20).
    ///
    /// A HERANÇA permanece intacta: o nível mais específico PRESENTE vence
    /// (site ?? cliente ?? servidor) e um nível ausente herda o de cima. Só o
    /// valor final passa pelo <see cref="McpToolRateLimitCatalog.Normalize"/>.
    ///
    /// É ESTÁTICO de propósito: a governança de tools (McpToolGovernance) usa
    /// este helper para resolver o teto efetivo no hot path do chat sem injetar
    /// IConfigurationResolver — o que criaria um ciclo de DI (o resolver não
    /// depende da governança, mas os repositórios de configuração e de políticas
    /// vivem no mesmo grafo scoped).
    /// </summary>
    public static int ResolveMcpToolCallsPerMinute(int? site, int? client, int server) =>
        McpToolRateLimitCatalog.Normalize(site ?? client ?? server);

    public async Task ValidateInheritanceAsync()
    {
        // Valida que todos os ClientId referenciados em SiteConfiguration existem
        // Esta operação é pesada e deve ser chamada apenas em manutenção
        await GetServerAsync();
    }

    public void ClearCache()
    {
        _ = _redisService.DeleteByPrefixAsync(ResolvedSiteCachePrefix);
    }

    /// <summary>
    /// Merge da configuração de processamento em segundo plano (global + cliente).
    /// </summary>
    private static BackgroundProcessingSettings ResolveBackgroundProcessing(string? clientJson, string serverJson)
        => BackgroundProcessingSettingsMerger.Merge(
            DeserializeOrDefault<BackgroundProcessingSettings>(serverJson),
            string.IsNullOrWhiteSpace(clientJson)
                ? null
                : DeserializeOrDefault<BackgroundProcessingSettingsOverride>(clientJson));

    public async Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(
        Guid? clientId, CancellationToken ct = default)
    {
        var server = await _serverRepo.GetOrCreateDefaultAsync();

        if (clientId is null || clientId == Guid.Empty)
            return ResolveBackgroundProcessing(null, server.BackgroundProcessingSettingsJson);

        var client = await _clientRepo.GetByClientIdAsync(clientId.Value);
        return ResolveBackgroundProcessing(client?.BackgroundProcessingSettingsJson, server.BackgroundProcessingSettingsJson);
    }

    // ============ IEmailSettingsResolver (consumidores não-HTTP) ============

    /// <summary>
    /// Configuração EFETIVA de e-mail no escopo do servidor, com segredos já
    /// descriptografados. É a base da herança dos outros dois métodos.
    /// </summary>
    public async Task<EmailSettings> ResolveServerAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var server = await _serverRepo.GetOrCreateDefaultAsync();
        return BuildEmailForScope(server, null, null);
    }

    /// <summary>
    /// Configuração EFETIVA de e-mail de um cliente (servidor → cliente). Cliente
    /// sem configuração ou inexistente herda o servidor integralmente.
    /// </summary>
    public async Task<EmailSettings> ResolveForClientAsync(Guid clientId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var server = await _serverRepo.GetOrCreateDefaultAsync();
        var client = await _clientRepo.GetByClientIdAsync(clientId);
        return BuildEmailForScope(server, client, null);
    }

    /// <summary>
    /// Configuração EFETIVA de e-mail de um site (servidor → cliente → site).
    /// O cliente é descoberto a partir do próprio site: o chamador só tem o id do
    /// site (é o que o agent conhece) e não deveria precisar de uma segunda
    /// consulta para saber de qual cliente ele herda.
    /// </summary>
    public async Task<EmailSettings> ResolveForSiteAsync(Guid siteId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var server = await _serverRepo.GetOrCreateDefaultAsync();
        var site = await _siteRepo.GetBySiteIdAsync(siteId);

        ClientConfiguration? client = null;
        var clientId = site?.ClientId;
        if (site is null)
        {
            // Site sem configuração própria ainda pode ter cliente (e o site pode
            // não existir mais): resolve o cliente pela entidade do site.
            var siteEntity = await _siteRepository.GetByIdAsync(siteId);
            clientId = siteEntity?.ClientId;
        }

        if (clientId.HasValue)
            client = await _clientRepo.GetByClientIdAsync(clientId.Value);

        return BuildEmailForScope(server, client, site);
    }

    /// <summary>
    /// Monta o <see cref="EmailSettings"/> efetivo de um escopo combinando as duas
    /// metades: o BLOB mesclado (herança campo a campo) e os escalares herdáveis
    /// (kill switch, test-mode, rate limit, allow-insecure, from padrão), mais os
    /// segredos do nível mais específico que os tiver.
    ///
    /// É o MESMO cálculo feito dentro de <see cref="BuildResolved"/> — duplicado
    /// de propósito, e não extraído: BuildResolved roda no hot path do agent com o
    /// cache de 5 min, enquanto este caminho atende jobs e serviços de background
    /// que precisam do valor FRESCO (ex.: enviar um e-mail logo após o operador
    /// salvar a configuração). Compartilhar o método criaria acoplamento entre os
    /// dois tempos de vida do cache.
    /// </summary>
    private EmailSettings BuildEmailForScope(
        ServerConfiguration server, ClientConfiguration? client, SiteConfiguration? site)
    {
        var blob = ResolveEmailBlob(site?.EmailSettingsJson, client?.EmailSettingsJson, server.EmailSettingsJson);
        var secrets = ResolveEmailSecrets(site, client, server);

        var enabled = site?.EmailEnabled ?? client?.EmailEnabled ?? server.EmailEnabled;
        var allowInsecure = site?.EmailAllowInsecureTransport
            ?? client?.EmailAllowInsecureTransport
            ?? server.EmailAllowInsecureTransport;
        var defaultFrom = FirstNonEmpty(
            site?.EmailDefaultFromAddress, client?.EmailDefaultFromAddress, server.EmailDefaultFromAddress);

        return blob with
        {
            // Mesma regra do BuildResolved: a coluna herdável manda no kill switch
            // (mais específico que a definiu vence; o blob não participa).
            Enabled = enabled,
            AllowInsecureTransport = allowInsecure || blob.AllowInsecureTransport,
            Username = string.IsNullOrWhiteSpace(secrets.Username) ? blob.Username : secrets.Username,
            Password = secrets.Password ?? blob.Password,
            ApiToken = secrets.ApiToken ?? blob.ApiToken,
            FromAddress = string.IsNullOrWhiteSpace(blob.FromAddress) && !string.IsNullOrWhiteSpace(defaultFrom)
                ? defaultFrom!.Trim().ToLowerInvariant()
                : blob.FromAddress,
        };
    }

    /// <summary>Primeiro valor não-vazio da cadeia (site → cliente → servidor).</summary>
    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    /// <summary>
    /// Resolve a allowlist de proxy (site ?? cliente ?? servidor), substituindo
    /// por inteiro (não há merge campo-a-campo: a lista é uma unidade de política).
    ///
    /// <paramref name="globalEntriesEnabled"/> = false zera APENAS o escopo
    /// servidor: as entradas globais ficam cadastradas porém inertes, enquanto
    /// Cliente/Site seguem valendo. É o comportamento de "cadastro global
    /// pré-pronto, mas desativado num primeiro momento".
    ///
    /// Sempre fail-closed: o parse tolerante cai em allowlist vazia diante de
    /// JSON ausente/corrompido — nunca em modo "open".
    /// </summary>
    private static RemoteProxyPolicy ResolveRemoteProxyPolicy(
        string? siteJson, string? clientJson, string serverJson, bool globalEntriesEnabled)
    {
        if (!string.IsNullOrWhiteSpace(siteJson))
            return RemoteProxyPolicy.Parse(siteJson);

        if (!string.IsNullOrWhiteSpace(clientJson))
            return RemoteProxyPolicy.Parse(clientJson);

        // Escopo servidor: inerte enquanto a flag global estiver desligada.
        if (!globalEntriesEnabled)
            return RemoteProxyPolicy.BlockAll();

        return RemoteProxyPolicy.Parse(serverJson);
    }

    /// <summary>
    /// Resolve a política de WebRTC (site ?? cliente ?? servidor), substituindo
    /// por INTEIRO — não há merge campo-a-campo nem união de listas de STUN: a
    /// política é uma unidade, como a allowlist de proxy. Um site que queira
    /// "herdar mas trocar só o TURN" precisa declarar a política completa; é
    /// deliberado, porque merge implícito de servidores ICE é impossível de
    /// auditar ("de onde veio este STUN?").
    ///
    /// Sempre fail-closed: JSON ausente/corrompido cai em WebRTC DESLIGADO —
    /// nunca em ligado. O default é o caminho NATS já validado em produção.
    /// </summary>
    private static RemoteAccessWebRtcPolicy ResolveWebRtcPolicy(
        string? siteJson, string? clientJson, string serverJson, HashSet<string> blockedFields)
    {
        if (blockedFields.Contains("RemoteAccessWebRtcPolicyJson"))
            return RemoteAccessWebRtcPolicy.Parse(serverJson);

        if (!string.IsNullOrWhiteSpace(siteJson))
            return RemoteAccessWebRtcPolicy.Parse(siteJson);

        if (!string.IsNullOrWhiteSpace(clientJson))
            return RemoteAccessWebRtcPolicy.Parse(clientJson);

        return RemoteAccessWebRtcPolicy.Parse(serverJson);
    }

    private static AgentUpdatePolicy ResolveAgentUpdate(string? siteJson, string? clientJson, string serverJson)
    {
        var policy = !string.IsNullOrWhiteSpace(siteJson)
            ? DeserializeOrDefault<AgentUpdatePolicy>(siteJson)
            : !string.IsNullOrWhiteSpace(clientJson)
                ? DeserializeOrDefault<AgentUpdatePolicy>(clientJson)
                : DeserializeOrDefault<AgentUpdatePolicy>(serverJson);

        policy.Normalize();
        return policy;
    }

    private AIIntegrationSettings ResolveAI(string? siteJson, string? clientJson, string serverJson)
    {
        // Sempre começa com a base global (servidor) — fonte de verdade para campos globais
        // (ApiKey, EmbeddingModel, Provider, EmbeddingEnabled, etc.)
        var result = DeserializeOrDefault<AIIntegrationSettings>(serverJson);
        result.ApiKey = _secretProtector.UnprotectOrSelf(result.ApiKey);
        result.EmbeddingApiKey = _secretProtector.UnprotectOrSelf(result.EmbeddingApiKey);

        // Aplica override de client: só campos presentes em AIIntegrationSettingsOverride
        // são sobrescritos; campos globais (ApiKey, EmbeddingModel, etc.) são ignorados por design.
        if (!string.IsNullOrWhiteSpace(clientJson))
            ApplyAiOverride(result, DeserializeOrDefault<AIIntegrationSettingsOverride>(clientJson));

        // Aplica override de site: tem precedência sobre client e servidor
        if (!string.IsNullOrWhiteSpace(siteJson))
            ApplyAiOverride(result, DeserializeOrDefault<AIIntegrationSettingsOverride>(siteJson));

        return result;
    }

    /// <summary>
    /// Aplica campos não-null de um AIIntegrationSettingsOverride sobre o objeto base do servidor.
    /// Campos ausentes (null) significam "herdar do nível superior".
    /// </summary>
    private static void ApplyAiOverride(AIIntegrationSettings target, AIIntegrationSettingsOverride ov)
    {
        if (ov.Enabled.HasValue) target.Enabled = ov.Enabled.Value;
        if (ov.ChatAIEnabled.HasValue) target.ChatAIEnabled = ov.ChatAIEnabled.Value;
        if (ov.KnowledgeBaseEnabled.HasValue) target.KnowledgeBaseEnabled = ov.KnowledgeBaseEnabled.Value;
        if (!string.IsNullOrWhiteSpace(ov.ChatModel)) target.ChatModel = ov.ChatModel;
        if (!string.IsNullOrWhiteSpace(ov.PromptTemplate)) target.PromptTemplate = ov.PromptTemplate;
        if (ov.Temperature.HasValue) target.Temperature = ov.Temperature.Value;
        if (ov.MaxTokensPerRequest.HasValue) target.MaxTokensPerRequest = ov.MaxTokensPerRequest.Value;
        if (ov.BudgetUsdMonthly.HasValue) target.BudgetUsdMonthly = ov.BudgetUsdMonthly.Value;
        if (ov.MaxHistoryMessages.HasValue) target.MaxHistoryMessages = ov.MaxHistoryMessages.Value;
        if (ov.MaxKbContextTokens.HasValue) target.MaxKbContextTokens = ov.MaxKbContextTokens.Value;
        if (ov.MaxKbChunks.HasValue) target.MaxKbChunks = ov.MaxKbChunks.Value;
        if (ov.MinSimilarityScore.HasValue) target.MinSimilarityScore = ov.MinSimilarityScore.Value;

        if (ov.ExecutiveSummaryAutoEnabled.HasValue)
            target.ExecutiveSummaryAutoEnabled = ov.ExecutiveSummaryAutoEnabled.Value;
        if (ov.ExecutiveSummaryQuietWindowMinutes.HasValue)
            target.ExecutiveSummaryQuietWindowMinutes = Math.Clamp(ov.ExecutiveSummaryQuietWindowMinutes.Value, 1, 120);
        if (ov.ExecutiveSummaryMaxDelayMinutes.HasValue)
            target.ExecutiveSummaryMaxDelayMinutes = Math.Clamp(ov.ExecutiveSummaryMaxDelayMinutes.Value, target.ExecutiveSummaryQuietWindowMinutes, 240);
        if (target.ExecutiveSummaryMaxDelayMinutes < target.ExecutiveSummaryQuietWindowMinutes)
            target.ExecutiveSummaryMaxDelayMinutes = target.ExecutiveSummaryQuietWindowMinutes;
        if (ov.ExecutiveSummaryCooldownMinutes.HasValue)
            target.ExecutiveSummaryCooldownMinutes = Math.Clamp(ov.ExecutiveSummaryCooldownMinutes.Value, 5, 1440);
        if (ov.ExecutiveSummaryMinComments.HasValue)
            target.ExecutiveSummaryMinComments = Math.Clamp(ov.ExecutiveSummaryMinComments.Value, 0, 20);
        if (ov.ExecutiveSummaryMinChars.HasValue)
            target.ExecutiveSummaryMinChars = Math.Clamp(ov.ExecutiveSummaryMinChars.Value, 0, 5000);
        if (ov.ExecutiveSummaryIncludeInternalNotes.HasValue)
            target.ExecutiveSummaryIncludeInternalNotes = ov.ExecutiveSummaryIncludeInternalNotes.Value;
        if (ov.ExecutiveSummaryGenerateOnClose.HasValue)
            target.ExecutiveSummaryGenerateOnClose = ov.ExecutiveSummaryGenerateOnClose.Value;
        if (ov.ExecutiveSummaryDisableReasoning.HasValue)
            target.ExecutiveSummaryDisableReasoning = ov.ExecutiveSummaryDisableReasoning.Value;
        if (ov.ExecutiveSummaryModelOverride is not null)
            target.ExecutiveSummaryModelOverride = string.IsNullOrWhiteSpace(ov.ExecutiveSummaryModelOverride)
                ? null
                : ov.ExecutiveSummaryModelOverride.Trim();
        if (ov.ExecutiveSummaryDailyBudgetPercent.HasValue)
            target.ExecutiveSummaryDailyBudgetPercent = Math.Clamp(ov.ExecutiveSummaryDailyBudgetPercent.Value, 5, 100);

        if (ov.ProcedurePrompts is { Count: > 0 })
            target.ProcedurePrompts = MergePromptDictionary(target.ProcedurePrompts, ov.ProcedurePrompts);

        if (ov.ToolPromptOverrides is { Count: > 0 })
            target.ToolPromptOverrides = MergePromptDictionary(target.ToolPromptOverrides, ov.ToolPromptOverrides);
    }

    private static Dictionary<string, string> MergePromptDictionary(
        Dictionary<string, string>? existing,
        Dictionary<string, string> overrides)
    {
        var merged = existing is { Count: > 0 }
            ? new Dictionary<string, string>(existing, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in overrides)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                continue;

            merged[kv.Key.Trim()] = kv.Value.Trim();
        }

        return merged;
    }

    private static T DeserializeOrDefault<T>(string? json) where T : new()
    {
        if (string.IsNullOrWhiteSpace(json)) return new T();
        try { return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web) ?? new T(); }
        catch { return new T(); }
    }

    private static HashSet<string> GetBlockedFields(string? lockedFieldsJson)
    {
        if (string.IsNullOrWhiteSpace(lockedFieldsJson))
            return [];

        try
        {
            var fields = JsonSerializer.Deserialize<string[]>(lockedFieldsJson, JsonSerializerOptions.Web) ?? [];
            return ConfigurationFieldCatalog.NormalizeFieldSet(fields);
        }
        catch
        {
            return [];
        }
    }

    private static (T Value, ConfigurationPriorityType Source) ResolveValue<T>(
        string fieldName,
        HashSet<string> blockedFields,
        T? siteValue,
        T? clientValue,
        T serverValue)
        where T : struct
    {
        var isBlocked = blockedFields.Contains(fieldName);

        if (siteValue.HasValue)
            return (siteValue.Value, isBlocked ? ConfigurationPriorityType.Block : ConfigurationPriorityType.Site);

        if (clientValue.HasValue)
            return (clientValue.Value, isBlocked ? ConfigurationPriorityType.Block : ConfigurationPriorityType.Client);

        return (serverValue, isBlocked ? ConfigurationPriorityType.Block : ConfigurationPriorityType.Global);
    }

    private static (string Value, ConfigurationPriorityType Source) ResolveStringValue(
        string fieldName,
        HashSet<string> blockedFields,
        string? siteValue,
        string? clientValue,
        string serverValue)
    {
        var isBlocked = blockedFields.Contains(fieldName);

        if (!string.IsNullOrWhiteSpace(siteValue))
            return (siteValue, isBlocked ? ConfigurationPriorityType.Block : ConfigurationPriorityType.Site);

        if (!string.IsNullOrWhiteSpace(clientValue))
            return (clientValue, isBlocked ? ConfigurationPriorityType.Block : ConfigurationPriorityType.Client);

        return (serverValue, isBlocked ? ConfigurationPriorityType.Block : ConfigurationPriorityType.Global);
    }

    private static ConfigurationPriorityType ResolveObjectSource(
        string fieldName,
        HashSet<string> blockedFields,
        string? siteJson,
        string? clientJson)
    {
        if (blockedFields.Contains(fieldName)) return ConfigurationPriorityType.Block;
        if (!string.IsNullOrWhiteSpace(siteJson)) return ConfigurationPriorityType.Site;
        if (!string.IsNullOrWhiteSpace(clientJson)) return ConfigurationPriorityType.Client;
        return ConfigurationPriorityType.Global;
    }

    private async Task<ResolvedConfiguration?> TryGetCachedResolvedConfigurationAsync(string cacheKey)
    {
        var cached = await _redisService.GetAsync(cacheKey);
        if (string.IsNullOrWhiteSpace(cached))
            return null;

        try
        {
            return JsonSerializer.Deserialize<ResolvedConfiguration>(cached, JsonOptions);
        }
        catch (JsonException)
        {
            await _redisService.DeleteAsync(cacheKey);
            return null;
        }
    }

    private static string GetResolvedSiteCacheKey(Guid siteId) => $"{ResolvedSiteCachePrefix}{siteId:N}";

    private static string NormalizeAgentUserAuthMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "required" => "required",
        "encouraged" => "encouraged",
        _ => "optional"
    };

    private static string[] ParseAdAllowedDomains(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            var items = JsonSerializer.Deserialize<string[]>(json, JsonOptions);
            if (items is null || items.Length == 0)
                return [];

            return items
                .Select(d => d?.Trim())
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }
}
