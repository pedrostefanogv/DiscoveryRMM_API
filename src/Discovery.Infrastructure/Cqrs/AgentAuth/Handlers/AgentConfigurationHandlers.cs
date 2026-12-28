using System.Text.Json;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.AgentAuth.Configuration;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Cqrs.AgentAuth.Handlers;

public sealed class GetAgentConfigurationHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IConfigurationService configService,
    IAgentTlsCertificateProbe tlsProbe,
    IMcpToolPolicyRepository mcpPolicyRepo,
    IPatchRepository patchRepo,
    ILogger<GetAgentConfigurationHandler> logger,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null
) : IRequestHandler<GetAgentConfigurationQuery, Result<object>>
{
    public async ValueTask<Result<object>> Handle(GetAgentConfigurationQuery q, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(q.AgentId);
        if (agent is null)
            return Result<object>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var serverConfig = await configService.GetServerConfigAsync();

        ClientConfiguration? clientConfig = null;
        SiteConfiguration? siteConfig = null;
        if (site is not null)
        {
            clientConfig = await configService.GetClientConfigAsync(site.ClientId);
            siteConfig = await configService.GetSiteConfigAsync(agent.SiteId);
        }

        // Resolve effective configuration (Site > Client > Server)
        // Sondas TLS em paralelo (fora do inicializador): cada uma tem timeout de 10s
        // no cache miss e este handler roda no provisionamento/refresh do agent —
        // sequenciais dobrariam o pior caso de latência do endpoint.
        var apiProbeTask = tlsProbe.GetExpectedTlsCertHashAsync(ct);
        var natsProbeTask = tlsProbe.GetExpectedNatsTlsCertHashAsync(ct);

        // Política de tools MCP do chat do agent: DERIVADA das políticas efetivas
        // de governança (mcp_tool_policies) no escopo do agente. A tela
        // /settings/mcp-tools é a ÚNICA fonte de verdade — o campo legado
        // mcp_tool_policy_json das configurações (server/client/site) não é mais
        // lido nem editável. Comportamento:
        //   • nenhuma tool desabilitada no escopo (ou nenhuma política) → null:
        //     o agent usa o default "all" (zero mudança de comportamento);
        //   • ao menos uma desabilitada → { mode: "allowlist", allow: [habilitadas] }:
        //     o agent recusa com tool_not_allowed o que o servidor já filtra antes
        //     de oferecer ao LLM (defesa em profundidade no gate local do agent).
        object? mcpToolPolicy = null;
        try
        {
            var mcpPolicies = await mcpPolicyRepo.GetEffectivePoliciesAsync(
                site?.ClientId, agent.SiteId, agent.Id, ct);
            mcpToolPolicy = DeriveMcpToolPolicy(mcpPolicies);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelamento do request não é falha da governança: propaga para o
            // pipeline em vez de devolver um payload parcial como sucesso.
            throw;
        }
        catch (Exception ex)
        {
            // Falha ao consultar a governança não pode impedir o provisionamento
            // do agent: sem política o agent fica em mode "all" (compat).
            logger.LogWarning(ex, "Falha ao derivar mcpToolPolicy para o agent {AgentId}", agent.Id);
        }

        // Origem de terceiros da POLÍTICA DE PATCHES (decisão D22) resolvida no
        // escopo do agente (Site > Client > Global): false = o agente NÃO coleta
        // nem reporta apps choco/winget no inventário de patches, e o servidor
        // também os esconde das visões de frota. Default do produto: DESATIVADO
        // (política sem "third_party" em sources) — habilitar é opt-in na tela
        // Patches → Política → Origens de patch. Falha ao ler a política é
        // fail-closed (false) por coerência com o default desativado.
        var isLinux = AutomationOsGuard.IsLinuxOperatingSystem(agent.OperatingSystem);

        var windowsUpdateThirdPartyEnabled = false;
        if (!isLinux)
        {
            try
            {
                var patchPolicies = await patchRepo.GetApplicablePoliciesForAgentAsync(
                    site?.ClientId ?? Guid.Empty, agent.SiteId, ct);
                windowsUpdateThirdPartyEnabled = Discovery.Core.Helpers.PatchSourcePolicy.AllowsThirdParty(
                    patchPolicies.OrderByDescending(item => (int)item.ScopeType).FirstOrDefault()?.Sources);
            }
            catch (Exception ex)
            {
                // Sem a política o agente não pode nem coletar: false é o default.
                logger.LogWarning(ex, "Falha ao resolver origem de terceiros da política de patches para o agent {AgentId}", agent.Id);
            }
        }

        var effective = new Dictionary<string, object?>
        {
            ["agentId"] = agent.Id.ToString(),
            ["clientId"] = site?.ClientId.ToString(),
            ["siteId"] = agent.SiteId.ToString(),

            // Feature flags (resolved hierarchy)
            ["recoveryEnabled"] = siteConfig?.RecoveryEnabled ?? clientConfig?.RecoveryEnabled ?? serverConfig.RecoveryEnabled,
            ["discoveryEnabled"] = siteConfig?.DiscoveryEnabled ?? clientConfig?.DiscoveryEnabled ?? serverConfig.DiscoveryEnabled,
            ["supportEnabled"] = siteConfig?.SupportEnabled ?? clientConfig?.SupportEnabled ?? serverConfig.SupportEnabled,
            ["knowledgeBaseEnabled"] = siteConfig?.KnowledgeBaseEnabled ?? clientConfig?.KnowledgeBaseEnabled ?? serverConfig.KnowledgeBaseEnabled,
            ["chatAIEnabled"] = siteConfig?.ChatAIEnabled ?? clientConfig?.ChatAIEnabled ?? serverConfig.ChatAIEnabled,
            // Kill switch da aba "Atualizações" (apps pendentes de update). Default
            // global true: ausência do campo no payload NÃO desliga a aba — o agent
            // só esconde quando recebe explicitamente false.
            ["updatesTabEnabled"] = siteConfig?.UpdatesTabEnabled ?? clientConfig?.UpdatesTabEnabled ?? serverConfig.UpdatesTabEnabled,
            ["filesTabEnabled"] = siteConfig?.FilesTabEnabled ?? clientConfig?.FilesTabEnabled ?? serverConfig.FilesTabEnabled,

            // Página inicial do agent (herdada; vazio cai para o default "status")
            ["agentHomeTab"] = AgentHomeTabCatalog.Normalize(
                FirstNonEmpty(siteConfig?.AgentHomeTab, clientConfig?.AgentHomeTab, serverConfig.AgentHomeTab)),
            ["p2pFilesEnabled"] = siteConfig?.P2PFilesEnabled ?? clientConfig?.P2PFilesEnabled ?? serverConfig.P2PFilesEnabled,
            ["p2pMtlsMode"] = NormalizeP2pMtlsMode(configuration?["AgentMtls:P2pMode"]),
            // Cofre TPM de credenciais de conexão do agent (servidor → cliente →
            // site; default false = opt-in). true = o agent grava as credenciais
            // no TPM; false = o cofre é limpo (ver AGENT_INTEGRATION_GUIDE).
            ["tpmRecoveryEnabled"] = siteConfig?.TpmRecoveryEnabled ?? clientConfig?.TpmRecoveryEnabled ?? serverConfig.TpmRecoveryEnabled,
            ["cloudBootstrapEnabled"] = clientConfig?.CloudBootstrapEnabled ?? serverConfig.CloudBootstrapEnabled,
            ["zeroTouchEnabled"] = siteConfig?.ZeroTouchEnabled ?? clientConfig?.ZeroTouchEnabled ?? serverConfig.ZeroTouchEnabled,
            // Estado do próprio agente: provisionado por zero-touch mas aguardando
            // aprovação de TI. O endpoint me/configuration aceita agentes pendentes
            // (allowPending=true) exatamente para o agente conseguir ler este flag e
            // mostrar "aguardando aprovação" em vez de tomar 403 nos demais endpoints
            // (achado Z5). O agente Go lê via ParseZeroTouchPending (agentconfig/service.go).
            ["zeroTouchPending"] = agent.ZeroTouchPending,

            // Modo de manutenção do agente + banner local na UI Windows
            ["maintenanceEnabled"] = agent.MaintenanceEnabled,
            ["maintenanceReason"] = agent.MaintenanceReason,
            ["maintenanceUntilUtc"] = agent.MaintenanceUntilUtc,
            ["maintenanceBannerEnabled"] = siteConfig?.MaintenanceBannerEnabled ?? clientConfig?.MaintenanceBannerEnabled ?? serverConfig.MaintenanceBannerEnabled,
            ["maintenanceBannerMessage"] = FirstNonEmpty(siteConfig?.MaintenanceBannerMessage, clientConfig?.MaintenanceBannerMessage, serverConfig.MaintenanceBannerMessage) ?? "Este computador está em manutenção pela equipe de TI.",

            // App store (exclusivo Windows: bloqueado em agentes Linux)
            ["appStoreEnabled"] = !isLinux && serverConfig.AppStorePolicy != Core.Enums.AppStorePolicyType.Disabled,
            ["appStorePolicy"] = isLinux
                ? Core.Enums.AppStorePolicyType.Disabled.ToString()
                : (siteConfig?.AppStorePolicy ?? clientConfig?.AppStorePolicy ?? serverConfig.AppStorePolicy).ToString(),

            // NATS configuration
            ["natsEnabled"] = serverConfig.NatsEnabled,
            ["natsServerHost"] = serverConfig.NatsServerHostExternal,
            ["natsServerHostInternal"] = serverConfig.NatsServerHostInternal,
            ["natsUseWssExternal"] = serverConfig.NatsUseWssExternal,
            ["natsAuthEnabled"] = serverConfig.NatsAuthEnabled,

            // Heartbeat
            ["heartbeatIntervalSeconds"] = serverConfig.AgentHeartbeatIntervalSeconds,
            ["onlineGraceSeconds"] = serverConfig.AgentOnlineGraceSeconds,

            // Inventory
            ["inventoryIntervalHours"] = siteConfig?.InventoryIntervalHours ?? clientConfig?.InventoryIntervalHours ?? serverConfig.InventoryIntervalHours,

            // Gerenciador de patches (Windows Update): kill switch e cadência (bloqueado no Linux).
            ["windowsUpdateEnabled"] = !isLinux && (siteConfig?.WindowsUpdateEnabled ?? clientConfig?.WindowsUpdateEnabled ?? serverConfig.WindowsUpdateEnabled),
            ["windowsUpdateScanIntervalMinutes"] = siteConfig?.WindowsUpdateScanIntervalMinutes ?? clientConfig?.WindowsUpdateScanIntervalMinutes ?? serverConfig.WindowsUpdateScanIntervalMinutes,
            // Origem de terceiros (choco/winget) da política de patches (D22).
            // SEMPRE enviado (o default do agente só cobre payload antigo).
            ["windowsUpdateThirdPartyEnabled"] = !isLinux && windowsUpdateThirdPartyEnabled,

            // Autorização de acesso remoto (informativo para diagnóstico; a
            // política efetiva por usuário é resolvida e enviada no start).
            ["remoteConsent"] = new
            {
                mode = (siteConfig?.RemoteConsentMode ?? clientConfig?.RemoteConsentMode ?? serverConfig.RemoteConsentMode).ToString(),
                timeoutSeconds = siteConfig?.RemoteConsentTimeoutSeconds ?? clientConfig?.RemoteConsentTimeoutSeconds ?? serverConfig.RemoteConsentTimeoutSeconds,
                timeoutAction = (siteConfig?.RemoteConsentTimeoutAction ?? clientConfig?.RemoteConsentTimeoutAction ?? serverConfig.RemoteConsentTimeoutAction).ToString(),
                showBanner = siteConfig?.RemoteConsentShowBanner ?? clientConfig?.RemoteConsentShowBanner ?? serverConfig.RemoteConsentShowBanner
            },

            // Update policies (JSON strings)
            ["agentUpdatePolicy"] = TryDeserializeJson(clientConfig?.AgentUpdatePolicyJson ?? serverConfig.AgentUpdatePolicyJson),
            // Janela de manutenção (reboot/patches): cascata site > client > server;
            // null/vazio herda. O agent tolera ausência (default: janela off).
            // mcpToolPolicy vem das políticas de governança (ver derivação acima);
            // o JSON legado mcp_tool_policy_json não é mais consumido.
            ["maintenanceWindow"] = TryDeserializeJson(siteConfig?.MaintenanceWindowJson ?? clientConfig?.MaintenanceWindowJson ?? serverConfig.MaintenanceWindowJson),
            ["mcpToolPolicy"] = mcpToolPolicy,
            // Teto GLOBAL de chamadas de tools MCP do chat IA por minuto, resolvido no
            // escopo do agente (Site > Client > Server). O limite POR TOOL vive em
            // mcp_tool_policies (tela /settings/mcp-tools) e o efetivo aplicado pelo
            // servidor é o MENOR dos dois — o agent não executa tools de servidor, então
            // este valor é informativo para diagnóstico/telemetria do próprio agent.
            // SEMPRE enviado (mesmo no default): ausência no payload NÃO pode ser lida
            // como "sem teto" por uma versão futura do agent.
            ["mcpToolCallsPerMinute"] = McpToolRateLimitCatalog.Normalize(
                siteConfig?.McpToolCallsPerMinute
                ?? clientConfig?.McpToolCallsPerMinute
                ?? serverConfig.McpToolCallsPerMinute),

            // Branding & notification
            ["brandingSettings"] = BrandingSettingsValidator.DeserializeNormalized(serverConfig.BrandingSettingsJson),

            // PSADT settings (from server config)
            ["psadtEnabled"] = false,
            ["psadtSettings"] = (object?)null,

            // Consolidation & rollout settings
            ["consolidationSettings"] = (object?)null,
            ["rolloutSettings"] = (object?)null,

            // AI integration
            ["aiIntegrationSettings"] = TryDeserializeJson(siteConfig?.AIIntegrationSettingsJson ?? clientConfig?.AIIntegrationSettingsJson ?? serverConfig.AIIntegrationSettingsJson),

            // Retention & reporting
            ["reportingSettings"] = TryDeserializeJson(serverConfig.ReportingSettingsJson),
            ["retentionSettings"] = TryDeserializeJson(serverConfig.RetentionSettingsJson),

            // TLS cert hashes (computed at runtime by the server)
            // C2 (pin de TLS no agent): a sonda observa o certificado publicado no
            // endpoint público (tipicamente nginx/Cloudflare) e publica o SHA-256.
            // Hash ausente mantém null — o agent só impõe o pin com enforce=true
            // COM hash publicado; enforce sem hash é fail-closed (tlsutil.PinnedTLSConfig).
                        ["apiTlsCertHash"] = await apiProbeTask,
            ["natsTlsCertHash"] = await natsProbeTask,
        };

        return Result<object>.Success(effective);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    /// <summary>
    /// Deriva o payload "mcpToolPolicy" do agent a partir das políticas efetivas
    /// de governança (mcp_tool_policies) — a tela /settings/mcp-tools é a única
    /// fonte de verdade. Null quando nenhuma tool está desabilitada no escopo
    /// (o agent usa o default "all": compat com a frota existente). Com ao menos
    /// uma tool desabilitada, envia { mode: "allowlist", allow: [habilitadas] }
    /// para o gate local do agent (defesa em profundidade — o servidor já filtra
    /// as desabilitadas antes de oferecer as tools ao LLM).
    /// </summary>
    internal static object? DeriveMcpToolPolicy(IReadOnlyList<McpToolPolicy> policies)
    {
        if (policies.Count == 0 || policies.All(p => p.IsEnabled))
            return null;

        return new
        {
            mode = "allowlist",
            allow = policies
                .Where(p => p.IsEnabled)
                .Select(p => p.ToolName)
                .ToArray(),
        };
    }

    private static string NormalizeP2pMtlsMode(string? raw)
        => raw?.Trim().ToLowerInvariant() switch
        {
            "off" => "off",
            "enforce" => "enforce",
            _ => "compat"
        };

    private static object? TryDeserializeJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}")
            return null;
        try { return JsonSerializer.Deserialize<object>(json); }
        catch { return json; }
    }
}

public sealed class ReportAgentTlsMismatchHandler(
    ILogger<ReportAgentTlsMismatchHandler> logger
) : IRequestHandler<ReportAgentTlsMismatchCommand, Result<object>>
{
    public ValueTask<Result<object>> Handle(ReportAgentTlsMismatchCommand cmd, CancellationToken ct)
    {
        logger.LogWarning(
            "Agent reported TLS mismatch for target '{Target}'",
            cmd.Target);

        return ValueTask.FromResult(Result<object>.Success(new { reported = true, target = cmd.Target }));
    }
}

public sealed class GetAgentSyncManifestHandler(
    IAgentRepository agentRepo
) : IRequestHandler<GetAgentSyncManifestQuery, Result<object>>
{
    public async ValueTask<Result<object>> Handle(GetAgentSyncManifestQuery q, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(q.AgentId);
        if (agent is null)
            return Result<object>.Failure(Error.NotFound("Agent not found."));

        var isLinux = AutomationOsGuard.IsLinuxOperatingSystem(agent.OperatingSystem);
        var now = DateTime.UtcNow;
        var resources = new List<AgentSyncManifestResourceDto>
        {
            new()
            {
                Resource = Core.Enums.SyncResourceType.Configuration,
                Revision = now.ToString("yyyyMMddHHmmss"),
                RecommendedSyncInSeconds = 300, // 5 min
                Endpoint = "/api/v1/agent-auth/me/configuration"
            }
        };

        if (!isLinux)
        {
            resources.Add(new AgentSyncManifestResourceDto
            {
                Resource = Core.Enums.SyncResourceType.AppStore,
                Revision = now.ToString("yyyyMMddHHmmss"),
                RecommendedSyncInSeconds = 3600, // 1 hour
                Endpoint = "/api/v1/agent-auth/me/app-store/effective"
            });
        }

        resources.AddRange(
        [
            new AgentSyncManifestResourceDto
            {
                Resource = Core.Enums.SyncResourceType.AutomationPolicy,
                Revision = now.ToString("yyyyMMddHHmmss"),
                RecommendedSyncInSeconds = 600, // 10 min
                Endpoint = "/api/v1/agent-auth/me/automation/policy-sync"
            },
            new AgentSyncManifestResourceDto
            {
                Resource = Core.Enums.SyncResourceType.AgentUpdate,
                Revision = now.ToString("yyyyMMddHHmmss"),
                RecommendedSyncInSeconds = 3600, // 1 hour
                Endpoint = "/api/v1/agent-auth/me/update/manifest"
            },
            new AgentSyncManifestResourceDto
            {
                // Configuração de sensores (estado + métricas). Endpoint próprio,
                // com fingerprint próprio — NÃO compartilha a chave da automação.
                Resource = Core.Enums.SyncResourceType.Sensors,
                Revision = now.ToString("yyyyMMddHHmmss"),
                RecommendedSyncInSeconds = 300, // 5 min
                Endpoint = "/api/v1/agent-auth/me/sensors/sync"
            },
            new AgentSyncManifestResourceDto
            {
                Resource = Core.Enums.SyncResourceType.ZeroTouchApproved,
                Revision = now.ToString("yyyyMMddHHmmss"),
                RecommendedSyncInSeconds = 300, // 5 min
                Endpoint = "/api/v1/agent-auth/me"
            }
        ]);

        var manifest = new AgentSyncManifestDto
        {
            GeneratedAtUtc = now,
            RecommendedPollSeconds = 60,
            MaxStaleSeconds = 300,
            Resources = resources
        };

        return Result<object>.Success(manifest);
    }
}