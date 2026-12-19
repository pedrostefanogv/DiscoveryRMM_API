using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;

namespace Discovery.Infrastructure.Cqrs.AutomationScripts;

/// <summary>
/// Regra única de visibilidade dos scripts de automação.
/// Scripts têm apenas ClientId: null significa script global (compartilhado por
/// qualquer usuário com Automation.View); os demais pertencem ao cliente e são
/// herdados pelos usuários com acesso a qualquer site desse cliente.
/// </summary>
public static class AutomationScriptReadAccess
{
    public static bool HasAnyAccess(UserScopeAccess access) =>
        access.HasGlobalAccess || access.AllowedClientIds.Count > 0 || access.AllowedSiteIds.Count > 0;

    public static async Task<bool> AllowsAsync(
        UserScopeAccess access,
        Guid? scriptClientId,
        ISiteRepository siteRepo,
        CancellationToken cancellationToken = default)
    {
        if (!HasAnyAccess(access)) return false;
        if (access.HasGlobalAccess) return true;
        if (!scriptClientId.HasValue) return true;
        if (access.AllowedClientIds.Contains(scriptClientId.Value)) return true;
        if (access.AllowedSiteIds.Count == 0) return false;

        var allowedSites = await siteRepo.GetByIdsAsync(access.AllowedSiteIds, includeInactive: true);
        return allowedSites.Any(site => site.ClientId == scriptClientId.Value);
    }
}
