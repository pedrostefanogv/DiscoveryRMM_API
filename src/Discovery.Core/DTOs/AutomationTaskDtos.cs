using Discovery.Core.Enums;

namespace Discovery.Core.DTOs;

public class AutomationTaskSummaryDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public AutomationTaskActionType ActionType { get; set; }
    /// <summary>
    /// Tipo de instalação e PackageId ficam no SUMMARY (não só no Detail) para que a
    /// listagem possa mostrar de qual pacote é o packageWarning (revisão 2026-10-31, A12).
    /// </summary>
    public AppInstallationType? InstallationType { get; set; }
    /// <summary>PackageId alvo (ações de pacote) — exposto também na listagem.</summary>
    public string? PackageId { get; set; }
    public AppApprovalScopeType ScopeType { get; set; }
    public Guid? ScopeId { get; set; }
    public string? ScopeName { get; set; }
    public string? ClientName { get; set; }
    public string? SiteName { get; set; }
    public string? AgentName { get; set; }
    /// <summary>ClientId resolvido do escopo (para popular cascata de selects na edição).</summary>
    public Guid? ScopeClientId { get; set; }
    /// <summary>SiteId resolvido do escopo (para popular cascata de selects na edição).</summary>
    public Guid? ScopeSiteId { get; set; }
    public bool IsActive { get; set; }
    /// <summary>Notifica o usuario (Welcome PSADT) antes de executar. Nao e aprovacao.</summary>
    public bool RequiresApproval { get; set; }
    /// <summary>Usuario pode adiar a execucao.</summary>
    public bool AllowDefer { get; set; } = true;
    /// <summary>Processos fechados antes de executar.</summary>
    public IReadOnlyList<string> CloseProcesses { get; set; } = [];
    /// <summary>Tempo (s) para a acao padrao continuar quando o usuario nao responde.</summary>
    public int PromptTimeoutSeconds { get; set; } = 60;
    /// <summary>Como notificar o usuario: Silent, Prompt (Welcome) ou Toast.</summary>
    public AutomationNotificationMode NotificationMode { get; set; } = AutomationNotificationMode.Silent;
    /// <summary>Momento do toast informativo (Before/After). So se aplica ao modo Toast.</summary>
    public AutomationToastTiming ToastTiming { get; set; } = AutomationToastTiming.After;
    /// <summary>Campo customizado que recebe a saida da execucao (tarefa coletora).</summary>
    public Guid? CollectorFieldDefinitionId { get; set; }
    /// <summary>Grava a saida da execucao como nota no agent.</summary>
    public bool WriteOutputToNote { get; set; }
    /// <summary>Opt-in: respeitar a janela de manutenção do agent nas ações de pacote.</summary>
    public bool TaskRespectMaintenanceWindow { get; set; }
    /// <summary>Ordem de execução no agent (0–99): menor executa primeiro.</summary>
    public int ExecutionOrder { get; set; } = 50;
    /// <summary>Chave padronizada (normalizada) da tarefa.</summary>
    public string? Key { get; set; }
    /// <summary>
    /// Pacote autorizado na App Store efetiva do escopo, avaliado na criação/edição.
    /// Null para tarefas que não são de pacote (ou registros antigos).
    /// A policy de automação sobrepõe a loja: false NÃO bloqueia a tarefa.
    /// </summary>
    public bool? PackageAuthorized { get; set; }
    /// <summary>Motivo do aviso quando <see cref="PackageAuthorized"/> é false (fora da loja / fora do catálogo).</summary>
    public string? PackageWarning { get; set; }
    public DateTime LastUpdatedAt { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
}

public class AutomationTaskDetailDto : AutomationTaskSummaryDto
{
    public Guid? ScriptId { get; set; }
    public string? CommandPayload { get; set; }
    public IReadOnlyList<string> IncludeTags { get; set; } = [];
    public IReadOnlyList<string> ExcludeTags { get; set; } = [];
    public bool TriggerImmediate { get; set; }
    public bool TriggerRecurring { get; set; }
    public bool TriggerOnUserLogin { get; set; }
    public bool TriggerOnAgentCheckIn { get; set; }
    public string? ScheduleCron { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class AutomationTaskPageDto
{
    [Obsolete("Substituído por CursorPageDto<AutomationTaskSummaryDto>. Remover na v2.")]
    public IReadOnlyList<AutomationTaskSummaryDto> Items { get; set; } = [];
    public int Count { get; set; }
    public int Total { get; set; }
    public int Limit { get; set; }
    public int Offset { get; set; }
    public string? Cursor { get; set; }
    public string? NextCursor { get; set; }
    public bool HasMore { get; set; }
}

public class AutomationTaskAuditDto
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public string ChangeType { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string? OldValueJson { get; set; }
    public string? NewValueJson { get; set; }
    public string? ChangedBy { get; set; }
    public string? ChangedByName { get; set; }
    public string? ChangedByLogin { get; set; }
    public string? ChangedByEmail { get; set; }
    public string? IpAddress { get; set; }
    public string? CorrelationId { get; set; }
    public DateTime ChangedAt { get; set; }
}

/// <summary>Execução de uma automation task (RunNow ou automática via policy-sync).</summary>
public class AutomationTaskExecutionDto
{
    public Guid Id { get; set; }
    public Guid? CommandId { get; set; }
    public Guid AgentId { get; set; }
    public string? AgentHostname { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? CorrelationId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public DateTime? ResultReceivedAt { get; set; }
    public int? ExitCode { get; set; }
    public string? ErrorMessage { get; set; }
    /// <summary>Motivo do skip benigno do winget (ex.: pacote já instalado). Null quando executou.</summary>
    public string? SkipReason { get; set; }
    /// <summary>Fonte da decisão: "winget" ou "inventory-cache" (winget indisponível).</summary>
    public string? DecidedBy { get; set; }
}

public class AutomationTaskTargetPreviewItemDto
{
    public Guid AgentId { get; set; }
    public Guid SiteId { get; set; }
    public string Hostname { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public AgentStatus Status { get; set; }
    public IReadOnlyList<string> AgentTags { get; set; } = [];
}

public class AutomationTaskTargetPreviewPageDto
{
    [Obsolete("Preview de targets mantém offset temporariamente. Migrar para cursor na v2.")]
    public Guid TaskId { get; set; }
    public string TaskName { get; set; } = string.Empty;
    public AppApprovalScopeType ScopeType { get; set; }
    public IReadOnlyList<string> IncludeTags { get; set; } = [];
    public IReadOnlyList<string> ExcludeTags { get; set; } = [];
    public IReadOnlyList<AutomationTaskTargetPreviewItemDto> Items { get; set; } = [];
    public int Count { get; set; }
    public int Total { get; set; }
    public int SkippedIncompatibleOsCount { get; set; }
    public int Limit { get; set; }
    public int Offset { get; set; }
}

public class CreateAutomationTaskRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public AutomationTaskActionType ActionType { get; set; }
    public AppInstallationType? InstallationType { get; set; }
    public string? PackageId { get; set; }
    public Guid? ScriptId { get; set; }
    public string? CommandPayload { get; set; }
    public AppApprovalScopeType ScopeType { get; set; } = AppApprovalScopeType.Global;
    public Guid? ScopeId { get; set; }
    public IReadOnlyList<string> IncludeTags { get; set; } = [];
    public IReadOnlyList<string> ExcludeTags { get; set; } = [];
    public bool TriggerImmediate { get; set; }
    public bool TriggerRecurring { get; set; }
    public bool TriggerOnUserLogin { get; set; }
    public bool TriggerOnAgentCheckIn { get; set; }
    public string? ScheduleCron { get; set; }
    public bool RequiresApproval { get; set; }
    public bool AllowDefer { get; set; } = true;
    public IReadOnlyList<string> CloseProcesses { get; set; } = [];
    /// <summary>Tempo (s) do prompt para a acao padrao continuar. Mesmo nome do contrato do agent.</summary>
    public int PromptTimeoutSeconds { get; set; } = 60;
    /// <summary>Como notificar o usuario. Ausente = derivado de <see cref="RequiresApproval"/>.</summary>
    public AutomationNotificationMode? NotificationMode { get; set; }
    /// <summary>Momento do toast informativo. Ausente = After.</summary>
    public AutomationToastTiming? ToastTiming { get; set; }
    /// <summary>Campo customizado de agente que recebe a saida da execucao (tarefa coletora).</summary>
    public Guid? CollectorFieldDefinitionId { get; set; }
    /// <summary>Grava a saida da execucao como nota no agent.</summary>
    public bool WriteOutputToNote { get; set; }
    /// <summary>Opt-in: respeitar a janela de manutenção do agent nas ações de pacote. Ausente = false.</summary>
    public bool TaskRespectMaintenanceWindow { get; set; }
    /// <summary>Ordem de execução no agent (0–99). Ausente = default do tipo de ação.</summary>
    public int? ExecutionOrder { get; set; }
    /// <summary>Chave padronizada (normalizada [a-z0-9_-]). Ausente = derivada do nome.</summary>
    public string? Key { get; set; }
    public bool IsActive { get; set; } = true;
}

public class UpdateAutomationTaskRequest : CreateAutomationTaskRequest
{
    public string? Reason { get; set; }
}
