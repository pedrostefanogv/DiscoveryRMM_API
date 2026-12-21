using Discovery.Core.DTOs;
using Discovery.Core.Enums;

namespace Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;

/// <summary>
/// Valida que a task/script carregada pertence ao tenant do alvo da execução.
/// A checagem de acesso ao agente/rota não autoresolve o objeto referenciado:
/// um usuário com Automation.Execute em A poderia usar um script/task de B por ID.
/// </summary>
internal static class AutomationExecutionScopeGuard
{
    public static bool TaskBelongsToClient(AutomationTaskDetailDto task, Guid clientId, Guid? siteId = null, Guid? agentId = null) =>
        task.ScopeType switch
        {
            AppApprovalScopeType.Global => true,
            AppApprovalScopeType.Client => task.ScopeId == clientId
                || (!task.ScopeId.HasValue && task.ScopeClientId == clientId),
            AppApprovalScopeType.Site => siteId.HasValue
                && task.ScopeId == siteId.Value
                && (!task.ScopeClientId.HasValue || task.ScopeClientId == clientId),
            AppApprovalScopeType.Agent => agentId.HasValue
                && task.ScopeId == agentId.Value
                && (!task.ScopeClientId.HasValue || task.ScopeClientId == clientId),
            _ => false
        };

    public static bool ScriptBelongsToClient(AutomationScriptDetailDto script, Guid clientId) =>
        !script.ClientId.HasValue || script.ClientId == clientId;
}
