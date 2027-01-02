using Discovery.Core.Configuration;
using Discovery.Core.Enums;

namespace Discovery.Core.ValueObjects;

/// <summary>
/// Configuração completamente resolvida para um site/agent, sem nenhum valor null.
/// Resultado da lógica de herança Server → Client → Site.
/// Consumida por agents via API e pelo frontend para exibir configurações efetivas.
/// </summary>
public class ResolvedConfiguration
{
    // ============ Funcionalidades ============

    public bool RecoveryEnabled { get; set; }

    public bool DiscoveryEnabled { get; set; }

    public bool P2PFilesEnabled { get; set; }

    /// <summary>
    /// Cofre TPM de credenciais de conexão do agent já resolvido
    /// (servidor → cliente → site). Default global = false (opt-in).
    /// </summary>
    public bool TpmRecoveryEnabled { get; set; }

    public bool CloudBootstrapEnabled { get; set; }

    public bool SupportEnabled { get; set; }

    /// <summary>
    /// Ativação efetiva de chamadas de voz/vídeo do suporte após a herança
    /// servidor → cliente → site. É a escolha da política antes da contenção
    /// emergencial; a disponibilidade final está em
    /// <see cref="SupportCallsAvailable"/>.
    /// </summary>
    public bool SupportCallsEnabled { get; set; }

    /// <summary>
    /// Contenção global da política de chamadas. Não herda e vence qualquer
    /// override de cliente/site.
    /// </summary>
    public bool SupportCallsEmergencyDisabled { get; set; }

    /// <summary>
    /// Gate final para iniciar/entrar em uma chamada de suporte:
    /// <see cref="SupportCallsEnabled"/> e ausência de contenção emergencial.
    /// </summary>
    public bool SupportCallsAvailable { get; set; }

    public bool ChatAIEnabled { get; set; }
    public bool KnowledgeBaseEnabled { get; set; }

    /// <summary>
    /// Kill switch da aba "Atualizações" do painel do agent já resolvido
    /// (servidor → cliente → site). Default global = true.
    /// </summary>
    public bool UpdatesTabEnabled { get; set; }

    /// <summary>
    /// Kill switch da aba "Arquivos" do painel do agent já resolvido
    /// (servidor → cliente → site). Default global = true.
    /// </summary>
    public bool FilesTabEnabled { get; set; } = true;

    public bool MaintenanceBannerEnabled { get; set; } = true;
    public string? MaintenanceBannerMessage { get; set; }

    public bool ZeroTouchEnabled { get; set; }

    /// <summary>
    /// Job de embeddings da base de conhecimento já resolvido (servidor → cliente → site).
    /// Default global = true; false = o <c>KnowledgeEmbeddingJob</c> não é agendado no Quartz.
    /// </summary>
    public bool KnowledgeEmbeddingEnabled { get; set; }

    // ============ Ferramentas MCP do chat de IA ============

    /// <summary>
    /// TETO GLOBAL de chamadas de ferramentas MCP por minuto já resolvido
    /// (servidor → cliente → site), sanitizado pelo
    /// <see cref="McpToolRateLimitCatalog"/>: 1..600 = limite explícito
    /// configurado pelo operador; 0 = SEM LIMITE (default da instalação desde
    /// 2026-11-28).
    /// É um PISO: o limite efetivo de cada tool é o MENOR entre o
    /// <c>McpToolPolicy.MaxCallsPerMinute</c> dela e este valor — e, quando este
    /// é 0, vale integralmente o limite da tool (o teto nunca cria limite).
    /// </summary>
    public int McpToolCallsPerMinute { get; set; } = McpToolRateLimitCatalog.DefaultCallsPerMinute;

    // ============ Kill switches de feature (CFG-A) ============

    /// <summary>Modo observação da autorização por departamento (true = só observa).</summary>
    public bool DepartmentAuthShadowMode { get; set; }

    /// <summary>Notificações push habilitadas.</summary>
    public bool PushEnabled { get; set; }

    /// <summary>Sync do catálogo winget habilitado.</summary>
    public bool WingetCatalogEnabled { get; set; }

    /// <summary>Modo público efetivo de QR Code de ativos CMDB ("AuthenticatedOnly" | "PublicMinimalTicket").</summary>
    public string AssetQrPublicMode { get; set; } = Discovery.Core.Entities.AssetQrPublicModes.AuthenticatedOnly;

    /// <summary>Acesso remoto habilitado.</summary>
    public bool RemoteAccessEnabled { get; set; }

    /// <summary>Gravação de sessões remotas habilitada.</summary>
    public bool RemoteAccessRecordingEnabled { get; set; }

    /// <summary>Remoção automática de gravações expiradas.</summary>
    public bool RemoteAccessRecordingAutoDeleteExpired { get; set; }

    /// <summary>
    /// Política de proxy/túnel do acesso remoto já resolvida (servidor → cliente
    /// → site). O escopo mais específico que definir o campo SUBSTITUI o de cima
    /// por inteiro. Sempre sanitizada e fail-closed: JSON ausente/inválido cai em
    /// allowlist vazia (bloqueio total), nunca em "open".
    /// </summary>
    public RemoteProxyPolicy RemoteProxy { get; set; } = RemoteProxyPolicy.BlockAll();

    /// <summary>
    /// Habilita o uso das entradas de proxy cadastradas em escopo GLOBAL
    /// (servidor). Nasce false: cadastro global pré-pronto, porém inerte.
    /// Não afeta entradas de Cliente/Site.
    /// </summary>
    public bool RemoteProxyGlobalEntriesEnabled { get; set; }

    /// <summary>
    /// Política de WebRTC do acesso remoto já resolvida (servidor → cliente →
    /// site). O escopo mais específico que definir o campo SUBSTITUI o de cima
    /// por inteiro. Fail-closed: JSON ausente/inválido cai em WebRTC DESLIGADO,
    /// nunca em ligado — o default é o caminho NATS já validado em produção.
    /// </summary>
    public RemoteAccessWebRtcPolicy RemoteAccessWebRtc { get; set; } = RemoteAccessWebRtcPolicy.Disabled();

    /// <summary>
    /// Kill switch herdável do WebRTC, já combinado com
    /// <see cref="RemoteAccessWebRtc"/>.Enabled. Efetivo = os dois ligados.
    /// Existe para a UI e o gate lerem um booleano só.
    /// </summary>
    public bool RemoteAccessWebRtcEnabled { get; set; }

    /// <summary>Log automático habilitado.</summary>
    public bool AutomaticLoggingEnabled { get; set; }

    /// <summary>Telemetria OpenTelemetry (servidor inteiro; não herda).</summary>
    public bool OpenTelemetryEnabled { get; set; }

    /// <summary>Migrations no boot (servidor inteiro; não herda). ⚠️ desligar dessincroniza o schema.</summary>
    public bool MigrationsRunOnStartup { get; set; }

    /// <summary>Modo do contrato de realtime: "auto" | "strict" | "legacy" (não herda).</summary>
    public string RealtimeContractMode { get; set; } = RealtimeContractModes.Auto;

    /// <summary>
    /// Aba inicial do agent já resolvida (servidor → cliente → site). Sempre um id
    /// válido de <see cref="AgentHomeTabCatalog"/>; o agent cai para "status" se a
    /// aba estiver desabilitada para ele.
    /// </summary>
    public string AgentHomeTab { get; set; } = AgentHomeTabCatalog.DefaultTab;

    // ============ Loja de aplicativos ============

    public AppStorePolicyType AppStorePolicy { get; set; }

    // ============ Inventário ============

    public int InventoryIntervalHours { get; set; }

    // ============ Updates automáticos ============

    public AgentUpdatePolicy AgentUpdate { get; set; } = new();

    // ============ IA ============

    public AIIntegrationSettings AIIntegration { get; set; } = new();

    /// <summary>
    /// Processamentos em segundo plano (métricas de atendente e triagem por IA)
    /// já mesclados: global + override do cliente.
    /// </summary>
    public BackgroundProcessingSettings BackgroundProcessing { get; set; } = new();

    // ============ Envio de e-mail (SMTP) ============

    /// <summary>
    /// Configuração EFETIVA de envio de e-mail (servidor → cliente → site),
    /// já mesclada campo a campo por <see cref="EmailSettingsMerger"/>.
    ///
    /// ATENÇÃO: <c>Password</c>/<c>ApiToken</c> chegam aqui DESCRIPTOGRAFADOS
    /// porque o objeto alimenta o envio. Esta configuração vai para o payload do
    /// agent e para o endpoint de configuração efetiva — quem serializa para
    /// esses caminhos PRECISA limpar os segredos (é o que o controller faz ao
    /// projetar o payload). Nunca logar nem exportar este objeto cru.
    /// </summary>
    public EmailSettings Email { get; set; } = EmailSettings.Default;

    /// <summary>
    /// Kill switch EFETIVO do envio, já combinado com a cadeia de herança.
    /// É o valor da coluna (EmailEnabled) do nível mais específico que o definiu;
    /// um nível com o envio desligado desliga todos os de baixo. Existe separado
    /// de <see cref="Email"/>.Enabled para a UI/agent lerem um booleano só, sem
    /// interpretar o BLOB.
    /// </summary>
    public bool EmailEnabled { get; set; }

    // ============ Token / Heartbeat ============

    public int AgentHeartbeatIntervalSeconds { get; set; }
    public int AgentOnlineGraceSeconds { get; set; }

    // ============ Autorização de acesso remoto (desktop) ============

    public RemoteConsentMode RemoteConsentMode { get; set; }
    public int RemoteConsentTimeoutSeconds { get; set; }
    public RemoteConsentTimeoutAction RemoteConsentTimeoutAction { get; set; }
    public bool RemoteConsentShowBanner { get; set; }
    public string RemoteConsentMessage { get; set; } = string.Empty;
    public string RemoteConsentBannerText { get; set; } = string.Empty;

    // ============ Portal do Cliente & SSO / Autenticação do Usuário no Agent ============

    public bool ClientPortalEnabled { get; set; }
    public string AgentUserAuthMode { get; set; } = "optional";
    public bool AdAgentAssertionEnabled { get; set; }
    public string[] AdAllowedDomains { get; set; } = [];
    public bool RequireStrongSsoForApprovals { get; set; } = true;
    public bool AgentSilentSsoEnabled { get; set; } = true;

    // ============ Metadados da resolução ============

    /// <summary>ID do site para o qual a configuração foi resolvida (null = nível cliente ou servidor)</summary>
    public Guid? SiteId { get; set; }

    /// <summary>ID do cliente para o qual a configuração foi resolvida (null = nível servidor)</summary>
    public Guid? ClientId { get; set; }

    /// <summary>Timestamp da resolução (para cache)</summary>
    public DateTime ResolvedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Origem efetiva de cada campo (0=Block, 2=Global, 3=Client, 4=Site).
    /// Exemplo: { "DiscoveryEnabled": 3 }
    /// </summary>
    public Dictionary<string, int> Inheritance { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Campos bloqueados para sobrescrita em níveis inferiores.
    /// </summary>
    public string[] BlockedFields { get; set; } = [];
}
