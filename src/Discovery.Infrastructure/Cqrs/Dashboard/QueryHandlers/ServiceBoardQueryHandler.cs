using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Dashboard.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Cqrs.Dashboard.QueryHandlers;

/// <summary>
/// Handler do Service Board (cockpit operacional multi-departamental):
/// • ticket     — chamados ativos (ClosedAt/DeletedAt nulos) com WorkflowState, SLA, departamento, responsável e flags de acesso;
/// • automation — execuções recentes (24h) de automação em falha ou andamento;
/// • patch      — agentes com patches pendentes (IsPresent &amp;&amp; IsPending não negado) com idade real via FirstSeenAt;
/// • alert      — alertas reais de monitoramento (AgentSensorStates Failing/Warning não silenciados).
///
/// Segurança: autorização composta (aceita qualquer permissão de leitura das 4 fontes)
/// com isolamento multi-tenant e filtragem por fonte via IScopeContext (SQL pushdown).
/// </summary>
public sealed class GetServiceBoardQueryHandler(
    DiscoveryDbContext db,
    IScopeContext scopeContext
) : IRequestHandler<GetServiceBoardQuery, Result<ServiceBoardDto>>
{
    public const string KindTicket = "ticket";
    public const string KindAutomation = "automation";
    public const string KindPatch = "patch";
    public const string KindAlert = "alert";

    private const string AiEscalationMarker = "[Escalonamento IA]";

    internal static int PriorityRank(string? priority)
    {
        if (string.IsNullOrWhiteSpace(priority)) return 1;
        var p = priority.Trim().ToLowerInvariant();
        if (p is "critical" or "crítica" or "critica" or "urgent" or "urgente" or "error") return 5;
        if (p is "high" or "alta" or "warning") return 4;
        if (p is "normal" or "medium" or "média" or "media" or "info") return 3;
        if (p is "low" or "baixa" or "success") return 2;
        return 1;
    }

    internal static int SlaSortRank(string? slaStatus) => slaStatus switch
    {
        "breached" => 4,
        "at_risk" => 3,
        "ok" => 2,
        "paused" => 1,
        _ => 0
    };

    private static bool HasAnyAccess(UserScopeAccess access) =>
        access.HasGlobalAccess || access.AllowedClientIds.Count > 0 || access.AllowedSiteIds.Count > 0;

    private static bool IsAiEscalatedTitle(string? title) =>
        !string.IsNullOrEmpty(title) &&
        title.Contains(AiEscalationMarker, StringComparison.OrdinalIgnoreCase);

    private static bool ScopeAllows(UserScopeAccess access, Guid? clientId, Guid? siteId)
    {
        if (!HasAnyAccess(access)) return false;
        if (access.HasGlobalAccess) return true;
        if (siteId.HasValue && siteId.Value != Guid.Empty)
        {
            return TenantScopePolicy.Allows(access, clientId ?? Guid.Empty, siteId.Value);
        }
        return clientId.HasValue && clientId.Value != Guid.Empty && access.AllowedClientIds.Contains(clientId.Value);
    }

    private static string? ComputeSlaStatus(
        DateTime now,
        bool isPaused,
        bool slaBreached,
        DateTime? slaExpiresAt,
        DateTime? slaFirstResponseExpiresAt,
        DateTime? firstRespondedAt)
    {
        if (isPaused)
            return "paused";

        if (slaBreached ||
            (slaExpiresAt.HasValue && slaExpiresAt.Value <= now) ||
            (!firstRespondedAt.HasValue && slaFirstResponseExpiresAt.HasValue && slaFirstResponseExpiresAt.Value <= now))
        {
            return "breached";
        }

        if ((slaExpiresAt.HasValue && (slaExpiresAt.Value - now).TotalHours <= 4) ||
            (!firstRespondedAt.HasValue && slaFirstResponseExpiresAt.HasValue && (slaFirstResponseExpiresAt.Value - now).TotalHours <= 2))
        {
            return "at_risk";
        }

        if (slaExpiresAt.HasValue || slaFirstResponseExpiresAt.HasValue)
            return "ok";

        return null;
    }

    private static bool MatchesSeverity(string? priority, string? severityFilter)
    {
        if (string.IsNullOrWhiteSpace(severityFilter)) return true;
        var rank = PriorityRank(priority);
        return severityFilter.Trim().ToLowerInvariant() switch
        {
            "urgent" => rank >= 4,
            "critical" => rank >= 5,
            "high" => rank == 4,
            "normal" => rank == 3,
            "low" => rank <= 2,
            _ => true
        };
    }

    private static HashSet<string> ParseKinds(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(part.ToLowerInvariant());
        }
        return set;
    }

    private static string NormalizeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var normalized = value.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string ComputeETag(
        Guid? userId,
        GetServiceBoardQuery query,
        ServiceBoardCountsDto counts,
        int filteredTotal,
        ServiceBoardKpisDto kpis,
        IReadOnlyList<ServiceBoardItemDto> items,
        ServiceBoardManagerSummaryDto? manager)
    {
        var sb = new StringBuilder(256);
        sb.Append(userId?.ToString("N") ?? "anon").Append('|');
        sb.Append(query.ClientId).Append('|').Append(query.SiteId).Append('|');
        sb.Append(query.DepartmentId).Append('|').Append(query.AssignedToUserId).Append('|');
        sb.Append(query.Lens).Append('|').Append(query.Kinds).Append('|');
        sb.Append(query.Severity).Append('|').Append(query.SlaStatus).Append('|');
        sb.Append(query.Search).Append('|').Append(query.Page).Append('|').Append(query.Limit).Append('|');
        sb.Append(counts.Ticket).Append(':').Append(counts.Automation).Append(':')
          .Append(counts.Patch).Append(':').Append(counts.Alert).Append('|');
        sb.Append(filteredTotal).Append('|');
        sb.Append(kpis.SlaBreached).Append(':').Append(kpis.SlaAtRisk).Append(':')
          .Append(kpis.Unassigned).Append(':').Append(kpis.AiEscalated).Append(':')
          .Append(kpis.Mine).Append(':').Append(kpis.Paused).Append(':').Append(kpis.WithoutWorklog).Append('|');

        foreach (var item in items)
        {
            sb.Append(item.Kind).Append(':').Append(item.Id.ToString("N")).Append(':')
              .Append(item.Status).Append(':').Append(item.Priority).Append(':')
              .Append(item.SlaStatus).Append(':').Append(item.AssignedToUserId?.ToString("N")).Append(':')
              .Append(item.HasWorklog ? '1' : '0').Append(':')
              .Append(item.UpdatedAtUtc?.Ticks ?? 0).Append(';');
        }

        if (manager is not null)
        {
            sb.Append("|M:").Append(manager.OpenTicketsCount).Append(':')
              .Append(manager.SlaBreachedCount).Append(':')
              .Append(manager.TicketsWithoutWorklogCount).Append(':')
              .Append(manager.AiEscalatedOpenCount).Append(':')
              .Append(manager.AiEscalatedResolvedLast30dCount);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return $"W/\"{Convert.ToHexString(hash, 0, 12).ToLowerInvariant()}\"";
    }

    public async ValueTask<Result<ServiceBoardDto>> Handle(GetServiceBoardQuery query, CancellationToken ct)
    {
        var ticketAccess = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.View);
        var ticketExecuteAccess = await scopeContext.GetAccessAsync(ResourceType.Tickets, ActionType.Execute);
        var automationAccess = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.View);
        var patchAccess = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.View);
        var sensorAccess = await scopeContext.GetAccessAsync(ResourceType.Sensors, ActionType.View);
        var reportsAccess = await scopeContext.GetAccessAsync(ResourceType.Reports, ActionType.View);
        var dashboardAccess = await scopeContext.GetAccessAsync(ResourceType.Dashboard, ActionType.View);

        var allowedKinds = new List<string>(4);
        if (HasAnyAccess(ticketAccess)) allowedKinds.Add(KindTicket);
        if (HasAnyAccess(automationAccess)) allowedKinds.Add(KindAutomation);
        if (HasAnyAccess(patchAccess)) allowedKinds.Add(KindPatch);
        if (HasAnyAccess(sensorAccess)) allowedKinds.Add(KindAlert);

        if (allowedKinds.Count == 0)
        {
            return Result<ServiceBoardDto>.Failure(
                Error.Forbidden("Você não tem permissão para visualizar nenhuma fila do Service Board."));
        }

        var now = DateTime.UtcNow;
        var pageSize = Math.Clamp(query.Limit, 1, 200);
        var page = Math.Max(1, query.Page);
        var currentUserId = scopeContext.UserId;

        // Valida escopo de cliente/site solicitado contra a união de acessos permitidos (SQL pushdown leve).
        Guid? resolvedSiteClientId = null;
        if (query.SiteId.HasValue)
        {
            resolvedSiteClientId = await db.Sites.AsNoTracking()
                .Where(s => s.Id == query.SiteId.Value)
                .Select(s => (Guid?)s.ClientId)
                .FirstOrDefaultAsync(ct);

            var siteAllowed =
                ScopeAllows(ticketAccess, resolvedSiteClientId, query.SiteId.Value) ||
                ScopeAllows(automationAccess, resolvedSiteClientId, query.SiteId.Value) ||
                ScopeAllows(patchAccess, resolvedSiteClientId, query.SiteId.Value) ||
                ScopeAllows(sensorAccess, resolvedSiteClientId, query.SiteId.Value);

            if (!siteAllowed)
                return Result<ServiceBoardDto>.Failure(Error.Forbidden("Você não tem acesso a este site."));
        }
        else if (query.ClientId.HasValue)
        {
            var clientSitesAllowed = await db.Sites.AsNoTracking()
                .Where(s => s.ClientId == query.ClientId.Value)
                .Select(s => s.Id)
                .ToListAsync(ct);

            bool ClientAllowedBy(UserScopeAccess acc) =>
                acc.HasGlobalAccess ||
                acc.AllowedClientIds.Contains(query.ClientId.Value) ||
                clientSitesAllowed.Any(sid => acc.AllowedSiteIds.Contains(sid));

            if (!ClientAllowedBy(ticketAccess) &&
                !ClientAllowedBy(automationAccess) &&
                !ClientAllowedBy(patchAccess) &&
                !ClientAllowedBy(sensorAccess))
            {
                return Result<ServiceBoardDto>.Failure(Error.Forbidden("Você não tem acesso a este cliente."));
            }
        }

        var effectiveSiteId = query.SiteId;
        var effectiveClientId = query.ClientId;
        if (effectiveSiteId.HasValue && resolvedSiteClientId.HasValue)
        {
            effectiveClientId = effectiveClientId.HasValue && effectiveClientId.Value != resolvedSiteClientId.Value
                ? effectiveClientId // escopo inconsistente: nenhum item casa
                : resolvedSiteClientId.Value;
        }

        // Resolve departamentos do usuário (com herança de 1 salto de global -> cliente).
        var allDepartments = await db.Departments.AsNoTracking()
            .Select(d => new { d.Id, d.Name, d.ClientId, d.InheritFromGlobalId, d.CanExecuteOnMachines, d.IsActive })
            .ToListAsync(ct);
        var deptById = allDepartments.ToDictionary(d => d.Id);

        var myDepartmentIds = new HashSet<Guid>();
        if (currentUserId.HasValue)
        {
            var directDeptIds = await db.DepartmentMembers.AsNoTracking()
                .Where(m => m.UserId == currentUserId.Value && m.IsActive)
                .Select(m => m.DepartmentId)
                .Distinct()
                .ToListAsync(ct);

            foreach (var did in directDeptIds)
            {
                if (deptById.TryGetValue(did, out var d) && d.IsActive)
                    myDepartmentIds.Add(did);
            }

            // Herança de 1 salto: departamentos de cliente que herdam de um global onde o usuário é membro.
            foreach (var d in allDepartments)
            {
                if (d.IsActive && d.ClientId.HasValue && d.InheritFromGlobalId.HasValue &&
                    deptById.TryGetValue(d.InheritFromGlobalId.Value, out var parent) &&
                    parent.ClientId == null && parent.IsActive &&
                    directDeptIds.Contains(parent.Id))
                {
                    myDepartmentIds.Add(d.Id);
                }
            }
        }

        bool DepartmentCanExecute(Guid? deptId)
        {
            if (!deptId.HasValue || !deptById.TryGetValue(deptId.Value, out var d)) return false;
            if (d.CanExecuteOnMachines) return true;
            if (d.InheritFromGlobalId.HasValue && deptById.TryGetValue(d.InheritFromGlobalId.Value, out var parent))
                return parent.CanExecuteOnMachines;
            return false;
        }

        var requestedKinds = ParseKinds(query.Kinds);
        var lens = query.Lens?.Trim().ToLowerInvariant();
        var searchTerm = NormalizeToken(query.Search);
        var slaFilter = query.SlaStatus?.Trim().ToLowerInvariant();

        var allItems = new List<ServiceBoardItemDto>();
        int ticketCount = 0, automationCount = 0, patchCount = 0, alertCount = 0;

        int kpiSlaBreached = 0, kpiSlaAtRisk = 0, kpiUnassigned = 0,
            kpiAiEscalated = 0, kpiMine = 0, kpiMyDepartments = 0,
            kpiPaused = 0, kpiWithoutWorklog = 0;

        // Para Modo Gestor (Fase 3): apenas se solicitado e usuário possui Reports.View ou Dashboard.View.
        var canViewManagerMetrics = query.IncludeManagerMetrics &&
                                    (HasAnyAccess(reportsAccess) || dashboardAccess.HasGlobalAccess);
        ServiceBoardManagerSummaryDto? managerSummary = null;

        // Dicionários lazy carregados apenas para IDs efetivamente presentes nas linhas filtradas.
        var clientIdsNeeded = new HashSet<Guid>();
        var siteIdsNeeded = new HashSet<Guid>();
        var agentIdsNeeded = new HashSet<Guid>();
        var userIdsNeeded = new HashSet<Guid>();
        var clientUserIdsNeeded = new HashSet<Guid>();
        var ticketRequesters = new Dictionary<Guid, (Guid? UserId, Guid? ClientUserId)>();

        // ── 1. Tickets ativos (SQL pushdown) ─────────────────────────────────
        if (HasAnyAccess(ticketAccess))
        {
            var ticketQuery = db.Tickets.AsNoTracking()
                .Where(t => t.ClosedAt == null && t.DeletedAt == null);

            if (!ticketAccess.HasGlobalAccess)
            {
                var allowedClients = ticketAccess.AllowedClientIds.ToList();
                var allowedSites = ticketAccess.AllowedSiteIds.ToList();
                ticketQuery = ticketQuery.Where(t =>
                    allowedClients.Contains(t.ClientId) ||
                    (t.SiteId.HasValue && allowedSites.Contains(t.SiteId.Value)));
            }

            if (effectiveSiteId.HasValue)
                ticketQuery = ticketQuery.Where(t => t.SiteId == effectiveSiteId.Value);
            else if (effectiveClientId.HasValue)
                ticketQuery = ticketQuery.Where(t => t.ClientId == effectiveClientId.Value);

            if (query.DepartmentId.HasValue)
                ticketQuery = ticketQuery.Where(t => t.DepartmentId == query.DepartmentId.Value);

            var ticketRows = await ticketQuery
                .Select(t => new
                {
                    t.Id,
                    t.Title,
                    t.Priority,
                    t.ClientId,
                    t.SiteId,
                    t.AgentId,
                    t.DepartmentId,
                    t.WorkflowStateId,
                    t.AssignedToUserId,
                    t.RequesterUserId,
                    t.RequesterClientUserId,
                    t.SlaExpiresAt,
                    t.SlaBreached,
                    t.SlaFirstResponseExpiresAt,
                    t.FirstRespondedAt,
                    t.SlaHoldStartedAt,
                    t.CreatedAt,
                    t.UpdatedAt
                })
                .ToListAsync(ct);

            // Busca WorkflowStates apenas dos IDs presentes.
            var stateIds = ticketRows.Select(t => t.WorkflowStateId).Where(id => id != Guid.Empty).Distinct().ToList();
            var statesById = stateIds.Count == 0
                ? new Dictionary<Guid, Discovery.Core.Entities.WorkflowState>()
                : await db.WorkflowStates.AsNoTracking()
                    .Where(s => stateIds.Contains(s.Id))
                    .ToDictionaryAsync(s => s.Id, ct);

            // Verifica quais tickets abertos já possuem ao menos 1 worklog (1 única query IN).
            var ticketIds = ticketRows.Select(t => t.Id).ToList();
            var ticketsWithWorklog = ticketIds.Count == 0
                ? new HashSet<Guid>()
                : (await db.TicketWorklogs.AsNoTracking()
                    .Where(w => ticketIds.Contains(w.TicketId))
                    .Select(w => w.TicketId)
                    .Distinct()
                    .ToListAsync(ct))
                .ToHashSet();

            // Agrega saúde por departamento para o Modo Gestor (antes da filtragem de lente/busca).
            var deptHealthAcc = new Dictionary<Guid, (int Open, int Breached, int Unassigned, int NoWorklog)>();
            int noDeptOpen = 0, noDeptBreached = 0, noDeptUnassigned = 0, noDeptNoWorklog = 0;
            int totalWithSla = 0, totalSlaOkOrPaused = 0;

            foreach (var t in ticketRows)
            {
                ticketCount++;
                var wf = statesById.GetValueOrDefault(t.WorkflowStateId);
                var isPaused = (wf?.PausesSla ?? false) || t.SlaHoldStartedAt.HasValue;
                var slaStatus = ComputeSlaStatus(now, isPaused, t.SlaBreached, t.SlaExpiresAt, t.SlaFirstResponseExpiresAt, t.FirstRespondedAt);
                var isAiEscalated = IsAiEscalatedTitle(t.Title);
                var isUnassigned = !t.AssignedToUserId.HasValue;
                var isMine = currentUserId.HasValue && t.AssignedToUserId == currentUserId.Value;
                var isMyDept = t.DepartmentId.HasValue && myDepartmentIds.Contains(t.DepartmentId.Value);
                var hasWorklog = ticketsWithWorklog.Contains(t.Id);

                if (slaStatus == "breached") kpiSlaBreached++;
                if (slaStatus == "at_risk") kpiSlaAtRisk++;
                if (slaStatus == "paused") kpiPaused++;
                if (isUnassigned) kpiUnassigned++;
                if (isAiEscalated) kpiAiEscalated++;
                if (isMine) kpiMine++;
                if (isMyDept) kpiMyDepartments++;
                if (!hasWorklog) kpiWithoutWorklog++;

                if (canViewManagerMetrics)
                {
                    if (slaStatus is not null)
                    {
                        totalWithSla++;
                        if (slaStatus != "breached") totalSlaOkOrPaused++;
                    }

                    if (t.DepartmentId.HasValue)
                    {
                        var cur = deptHealthAcc.GetValueOrDefault(t.DepartmentId.Value);
                        deptHealthAcc[t.DepartmentId.Value] = (
                            cur.Open + 1,
                            cur.Breached + (slaStatus == "breached" ? 1 : 0),
                            cur.Unassigned + (isUnassigned ? 1 : 0),
                            cur.NoWorklog + (hasWorklog ? 0 : 1));
                    }
                    else
                    {
                        noDeptOpen++;
                        if (slaStatus == "breached") noDeptBreached++;
                        if (isUnassigned) noDeptUnassigned++;
                        if (!hasWorklog) noDeptNoWorklog++;
                    }
                }

                // Coleta IDs para lookup único (evita ToListAsync global).
                clientIdsNeeded.Add(t.ClientId);
                if (t.SiteId.HasValue) siteIdsNeeded.Add(t.SiteId.Value);
                if (t.AgentId.HasValue) agentIdsNeeded.Add(t.AgentId.Value);
                if (t.AssignedToUserId.HasValue) userIdsNeeded.Add(t.AssignedToUserId.Value);
                if (t.RequesterUserId.HasValue) userIdsNeeded.Add(t.RequesterUserId.Value);
                if (t.RequesterClientUserId.HasValue) clientUserIdsNeeded.Add(t.RequesterClientUserId.Value);
                if (t.RequesterUserId.HasValue || t.RequesterClientUserId.HasValue)
                    ticketRequesters[t.Id] = (t.RequesterUserId, t.RequesterClientUserId);

                var canTreat = ticketAccess.HasGlobalAccess || isMyDept;
                var canExec = canTreat &&
                              DepartmentCanExecute(t.DepartmentId) &&
                              ScopeAllows(ticketExecuteAccess, t.ClientId, t.SiteId);

                var statusLabel = wf is not null && !string.IsNullOrWhiteSpace(wf.Name) ? wf.Name : "open";
                var updatedAt = t.UpdatedAt > t.CreatedAt ? t.UpdatedAt : t.CreatedAt;

                allItems.Add(new ServiceBoardItemDto(
                    Kind: KindTicket,
                    Id: t.Id,
                    Title: t.Title,
                    Status: statusLabel,
                    Priority: t.Priority.ToString(),
                    AgeHours: Math.Max(0, (now - t.CreatedAt).TotalHours),
                    ClientId: t.ClientId,
                    ClientName: null,
                    SiteId: t.SiteId,
                    DeepLink: $"/tickets/{t.Id}",
                    ShortCode: $"#{t.Id.ToString("N")[..8]}",
                    ResourceType: KindTicket,
                    ResourceId: t.Id,
                    WorkflowStateId: t.WorkflowStateId == Guid.Empty ? null : t.WorkflowStateId,
                    WorkflowStateName: wf?.Name,
                    WorkflowStateColor: wf?.Color,
                    IsSlaPaused: isPaused,
                    DepartmentId: t.DepartmentId,
                    DepartmentName: t.DepartmentId.HasValue ? deptById.GetValueOrDefault(t.DepartmentId.Value)?.Name : null,
                    AssignedToUserId: t.AssignedToUserId,
                    RequesterName: null,
                    AgentId: t.AgentId,
                    SlaDueAtUtc: t.SlaExpiresAt,
                    SlaFirstResponseDueAtUtc: t.FirstRespondedAt.HasValue ? null : t.SlaFirstResponseExpiresAt,
                    SlaStatus: slaStatus,
                    IsAiEscalated: isAiEscalated,
                    CanTreat: canTreat,
                    CanExecuteOnMachines: canExec,
                    HasWorklog: hasWorklog,
                    UpdatedAtUtc: updatedAt));
            }

            if (canViewManagerMetrics)
            {
                var thirtyDaysAgo = now.AddDays(-30);
                var resolvedAiQuery = db.Tickets.AsNoTracking()
                    .Where(t => t.ClosedAt != null && t.ClosedAt >= thirtyDaysAgo && t.DeletedAt == null);

                if (!ticketAccess.HasGlobalAccess)
                {
                    var allowedClients = ticketAccess.AllowedClientIds.ToList();
                    var allowedSites = ticketAccess.AllowedSiteIds.ToList();
                    resolvedAiQuery = resolvedAiQuery.Where(t =>
                        allowedClients.Contains(t.ClientId) ||
                        (t.SiteId.HasValue && allowedSites.Contains(t.SiteId.Value)));
                }
                if (effectiveSiteId.HasValue)
                    resolvedAiQuery = resolvedAiQuery.Where(t => t.SiteId == effectiveSiteId.Value);
                else if (effectiveClientId.HasValue)
                    resolvedAiQuery = resolvedAiQuery.Where(t => t.ClientId == effectiveClientId.Value);
                if (query.DepartmentId.HasValue)
                    resolvedAiQuery = resolvedAiQuery.Where(t => t.DepartmentId == query.DepartmentId.Value);

                var resolvedTitles = await resolvedAiQuery.Select(t => t.Title).ToListAsync(ct);
                var aiResolved30d = resolvedTitles.Count(IsAiEscalatedTitle);

                var deptList = deptHealthAcc
                    .Select(kv =>
                    {
                        var d = deptById.GetValueOrDefault(kv.Key);
                        return new ServiceBoardDepartmentHealthDto(
                            kv.Key,
                            d?.Name ?? "Departamento",
                            DepartmentCanExecute(kv.Key),
                            kv.Value.Open,
                            kv.Value.Breached,
                            kv.Value.Unassigned,
                            kv.Value.NoWorklog);
                    })
                    .OrderByDescending(d => d.SlaBreachedCount)
                    .ThenByDescending(d => d.OpenCount)
                    .ToList();

                if (noDeptOpen > 0)
                {
                    deptList.Add(new ServiceBoardDepartmentHealthDto(
                        null,
                        "Sem departamento",
                        false,
                        noDeptOpen,
                        noDeptBreached,
                        noDeptUnassigned,
                        noDeptNoWorklog));
                }

                var compliancePct = totalWithSla == 0
                    ? 100d
                    : Math.Round((double)totalSlaOkOrPaused / totalWithSla * 100d, 1);

                managerSummary = new ServiceBoardManagerSummaryDto(
                    compliancePct,
                    ticketCount,
                    kpiSlaBreached,
                    kpiWithoutWorklog,
                    kpiAiEscalated,
                    aiResolved30d,
                    deptList);
            }
        }

        // Helper para escopo de agente + site em um único Join SQL (sem joins redundantes).
        var scopedAgentsWithSites = (UserScopeAccess access) =>
        {
            var q = db.Agents.AsNoTracking()
                .Where(a => a.DeletedAt == null)
                .Join(db.Sites.AsNoTracking(), a => a.SiteId, s => s.Id, (a, s) => new
                {
                    AgentId = a.Id,
                    a.SiteId,
                    s.ClientId,
                    SiteName = s.Name,
                    AgentDisplayName = a.DisplayName,
                    AgentHostname = a.Hostname
                });

            if (effectiveSiteId.HasValue)
                q = q.Where(x => x.SiteId == effectiveSiteId.Value);
            else if (effectiveClientId.HasValue)
                q = q.Where(x => x.ClientId == effectiveClientId.Value);

            if (!access.HasGlobalAccess)
            {
                var allowedSites = access.AllowedSiteIds.ToList();
                var allowedClients = access.AllowedClientIds.ToList();
                q = q.Where(x => allowedSites.Contains(x.SiteId) || allowedClients.Contains(x.ClientId));
            }

            return q;
        };

        // ── 2. Automações em falha / execução recente (24h) ─────────────────
        if (HasAnyAccess(automationAccess))
        {
            var automationCutoff = now.AddHours(-24);
            var scopedAgents = scopedAgentsWithSites(automationAccess);

            var execRows = await db.AutomationExecutionReports.AsNoTracking()
                .Where(r => r.CreatedAt >= automationCutoff &&
                            (r.Status == AutomationExecutionStatus.Failed ||
                             r.Status == AutomationExecutionStatus.Dispatched ||
                             r.Status == AutomationExecutionStatus.Acknowledged))
                .Join(scopedAgents, r => r.AgentId, a => a.AgentId, (r, a) => new
                {
                    r.Id,
                    r.TaskId,
                    r.AgentId,
                    r.Status,
                    r.CreatedAt,
                    r.UpdatedAt,
                    a.SiteId,
                    a.ClientId,
                    a.SiteName,
                    a.AgentDisplayName,
                    a.AgentHostname
                })
                .ToListAsync(ct);

            var taskIds = execRows.Where(x => x.TaskId.HasValue).Select(x => x.TaskId!.Value).Distinct().ToList();
            var taskNameById = taskIds.Count == 0
                ? new Dictionary<Guid, string>()
                : await db.AutomationTaskDefinitions.AsNoTracking()
                    .Where(t => taskIds.Contains(t.Id))
                    .ToDictionaryAsync(t => t.Id, t => t.Name, ct);

            foreach (var r in execRows)
            {
                automationCount++;
                clientIdsNeeded.Add(r.ClientId);
                var title = r.TaskId.HasValue
                    ? taskNameById.GetValueOrDefault(r.TaskId.Value, "Tarefa de automação")
                    : "Tarefa de automação";
                var agentName = string.IsNullOrEmpty(r.AgentDisplayName) ? r.AgentHostname : r.AgentDisplayName!;

                allItems.Add(new ServiceBoardItemDto(
                    Kind: KindAutomation,
                    Id: r.Id,
                    Title: title,
                    Status: r.Status.ToString(),
                    Priority: r.Status == AutomationExecutionStatus.Failed ? "High" : "Normal",
                    AgeHours: Math.Max(0, (now - r.CreatedAt).TotalHours),
                    ClientId: r.ClientId,
                    ClientName: null,
                    SiteId: r.SiteId,
                    DeepLink: "/automation/operations",
                    ResourceType: KindAutomation,
                    ResourceId: r.Id,
                    SiteName: r.SiteName,
                    AgentId: r.AgentId,
                    AgentName: agentName,
                    UpdatedAtUtc: r.UpdatedAt > r.CreatedAt ? r.UpdatedAt : r.CreatedAt));
            }
        }

        // ── 3. Agentes com patches pendentes (Join antes de GroupBy → SQL único no Npgsql) ──
        if (HasAnyAccess(patchAccess))
        {
            var scopedAgents = scopedAgentsWithSites(patchAccess);

            var patchRows = await db.AgentWindowsUpdates.AsNoTracking()
                .Where(u => u.IsPresent && u.IsPending && u.ApprovalState != PatchApprovalState.Denied)
                .Join(scopedAgents, u => u.AgentId, a => a.AgentId, (u, a) => new
                {
                    u.AgentId,
                    u.FirstSeenAt,
                    a.SiteId,
                    a.ClientId,
                    a.SiteName,
                    a.AgentDisplayName,
                    a.AgentHostname
                })
                .GroupBy(x => new { x.AgentId, x.SiteId, x.ClientId, x.SiteName, x.AgentDisplayName, x.AgentHostname })
                .Select(g => new
                {
                    g.Key.AgentId,
                    g.Key.SiteId,
                    g.Key.ClientId,
                    g.Key.SiteName,
                    g.Key.AgentDisplayName,
                    g.Key.AgentHostname,
                    Pending = g.Count(),
                    OldestFirstSeenAt = g.Min(x => x.FirstSeenAt)
                })
                .ToListAsync(ct);

            foreach (var p in patchRows)
            {
                if (p.Pending <= 0) continue;
                patchCount++;
                clientIdsNeeded.Add(p.ClientId);
                var agentName = string.IsNullOrEmpty(p.AgentDisplayName) ? p.AgentHostname : p.AgentDisplayName!;
                var ageHours = p.OldestFirstSeenAt > DateTime.UnixEpoch
                    ? Math.Max(0, (now - p.OldestFirstSeenAt).TotalHours)
                    : 0;

                allItems.Add(new ServiceBoardItemDto(
                    Kind: KindPatch,
                    Id: p.AgentId,
                    Title: $"{p.Pending} patches pendentes — {agentName}",
                    Status: "pending",
                    Priority: ageHours >= 168 ? "High" : "Normal",
                    AgeHours: ageHours,
                    ClientId: p.ClientId,
                    ClientName: null,
                    SiteId: p.SiteId,
                    DeepLink: $"/agents/{p.AgentId}",
                    ResourceType: KindPatch,
                    ResourceId: p.AgentId,
                    SiteName: p.SiteName,
                    AgentId: p.AgentId,
                    AgentName: agentName,
                    UpdatedAtUtc: p.OldestFirstSeenAt > DateTime.UnixEpoch ? p.OldestFirstSeenAt : null));
            }
        }

        // ── 4. Alertas reais de monitoramento (Sensores críticos / warning) ──
        if (HasAnyAccess(sensorAccess))
        {
            var scopedAgents = scopedAgentsWithSites(sensorAccess);

            var sensorRows = await db.AgentSensorStates.AsNoTracking()
                .Where(st => (st.Status == SensorStatus.Failing || st.Status == SensorStatus.Warning) &&
                             (st.MutedUntil == null || st.MutedUntil <= now))
                .Join(scopedAgents, st => st.AgentId, a => a.AgentId, (st, a) => new { st, a })
                .Join(db.SensorDefinitions.AsNoTracking().Where(d => d.IsActive && d.DeletedAt == null),
                    x => x.st.SensorId, d => d.Id,
                    (x, d) => new
                    {
                        x.st.Id,
                        x.st.AgentId,
                        x.st.SensorId,
                        x.st.TargetKey,
                        x.st.Status,
                        x.st.Severity,
                        x.st.Message,
                        x.st.LastStatusChangedAt,
                        x.st.LastAlertedAt,
                        x.st.UpdatedAt,
                        SensorName = d.Name,
                        x.a.AgentDisplayName,
                        x.a.AgentHostname,
                        x.a.SiteId,
                        x.a.ClientId,
                        x.a.SiteName
                    })
                .ToListAsync(ct);

            foreach (var sr in sensorRows)
            {
                alertCount++;
                clientIdsNeeded.Add(sr.ClientId);
                var agentName = string.IsNullOrEmpty(sr.AgentDisplayName) ? sr.AgentHostname : sr.AgentDisplayName!;
                var targetSuffix = string.IsNullOrWhiteSpace(sr.TargetKey) ? string.Empty : $" ({sr.TargetKey})";
                var title = $"{sr.SensorName}{targetSuffix} — {agentName}";

                var priority = sr.Severity == SensorSeverity.Critical || sr.Status == SensorStatus.Failing
                    ? "Critical"
                    : sr.Severity == SensorSeverity.Warning || sr.Status == SensorStatus.Warning
                        ? "High"
                        : "Normal";

                var since = sr.LastStatusChangedAt ?? sr.LastAlertedAt ?? sr.UpdatedAt;
                var ageHours = since > DateTime.UnixEpoch ? Math.Max(0, (now - since).TotalHours) : 0;

                allItems.Add(new ServiceBoardItemDto(
                    Kind: KindAlert,
                    Id: sr.Id,
                    Title: title,
                    Status: sr.Status.ToString(),
                    Priority: priority,
                    AgeHours: ageHours,
                    ClientId: sr.ClientId,
                    ClientName: null,
                    SiteId: sr.SiteId,
                    DeepLink: $"/sensors?agentId={sr.AgentId}",
                    ResourceType: "sensor",
                    ResourceId: sr.Id,
                    SiteName: sr.SiteName,
                    AgentId: sr.AgentId,
                    AgentName: agentName,
                    UpdatedAtUtc: sr.UpdatedAt > DateTime.UnixEpoch ? sr.UpdatedAt : null));
            }
        }

        // ── Resolve nomes apenas dos IDs realmente necessários (sem full-table scan) ──
        var clientNames = clientIdsNeeded.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Clients.AsNoTracking()
                .Where(c => clientIdsNeeded.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var siteNames = siteIdsNeeded.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Sites.AsNoTracking()
                .Where(s => siteIdsNeeded.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var agentNames = agentIdsNeeded.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Agents.AsNoTracking()
                .Where(a => agentIdsNeeded.Contains(a.Id))
                .Select(a => new { a.Id, Name = string.IsNullOrEmpty(a.DisplayName) ? a.Hostname : a.DisplayName! })
                .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        var userNames = userIdsNeeded.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Users.AsNoTracking()
                .Where(u => userIdsNeeded.Contains(u.Id))
                .Select(u => new { u.Id, Name = string.IsNullOrWhiteSpace(u.FullName) ? u.Login : u.FullName })
                .ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        var clientUserNames = clientUserIdsNeeded.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.ClientUsers.AsNoTracking()
                .Where(u => clientUserIdsNeeded.Contains(u.Id))
                .Select(u => new { u.Id, Name = string.IsNullOrWhiteSpace(u.FullName) ? u.Email : u.FullName })
                .ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        // Hidrata nomes nos itens antes de aplicar busca textual (para que busca por nome de cliente/atendente funcione).
        var hydrated = new List<ServiceBoardItemDto>(allItems.Count);
        foreach (var item in allItems)
        {
            var clientName = item.ClientName ?? (item.ClientId.HasValue ? clientNames.GetValueOrDefault(item.ClientId.Value) : null);
            var siteName = item.SiteName ?? (item.SiteId.HasValue ? siteNames.GetValueOrDefault(item.SiteId.Value) : null);
            var agentName = item.AgentName ?? (item.AgentId.HasValue ? agentNames.GetValueOrDefault(item.AgentId.Value) : null);
            var assignedName = item.AssignedToUserId.HasValue ? userNames.GetValueOrDefault(item.AssignedToUserId.Value) : null;

            hydrated.Add(item with
            {
                ClientName = clientName,
                SiteName = siteName,
                AgentName = agentName,
                AssignedToName = assignedName
            });
        }

        // Preenche RequesterName para tickets a partir do mapa coletado na query inicial (zero query extra).
        if (ticketRequesters.Count > 0 && (clientUserNames.Count > 0 || userNames.Count > 0))
        {
            for (int i = 0; i < hydrated.Count; i++)
            {
                var item = hydrated[i];
                if (item.Kind != KindTicket || !ticketRequesters.TryGetValue(item.Id, out var req)) continue;
                string? reqName = null;
                if (req.ClientUserId.HasValue)
                    reqName = clientUserNames.GetValueOrDefault(req.ClientUserId.Value);
                if (string.IsNullOrWhiteSpace(reqName) && req.UserId.HasValue)
                    reqName = userNames.GetValueOrDefault(req.UserId.Value);
                if (!string.IsNullOrWhiteSpace(reqName))
                    hydrated[i] = item with { RequesterName = reqName };
            }
        }

        // ── Filtragem server-side (antes da paginação / truncamento!) ────────
        IEnumerable<ServiceBoardItemDto> filtered = hydrated;

        if (requestedKinds.Count > 0)
            filtered = filtered.Where(i => requestedKinds.Contains(i.Kind));

        if (query.DepartmentId.HasValue)
            filtered = filtered.Where(i => i.Kind == KindTicket && i.DepartmentId == query.DepartmentId.Value);

        if (query.AssignedToUserId.HasValue)
            filtered = filtered.Where(i => i.AssignedToUserId == query.AssignedToUserId.Value);

        if (!string.IsNullOrWhiteSpace(query.Severity))
            filtered = filtered.Where(i => MatchesSeverity(i.Priority, query.Severity));

        if (!string.IsNullOrWhiteSpace(slaFilter))
            filtered = filtered.Where(i => string.Equals(i.SlaStatus, slaFilter, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(lens))
        {
            filtered = lens switch
            {
                "mine" => filtered.Where(i => i.Kind == KindTicket && currentUserId.HasValue && i.AssignedToUserId == currentUserId.Value),
                "unassigned" => filtered.Where(i => i.Kind == KindTicket && !i.AssignedToUserId.HasValue),
                "my_departments" => filtered.Where(i => i.Kind == KindTicket && i.DepartmentId.HasValue && myDepartmentIds.Contains(i.DepartmentId.Value)),
                "sla_risk" => filtered.Where(i => i.SlaStatus is "breached" or "at_risk"),
                "ai_escalated" => filtered.Where(i => i.IsAiEscalated),
                "paused" => filtered.Where(i => i.IsSlaPaused),
                "without_worklog" => filtered.Where(i => i.Kind == KindTicket && !i.HasWorklog),
                _ => filtered
            };
        }

        if (!string.IsNullOrEmpty(searchTerm))
        {
            filtered = filtered.Where(i =>
                NormalizeToken(i.Title).Contains(searchTerm, StringComparison.Ordinal) ||
                NormalizeToken(i.ClientName).Contains(searchTerm, StringComparison.Ordinal) ||
                NormalizeToken(i.SiteName).Contains(searchTerm, StringComparison.Ordinal) ||
                NormalizeToken(i.Status).Contains(searchTerm, StringComparison.Ordinal) ||
                NormalizeToken(i.Priority).Contains(searchTerm, StringComparison.Ordinal) ||
                NormalizeToken(i.DepartmentName).Contains(searchTerm, StringComparison.Ordinal) ||
                NormalizeToken(i.AssignedToName).Contains(searchTerm, StringComparison.Ordinal) ||
                NormalizeToken(i.AgentName).Contains(searchTerm, StringComparison.Ordinal) ||
                NormalizeToken(i.ShortCode).Contains(searchTerm, StringComparison.Ordinal));
        }

        // Ordenação operacional inteligente:
        // 1) SLA (estourado > em risco > ok > pausado > sem SLA)
        // 2) Prioridade (Crítica > Alta > Normal > Baixa)
        // 3) Escalonamento IA
        // 4) Idade decrescente (mais antigo/abandonado primeiro)
        var ordered = filtered
            .OrderByDescending(i => SlaSortRank(i.SlaStatus))
            .ThenByDescending(i => PriorityRank(i.Priority))
            .ThenByDescending(i => i.IsAiEscalated)
            .ThenByDescending(i => i.AgeHours)
            .ToList();

        var filteredTotal = ordered.Count;
        var pageItems = ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        var counts = new ServiceBoardCountsDto(ticketCount, automationCount, patchCount, alertCount);
        var kpis = new ServiceBoardKpisDto(
            kpiSlaBreached,
            kpiSlaAtRisk,
            kpiUnassigned,
            kpiAiEscalated,
            kpiMine,
            kpiMyDepartments,
            kpiPaused,
            kpiWithoutWorklog);

        var etag = ComputeETag(currentUserId, query, counts, filteredTotal, kpis, pageItems, managerSummary);

        var dto = new ServiceBoardDto(
            now,
            counts,
            pageItems,
            allowedKinds,
            filteredTotal,
            page,
            pageSize,
            kpis,
            managerSummary,
            etag);

        return Result<ServiceBoardDto>.Success(dto);
    }
}
