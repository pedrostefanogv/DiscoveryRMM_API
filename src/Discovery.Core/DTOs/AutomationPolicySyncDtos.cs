using Discovery.Core.Enums;

namespace Discovery.Core.DTOs;

public class AgentAutomationPolicySyncRequest
{
    public string? KnownPolicyFingerprint { get; set; }
    public bool IncludeScriptContent { get; set; }
}

public class AgentAutomationPolicySyncResponse
{
    public bool UpToDate { get; set; }
    public string PolicyFingerprint { get; set; } = string.Empty;
    public DateTime GeneratedAt { get; set; }
    public int TaskCount { get; set; }
    public IReadOnlyList<AgentAutomationTaskPolicyDto> Tasks { get; set; } = [];

    /// <summary>
    /// Packages que o agent deve avaliar para PRÉ-CARGA no cache P2P
    /// (download+publish sem instalar), vindos das tasks ativas do escopo do
    /// agent com o ActionType de origem. O AGENT decide pela necessidade real:
    /// InstallPackage → baixa só se o pacote NÃO está instalado;
    /// UpdatePackage → baixa só se há update pendente;
    /// UpdateOrInstallPackage → baixa se não instalado OU há update pendente.
    /// Assim o instalador não é re-baixado quando o pacote já está em estado
    /// final (instalado/atualizado), evitando desperdiçar disco/banda — com o
    /// tempo o TTL local remove o arquivo e ele não volta.
    /// </summary>
    public IReadOnlyList<AgentPreloadPackageDto>? PreloadPackages { get; set; }
}

public class AgentPreloadPackageDto
{
    public string PackageId { get; set; } = string.Empty;
    public AutomationTaskActionType ActionType { get; set; }
    public AppInstallationType? InstallationType { get; set; }
    public string? Version { get; set; }
    public bool InLocalCache { get; set; }
    public int SitePeerCount { get; set; }
    public DateTime? LocalCacheLastSeenAt { get; set; }
    public string? Source { get; set; }
    public Guid? CampaignId { get; set; }
    public string? CampaignName { get; set; }
    public string? ScopeType { get; set; }
    public bool PinArtifact { get; set; }
    public bool RespectMaintenanceWindow { get; set; }
}

public class AgentCachedArtifactDto
{
    public Guid ArtifactId { get; set; }
    public string? ArtifactName { get; set; }
    public DateTime LastSeenAt { get; set; }
}

/// <summary>
/// Prévia das políticas de automação APLICÁVEIS a um agente — o MESMO conjunto
/// que o agent recebe no policy-sync, exposto para verificação na UI (aba
/// "Políticas" do detalhe do agente). Não inclui o conteúdo do script, apenas a
/// referência (nome/versão/resumo), para não trafegar código ao navegador.
/// </summary>
public class AgentAutomationPolicyPreviewDto
{
    public Guid AgentId { get; set; }
    /// <summary>Fingerprint do que se aplica AGORA ao agente.</summary>
    public string PolicyFingerprint { get; set; } = string.Empty;
    /// <summary>
    /// Fingerprint entregue ao agent no último policy-sync registrado (null
    /// quando ele ainda não recebeu nenhuma policy).
    /// </summary>
    public string? LastSyncedPolicyFingerprint { get; set; }
    /// <summary>Quando a policy vigente foi entregue/confirmada pelo agent.</summary>
    public DateTime? LastPolicySyncAt { get; set; }
    /// <summary>True quando o último fingerprint entregue == o atual.</summary>
    public bool UpToDate { get; set; }
    public DateTime GeneratedAt { get; set; }
    public int TaskCount { get; set; }
    public IReadOnlyList<AgentAutomationTaskPolicyDto> Tasks { get; set; } = [];
    public IReadOnlyList<AgentPreloadPackageDto> PreloadPackages { get; set; } = [];
    public IReadOnlyList<AgentCachedArtifactDto> CachedArtifacts { get; set; } = [];
}

public class AgentAutomationTaskPolicyDto
{
    public Guid TaskId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public AutomationTaskActionType ActionType { get; set; }
    public AppInstallationType? InstallationType { get; set; }
    public string? PackageId { get; set; }
    public Guid? ScriptId { get; set; }
    public string? CommandPayload { get; set; }
    public AppApprovalScopeType ScopeType { get; set; }
    /// <summary>Notifica o usuario (Welcome PSADT) antes de executar.</summary>
    public bool RequiresApproval { get; set; }
    public bool AllowDefer { get; set; } = true;
    public IReadOnlyList<string> CloseProcesses { get; set; } = [];
    public int PromptTimeoutSeconds { get; set; } = 60;
    /// <summary>Como notificar o usuario: Silent, Prompt (Welcome) ou Toast.</summary>
    public AutomationNotificationMode NotificationMode { get; set; } = AutomationNotificationMode.Silent;
    /// <summary>Momento do toast informativo (Before/After).</summary>
    public AutomationToastTiming ToastTiming { get; set; } = AutomationToastTiming.After;
    /// <summary>Campo customizado que recebe a saida da execucao (tarefa coletora).</summary>
    public Guid? CollectorFieldDefinitionId { get; set; }
    /// <summary>Grava a saida da execucao como nota no agent.</summary>
    public bool WriteOutputToNote { get; set; }
    /// <summary>
    /// Opt-in por tarefa: respeitar a janela de manutenção do agent nas ações
    /// de pacote. Ausente/false = comportamento atual (executa fora da janela).
    /// </summary>
    public bool TaskRespectMaintenanceWindow { get; set; }
    /// <summary>Ordem de execução no agent (0–99): menor executa primeiro; empate pela data de update.</summary>
    public int ExecutionOrder { get; set; }
    public bool TriggerImmediate { get; set; }
    public bool TriggerRecurring { get; set; }
    public bool TriggerOnUserLogin { get; set; }
    public bool TriggerOnAgentCheckIn { get; set; }
    public string? ScheduleCron { get; set; }
    public IReadOnlyList<string> IncludeTags { get; set; } = [];
    public IReadOnlyList<string> ExcludeTags { get; set; } = [];
    public DateTime LastUpdatedAt { get; set; }
    public AutomationExecutionStatus? LastExecutionStatus { get; set; }
    public DateTime? LastExecutionAt { get; set; }
    public AgentAutomationScriptRefDto? Script { get; set; }
}

public class AgentAutomationScriptRefDto
{
    public Guid ScriptId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public AutomationScriptType ScriptType { get; set; }
    public DateTime LastUpdatedAt { get; set; }
    public string ContentHashSha256 { get; set; } = string.Empty;
    public string? Content { get; set; }
    public Dictionary<string, object?>? Parameters { get; set; }
    public bool LogOutputToAgent { get; set; }
}
