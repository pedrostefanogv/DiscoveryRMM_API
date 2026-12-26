using System.Text.Json;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Automation.Commands;
using Discovery.Core.Cqrs.Agents.P2p.Commands;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;

internal static class P2pCampaignHelper
{
    internal static IReadOnlyList<string> DeserializeStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<Guid> DeserializeGuidList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    internal static string BuildArtifactKey(P2pPreloadCampaign c)
        => string.Equals(c.InstallationType, "custom", StringComparison.OrdinalIgnoreCase)
            ? P2pArtifactIdHelper.CustomArtifactId(c.PackageId, c.Version)
            : P2pArtifactIdHelper.WingetArtifactId(c.PackageId);

    internal static async Task<List<Agent>> ResolveCampaignAgentsAsync(
        P2pPreloadCampaign c,
        IAgentRepository agentRepo,
        IAgentLabelRepository labelRepo,
        CancellationToken ct)
    {
        List<Agent> candidates;
        var agentIds = DeserializeGuidList(c.AgentIdsJson);
        if (agentIds.Count > 0)
        {
            candidates = (await agentRepo.GetByIdsAsync(agentIds, ct)).Where(a => a.DeletedAt is null).ToList();
        }
        else if (c.SiteId.HasValue)
        {
            candidates = (await agentRepo.GetBySiteIdAsync(c.SiteId.Value)).Where(a => a.DeletedAt is null).ToList();
        }
        else if (c.ClientId.HasValue)
        {
            candidates = (await agentRepo.GetByClientIdAsync(c.ClientId.Value)).Where(a => a.DeletedAt is null).ToList();
        }
        else
        {
            candidates = (await agentRepo.GetAllAsync()).Where(a => a.DeletedAt is null).ToList();
        }

        var inc = DeserializeStringList(c.IncludeTagsJson).Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exc = DeserializeStringList(c.ExcludeTagsJson).Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (inc.Count == 0 && exc.Count == 0) return candidates;

        var ids = candidates.Select(a => a.Id).ToList();
        var rawLabels = await labelRepo.GetByAgentIdsAsync(ids);
        var labelsByAgent = rawLabels
            .GroupBy(l => l.AgentId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(l => l.Label.Trim().ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase));

        return candidates.Where(a =>
        {
            var tags = labelsByAgent.TryGetValue(a.Id, out var set) ? set : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (inc.Count > 0 && !inc.All(t => tags.Contains(t))) return false;
            if (exc.Count > 0 && exc.Any(t => tags.Contains(t))) return false;
            return true;
        }).ToList();
    }

    internal static async Task<P2pPreloadCampaignDto> BuildCampaignDtoAsync(
        P2pPreloadCampaign c,
        DiscoveryDbContext db,
        IAgentRepository agentRepo,
        IAgentLabelRepository labelRepo,
        CancellationToken ct)
    {
        var agents = await ResolveCampaignAgentsAsync(c, agentRepo, labelRepo, ct);
        var total = agents.Count > 0 ? agents.Count : c.TotalTargeted;
        var artifactKey = BuildArtifactKey(c);
        var (presenceId, _) = P2pArtifactIdHelper.ResolveArtifactPresenceId(artifactKey);

        var cachedCount = 0;
        if (presenceId != Guid.Empty && agents.Count > 0)
        {
            var cutoff = DateTime.UtcNow.AddHours(-2);
            var agentIds = agents.Select(a => a.Id).ToList();
            cachedCount = await db.P2pArtifactPresences
                .AsNoTracking()
                .Where(p => p.ArtifactId == presenceId && agentIds.Contains(p.AgentId) && p.LastSeenAt >= cutoff)
                .Select(p => p.AgentId)
                .Distinct()
                .CountAsync(ct);
        }

        var pending = Math.Max(0, total - cachedCount);
        var readiness = total > 0 ? (int)Math.Round(cachedCount * 100.0 / total) : 0;
        var thresholdReached = total > 0 && readiness >= c.ReadinessThresholdPercent;

        var linkedTaskDeleted = false;
        if (c.LinkedTaskId.HasValue)
        {
            var taskExists = await db.AutomationTaskDefinitions
                .AsNoTracking()
                .AnyAsync(t => t.Id == c.LinkedTaskId.Value && t.DeletedAt == null, ct);
            linkedTaskDeleted = !taskExists;
        }

        var baseStatus = c.Status == "converted" && linkedTaskDeleted ? "active" : c.Status;
        var effectiveStatus = baseStatus == "active" && thresholdReached ? "ready" : baseStatus;

        return new P2pPreloadCampaignDto(
            Id: c.Id,
            Name: c.Name,
            PackageId: c.PackageId,
            InstallationType: c.InstallationType,
            Version: c.Version,
            ActionType: c.ActionType,
            ForceCache: c.ForceCache,
            PinArtifact: c.PinArtifact,
            RespectMaintenanceWindow: c.RespectMaintenanceWindow,
            ReadinessThresholdPercent: c.ReadinessThresholdPercent,
            ScopeType: c.ScopeType,
            ClientId: c.ClientId,
            SiteId: c.SiteId,
            IncludeTags: DeserializeStringList(c.IncludeTagsJson),
            ExcludeTags: DeserializeStringList(c.ExcludeTagsJson),
            TotalTargeted: total,
            DispatchedCount: c.DispatchedCount,
            QueuedCount: c.QueuedCount,
            CachedCount: cachedCount,
            PendingCount: pending,
            ReadinessPercent: readiness,
            ThresholdReached: thresholdReached,
            Status: effectiveStatus,
            LinkedTaskId: linkedTaskDeleted ? null : c.LinkedTaskId,
            CreatedBy: c.CreatedBy,
            CreatedAtUtc: c.CreatedAtUtc,
            LastDispatchedAtUtc: c.LastDispatchedAtUtc,
            UpdatedAtUtc: c.UpdatedAtUtc,
            LinkedTaskDeleted: linkedTaskDeleted);
    }
}

public sealed class ListP2pPreloadCampaignsQueryHandler(
    DiscoveryDbContext db,
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IAgentLabelRepository labelRepo,
    IScopeContext? scopeContext = null
) : IRequestHandler<ListP2pPreloadCampaignsQuery, Result<IReadOnlyList<P2pPreloadCampaignDto>>>
{
    public async ValueTask<Result<IReadOnlyList<P2pPreloadCampaignDto>>> Handle(ListP2pPreloadCampaignsQuery query, CancellationToken ct)
    {
        var q = db.P2pPreloadCampaigns.AsNoTracking().AsQueryable();
        if (query.ClientId.HasValue) q = q.Where(c => c.ClientId == query.ClientId.Value);
        if (query.SiteId.HasValue) q = q.Where(c => c.SiteId == query.SiteId.Value);
        if (!string.IsNullOrWhiteSpace(query.Status)) q = q.Where(c => c.Status == query.Status.Trim());

        var campaigns = await q
            .OrderByDescending(c => c.CreatedAtUtc)
            .Take(50)
            .ToListAsync(ct);

        if (scopeContext is not null && campaigns.Count > 0)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.View);
            campaigns = campaigns
                .Where(c => !c.ClientId.HasValue || TenantScopePolicy.Allows(access, c.ClientId.Value, c.SiteId ?? Guid.Empty))
                .ToList();
        }

        var result = new List<P2pPreloadCampaignDto>(campaigns.Count);
        _ = siteRepo;

        foreach (var c in campaigns)
        {
            result.Add(await P2pCampaignHelper.BuildCampaignDtoAsync(c, db, agentRepo, labelRepo, ct));
        }

        return Result<IReadOnlyList<P2pPreloadCampaignDto>>.Success(result);
    }
}

public sealed class RetryPendingP2pCampaignCommandHandler(
    DiscoveryDbContext db,
    IAgentRepository agentRepo,
    IAgentLabelRepository labelRepo,
    IAgentCommandDispatcher dispatcher,
    IAppPackageRepository appPackageRepo,
    IOptionsMonitor<NatsCommandRedeliveryOptions> redeliveryOptions,
    IScopeContext? scopeContext = null
) : IRequestHandler<RetryPendingP2pCampaignCommand, Result<AutomationScopeDispatchResultDto>>
{
    public async ValueTask<Result<AutomationScopeDispatchResultDto>> Handle(RetryPendingP2pCampaignCommand cmd, CancellationToken ct)
    {
        var campaign = await db.P2pPreloadCampaigns.FirstOrDefaultAsync(c => c.Id == cmd.CampaignId, ct);
        if (campaign is null)
            return Result<AutomationScopeDispatchResultDto>.Failure(Error.NotFound("Campanha não encontrada."));
        if (scopeContext is not null && campaign.ClientId.HasValue)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
            if (!TenantScopePolicy.Allows(access, campaign.ClientId.Value, campaign.SiteId ?? Guid.Empty))
                return Result<AutomationScopeDispatchResultDto>.Failure(Error.Forbidden("Você não tem acesso a esta campanha."));
        }
        if (campaign.Status == "cancelled")
            return Result<AutomationScopeDispatchResultDto>.Failure(Error.Validation("campaign", "Esta campanha já foi cancelada."));
        if (campaign.Status == "converted")
        {
            var stillExists = campaign.LinkedTaskId.HasValue && await db.AutomationTaskDefinitions
                .AsNoTracking()
                .AnyAsync(t => t.Id == campaign.LinkedTaskId.Value && t.DeletedAt == null, ct);
            if (stillExists)
                return Result<AutomationScopeDispatchResultDto>.Failure(Error.Validation("campaign", "Esta campanha já foi convertida em política ativa."));
            campaign.LinkedTaskId = null;
            campaign.Status = "active";
        }

        var agents = await P2pCampaignHelper.ResolveCampaignAgentsAsync(campaign, agentRepo, labelRepo, ct);
        var artifactKey = P2pCampaignHelper.BuildArtifactKey(campaign);
        var (presenceId, _) = P2pArtifactIdHelper.ResolveArtifactPresenceId(artifactKey);
        var cutoff = DateTime.UtcNow.AddHours(-2);

        var cachedIds = presenceId != Guid.Empty && agents.Count > 0
            ? (await db.P2pArtifactPresences
                .AsNoTracking()
                .Where(p => p.ArtifactId == presenceId && p.LastSeenAt >= cutoff)
                .Select(p => p.AgentId)
                .ToListAsync(ct)).ToHashSet()
            : new HashSet<Guid>();

        var pendingAgents = agents.Where(a => !cachedIds.Contains(a.Id)).ToList();

        var (payload, payloadError) = await P2pPreloadPayloadBuilder.BuildAsync(
            [
                new PreloadPackageRequest(
                    campaign.PackageId,
                    campaign.ActionType,
                    campaign.InstallationType,
                    campaign.Version,
                    campaign.ForceCache,
                    campaign.PinArtifact,
                    campaign.RespectMaintenanceWindow)
            ],
            "preload",
            appPackageRepo,
            ct);
        if (payloadError is not null)
            return Result<AutomationScopeDispatchResultDto>.Failure(payloadError);

        var queueOffline = redeliveryOptions.CurrentValue.Enabled;
        var items = new List<AutomationScopeDispatchItemDto>(pendingAgents.Count);
        int dispatched = 0, queued = 0, failed = 0, skippedOffline = 0, skippedMaintenance = 0;

        foreach (var agent in pendingAgents.OrderBy(a => a.Hostname, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (agent.MaintenanceEnabled || agent.EffectiveStatus == AgentStatus.Maintenance)
            {
                skippedMaintenance++;
                items.Add(new AutomationScopeDispatchItemDto(agent.Id, agent.Hostname, AutomationScopeDispatchStatus.SkippedMaintenance, null));
                continue;
            }
            var offline = agent.EffectiveStatus != AgentStatus.Online;
            if (offline && !queueOffline)
            {
                skippedOffline++;
                items.Add(new AutomationScopeDispatchItemDto(agent.Id, agent.Hostname, AutomationScopeDispatchStatus.SkippedOffline, null));
                continue;
            }
            try
            {
                await dispatcher.DispatchAsync(new AgentCommand
                {
                    AgentId = agent.Id,
                    CommandType = CommandType.P2pPreload,
                    Payload = payload!
                }, ct);
                if (offline)
                {
                    queued++;
                    items.Add(new AutomationScopeDispatchItemDto(agent.Id, agent.Hostname, AutomationScopeDispatchStatus.Queued, "agent offline: aguardando reconexão"));
                }
                else
                {
                    dispatched++;
                    items.Add(new AutomationScopeDispatchItemDto(agent.Id, agent.Hostname, AutomationScopeDispatchStatus.Dispatched, null));
                }
            }
            catch (Exception ex)
            {
                failed++;
                items.Add(new AutomationScopeDispatchItemDto(agent.Id, agent.Hostname, AutomationScopeDispatchStatus.Failed, ex.Message));
            }
        }

        campaign.LastDispatchedAtUtc = DateTime.UtcNow;
        campaign.UpdatedAtUtc = DateTime.UtcNow;
        campaign.DispatchedCount += dispatched;
        campaign.QueuedCount += queued;
        await db.SaveChangesAsync(ct);

        var correlationId = AutomationScopeBatch.ResolveCorrelationId(cmd.CorrelationId, $"p2p-campaign-retry-{campaign.Id:N}");
        return Result<AutomationScopeDispatchResultDto>.Success(new AutomationScopeDispatchResultDto(
            Scope: campaign.ScopeType,
            ScopeId: campaign.SiteId ?? campaign.ClientId ?? Guid.Empty,
            CorrelationId: correlationId,
            TotalAgents: pendingAgents.Count,
            EligibleAgents: dispatched + queued + failed + skippedOffline,
            Dispatched: dispatched,
            Queued: queued,
            Failed: failed,
            SkippedOffline: skippedOffline,
            SkippedMaintenance: skippedMaintenance,
            Items: items));
    }
}

public sealed class CancelP2pPreloadCampaignCommandHandler(
    DiscoveryDbContext db,
    IScopeContext? scopeContext = null
) : IRequestHandler<CancelP2pPreloadCampaignCommand, Result<P2pPreloadCampaignDto>>
{
    public async ValueTask<Result<P2pPreloadCampaignDto>> Handle(CancelP2pPreloadCampaignCommand cmd, CancellationToken ct)
    {
        var c = await db.P2pPreloadCampaigns.FirstOrDefaultAsync(x => x.Id == cmd.CampaignId, ct);
        if (c is null)
            return Result<P2pPreloadCampaignDto>.Failure(Error.NotFound("Campanha não encontrada."));
        if (scopeContext is not null && c.ClientId.HasValue)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
            if (!TenantScopePolicy.Allows(access, c.ClientId.Value, c.SiteId ?? Guid.Empty))
                return Result<P2pPreloadCampaignDto>.Failure(Error.Forbidden("Você não tem acesso a esta campanha."));
        }

        c.Status = "cancelled";
        c.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Result<P2pPreloadCampaignDto>.Success(new P2pPreloadCampaignDto(
            c.Id, c.Name, c.PackageId, c.InstallationType, c.Version, c.ActionType,
            c.ForceCache, c.PinArtifact, c.RespectMaintenanceWindow, c.ReadinessThresholdPercent,
            c.ScopeType, c.ClientId, c.SiteId,
            P2pCampaignHelper.DeserializeStringList(c.IncludeTagsJson),
            P2pCampaignHelper.DeserializeStringList(c.ExcludeTagsJson),
            c.TotalTargeted, c.DispatchedCount, c.QueuedCount, 0, c.TotalTargeted, 0, false,
            c.Status, c.LinkedTaskId, c.CreatedBy, c.CreatedAtUtc, c.LastDispatchedAtUtc, c.UpdatedAtUtc));
    }
}

public sealed class ConvertP2pCampaignToPolicyCommandHandler(
    DiscoveryDbContext db,
    IAutomationTaskService taskService,
    IScopeContext? scopeContext = null
) : IRequestHandler<ConvertP2pCampaignToPolicyCommand, Result<AutomationTaskDetailDto>>
{
    public async ValueTask<Result<AutomationTaskDetailDto>> Handle(ConvertP2pCampaignToPolicyCommand cmd, CancellationToken ct)
    {
        var c = await db.P2pPreloadCampaigns.FirstOrDefaultAsync(x => x.Id == cmd.CampaignId, ct);
        if (c is null)
            return Result<AutomationTaskDetailDto>.Failure(Error.NotFound("Campanha não encontrada."));
        if (scopeContext is not null && c.ClientId.HasValue)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Create);
            if (!TenantScopePolicy.Allows(access, c.ClientId.Value, c.SiteId ?? Guid.Empty))
                return Result<AutomationTaskDetailDto>.Failure(Error.Forbidden("Você não tem acesso a esta campanha."));
        }
        if (c.Status == "cancelled")
            return Result<AutomationTaskDetailDto>.Failure(Error.Validation("campaign", "Campanha cancelada não pode ser convertida em política."));
        if (c.LinkedTaskId.HasValue)
        {
            var taskExists = await db.AutomationTaskDefinitions
                .AsNoTracking()
                .AnyAsync(t => t.Id == c.LinkedTaskId.Value && t.DeletedAt == null, ct);
            if (taskExists)
            {
                var existing = await taskService.GetByIdAsync(c.LinkedTaskId.Value, includeInactive: true, ct);
                if (existing is not null)
                    return Result<AutomationTaskDetailDto>.Success(existing);
            }
            else
            {
                c.LinkedTaskId = null;
                c.Status = "active";
            }
        }

        var actionType = Enum.TryParse<AutomationTaskActionType>(c.ActionType, true, out var parsedAction)
            ? parsedAction
            : AutomationTaskActionType.UpdateOrInstallPackage;

        var instType = string.Equals(c.InstallationType, "custom", StringComparison.OrdinalIgnoreCase)
            ? AppInstallationType.Custom
            : AppInstallationType.Winget;

        var scopeType = c.SiteId.HasValue
            ? AppApprovalScopeType.Site
            : c.ClientId.HasValue
                ? AppApprovalScopeType.Client
                : AppApprovalScopeType.Global;

        Guid? scopeId = c.SiteId ?? c.ClientId;

        var policyName = !string.IsNullOrWhiteSpace(cmd.PolicyName)
            ? cmd.PolicyName.Trim()
            : $"Instalar {c.PackageId} (via pré-carga P2P)";
        if (policyName.Length > 200) policyName = policyName[..200];

        var req = new CreateAutomationTaskRequest
        {
            Name = policyName,
            Description = $"Criada a partir da campanha de pré-carga P2P \"{c.Name}\".",
            ActionType = actionType,
            InstallationType = instType,
            PackageId = c.PackageId,
            ScopeType = scopeType,
            ScopeId = scopeId,
            IncludeTags = P2pCampaignHelper.DeserializeStringList(c.IncludeTagsJson),
            ExcludeTags = P2pCampaignHelper.DeserializeStringList(c.ExcludeTagsJson),
            TriggerImmediate = cmd.TriggerImmediate,
            TriggerOnAgentCheckIn = cmd.TriggerOnAgentCheckIn,
            TaskRespectMaintenanceWindow = c.RespectMaintenanceWindow,
            IsActive = true,
        };

        var created = await taskService.CreateAsync(
            req,
            cmd.ChangedBy,
            cmd.IpAddress,
            cmd.CorrelationId ?? $"p2p-campaign-{c.Id:N}",
            ct);

        c.LinkedTaskId = created.Id;
        c.Status = "converted";
        c.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Result<AutomationTaskDetailDto>.Success(created);
    }
}

public sealed class UpdateP2pPreloadCampaignCommandHandler(
    DiscoveryDbContext db,
    IAgentRepository agentRepo,
    IAgentLabelRepository labelRepo,
    IScopeContext? scopeContext = null
) : IRequestHandler<UpdateP2pPreloadCampaignCommand, Result<P2pPreloadCampaignDto>>
{
    public async ValueTask<Result<P2pPreloadCampaignDto>> Handle(UpdateP2pPreloadCampaignCommand cmd, CancellationToken ct)
    {
        var c = await db.P2pPreloadCampaigns.FirstOrDefaultAsync(x => x.Id == cmd.CampaignId, ct);
        if (c is null)
            return Result<P2pPreloadCampaignDto>.Failure(Error.NotFound("Campanha não encontrada."));

        if (scopeContext is not null && c.ClientId.HasValue)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Edit);
            if (!TenantScopePolicy.Allows(access, c.ClientId.Value, c.SiteId ?? Guid.Empty))
                return Result<P2pPreloadCampaignDto>.Failure(Error.Forbidden("Você não tem acesso a esta campanha."));
        }

        if (c.Status == "cancelled")
            return Result<P2pPreloadCampaignDto>.Failure(Error.Validation("campaign", "Campanhas canceladas não podem ser editadas."));
        if (c.Status == "converted")
        {
            var stillExists = c.LinkedTaskId.HasValue && await db.AutomationTaskDefinitions
                .AsNoTracking()
                .AnyAsync(t => t.Id == c.LinkedTaskId.Value && t.DeletedAt == null, ct);
            if (stillExists)
                return Result<P2pPreloadCampaignDto>.Failure(Error.Validation("campaign", "Campanhas convertidas em política ativa não podem ser editadas."));
            c.LinkedTaskId = null;
            c.Status = "active";
        }

        if (cmd.Name is not null)
        {
            var trimmed = cmd.Name.Trim();
            if (trimmed.Length == 0)
                return Result<P2pPreloadCampaignDto>.Failure(Error.Validation("name", "Informe um nome válido para a campanha."));
            c.Name = trimmed.Length > 200 ? trimmed[..200] : trimmed;
        }

        if (cmd.ActionType is not null)
            c.ActionType = string.IsNullOrWhiteSpace(cmd.ActionType) ? null : cmd.ActionType.Trim();
        if (cmd.ForceCache.HasValue)
            c.ForceCache = cmd.ForceCache.Value;
        if (cmd.PinArtifact.HasValue)
            c.PinArtifact = cmd.PinArtifact.Value;
        if (cmd.RespectMaintenanceWindow.HasValue)
            c.RespectMaintenanceWindow = cmd.RespectMaintenanceWindow.Value;
        if (cmd.ReadinessThresholdPercent.HasValue)
            c.ReadinessThresholdPercent = Math.Clamp(cmd.ReadinessThresholdPercent.Value, 1, 100);
        if (cmd.IncludeTags is not null)
        {
            var inc = cmd.IncludeTags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            c.IncludeTagsJson = inc.Count > 0 ? JsonSerializer.Serialize(inc) : null;
        }
        if (cmd.ExcludeTags is not null)
        {
            var exc = cmd.ExcludeTags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            c.ExcludeTagsJson = exc.Count > 0 ? JsonSerializer.Serialize(exc) : null;
        }

        c.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var dto = await P2pCampaignHelper.BuildCampaignDtoAsync(c, db, agentRepo, labelRepo, ct);
        return Result<P2pPreloadCampaignDto>.Success(dto);
    }
}

public sealed class DeleteP2pPreloadCampaignCommandHandler(
    DiscoveryDbContext db,
    IScopeContext? scopeContext = null
) : IRequestHandler<DeleteP2pPreloadCampaignCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteP2pPreloadCampaignCommand cmd, CancellationToken ct)
    {
        var c = await db.P2pPreloadCampaigns.FirstOrDefaultAsync(x => x.Id == cmd.CampaignId, ct);
        if (c is null)
            return Result<VoidResult>.Failure(Error.NotFound("Campanha não encontrada."));

        if (scopeContext is not null && c.ClientId.HasValue)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Delete);
            if (!TenantScopePolicy.Allows(access, c.ClientId.Value, c.SiteId ?? Guid.Empty))
                return Result<VoidResult>.Failure(Error.Forbidden("Você não tem acesso a esta campanha."));
        }

        db.P2pPreloadCampaigns.Remove(c);
        await db.SaveChangesAsync(ct);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class GetP2pCampaignDetailQueryHandler(
    DiscoveryDbContext db,
    IAgentRepository agentRepo,
    IAgentLabelRepository labelRepo,
    IScopeContext? scopeContext = null
) : IRequestHandler<GetP2pCampaignDetailQuery, Result<P2pPreloadCampaignDetailDto>>
{
    public async ValueTask<Result<P2pPreloadCampaignDetailDto>> Handle(GetP2pCampaignDetailQuery query, CancellationToken ct)
    {
        var c = await db.P2pPreloadCampaigns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == query.CampaignId, ct);
        if (c is null)
            return Result<P2pPreloadCampaignDetailDto>.Failure(Error.NotFound("Campanha não encontrada."));

        if (scopeContext is not null && c.ClientId.HasValue)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.View);
            if (!TenantScopePolicy.Allows(access, c.ClientId.Value, c.SiteId ?? Guid.Empty))
                return Result<P2pPreloadCampaignDetailDto>.Failure(Error.Forbidden("Você não tem acesso a esta campanha."));
        }

        var dto = await P2pCampaignHelper.BuildCampaignDtoAsync(c, db, agentRepo, labelRepo, ct);
        var agents = await P2pCampaignHelper.ResolveCampaignAgentsAsync(c, agentRepo, labelRepo, ct);
        var agentIds = agents.Select(a => a.Id).ToList();

        var artifactKey = P2pCampaignHelper.BuildArtifactKey(c);
        var (presenceId, _) = P2pArtifactIdHelper.ResolveArtifactPresenceId(artifactKey);
        var cutoff = DateTime.UtcNow.AddHours(-2);

        var presences = presenceId != Guid.Empty && agentIds.Count > 0
            ? await db.P2pArtifactPresences
                .AsNoTracking()
                .Where(p => p.ArtifactId == presenceId && agentIds.Contains(p.AgentId) && p.LastSeenAt >= cutoff)
                .ToDictionaryAsync(p => p.AgentId, p => p.LastSeenAt, ct)
            : new Dictionary<Guid, DateTime>();

        var pkgNeedle = c.PackageId.ToLowerInvariant();
        var recentCmds = agentIds.Count > 0
            ? await db.AgentCommands
                .AsNoTracking()
                .Where(cmd => cmd.CommandType == CommandType.P2pPreload
                    && agentIds.Contains(cmd.AgentId)
                    && cmd.Payload != null
                    && cmd.Payload.ToLower().Contains(pkgNeedle))
                .OrderByDescending(cmd => cmd.CreatedAt)
                .ToListAsync(ct)
            : [];

        var lastCmdByAgent = new Dictionary<Guid, AgentCommand>();
        foreach (var cmd in recentCmds)
        {
            lastCmdByAgent.TryAdd(cmd.AgentId, cmd);
        }

        var agentDetails = agents
            .OrderBy(a => a.Hostname, StringComparer.OrdinalIgnoreCase)
            .Select(a =>
            {
                var cached = presences.TryGetValue(a.Id, out var seenAt);
                lastCmdByAgent.TryGetValue(a.Id, out var lastCmd);
                return new P2pPreloadCampaignAgentDetailDto(
                    AgentId: a.Id,
                    Hostname: a.Hostname,
                    IsOnline: a.EffectiveStatus == AgentStatus.Online,
                    Cached: cached,
                    CachedLastSeenAt: cached ? seenAt : null,
                    LastCommandStatus: lastCmd?.Status.ToString(),
                    LastCommandAt: lastCmd?.CreatedAt,
                    LastCommandOutput: lastCmd?.Result,
                    LastCommandError: lastCmd?.ErrorMessage);
            })
            .ToList();

        return Result<P2pPreloadCampaignDetailDto>.Success(new P2pPreloadCampaignDetailDto(dto, agentDetails));
    }
}

public sealed class ListP2pPreloadHistoryQueryHandler(
    DiscoveryDbContext db,
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IScopeContext? scopeContext = null
) : IRequestHandler<ListP2pPreloadHistoryQuery, Result<IReadOnlyList<P2pPreloadHistoryItemDto>>>
{
    public async ValueTask<Result<IReadOnlyList<P2pPreloadHistoryItemDto>>> Handle(ListP2pPreloadHistoryQuery query, CancellationToken ct)
    {
        var limit = Math.Clamp(query.Limit <= 0 ? 50 : query.Limit, 1, 100);
        var q = db.AgentCommands
            .AsNoTracking()
            .Where(c => c.CommandType == CommandType.P2pPreload);

        if (query.AgentId.HasValue)
            q = q.Where(c => c.AgentId == query.AgentId.Value);

        var fetchLimit = scopeContext is not null ? Math.Min(limit * 4, 400) : limit;
        var commands = await q
            .OrderByDescending(c => c.CreatedAt)
            .Take(fetchLimit)
            .ToListAsync(ct);

        if (commands.Count == 0)
            return Result<IReadOnlyList<P2pPreloadHistoryItemDto>>.Success([]);

        var agentIds = commands.Select(c => c.AgentId).Distinct().ToList();
        var agentsById = (await agentRepo.GetByIdsAsync(agentIds, ct)).ToDictionary(a => a.Id);

        if (scopeContext is not null)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.View);
            var siteIds = agentsById.Values.Select(a => a.SiteId).Distinct().ToList();
            var sitesById = new Dictionary<Guid, Site>(siteIds.Count);
            foreach (var sid in siteIds)
            {
                var site = await siteRepo.GetByIdAsync(sid);
                if (site is not null) sitesById[sid] = site;
            }
            commands = commands
                .Where(c => agentsById.TryGetValue(c.AgentId, out var ag)
                    && sitesById.TryGetValue(ag.SiteId, out var site)
                    && TenantScopePolicy.Allows(access, site.ClientId, site.Id))
                .Take(limit)
                .ToList();
        }

        var items = new List<P2pPreloadHistoryItemDto>(commands.Count);
        foreach (var cmd in commands)
        {
            var (action, pkgIds) = ParsePayloadSummary(cmd.Payload);
            var hostname = agentsById.TryGetValue(cmd.AgentId, out var ag) ? ag.Hostname : cmd.AgentId.ToString();
            items.Add(new P2pPreloadHistoryItemDto(
                CommandId: cmd.Id,
                AgentId: cmd.AgentId,
                Hostname: hostname,
                Action: action,
                PackageIds: pkgIds,
                Status: cmd.Status.ToString(),
                CreatedAt: cmd.CreatedAt,
                CompletedAt: cmd.CompletedAt,
                Result: cmd.Result,
                ErrorMessage: cmd.ErrorMessage));
        }

        return Result<IReadOnlyList<P2pPreloadHistoryItemDto>>.Success(items);
    }

    private static (string Action, IReadOnlyList<string> PackageIds) ParsePayloadSummary(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return ("preload", []);
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var actProp) && actProp.ValueKind == JsonValueKind.String
                ? (actProp.GetString() ?? "preload")
                : "preload";
            var pkgs = new List<string>();
            if (root.TryGetProperty("packages", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("packageId", out var pid) && pid.ValueKind == JsonValueKind.String)
                    {
                        var val = pid.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) pkgs.Add(val);
                    }
                }
            }
            return (action, pkgs);
        }
        catch
        {
            return ("preload", []);
        }
    }
}
