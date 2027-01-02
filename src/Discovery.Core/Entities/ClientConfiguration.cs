using Discovery.Core.Configuration;
using Discovery.Core.Enums;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace Discovery.Core.Entities;

/// <summary>
/// Configurações por cliente. Herdam do ServerConfiguration.
/// Podem ser sobrescritas por SiteConfiguration em níveis específicos.
/// </summary>
public class ClientConfiguration
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }

    // ============ Funcionalidades ============

    /// <summary>Recovery automática: detecta se o agent foi instalado antes para reutilizar dados</summary>
    public bool? RecoveryEnabled { get; set; } // null = herda de servidor

    /// <summary>Discovery automática de rede pelos agents</summary>
    public bool? DiscoveryEnabled { get; set; }

    /// <summary>Transferência de arquivos P2P entre agents</summary>
    public bool? P2PFilesEnabled { get; set; }

    /// <summary>Cofre TPM de credenciais de conexão do agent (null = herda servidor)</summary>
    public bool? TpmRecoveryEnabled { get; set; }

    /// <summary>Habilita o bootstrap P2P via cloud para este cliente (null = herda servidor)</summary>
    public bool? CloudBootstrapEnabled { get; set; }

    /// <summary>Suporte habilitado: permite abertura de chamados/tickets</summary>
    public bool? SupportEnabled { get; set; }

    /// <summary>
    /// Ativação das chamadas de voz/vídeo do suporte neste cliente.
    /// null = herda do servidor; true/false = override explícito do cliente.
    /// </summary>
    public bool? SupportCallsEnabled { get; set; }

    /// <summary>Chat de IA para suporte (null = herda servidor)</summary>
    public bool? ChatAIEnabled { get; set; }

    /// <summary>Base de conhecimento habilitada (null = herda servidor)</summary>
    public bool? KnowledgeBaseEnabled { get; set; }

    /// <summary>
    /// Kill switch da aba "Atualizações" do painel do agent para este cliente.
    /// null = herda do servidor (default global true). Sobrescrevível por site.
    /// </summary>
    public bool? UpdatesTabEnabled { get; set; }

    /// <summary>
    /// Kill switch da aba "Arquivos" do painel do agent para este cliente
    /// (null = herda do servidor, default global true).
    /// </summary>
    public bool? FilesTabEnabled { get; set; }

    /// <summary>Override do banner de manutenção na UI local do agente (null = herda).</summary>
    public bool? MaintenanceBannerEnabled { get; set; }

    /// <summary>Override da mensagem do banner de manutenção (null/vazio = herda).</summary>
    public string? MaintenanceBannerMessage { get; set; }

    /// <summary>
    /// Página inicial do agent para este cliente (null/vazio = herda servidor).
    /// Ids aceitos em <see cref="AgentHomeTabCatalog"/>.
    /// </summary>
    public string? AgentHomeTab { get; set; }

    /// <summary>Zero-touch provisioning habilitado (null = herda servidor)</summary>
    public bool? ZeroTouchEnabled { get; set; }

    /// <summary>
    /// Override do job de embeddings da base de conhecimento para este cliente
    /// (null = herda do servidor, cujo default global é true). Sobrescrevível por site.
    /// </summary>
    public bool? KnowledgeEmbeddingEnabled { get; set; }

    /// <summary>
    /// TETO GLOBAL de chamadas de ferramentas MCP por minuto para este cliente
    /// (null = herda do servidor, cujo default é 20). Sobrescrevível por site.
    /// É um PISO sobre o limite por tool de cada política: o efetivo é o menor.
    /// Faixa: 1..600.
    /// </summary>
    public int? McpToolCallsPerMinute { get; set; }

    // ============ Kill switches de feature (CFG-A) — null = herda servidor ============

    /// <summary>Modo observação da autorização por departamento (null = herda servidor, default true).</summary>
    public bool? DepartmentAuthShadowMode { get; set; }

    /// <summary>Notificações push habilitadas (null = herda servidor).</summary>
    public bool? PushEnabled { get; set; }

    /// <summary>Sync do catálogo winget habilitado (null = herda servidor).</summary>
    public bool? WingetCatalogEnabled { get; set; }

    /// <summary>Override do modo público de QR Code de ativos CMDB (null = herda servidor).</summary>
    public string? AssetQrPublicMode { get; set; }

    /// <summary>Acesso remoto habilitado (null = herda servidor).</summary>
    public bool? RemoteAccessEnabled { get; set; }

    /// <summary>Gravação de sessões remotas (null = herda servidor).</summary>
    public bool? RemoteAccessRecordingEnabled { get; set; }

    /// <summary>Remoção automática de gravações expiradas (null = herda servidor).</summary>
    public bool? RemoteAccessRecordingAutoDeleteExpired { get; set; }

    /// <summary>Log automático habilitado (null = herda servidor).</summary>
    public bool? AutomaticLoggingEnabled { get; set; }
    // OpenTelemetryEnabled, MigrationsRunOnStartup e RealtimeContractMode NÃO têm
    // override por cliente: são do servidor inteiro (pipeline de telemetria do
    // processo, schema do banco e contrato global do dashboard).

    // ============ Loja de aplicativos ============

    /// <summary>Política de acesso à loja de aplicativos (null = herda servidor)</summary>
    public AppStorePolicyType? AppStorePolicy { get; set; }

    // ============ IA ============

    /// <summary>
    /// Override de configurações de IA para este cliente (null = herda servidor integralmente).
    /// Armazena apenas campos sobrescritíveis (AIIntegrationSettingsOverride): ChatModel,
    /// Temperature, PromptTemplate, MaxHistoryMessages, etc.
    /// Campos globais (ApiKey, EmbeddingModel, Provider) são sempre herdados do servidor
    /// e removidos automaticamente ao salvar.
    /// </summary>
    public string? AIIntegrationSettingsJson { get; set; }

    /// <summary>
    /// Override da configuração de processamentos em segundo plano (null = herda o
    /// global integralmente). Armazena apenas campos sobrescrevíveis
    /// (BackgroundProcessingSettingsOverride); ausentes herdam o global.
    /// </summary>
    public string? BackgroundProcessingSettingsJson { get; set; }

    // ============ Configuração de Inventário e Updates ============

    /// <summary>Intervalo de atualização de inventário (horas)</summary>
    public int? InventoryIntervalHours { get; set; }

    /// <summary>Configurações de self-update do agent para este cliente</summary>
    public string? AgentUpdatePolicyJson { get; set; }

    // ============ Configurações de conexão de agent ============

    /// <summary>Intervalo esperado de heartbeat do agent (segundos)</summary>
    public int? AgentHeartbeatIntervalSeconds { get; set; }

    /// <summary>Janela de tolerancia para considerar o agent online (segundos)</summary>
    public int? AgentOnlineGraceSeconds { get; set; }

    // ============ Gerenciador de Patches (Windows Update) ============

    /// <summary>Kill switch do módulo de patches neste cliente (null = herda).</summary>
    public bool? WindowsUpdateEnabled { get; set; }

    /// <summary>Intervalo do scan WUA (minutos) neste cliente (null = herda).</summary>
    public int? WindowsUpdateScanIntervalMinutes { get; set; }

    // ============ Autorização de acesso remoto (null = herda servidor) ============

    /// <summary>Modo de consentimento de acesso remoto neste cliente (null = herda).</summary>
    public RemoteConsentMode? RemoteConsentMode { get; set; }

    /// <summary>Timeout do prompt em segundos (null = herda).</summary>
    public int? RemoteConsentTimeoutSeconds { get; set; }

    /// <summary>Ação no timeout do prompt (null = herda).</summary>
    public RemoteConsentTimeoutAction? RemoteConsentTimeoutAction { get; set; }

    /// <summary>Exibe banner local durante a sessão (null = herda).</summary>
    public bool? RemoteConsentShowBanner { get; set; }

    /// <summary>Mensagem do prompt (null = herda).</summary>
    public string? RemoteConsentMessage { get; set; }

    /// <summary>Texto do banner local (null = herda).</summary>
    public string? RemoteConsentBannerText { get; set; }

    /// <summary>
    /// Política de proxy/túnel do acesso remoto (allowlist de destinos) deste
    /// cliente. null = herda do servidor; quando definida, SUBSTITUI a do
    /// servidor por inteiro. Ver Discovery.Core.Configuration.RemoteProxyPolicy.
    /// </summary>
    public string? RemoteProxyPolicyJson { get; set; }

    /// <summary>
    /// Política de WebRTC do acesso remoto deste cliente. null = herda do
    /// servidor; quando definida, SUBSTITUI a do servidor por inteiro.
    /// Ver Discovery.Core.Configuration.RemoteAccessWebRtcPolicy.
    /// </summary>
    public string? RemoteAccessWebRtcPolicyJson { get; set; }

    /// <summary>WebRTC habilitado (null = herda servidor).</summary>
    public bool? RemoteAccessWebRtcEnabled { get; set; }

    /// <summary>
    /// Lista de campos bloqueados no nível de cliente (JSON array de nomes de propriedade).
    /// Bloqueia sobrescrita nos sites e agents deste cliente.
    /// </summary>
    public string LockedFieldsJson { get; set; } = "[]";

    /// <summary>
    /// Política de auto-ticket deste nível (JSON, ver AutoTicketPolicy).
    /// Null/vazio = HERDA integralmente do nível superior (Server -> Client -> Site).
    /// Preenchido = sobrescreve apenas os campos presentes no blob.
    /// </summary>
    // Default null (e NÃO string.Empty): a coluna é jsonb e "" não é JSON válido.
    // Com o default vazio, o INSERT da PRIMEIRA configuração do escopo falhava com
    // 22P02 (invalid input syntax for type json): o operador via 500 ao salvar
    // qualquer campo em um cliente/site ainda sem linha de configuração.
    public string? AutoTicketPolicyJson { get; set; } = null;


    // ============ Auditoria ============

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; } = 1;

    /// <summary>
    /// Janela de manutenção do agent (reboot/patches): JSON
    /// { enabled, daysOfWeek, startUtc, durationMinutes, rebootGraceSeconds }.
    /// Null/vazio = herda/usa default (desligado).
    /// </summary>
    // Default null (e NÃO string.Empty): a coluna é jsonb e "" não é JSON válido.
    // Com o default vazio, o INSERT da PRIMEIRA configuração do escopo falhava com
    // 22P02 (invalid input syntax for type json): o operador via 500 ao salvar
    // qualquer campo em um cliente/site ainda sem linha de configuração.
    public string? MaintenanceWindowJson { get; set; } = null;

    /// <summary>
    /// [LEGADO] Política de tools MCP do chat do agent (M243): JSON
    /// { mode: "all"|"allowlist", allow: [nomes] }. NÃO é mais lida pelo
    /// payload do agent nem editável nas telas de configuração — a fonte de
    /// verdade é a governança de /settings/mcp-tools (mcp_tool_policies),
    /// da qual o servidor deriva a allowlist enviada ao agent. A coluna
    /// permanece apenas para histórico; uma migração futura pode removê-la.
    /// </summary>
    // Default null (e NÃO string.Empty): a coluna é jsonb e "" não é JSON válido.
    // Com o default vazio, o INSERT da PRIMEIRA configuração do escopo falhava com
    // 22P02 (invalid input syntax for type json): o operador via 500 ao salvar
    // qualquer campo em um cliente/site ainda sem linha de configuração.
    public string? McpToolPolicyJson { get; set; } = null;

    // ============ Envio de e-mail (SMTP) — herda do servidor/cliente ============

    /// <summary>Kill switch do envio de e-mail neste nível (null = herda).</summary>
    public bool? EmailEnabled { get; set; }

    /// <summary>
    /// BLOB de configuração SMTP deste nível (JSON, ver
    /// <see cref="Discovery.Core.ValueObjects.EmailSettingsOverride"/>).
    /// null/vazio = herda integralmente; preenchido = sobrescreve apenas os
    /// campos presentes (merge campo a campo). NUNCA contém senha/token — os
    /// segredos ficam nas colunas cifradas e o blob é gravado por
    /// <c>EmailSettingsCatalog.ToPersistedJson</c>.
    /// </summary>
    public string? EmailSettingsJson { get; set; }

    /// <summary>Modo de teste do envio neste nível (null = herda; o default global nasce true).</summary>
    public bool? EmailTestModeEnabled { get; set; }

    /// <summary>Destinatários do modo de teste (CSV) neste nível (null = herda).</summary>
    public string? EmailTestRecipients { get; set; }

    /// <summary>Remetente padrão deste nível (null = herda).</summary>
    public string? EmailDefaultFromAddress { get; set; }

    /// <summary>Teto de envios por minuto neste nível (null = herda; 0 = sem limite).</summary>
    public int? EmailRateLimitPerMinute { get; set; }

    /// <summary>Liberação de transporte sem TLS neste nível (null = herda).</summary>
    public bool? EmailAllowInsecureTransport { get; set; }

    /// <summary>
    /// Usuário SMTP cifrado em repouso deste nível (ISecretProtector, "enc:v1:").
    /// [JsonIgnore] porque a entidade é projetada inteira para o browser e
    /// copiada no export/import.
    /// </summary>
    [JsonIgnore]
    public string? EmailUsernameEncrypted { get; set; }

    /// <summary>Senha SMTP cifrada em repouso deste nível. Write-only.</summary>
    [JsonIgnore]
    public string? EmailPasswordEncrypted { get; set; }

    /// <summary>Token de API/OAuth2 cifrado em repouso deste nível. Write-only.</summary>
    [JsonIgnore]
    public string? EmailApiTokenEncrypted { get; set; }

    /// <summary>Somente leitura: há usuário SMTP configurado neste nível. Não persistido.</summary>
    [NotMapped]
    public bool EmailUsernameConfigured { get; set; }

    /// <summary>Somente leitura: há senha SMTP configurada neste nível. Não persistido.</summary>
    [NotMapped]
    public bool EmailPasswordConfigured { get; set; }

    /// <summary>Somente leitura: há token de API de e-mail configurado neste nível. Não persistido.</summary>
    [NotMapped]
    public bool EmailApiTokenConfigured { get; set; }

    // ============ Portal do Cliente & SSO / Autenticação do Usuário no Agent ============

    /// <summary>Portal web do cliente habilitado neste nível (null = herda; default efetivo false).</summary>
    public bool? ClientPortalEnabled { get; set; }

    /// <summary>Modo de autenticação do usuário final no Agent ("optional" | "encouraged" | "required").</summary>
    public string? AgentUserAuthMode { get; set; }

    /// <summary>Habilita asserção opt-in de identidade AD pelo Agent (null = herda; default efetivo false).</summary>
    public bool? AdAgentAssertionEnabled { get; set; }

    /// <summary>JSON array de domínios AD NetBIOS/DNS permitidos para ad_agent_asserted.</summary>
    public string? AdAllowedDomains { get; set; }

    /// <summary>Exige SSO criptográfico (rejeita ad_agent_asserted) para decisões de aprovação (default efetivo true).</summary>
    public bool? RequireStrongSsoForApprovals { get; set; }

    /// <summary>Habilita SSO silencioso via WebView2/PRT no Agent (default efetivo true).</summary>
    public bool? AgentSilentSsoEnabled { get; set; }

    // ============ Evolução de Chamados por E-mail & Inbound (IMAP) ============

    public string? TicketEmailSettingsJson { get; set; }
    public string? EmailInboundSettingsJson { get; set; }

    [JsonIgnore]
    public string? EmailInboundUsernameEncrypted { get; set; }

    [JsonIgnore]
    public string? EmailInboundPasswordEncrypted { get; set; }

    [NotMapped]
    public bool EmailInboundUsernameConfigured { get; set; }

    [NotMapped]
    public bool EmailInboundPasswordConfigured { get; set; }
}
