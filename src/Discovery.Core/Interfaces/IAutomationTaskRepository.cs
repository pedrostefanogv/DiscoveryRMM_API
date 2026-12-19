using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces.Auth;

namespace Discovery.Core.Interfaces;

public interface IAutomationTaskRepository
{
    Task<AutomationTaskDefinition> CreateAsync(AutomationTaskDefinition task);
    Task<AutomationTaskDefinition?> GetByIdAsync(Guid id, bool includeInactive = false);
    Task<AutomationTaskDefinition?> GetByIdIncludingDeletedAsync(Guid id, bool includeInactive = false);

    /// <summary>
    /// Nomes por id numa única consulta (projeção leve, inclui inativos e
    /// excluídos). Evita N+1 ao enriquecer listagens de execuções.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> GetNamesByIdsAsync(IReadOnlyCollection<Guid> ids);

    Task<IReadOnlyList<AutomationTaskDefinition>> GetListPageAsync(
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
        IReadOnlyList<string>? triggers,
        bool? isActive,
        string? cursor,
        int limit,
        bool includeInherited = false,
        UserScopeAccess? scopeAccess = null);
    Task<int> CountAsync(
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
        IReadOnlyList<string>? triggers,
        bool? isActive,
        bool includeInherited = false);
    /// <summary>
    /// Existe outra tarefa ATIVA (não soft-deleted) com esta chave **no mesmo escopo**?
    /// A unicidade é por escopo (cliente/site/agent; global usa o escopo nulo), não
    /// global — a mesma policy pode existir em clientes/sites diferentes.
    /// </summary>
    Task<bool> ExistsKeyAsync(string key, Guid? clientId, Guid? siteId, Guid? agentId, Guid? excludeId = null);

    Task UpdateAsync(AutomationTaskDefinition task);
    Task DeleteAsync(Guid id);
    Task<AutomationTaskDefinition?> RestoreAsync(Guid id);

    /// <summary>
    /// Returns active tasks for an agent, resolving hierarchical scope (Global → Client → Site → Agent).
    /// </summary>
    Task<IReadOnlyList<AutomationTaskDefinition>> GetActiveTasksForAgentAsync(
        Guid agentId,
        Guid? agentSiteId,
        Guid? siteClientId,
        int limit = 200);
}
