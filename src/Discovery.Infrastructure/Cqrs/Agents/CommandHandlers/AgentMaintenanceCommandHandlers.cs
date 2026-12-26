using System.Text.Json;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Crud.Commands;
using Discovery.Core.Cqrs.Agents.Maintenance.Commands;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Security;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Cqrs.Agents.QueryHandlers;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;

public sealed class SetAgentMaintenanceCommandHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IHeartbeatCacheService heartbeatCache,
    IAgentMessaging messaging,
    ISyncPingDispatchQueue? syncPingQueue = null,
    IAuthAuditLogRepository? auditLog = null,
    IScopeContext? scopeContext = null,
    ILogger<SetAgentMaintenanceCommandHandler>? logger = null
) : IRequestHandler<SetAgentMaintenanceCommand, Result<AgentDto>>
{
    public async ValueTask<Result<AgentDto>> Handle(SetAgentMaintenanceCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null) return Result<AgentDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        if (site is null) return Result<AgentDto>.Failure(Error.NotFound("Site not found."));

        if (scopeContext is not null)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
            if (!TenantScopePolicy.Allows(access, site.ClientId, agent.SiteId))
                return Result<AgentDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));
        }

        var now = DateTime.UtcNow;
        var reason = string.IsNullOrWhiteSpace(cmd.Reason) ? null : cmd.Reason.Trim();
        if (reason is { Length: > 500 }) reason = reason[..500];
        var untilUtc = cmd.Enabled ? cmd.UntilUtc?.ToUniversalTime() : null;
        var actorUserId = cmd.ChangedByUserId != Guid.Empty ? cmd.ChangedByUserId : (scopeContext?.UserId ?? Guid.Empty);

        var beforeEnabled = agent.MaintenanceEnabled;
        var beforeReason = agent.MaintenanceReason;
        var beforeUntil = agent.MaintenanceUntilUtc;

        await agentRepo.SetMaintenanceAsync(cmd.AgentId, cmd.Enabled, reason, untilUtc, actorUserId);

        agent.MaintenanceEnabled = cmd.Enabled;
        agent.MaintenanceReason = reason;
        agent.MaintenanceChangedAt = now;
        agent.MaintenanceChangedByUserId = actorUserId;
        agent.MaintenanceUntilUtc = untilUtc;
        agent.UpdatedAt = now;

        var heartbeat = await heartbeatCache.GetHeartbeatAsync(cmd.AgentId);
        if (heartbeat is not null)
        {
            agent.Status = AgentStatus.Online;
            agent.LastSeenAt = heartbeat.LastHeartbeatAt;
        }

        await MaintenanceSyncHelper.PublishAndNotifyAsync(
            messaging,
            syncPingQueue,
            auditLog,
            logger,
            new[] { (agent.Id, site.ClientId, agent.SiteId) },
            cmd.Enabled,
            reason,
            untilUtc,
            now,
            actorUserId,
            scopeType: "Agent",
            scopeId: agent.Id,
            beforeState: new { maintenanceEnabled = beforeEnabled, maintenanceReason = beforeReason, maintenanceUntilUtc = beforeUntil },
            ct);

        var dto = AgentQueryHelper.MapToDto(agent, heartbeat) with { ClientId = site.ClientId };
        return Result<AgentDto>.Success(dto);
    }
}

public sealed class SetScopeMaintenanceCommandHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IClientRepository clientRepo,
    IAgentMessaging messaging,
    ISyncPingDispatchQueue? syncPingQueue = null,
    IAuthAuditLogRepository? auditLog = null,
    IScopeContext? scopeContext = null,
    ILogger<SetScopeMaintenanceCommandHandler>? logger = null
) : IRequestHandler<SetScopeMaintenanceCommand, Result<BulkMaintenanceResultDto>>
{
    public async ValueTask<Result<BulkMaintenanceResultDto>> Handle(SetScopeMaintenanceCommand cmd, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var reason = string.IsNullOrWhiteSpace(cmd.Reason) ? null : cmd.Reason.Trim();
        if (reason is { Length: > 500 }) reason = reason[..500];
        var untilUtc = cmd.Enabled ? cmd.UntilUtc?.ToUniversalTime() : null;
        var actorUserId = cmd.ChangedByUserId != Guid.Empty ? cmd.ChangedByUserId : (scopeContext?.UserId ?? Guid.Empty);

        List<(Guid AgentId, Guid ClientId, Guid SiteId)> targets;
        Guid? auditScopeId = cmd.ScopeId;

        switch (cmd.ScopeType.ToLowerInvariant())
        {
            case "site":
            {
                if (!cmd.ScopeId.HasValue || cmd.ScopeId.Value == Guid.Empty)
                    return Result<BulkMaintenanceResultDto>.Failure(Error.Validation("Validation", "SiteId é obrigatório."));
                var site = await siteRepo.GetByIdAsync(cmd.ScopeId.Value);
                if (site is null)
                    return Result<BulkMaintenanceResultDto>.Failure(Error.NotFound("Site not found."));

                if (!cmd.SkipAuthorization && scopeContext is not null)
                {
                    var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
                    if (!TenantScopePolicy.Allows(access, site.ClientId, site.Id))
                        return Result<BulkMaintenanceResultDto>.Failure(Error.Forbidden("Você não tem acesso a este site."));
                }

                var agents = await agentRepo.GetBySiteIdAsync(site.Id);
                targets = agents
                    .Where(a => a.DeletedAt is null)
                    .Select(a => (a.Id, site.ClientId, site.Id))
                    .ToList();
                break;
            }
            case "client":
            {
                if (!cmd.ScopeId.HasValue || cmd.ScopeId.Value == Guid.Empty)
                    return Result<BulkMaintenanceResultDto>.Failure(Error.Validation("Validation", "ClientId é obrigatório."));
                var client = await clientRepo.GetByIdAsync(cmd.ScopeId.Value);
                if (client is null)
                    return Result<BulkMaintenanceResultDto>.Failure(Error.NotFound("Client not found."));

                if (!cmd.SkipAuthorization && scopeContext is not null)
                {
                    var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
                    if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(client.Id))
                        return Result<BulkMaintenanceResultDto>.Failure(Error.Forbidden("Você não tem acesso a este cliente."));
                }

                var sites = (await siteRepo.GetByClientIdAsync(client.Id, includeInactive: true))
                    .ToDictionary(s => s.Id);
                var agents = await agentRepo.GetByClientIdAsync(client.Id);
                targets = agents
                    .Where(a => a.DeletedAt is null)
                    .Select(a => (a.Id, client.Id, a.SiteId))
                    .ToList();
                break;
            }
            case "bulk":
            {
                if (cmd.AgentIds is null || cmd.AgentIds.Count == 0)
                    return Result<BulkMaintenanceResultDto>.Failure(Error.Validation("Validation", "Selecione ao menos um agente."));

                var distinctIds = cmd.AgentIds.Where(id => id != Guid.Empty).Distinct().ToArray();
                var loadedAgents = await agentRepo.GetByIdsAsync(distinctIds, ct);
                var activeAgents = loadedAgents.Where(a => a.DeletedAt is null).ToList();
                if (activeAgents.Count == 0)
                    return Result<BulkMaintenanceResultDto>.Failure(Error.NotFound("Nenhum agente ativo encontrado."));

                var siteIds = activeAgents.Select(a => a.SiteId).Distinct().ToList();
                var siteMap = new Dictionary<Guid, Site>();
                foreach (var sid in siteIds)
                {
                    var s = await siteRepo.GetByIdAsync(sid);
                    if (s is not null) siteMap[sid] = s;
                }

                if (!cmd.SkipAuthorization && scopeContext is not null)
                {
                    var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
                    foreach (var a in activeAgents)
                    {
                        var cid = siteMap.TryGetValue(a.SiteId, out var s) ? s.ClientId : Guid.Empty;
                        if (!TenantScopePolicy.Allows(access, cid, a.SiteId))
                            return Result<BulkMaintenanceResultDto>.Failure(Error.Forbidden("Você não tem acesso a um ou mais agentes selecionados."));
                    }
                }

                targets = activeAgents
                    .Select(a => (a.Id, siteMap.TryGetValue(a.SiteId, out var s) ? s.ClientId : Guid.Empty, a.SiteId))
                    .ToList();
                break;
            }
            default:
                return Result<BulkMaintenanceResultDto>.Failure(Error.Validation("Validation", "Escopo de manutenção inválido."));
        }

        var agentIds = targets.Select(t => t.AgentId).ToList();
        if (agentIds.Count > 0)
        {
            await agentRepo.SetMaintenanceBulkAsync(agentIds, cmd.Enabled, reason, untilUtc, actorUserId, ct);

            await MaintenanceSyncHelper.PublishAndNotifyAsync(
                messaging,
                syncPingQueue,
                auditLog,
                logger,
                targets,
                cmd.Enabled,
                reason,
                untilUtc,
                now,
                actorUserId,
                scopeType: cmd.ScopeType,
                scopeId: auditScopeId,
                beforeState: null,
                ct);
        }

        return Result<BulkMaintenanceResultDto>.Success(new BulkMaintenanceResultDto(
            agentIds.Count,
            agentIds,
            cmd.Enabled,
            now,
            untilUtc,
            reason));
    }
}

internal static class MaintenanceSyncHelper
{
    public static async Task PublishAndNotifyAsync(
        IAgentMessaging messaging,
        ISyncPingDispatchQueue? syncPingQueue,
        IAuthAuditLogRepository? auditLog,
        ILogger? logger,
        IReadOnlyList<(Guid AgentId, Guid ClientId, Guid SiteId)> targets,
        bool enabled,
        string? reason,
        DateTime? untilUtc,
        DateTime changedAtUtc,
        Guid actorUserId,
        string scopeType,
        Guid? scopeId,
        object? beforeState,
        CancellationToken ct)
    {
        var eventId = Guid.NewGuid();
        var revision = changedAtUtc.ToString("yyyyMMddHHmmssfff");
        var syncReason = enabled ? "agent_maintenance_enabled" : "agent_maintenance_disabled";

        foreach (var (agentId, clientId, siteId) in targets)
        {
            try
            {
                await messaging.PublishDashboardEventAsync(
                    DashboardEventMessage.Create("AgentStatusChanged", new
                    {
                        agentId,
                        maintenanceEnabled = enabled,
                        maintenanceReason = reason,
                        maintenanceUntilUtc = untilUtc,
                        maintenanceChangedAt = changedAtUtc,
                        changedAtUtc
                    }, clientId, siteId), ct);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Falha ao publicar evento AgentStatusChanged de manutenção para agente {AgentId}", agentId);
            }

            if (syncPingQueue is not null)
            {
                foreach (var resource in new[] { SyncResourceType.Configuration, SyncResourceType.Sensors, SyncResourceType.AutomationPolicy })
                {
                    try
                    {
                        await syncPingQueue.EnqueueAsync(new SyncInvalidationPingDto
                        {
                            EventId = eventId,
                            AgentId = agentId,
                            Resource = resource,
                            ScopeType = AppApprovalScopeType.Site,
                            ScopeId = siteId,
                            Revision = revision,
                            Reason = syncReason,
                            ChangedAtUtc = changedAtUtc
                        }, ct);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex, "Falha ao enfileirar SyncPing {Resource} para agente {AgentId}", resource, agentId);
                    }
                }
            }
        }

        if (auditLog is not null)
        {
            try
            {
                await auditLog.AddAsync(new AuthAuditLog
                {
                    Id = Guid.NewGuid(),
                    UserId = actorUserId != Guid.Empty ? actorUserId : null,
                    ActorUserId = actorUserId != Guid.Empty ? actorUserId : null,
                    EventType = enabled ? "AgentMaintenanceEnabled" : "AgentMaintenanceDisabled",
                    Success = true,
                    TargetType = scopeType,
                    TargetId = scopeId ?? (targets.Count == 1 ? targets[0].AgentId : null),
                    Detail = $"Escopo={scopeType}; Agentes={targets.Count}; Motivo={reason ?? "-"}; Até={untilUtc?.ToString("O") ?? "Indeterminado"}",
                    BeforeState = beforeState is null ? null : JsonSerializer.Serialize(beforeState),
                    AfterState = JsonSerializer.Serialize(new
                    {
                        maintenanceEnabled = enabled,
                        maintenanceReason = reason,
                        maintenanceUntilUtc = untilUtc,
                        affectedCount = targets.Count
                    }),
                    OccurredAt = changedAtUtc
                });
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Falha ao gravar auditoria de manutenção");
            }
        }
    }
}
