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
    public static bool TaskBelongsToClient(AutomationTaskDetailDto task, Guid clientId) =>
        task.ScopeType == AppApprovalScopeType.Global
        || task.ScopeClientId == clientId
        || (task.ScopeType == AppApprovalScopeType.Client && task.ScopeId == clientId);

    public static bool ScriptBelongsToClient(AutomationScriptDetailDto script, Guid clientId) =>
        !script.ClientId.HasValue || script.ClientId == clientId;
}
