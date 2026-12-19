using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories;

public class AutomationTaskRepository : IAutomationTaskRepository
{
    private readonly DiscoveryDbContext _db;

    public AutomationTaskRepository(DiscoveryDbContext db) => _db = db;

    public async Task<AutomationTaskDefinition> CreateAsync(AutomationTaskDefinition task)
    {
        task.Id = IdGenerator.NewId();
        task.CreatedAt = DateTime.UtcNow;
        task.UpdatedAt = DateTime.UtcNow;
        task.LastUpdatedAt = DateTime.UtcNow;

        _db.AutomationTaskDefinitions.Add(task);
        await _db.SaveChangesAsync();
        return task;
    }

    public async Task<AutomationTaskDefinition?> GetByIdAsync(Guid id, bool includeInactive = false)
    {
        var query = _db.AutomationTaskDefinitions
            .AsNoTracking()
            .Where(t => t.Id == id && t.DeletedAt == null);
        if (!includeInactive)
            query = query.Where(t => t.IsActive);

        return await query.SingleOrDefaultAsync();
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetNamesByIdsAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();

        var idList = ids.Distinct().ToList();
        var rows = await _db.AutomationTaskDefinitions
            .AsNoTracking()
            .Where(t => idList.Contains(t.Id))
            .Select(t => new { t.Id, t.Name })
            .ToListAsync();

        return rows.ToDictionary(row => row.Id, row => row.Name);
    }

    public async Task<AutomationTaskDefinition?> GetByIdIncludingDeletedAsync(Guid id, bool includeInactive = false)
    {
        // includeInactive is intentionally ignored here: deleted tasks always have IsActive=false,
        // so filtering by IsActive would prevent fetching soft-deleted records.
        return await _db.AutomationTaskDefinitions
            .AsNoTracking()
            .Where(t => t.Id == id)
            .SingleOrDefaultAsync();
    }

    public async Task<IReadOnlyList<AutomationTaskDefinition>> GetListPageAsync(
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
        UserScopeAccess? scopeAccess = null)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var query = await BuildTaskQueryAsync(
            scopeType, scopeId, activeOnly, deletedOnly, includeDeleted,
            search, clientId, siteId, agentId, scopeTypes, actionTypes, triggers, isActive, includeInherited, scopeAccess);

        if (CursorPaginationHelper.TryDecodeCreatedAtCursor(cursor, out var cursorUpdatedAtUtc, out var cursorId))
        {
            query = CursorPaginationHelper.ApplyCreatedAtCursor(
                query, cursorUpdatedAtUtc, cursorId,
                task => task.UpdatedAt, task => task.Id);
        }

        return await query
            .OrderByDescending(t => t.UpdatedAt)
            .ThenByDescending(t => t.Id)
            .Take(safeLimit + 1)
            .ToListAsync();
    }

    private async Task<IQueryable<AutomationTaskDefinition>> BuildTaskQueryAsync(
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
        bool includeInherited,
        UserScopeAccess? scopeAccess = null)
    {
        var query = _db.AutomationTaskDefinitions.AsNoTracking().AsQueryable();

        if (deletedOnly)
            query = query.Where(t => t.DeletedAt != null);
        else if (!includeDeleted)
            query = query.Where(t => t.DeletedAt == null);

        var effectiveAgentId = agentId ?? (scopeType == AppApprovalScopeType.Agent ? scopeId : null);
        var effectiveSiteId = siteId ?? (scopeType == AppApprovalScopeType.Site ? scopeId : null);
        var effectiveClientId = clientId ?? (scopeType == AppApprovalScopeType.Client ? scopeId : null);

        var hasTarget = effectiveAgentId.HasValue || effectiveSiteId.HasValue || effectiveClientId.HasValue;

        if (includeInherited && scopeType != AppApprovalScopeType.Global && hasTarget)
        {
            if (effectiveAgentId.HasValue)
            {
                var targetAgentId = effectiveAgentId.Value;
                // A hierarquia vem do banco (Agente → Site → Cliente). Nunca do
                // clientId/siteId crus da query: um alvo divergente não pode
                // acrescentar outro cliente ao includeInherited.
                var resolved = await _db.Agents.AsNoTracking()
                    .Where(a => a.Id == targetAgentId)
                    .Join(
                        _db.Sites.AsNoTracking(),
                        a => a.SiteId,
                        s => s.Id,
                        (a, s) => new { SiteId = s.Id, s.ClientId })
                    .FirstOrDefaultAsync();

                if (resolved is null)
                {
                    query = query.Where(_ => false);
                }
                else
                {
                    query = query.Where(t =>
                        t.ScopeType == AppApprovalScopeType.Global
                        || (t.ScopeType == AppApprovalScopeType.Client && t.ClientId == resolved.ClientId)
                        || (t.ScopeType == AppApprovalScopeType.Site && t.SiteId == resolved.SiteId)
                        || (t.ScopeType == AppApprovalScopeType.Agent && t.AgentId == targetAgentId));
                }
            }
            else if (effectiveSiteId.HasValue)
            {
                var targetSiteId = effectiveSiteId.Value;
                var resolvedClientId = await _db.Sites.AsNoTracking()
                    .Where(s => s.Id == targetSiteId)
                    .Select(s => (Guid?)s.ClientId)
                    .FirstOrDefaultAsync();

                if (!resolvedClientId.HasValue)
                {
                    query = query.Where(_ => false);
                }
                else
                {
                    var resolvedClientForSite = resolvedClientId.Value;
                    query = query.Where(t =>
                        t.ScopeType == AppApprovalScopeType.Global
                        || (t.ScopeType == AppApprovalScopeType.Client && t.ClientId == resolvedClientForSite)
                        || (t.ScopeType == AppApprovalScopeType.Site && t.SiteId == targetSiteId));
                }
            }
            else if (effectiveClientId.HasValue)
            {
                var targetClientId = effectiveClientId.Value;
                query = query.Where(t =>
                    t.ScopeType == AppApprovalScopeType.Global
                    || (t.ScopeType == AppApprovalScopeType.Client && t.ClientId == targetClientId));
            }
        }
        else if (scopeType.HasValue)
        {
            query = query.Where(t => t.ScopeType == scopeType.Value);
            switch (scopeType.Value)
            {
                case AppApprovalScopeType.Client:
                    if (effectiveClientId.HasValue)
                        query = query.Where(t => t.ClientId == effectiveClientId.Value);
                    break;
                case AppApprovalScopeType.Site:
                    if (effectiveSiteId.HasValue)
                    {
                        var targetSiteId = effectiveSiteId.Value;
                        query = query.Where(t => t.SiteId == targetSiteId);
                    }
                    else if (effectiveClientId.HasValue)
                    {
                        var targetClientId = effectiveClientId.Value;
                        var clientSiteIds = _db.Sites.AsNoTracking()
                            .Where(s => s.ClientId == targetClientId)
                            .Select(s => s.Id);
                        query = query.Where(t => t.SiteId.HasValue && clientSiteIds.Contains(t.SiteId.Value));
                    }
                    break;
                case AppApprovalScopeType.Agent:
                    if (effectiveAgentId.HasValue)
                    {
                        var targetAgentId = effectiveAgentId.Value;
                        query = query.Where(t => t.AgentId == targetAgentId);
                    }
                    else if (effectiveSiteId.HasValue)
                    {
                        var targetSiteId = effectiveSiteId.Value;
                        var siteAgentIds = _db.Agents.AsNoTracking()
                            .Where(a => a.SiteId == targetSiteId)
                            .Select(a => a.Id);
                        query = query.Where(t => t.AgentId.HasValue && siteAgentIds.Contains(t.AgentId.Value));
                    }
                    else if (effectiveClientId.HasValue)
                    {
                        var targetClientId = effectiveClientId.Value;
                        var clientAgentIds = _db.Agents.AsNoTracking()
                            .Join(
                                _db.Sites.AsNoTracking().Where(s => s.ClientId == targetClientId),
                                a => a.SiteId,
                                s => s.Id,
                                (a, _) => a.Id);
                        query = query.Where(t => t.AgentId.HasValue && clientAgentIds.Contains(t.AgentId.Value));
                    }
                    break;
            }
        }
        else
        {
            if (effectiveAgentId.HasValue)
            {
                var targetAgentId = effectiveAgentId.Value;
                query = query.Where(t => t.AgentId == targetAgentId);
            }
            else if (effectiveSiteId.HasValue)
            {
                var targetSiteId = effectiveSiteId.Value;
                query = query.Where(t => t.SiteId == targetSiteId);
            }
            else if (effectiveClientId.HasValue)
            {
                var targetClientId = effectiveClientId.Value;
                query = query.Where(t => t.ClientId == targetClientId);
            }
        }

        // Recorte por Automation.View (AccessList): a checagem do controller só
        // garante que o usuário tem a permissão em ALGUM escopo. O filtro entra
        // antes de cursor/ordenação/Take para não vazar nem a contagem da página.
        if (scopeAccess is not null && !scopeAccess.HasGlobalAccess)
        {
            var allowedClientIds = scopeAccess.AllowedClientIds.Distinct().ToArray();
            var allowedSiteIds = scopeAccess.AllowedSiteIds.Distinct().ToArray();

            if (allowedClientIds.Length == 0 && allowedSiteIds.Length == 0)
            {
                query = query.Where(_ => false);
            }
            else
            {
                // Um grant de site só pode revelar tasks de CLIENTE do cliente pai
                // desse site; não pode liberar os outros sites do mesmo cliente.
                var clientIdsFromAllowedSites = await _db.Sites.AsNoTracking()
                    .Where(site => allowedSiteIds.Contains(site.Id))
                    .Select(site => site.ClientId)
                    .Distinct()
                    .ToArrayAsync();
                var allowedClientIdsForClientTasks = allowedClientIds
                    .Concat(clientIdsFromAllowedSites)
                    .Distinct()
                    .ToArray();

                query = query.Where(t =>
                    t.ScopeType == AppApprovalScopeType.Global
                    || (t.ScopeType == AppApprovalScopeType.Client && t.ClientId.HasValue
                        && allowedClientIdsForClientTasks.Contains(t.ClientId.Value))
                    || (t.ScopeType == AppApprovalScopeType.Site && t.SiteId.HasValue
                        && (allowedSiteIds.Contains(t.SiteId.Value)
                            || _db.Sites.Any(site => site.Id == t.SiteId.Value
                                && allowedClientIds.Contains(site.ClientId))))
                    || (t.ScopeType == AppApprovalScopeType.Agent && t.AgentId.HasValue
                        && _db.Agents.IgnoreQueryFilters().Any(agent => agent.Id == t.AgentId.Value
                            && (allowedSiteIds.Contains(agent.SiteId)
                                || _db.Sites.Any(site => site.Id == agent.SiteId
                                    && allowedClientIds.Contains(site.ClientId))))));
            }
        }

        if (activeOnly)
            query = query.Where(t => t.IsActive);

        return ApplyAdvancedFilters(query, search, scopeTypes, actionTypes, triggers, isActive);
    }

    public async Task<int> CountAsync(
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
        bool includeInherited = false)
    {
        var query = await BuildTaskQueryAsync(
            scopeType, scopeId, activeOnly, deletedOnly, includeDeleted,
            search, clientId, siteId, agentId, scopeTypes, actionTypes, triggers, isActive, includeInherited);

        return await query.CountAsync();
    }

    private static IQueryable<AutomationTaskDefinition> ApplyAdvancedFilters(
        IQueryable<AutomationTaskDefinition> query,
        string? search,
        IReadOnlyList<AppApprovalScopeType>? scopeTypes,
        IReadOnlyList<AutomationTaskActionType>? actionTypes,
        IReadOnlyList<string>? triggers,
        bool? isActive)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(t =>
                EF.Functions.ILike(t.Name, pattern)
                || (t.Description != null && EF.Functions.ILike(t.Description, pattern))
                || (t.PackageId != null && EF.Functions.ILike(t.PackageId, pattern))
                || (t.CommandPayload != null && EF.Functions.ILike(t.CommandPayload, pattern)));
        }

        if (scopeTypes is { Count: > 0 })
            query = query.Where(t => scopeTypes.Contains(t.ScopeType));

        if (actionTypes is { Count: > 0 })
            query = query.Where(t => actionTypes.Contains(t.ActionType));

        // Trigger: OR entre as flags selecionadas. Valor desconhecido não casa com nada.
        if (triggers is { Count: > 0 })
        {
            var immediate = Enumerable.Contains(triggers, "Immediate", StringComparer.OrdinalIgnoreCase);
            var recurring = Enumerable.Contains(triggers, "Recurring", StringComparer.OrdinalIgnoreCase);
            var onUserLogin = Enumerable.Contains(triggers, "OnUserLogin", StringComparer.OrdinalIgnoreCase);
            var onAgentCheckIn = Enumerable.Contains(triggers, "OnAgentCheckIn", StringComparer.OrdinalIgnoreCase);

            query = query.Where(t =>
                (immediate && t.TriggerImmediate)
                || (recurring && t.TriggerRecurring)
                || (onUserLogin && t.TriggerOnUserLogin)
                || (onAgentCheckIn && t.TriggerOnAgentCheckIn));
        }

        if (isActive.HasValue)
            query = query.Where(t => t.IsActive == isActive.Value);

        return query;
    }

    /// <inheritdoc />
    public Task<bool> ExistsKeyAsync(string key, Guid? clientId, Guid? siteId, Guid? agentId, Guid? excludeId = null)
    {
        var normalized = key.Trim().ToLowerInvariant();

        // Unicidade por escopo + só tarefas ativas: tarefa excluída não bloqueia o
        // reuso da chave, e a mesma policy pode ser criada em outro cliente/site.
        // O índice ux_automation_task_definitions_scope_key (M254) garante o mesmo
        // critério no banco (parcial: key IS NOT NULL AND deleted_at IS NULL).
        return _db.AutomationTaskDefinitions
            .AsNoTracking()
            .AnyAsync(task =>
                task.Key == normalized
                && task.DeletedAt == null
                && task.ClientId == clientId
                && task.SiteId == siteId
                && task.AgentId == agentId
                && (excludeId == null || task.Id != excludeId.Value));
    }

    public async Task UpdateAsync(AutomationTaskDefinition task)
    {
        var existing = await _db.AutomationTaskDefinitions.SingleOrDefaultAsync(t => t.Id == task.Id);
        if (existing is null)
            return;

        existing.Name = task.Name;
        existing.Description = task.Description;
        existing.ActionType = task.ActionType;
        existing.InstallationType = task.InstallationType;
        existing.PackageId = task.PackageId;
        // Autorização do pacote avaliada no serviço (policy sobrepõe a loja):
        // sem esta cópia o campo seria descartado no PUT.
        existing.PackageAuthorized = task.PackageAuthorized;
        existing.PackageWarning = task.PackageWarning;
        existing.ScriptId = task.ScriptId;
        existing.CommandPayload = task.CommandPayload;
        existing.ScopeType = task.ScopeType;
        existing.ClientId = task.ClientId;
        existing.SiteId = task.SiteId;
        existing.AgentId = task.AgentId;
        existing.IncludeTagsJson = task.IncludeTagsJson;
        existing.ExcludeTagsJson = task.ExcludeTagsJson;
        existing.TriggerImmediate = task.TriggerImmediate;
        existing.TriggerRecurring = task.TriggerRecurring;
        existing.TriggerOnUserLogin = task.TriggerOnUserLogin;
        existing.TriggerOnAgentCheckIn = task.TriggerOnAgentCheckIn;
        existing.ScheduleCron = task.ScheduleCron;
        existing.RequiresApproval = task.RequiresApproval;
        // NotificationMode/ToastTiming TÊM de estar nesta lista: GetByIdAsync usa
        // AsNoTracking, então a entidade que o serviço muta chega aqui DESTACADA e
        // só o que é copiado explicitamente é persistido. Sem estas duas linhas o
        // modo escolhido na UI era descartado em silêncio — a tarefa continuava em
        // "Prompt PSADT" e o agente seguia exibindo o Welcome, mesmo com o PUT
        // respondendo sucesso (só RequiresApproval mudava).
        existing.NotificationMode = task.NotificationMode;
        existing.ToastTiming = task.ToastTiming;
        // Mesmo motivo das linhas acima: sem esta cópia o campo do coletor
        // escolhido na UI seria descartado no PUT.
        existing.CollectorFieldDefinitionId = task.CollectorFieldDefinitionId;
        existing.WriteOutputToNote = task.WriteOutputToNote;
        existing.TaskRespectMaintenanceWindow = task.TaskRespectMaintenanceWindow;
        existing.ExecutionOrder = task.ExecutionOrder;
        existing.Key = task.Key;
        existing.AllowDefer = task.AllowDefer;
        existing.CloseProcessesJson = task.CloseProcessesJson;
        existing.UserPromptTimeoutSeconds = task.UserPromptTimeoutSeconds;
        existing.IsActive = task.IsActive;
        existing.LastUpdatedAt = DateTime.UtcNow;
        existing.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
    }

    public async Task DeleteAsync(Guid id)
    {
        var existing = await _db.AutomationTaskDefinitions.SingleOrDefaultAsync(t => t.Id == id && t.DeletedAt == null);
        if (existing is null)
            return;

        var now = DateTime.UtcNow;
        existing.IsActive = false;
        existing.DeletedAt = now;
        existing.LastUpdatedAt = now;
        existing.UpdatedAt = now;

        await _db.SaveChangesAsync();
    }

    public async Task<AutomationTaskDefinition?> RestoreAsync(Guid id)
    {
        var existing = await _db.AutomationTaskDefinitions.SingleOrDefaultAsync(t => t.Id == id && t.DeletedAt != null);
        if (existing is null)
            return null;

        var now = DateTime.UtcNow;
        existing.DeletedAt = null;
        existing.IsActive = true;
        existing.LastUpdatedAt = now;
        existing.UpdatedAt = now;

        await _db.SaveChangesAsync();
        return existing;
    }

    public async Task<IReadOnlyList<AutomationTaskDefinition>> GetActiveTasksForAgentAsync(
        Guid agentId,
        Guid? agentSiteId,
        Guid? siteClientId,
        int limit = 200)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);

        var query = _db.AutomationTaskDefinitions
            .AsNoTracking()
            .Where(t => t.DeletedAt == null && t.IsActive);

        // Hierarchical scope resolution: Global(0) -> Client(1) -> Site(2) -> Agent(3)
        query = query.Where(t =>
            t.ScopeType == AppApprovalScopeType.Global
            || (t.ScopeType == AppApprovalScopeType.Client && siteClientId.HasValue && t.ClientId == siteClientId.Value)
            || (t.ScopeType == AppApprovalScopeType.Site && agentSiteId.HasValue && t.SiteId == agentSiteId.Value)
            || (t.ScopeType == AppApprovalScopeType.Agent && t.AgentId == agentId));

        return await query
            .OrderByDescending(t => t.UpdatedAt)
            .ThenByDescending(t => t.Id)
            .Take(safeLimit + 1)
            .ToListAsync();
    }
}
