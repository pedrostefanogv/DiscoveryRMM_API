using Discovery.Core.DTOs;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces.Auth;

namespace Discovery.Core.Interfaces;

public interface IAutomationTaskService
{
    Task<CursorPageDto<AutomationTaskSummaryDto>> GetListPageAsync(
        AppApprovalScopeType? scopeType,
        Guid? scopeId,
        bool activeOnly,
        bool deletedOnly,
        bool includeDeleted,
        string? search,
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        IReadOnlyList<AppApprovalScopeType>? scopeTypes,
        IReadOnlyList<AutomationTaskActionType>? actionTypes,
        IReadOnlyList<string>? labels,
        IReadOnlyList<string>? triggers,
        bool? isActive,
        string? cursor,
        int limit,
        CancellationToken cancellationToken = default,
        bool includeInherited = false,
        UserScopeAccess? scopeAccess = null);
    Task<AutomationTaskDetailDto?> GetByIdAsync(Guid id, bool includeInactive = false, CancellationToken cancellationToken = default);
    Task<AutomationTaskDetailDto> CreateAsync(CreateAutomationTaskRequest request, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default);
    Task<AutomationTaskDetailDto?> UpdateAsync(Guid id, UpdateAutomationTaskRequest request, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, string? changedBy, string? ipAddress, string correlationId, string? reason, CancellationToken cancellationToken = default);
    Task<AutomationTaskDetailDto?> RestoreAsync(Guid id, string? changedBy, string? ipAddress, string correlationId, string? reason, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AutomationTaskAuditDto>> GetAuditAsync(Guid id, int limit = 100, CancellationToken cancellationToken = default);
    Task<AutomationTaskTargetPreviewPageDto?> PreviewTargetAgentsAsync(Guid taskId, int limit = 50, int offset = 0, CancellationToken cancellationToken = default, UserScopeAccess? viewAccess = null);
    Task<string> GetPolicyFingerprintForAgentAsync(Guid agentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Mesmo conjunto de políticas que o agent recebe no policy-sync, mas para
    /// LEITURA na UI (sem conteúdo de script e sem efeitos colaterais). É a
    /// fonte da aba "Políticas" do detalhe do agente.
    /// </summary>
    Task<AgentAutomationPolicyPreviewDto> GetApplicablePoliciesForAgentAsync(Guid agentId, CancellationToken cancellationToken = default);
    Task<AgentAutomationPolicySyncResponse> SyncPolicyForAgentAsync(Guid agentId, AgentAutomationPolicySyncRequest request, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default);
}
