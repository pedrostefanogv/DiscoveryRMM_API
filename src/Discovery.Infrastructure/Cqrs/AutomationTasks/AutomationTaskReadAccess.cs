using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Cqrs.AutomationTasks;

/// <summary>
/// Regra única de visibilidade de leitura de tarefas de automação.
///
/// A permissão Automation.View em AccessList só prova que o usuário tem acesso
/// a ALGUM escopo. O recorte efetivo precisa considerar a hierarquia Global →
/// Cliente → Site → Agente: tasks globais são herdadas por qualquer usuário com
/// a permissão; tasks de cliente são visíveis para o cliente ou para quem tem
/// acesso a um site daquele cliente; tasks de site/agente só ficam visíveis para
/// o site ou para o cliente dono do site.
/// </summary>
public static class AutomationTaskReadAccess
{
    public static bool HasAnyAccess(UserScopeAccess access) =>
        access.HasGlobalAccess || access.AllowedClientIds.Count > 0 || access.AllowedSiteIds.Count > 0;

    public static async Task<bool> AllowsAsync(
        UserScopeAccess access,
        AutomationTaskSummaryDto task,
        ISiteRepository siteRepo,
        CancellationToken cancellationToken = default)
    {
        if (!HasAnyAccess(access)) return false;
        if (access.HasGlobalAccess) return true;
        if (task.ScopeType == AppApprovalScopeType.Global) return true;

        switch (task.ScopeType)
        {
            case AppApprovalScopeType.Client:
            {
                var targetClientId = task.ScopeClientId ?? task.ScopeId;
                if (!targetClientId.HasValue) return false;
                if (access.AllowedClientIds.Contains(targetClientId.Value)) return true;
                if (access.AllowedSiteIds.Count == 0) return false;
                var sites = await siteRepo.GetByIdsAsync(access.AllowedSiteIds, includeInactive: true);
                return sites.Any(site => site.ClientId == targetClientId.Value);
            }
            case AppApprovalScopeType.Site:
            case AppApprovalScopeType.Agent:
            {
                var targetSiteId = task.ScopeSiteId
                    ?? (task.ScopeType == AppApprovalScopeType.Site ? task.ScopeId : null);
                if (targetSiteId.HasValue && access.AllowedSiteIds.Contains(targetSiteId.Value)) return true;
                if (task.ScopeClientId.HasValue && access.AllowedClientIds.Contains(task.ScopeClientId.Value)) return true;
                if (targetSiteId.HasValue && access.AllowedClientIds.Count > 0)
                {
                    var targetSite = await siteRepo.GetByIdAsync(targetSiteId.Value);
                    return targetSite is not null && access.AllowedClientIds.Contains(targetSite.ClientId);
                }
                return false;
            }
            default:
                return false;
        }
    }

    public static async Task<bool> AllowsAsync(
        UserScopeAccess access,
        AutomationTaskDefinition task,
        ISiteRepository siteRepo,
        IAgentRepository agentRepo,
        CancellationToken cancellationToken = default)
    {
        if (!HasAnyAccess(access)) return false;
        if (access.HasGlobalAccess) return true;
        if (task.ScopeType == AppApprovalScopeType.Global) return true;

        Guid? clientId = task.ClientId;
        Guid? siteId = task.SiteId;

        if (task.ScopeType == AppApprovalScopeType.Agent && task.AgentId.HasValue)
        {
            var agent = await agentRepo.GetByIdAsync(task.AgentId.Value);
            if (agent is null) return false;
            siteId = agent.SiteId;
        }

        if (siteId.HasValue && !clientId.HasValue)
        {
            var site = await siteRepo.GetByIdAsync(siteId.Value);
            if (site is null) return false;
            clientId = site.ClientId;
        }

        if (task.ScopeType == AppApprovalScopeType.Client && task.ClientId.HasValue)
        {
            if (access.AllowedClientIds.Contains(task.ClientId.Value)) return true;
            if (access.AllowedSiteIds.Count == 0) return false;
            var allowedSites = await siteRepo.GetByIdsAsync(access.AllowedSiteIds, includeInactive: true);
            return allowedSites.Any(site => site.ClientId == task.ClientId.Value);
        }

        if (siteId.HasValue && access.AllowedSiteIds.Contains(siteId.Value)) return true;
        return clientId.HasValue && access.AllowedClientIds.Contains(clientId.Value);
    }

    /// <summary>
    /// Agentes visíveis no escopo do usuário, para filtrar preview-targets e
    /// execuções de uma task herdada/global. Null significa acesso global (sem
    /// filtro); conjunto vazio significa nenhum agente acessível.
    /// </summary>
    public static async Task<HashSet<Guid>?> GetAllowedAgentIdsAsync(
        DiscoveryDbContext db,
        UserScopeAccess access,
        CancellationToken cancellationToken = default)
    {
        if (access.HasGlobalAccess) return null;
        if (!HasAnyAccess(access)) return [];

        var allowedClientIds = access.AllowedClientIds.Distinct().ToArray();
        var allowedSiteIds = access.AllowedSiteIds.Distinct().ToArray();
        var siteIds = await db.Sites.AsNoTracking()
            .Where(site => allowedSiteIds.Contains(site.Id) || allowedClientIds.Contains(site.ClientId))
            .Select(site => site.Id)
            .ToListAsync(cancellationToken);

        // Histórico de execução sobrevive à lixeira do agente; o recorte aqui é de
        // identidade/escopo, não de existência operacional do agente.
        return (await db.Agents.IgnoreQueryFilters().AsNoTracking()
                .Where(agent => siteIds.Contains(agent.SiteId))
                .Select(agent => agent.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }
}
