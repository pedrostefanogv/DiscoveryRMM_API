using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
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
public class ConfigurationResolver : IConfigurationResolver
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
        return DeserializeOrDefault<BrandingSettings>(server.BrandingSettingsJson);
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
        var chatAi = ResolveValue("ChatAIEnabled", blocked, site?.ChatAIEnabled, client?.ChatAIEnabled, server.ChatAIEnabled);
        var knowledge = ResolveValue("KnowledgeBaseEnabled", blocked, site?.KnowledgeBaseEnabled, client?.KnowledgeBaseEnabled, server.KnowledgeBaseEnabled);
        var updatesTab = ResolveValue("UpdatesTabEnabled", blocked, site?.UpdatesTabEnabled, client?.UpdatesTabEnabled, server.UpdatesTabEnabled);
        var filesTab = ResolveValue("FilesTabEnabled", blocked, site?.FilesTabEnabled, client?.FilesTabEnabled, server.FilesTabEnabled);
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
            ChatAIEnabled = chatAi.Value,
            KnowledgeBaseEnabled = knowledge.Value,
            UpdatesTabEnabled = updatesTab.Value,
            FilesTabEnabled = filesTab.Value,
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
            AgentUpdate = agentUpdate,
            AIIntegration = ai,
            BackgroundProcessing = backgroundProcessing,
            BlockedFields = blocked.OrderBy(x => x).ToArray(),
        };

        resolved.Inheritance["RecoveryEnabled"] = (int)recovery.Source;
        resolved.Inheritance["DiscoveryEnabled"] = (int)discovery.Source;
        resolved.Inheritance["P2PFilesEnabled"] = (int)p2p.Source;
        resolved.Inheritance["TpmRecoveryEnabled"] = (int)tpmRecovery.Source;
        resolved.Inheritance["CloudBootstrapEnabled"] = (int)cloudBootstrap.Source;
        resolved.Inheritance["SupportEnabled"] = (int)support.Source;
        resolved.Inheritance["ChatAIEnabled"] = (int)chatAi.Source;
        resolved.Inheritance["KnowledgeBaseEnabled"] = (int)knowledge.Source;
        resolved.Inheritance["UpdatesTabEnabled"] = (int)updatesTab.Source;
        resolved.Inheritance["FilesTabEnabled"] = (int)filesTab.Source;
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
        resolved.Inheritance["AgentUpdate"] = (int)agentUpdateSource;
        resolved.Inheritance["AIIntegration"] = (int)aiSource;
        resolved.Inheritance["BackgroundProcessing"] = (int)backgroundSource;

        return resolved;
    }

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
        if (ov.MaxHistoryMessages.HasValue) target.MaxHistoryMessages = ov.MaxHistoryMessages.Value;
        if (ov.MaxKbContextTokens.HasValue) target.MaxKbContextTokens = ov.MaxKbContextTokens.Value;
        if (ov.MaxKbChunks.HasValue) target.MaxKbChunks = ov.MaxKbChunks.Value;
        if (ov.MinSimilarityScore.HasValue) target.MinSimilarityScore = ov.MinSimilarityScore.Value;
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
}
