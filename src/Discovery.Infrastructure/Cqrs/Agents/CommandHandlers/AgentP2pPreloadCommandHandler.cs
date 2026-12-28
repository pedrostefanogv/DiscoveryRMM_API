using System.Text.Json;
using System.Text.Json.Serialization;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Automation.Commands;
using Discovery.Core.Cqrs.Agents.P2p.Commands;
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

internal static class P2pPreloadPayloadBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record WirePreloadPackage(
        [property: JsonPropertyName("packageId")] string PackageId,
        [property: JsonPropertyName("actionType")] string? ActionType,
        [property: JsonPropertyName("installationType")] string InstallationType,
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("fileUrl")] string? FileUrl,
        [property: JsonPropertyName("fileName")] string? FileName,
        [property: JsonPropertyName("fileChecksum")] string? FileChecksum,
        [property: JsonPropertyName("fileSizeBytes")] long? FileSizeBytes,
        [property: JsonPropertyName("force")] bool Force,
        [property: JsonPropertyName("pin")] bool Pin,
        [property: JsonPropertyName("respectMaintenanceWindow")] bool RespectMaintenanceWindow
    );

    internal static async Task<(string? Payload, Error? Error)> BuildAsync(
        IReadOnlyList<PreloadPackageRequest>? packages,
        string? action,
        IAppPackageRepository? appPackageRepo,
        CancellationToken ct,
        bool defaultPin = false,
        bool defaultRespectMaintenanceWindow = false)
    {
        var normalizedAction = (action ?? "preload").Trim().ToLowerInvariant() switch
        {
            "cancel" => "cancel",
            "pin" => "pin",
            "unpin" => "unpin",
            _ => "preload"
        };

        var items = packages ?? [];
        if (normalizedAction != "cancel" && items.Count == 0)
            return (null, Error.Validation("packages", "Informe ao menos um pacote para pré-carga."));

        Dictionary<string, AppPackage>? customById = null;
        if (appPackageRepo is not null && items.Count > 0)
        {
            var ids = items
                .Where(p => !string.IsNullOrWhiteSpace(p.PackageId)
                    && !string.Equals(p.InstallationType, "winget", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.PackageId.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (ids.Count > 0)
            {
                var found = await appPackageRepo.GetByInstallationTypeAndPackageIdsAsync(
                    AppInstallationType.Custom, ids, ct);
                customById = found.ToDictionary(p => p.PackageId, StringComparer.OrdinalIgnoreCase);
            }
        }

        var wirePackages = new List<WirePreloadPackage>(items.Count);
        foreach (var pkg in items)
        {
            var packageId = pkg.PackageId?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(packageId))
            {
                if (normalizedAction == "cancel") continue;
                return (null, Error.Validation("packages", "Cada item precisa de um 'packageId' válido."));
            }

            AppPackage? customPkg = null;
            var isCustom = string.Equals(pkg.InstallationType, "custom", StringComparison.OrdinalIgnoreCase)
                || (customById is not null && customById.TryGetValue(packageId, out customPkg));

            if (isCustom && customPkg is null && customById is not null)
                customById.TryGetValue(packageId, out customPkg);

            if (isCustom && normalizedAction == "preload" && customPkg is not null && string.IsNullOrWhiteSpace(customPkg.FileObjectKey))
            {
                return (null, Error.Validation("packages", $"O pacote customizado '{packageId}' ainda não possui instalador enviado."));
            }

            if (isCustom)
            {
                var canonicalId = customPkg?.PackageId ?? packageId;
                wirePackages.Add(new WirePreloadPackage(
                    PackageId: canonicalId,
                    ActionType: pkg.ActionType,
                    InstallationType: "custom",
                    Version: customPkg?.Version ?? pkg.Version,
                    FileUrl: $"/api/v1/agent-auth/me/app-store/custom/{Uri.EscapeDataString(canonicalId)}/file",
                    FileName: customPkg?.FileName,
                    FileChecksum: customPkg?.FileChecksum,
                    FileSizeBytes: customPkg?.FileSizeBytes,
                    Force: pkg.Force,
                    Pin: pkg.Pin || defaultPin,
                    RespectMaintenanceWindow: pkg.RespectMaintenanceWindow || defaultRespectMaintenanceWindow));
            }
            else
            {
                wirePackages.Add(new WirePreloadPackage(
                    PackageId: packageId,
                    ActionType: pkg.ActionType,
                    InstallationType: "winget",
                    Version: pkg.Version,
                    FileUrl: null,
                    FileName: null,
                    FileChecksum: null,
                    FileSizeBytes: null,
                    Force: pkg.Force,
                    Pin: pkg.Pin || defaultPin,
                    RespectMaintenanceWindow: pkg.RespectMaintenanceWindow || defaultRespectMaintenanceWindow));
            }
        }

        var payload = JsonSerializer.Serialize(new
        {
            action = normalizedAction,
            packages = wirePackages
        }, JsonOptions);

        return (payload, null);
    }
}

/// <summary>
/// Despacha o comando de pré-carga P2P para um agent específico.
/// O agent decide quando baixar conforme o score de eleição local (o melhor
/// candidato baixa; os demais replicam via re-seed P2P).
/// </summary>
public sealed class RequestP2pPreloadCommandHandler(
    IAgentRepository agentRepo,
    IAgentCommandDispatcher dispatcher,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    IAppPackageRepository? appPackageRepo = null
) : IRequestHandler<RequestP2pPreloadCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(RequestP2pPreloadCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null) return Result<VoidResult>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<VoidResult>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        if (AutomationOsGuard.IsLinuxOperatingSystem(agent.OperatingSystem))
            return Result<VoidResult>.Failure(Error.Validation("operatingSystem",
                "Pré-carga P2P de pacotes Windows (Winget/Custom) não é suportada em agentes Linux."));

        var (payload, error) = await P2pPreloadPayloadBuilder.BuildAsync(cmd.Packages, cmd.Action, appPackageRepo, ct);
        if (error is not null) return Result<VoidResult>.Failure(error);

        var command = new AgentCommand { AgentId = cmd.AgentId, CommandType = CommandType.P2pPreload, Payload = payload! };
        await dispatcher.DispatchAsync(command, ct);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

/// <summary>
/// Despacha pré-carga P2P em massa para um escopo (Global, Cliente, Site ou
/// lista explícita de agentes), com filtro opcional de tags. Agentes offline
/// têm o comando enfileirado para entrega na reconexão.
/// </summary>
public sealed class RequestP2pPreloadForScopeCommandHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IClientRepository clientRepo,
    IAgentLabelRepository labelRepo,
    IAgentCommandDispatcher dispatcher,
    IAppPackageRepository appPackageRepo,
    IOptionsMonitor<NatsCommandRedeliveryOptions> redeliveryOptions,
    IScopeContext? scopeContext = null,
    DiscoveryDbContext? db = null
) : IRequestHandler<RequestP2pPreloadForScopeCommand, Result<AutomationScopeDispatchResultDto>>
{
    public async ValueTask<Result<AutomationScopeDispatchResultDto>> Handle(RequestP2pPreloadForScopeCommand cmd, CancellationToken ct)
    {
        var (payload, payloadError) = await P2pPreloadPayloadBuilder.BuildAsync(
            cmd.Packages,
            cmd.Action,
            appPackageRepo,
            ct,
            defaultPin: cmd.PinArtifact,
            defaultRespectMaintenanceWindow: cmd.RespectMaintenanceWindow);
        if (payloadError is not null)
            return Result<AutomationScopeDispatchResultDto>.Failure(payloadError);

        var (scopeName, scopeId, candidates, scopeError) = await ResolveTargetsAsync(cmd, ct);
        if (scopeError is not null)
            return Result<AutomationScopeDispatchResultDto>.Failure(scopeError);

        var filtered = (await FilterByTagsAsync(candidates, cmd.IncludeTags, cmd.ExcludeTags, ct))
            .Where(a => !AutomationOsGuard.IsLinuxOperatingSystem(a.OperatingSystem))
            .ToList();
        var sizeError = AutomationScopeValidation.ValidateBatchSize(filtered.Count);
        if (sizeError is not null)
            return Result<AutomationScopeDispatchResultDto>.Failure(sizeError);

        var queueOffline = redeliveryOptions.CurrentValue.Enabled;
        var items = new List<AutomationScopeDispatchItemDto>(filtered.Count);
        var dispatched = 0;
        var queued = 0;
        var failed = 0;
        var skippedOffline = 0;
        var skippedMaintenance = 0;

        foreach (var agent in filtered.OrderBy(a => a.Hostname, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();

            if (agent.MaintenanceEnabled || agent.EffectiveStatus == AgentStatus.Maintenance)
            {
                skippedMaintenance++;
                items.Add(new AutomationScopeDispatchItemDto(
                    agent.Id, agent.Hostname, AutomationScopeDispatchStatus.SkippedMaintenance, null));
                continue;
            }

            var offline = agent.EffectiveStatus != AgentStatus.Online;
            if (offline && !queueOffline)
            {
                skippedOffline++;
                items.Add(new AutomationScopeDispatchItemDto(
                    agent.Id, agent.Hostname, AutomationScopeDispatchStatus.SkippedOffline, null));
                continue;
            }

            try
            {
                var command = new AgentCommand
                {
                    AgentId = agent.Id,
                    CommandType = CommandType.P2pPreload,
                    Payload = payload!
                };
                await dispatcher.DispatchAsync(command, ct);

                if (offline)
                {
                    queued++;
                    items.Add(new AutomationScopeDispatchItemDto(
                        agent.Id, agent.Hostname, AutomationScopeDispatchStatus.Queued, "agent offline: aguardando reconexão"));
                }
                else
                {
                    dispatched++;
                    items.Add(new AutomationScopeDispatchItemDto(
                        agent.Id, agent.Hostname, AutomationScopeDispatchStatus.Dispatched, null));
                }
            }
            catch (Exception ex)
            {
                failed++;
                items.Add(new AutomationScopeDispatchItemDto(
                    agent.Id, agent.Hostname, AutomationScopeDispatchStatus.Failed, ex.Message));
            }
        }

        var eligible = dispatched + queued + failed + skippedOffline;
        var correlationId = AutomationScopeBatch.ResolveCorrelationId(cmd.CorrelationId, $"p2p-preload-{scopeName}");

        if (cmd.SaveAsCampaign && db is not null && !string.Equals(cmd.Action, "cancel", StringComparison.OrdinalIgnoreCase))
        {
            var now = DateTime.UtcNow;
            var threshold = Math.Clamp(cmd.ReadinessThresholdPercent <= 0 ? 80 : cmd.ReadinessThresholdPercent, 1, 100);
            // Persiste somente os alvos já filtrados pelo escopo: cmd.AgentIds cru
            // poderia incluir agentes de outro tenant e ficaria gravado para o
            // policy-sync. Para escopo global de usuário restrito, fixa os IDs
            // permitidos; para admin global mantém a campanha global aberta.
            var restrictedGlobal = scopeName == "global" && scopeContext is not null
                && !(await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute)).HasGlobalAccess;
            var explicitOrRestricted = scopeName == "agents" || restrictedGlobal;
            var agentIdsJson = explicitOrRestricted
                ? JsonSerializer.Serialize(filtered.Select(a => a.Id).ToList())
                : null;
            var campaignClientId = scopeName == "client" ? cmd.ClientId : null;
            var campaignSiteId = scopeName == "site" ? cmd.SiteId : null;
            var incJson = cmd.IncludeTags is { Count: > 0 } ? JsonSerializer.Serialize(cmd.IncludeTags) : null;
            var excJson = cmd.ExcludeTags is { Count: > 0 } ? JsonSerializer.Serialize(cmd.ExcludeTags) : null;

            foreach (var pkg in cmd.Packages.Where(p => !string.IsNullOrWhiteSpace(p.PackageId)))
            {
                var pkgId = pkg.PackageId.Trim();
                var instType = string.Equals(pkg.InstallationType, "custom", StringComparison.OrdinalIgnoreCase)
                    ? "custom"
                    : "winget";
                var resolvedVersion = pkg.Version;
                if (instType == "custom" && string.IsNullOrWhiteSpace(resolvedVersion))
                {
                    var found = await appPackageRepo.GetByInstallationTypeAndPackageIdAsync(
                        AppInstallationType.Custom, pkgId, cancellationToken: ct);
                    if (found is not null)
                    {
                        pkgId = found.PackageId;
                        resolvedVersion = found.Version;
                    }
                }

                var campaignName = !string.IsNullOrWhiteSpace(cmd.CampaignName)
                    ? (cmd.Packages.Count > 1 ? $"{cmd.CampaignName.Trim()} ({pkgId})" : cmd.CampaignName.Trim())
                    : $"Pré-carga {pkgId}";
                if (campaignName.Length > 200) campaignName = campaignName[..200];

                db.P2pPreloadCampaigns.Add(new P2pPreloadCampaign
                {
                    Id = Guid.NewGuid(),
                    Name = campaignName,
                    PackageId = pkgId,
                    InstallationType = instType,
                    Version = resolvedVersion,
                    ActionType = pkg.ActionType,
                    ForceCache = pkg.Force,
                    PinArtifact = pkg.Pin || cmd.PinArtifact,
                    RespectMaintenanceWindow = pkg.RespectMaintenanceWindow || cmd.RespectMaintenanceWindow,
                    ReadinessThresholdPercent = threshold,
                    ScopeType = scopeName,
                    ClientId = campaignClientId,
                    SiteId = campaignSiteId,
                    AgentIdsJson = agentIdsJson,
                    IncludeTagsJson = incJson,
                    ExcludeTagsJson = excJson,
                    TotalTargeted = filtered.Count,
                    DispatchedCount = dispatched,
                    QueuedCount = queued,
                    Status = "active",
                    CreatedBy = scopeContext?.UserId.ToString(),
                    CreatedAtUtc = now,
                    LastDispatchedAtUtc = now,
                    UpdatedAtUtc = now
                });
            }
            await db.SaveChangesAsync(ct);
        }

        return Result<AutomationScopeDispatchResultDto>.Success(new AutomationScopeDispatchResultDto(
            Scope: scopeName,
            ScopeId: scopeId,
            CorrelationId: correlationId,
            TotalAgents: filtered.Count,
            EligibleAgents: eligible,
            Dispatched: dispatched,
            Queued: queued,
            Failed: failed,
            SkippedOffline: skippedOffline,
            SkippedMaintenance: skippedMaintenance,
            Items: items));
    }

    private async Task<(string ScopeName, Guid ScopeId, IReadOnlyList<Agent> Agents, Error? Error)> ResolveTargetsAsync(
        RequestP2pPreloadForScopeCommand cmd,
        CancellationToken ct)
    {
        if (cmd.AgentIds is { Count: > 0 })
        {
            var distinctIds = cmd.AgentIds.Where(id => id != Guid.Empty).Distinct().ToList();
            if (distinctIds.Count == 0)
                return ("agents", Guid.Empty, [], Error.Validation("agentIds", "Informe ao menos um agente válido."));

            var agents = (await agentRepo.GetByIdsAsync(distinctIds, ct))
                .Where(a => a.DeletedAt is null)
                .ToList();

            if (scopeContext is not null)
            {
                var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
                var sitesById = await LoadSitesByIdAsync(agents);
                agents = agents
                    .Where(a => sitesById.TryGetValue(a.SiteId, out var site)
                        && TenantScopePolicy.Allows(access, site.ClientId, site.Id))
                    .ToList();
            }

            return agents.Count == 0
                ? ("agents", Guid.Empty, [], Error.NotFound("Nenhum agente acessível encontrado para a seleção."))
                : ("agents", Guid.Empty, agents, null);
        }

        if (cmd.SiteId.HasValue)
        {
            var site = await siteRepo.GetByIdAsync(cmd.SiteId.Value);
            var ownershipError = AutomationScopeValidation.ValidateSiteOwnership(site, cmd.ClientId);
            if (ownershipError is not null)
                return ("site", cmd.SiteId.Value, [], ownershipError);

            if (scopeContext is not null)
            {
                var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
                if (!TenantScopePolicy.Allows(access, site!.ClientId, site.Id))
                    return ("site", cmd.SiteId.Value, [], Error.Forbidden("Você não tem acesso a este site."));
            }

            var siteAgents = (await agentRepo.GetBySiteIdAsync(cmd.SiteId.Value))
                .Where(a => a.DeletedAt is null)
                .ToList();
            return siteAgents.Count == 0
                ? ("site", cmd.SiteId.Value, [], Error.NotFound("Nenhum agente encontrado para o site informado."))
                : ("site", cmd.SiteId.Value, siteAgents, null);
        }

        if (cmd.ClientId.HasValue)
        {
            var client = await clientRepo.GetByIdAsync(cmd.ClientId.Value);
            if (client is null)
                return ("client", cmd.ClientId.Value, [], Error.NotFound("Client not found."));

            if (scopeContext is not null)
            {
                var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
                if (!TenantScopePolicy.Allows(access, cmd.ClientId.Value, Guid.Empty))
                    return ("client", cmd.ClientId.Value, [], Error.Forbidden("Você não tem acesso a este cliente."));
            }

            var clientAgents = (await agentRepo.GetByClientIdAsync(cmd.ClientId.Value))
                .Where(a => a.DeletedAt is null)
                .ToList();
            return clientAgents.Count == 0
                ? ("client", cmd.ClientId.Value, [], Error.NotFound("Nenhum agente encontrado para o cliente informado."))
                : ("client", cmd.ClientId.Value, clientAgents, null);
        }

        // Escopo Global (respeita AccessList do usuário)
        var allAgents = (await agentRepo.GetAllAsync())
            .Where(a => a.DeletedAt is null)
            .ToList();

        if (scopeContext is not null)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
            var sitesById = await LoadSitesByIdAsync(allAgents);
            allAgents = allAgents
                .Where(a => sitesById.TryGetValue(a.SiteId, out var site)
                    && TenantScopePolicy.Allows(access, site.ClientId, site.Id))
                .ToList();
        }

        return allAgents.Count == 0
            ? ("global", Guid.Empty, [], Error.NotFound("Nenhum agente acessível encontrado."))
            : ("global", Guid.Empty, allAgents, null);
    }

    private async Task<Dictionary<Guid, Site>> LoadSitesByIdAsync(IReadOnlyList<Agent> agents)
    {
        var siteIds = agents.Select(a => a.SiteId).Distinct().ToList();
        var dict = new Dictionary<Guid, Site>(siteIds.Count);
        foreach (var siteId in siteIds)
        {
            var site = await siteRepo.GetByIdAsync(siteId);
            if (site is not null) dict[siteId] = site;
        }
        return dict;
    }

    private async Task<IReadOnlyList<Agent>> FilterByTagsAsync(
        IReadOnlyList<Agent> agents,
        IReadOnlyList<string>? includeTags,
        IReadOnlyList<string>? excludeTags,
        CancellationToken ct)
    {
        var inc = NormalizeTags(includeTags);
        var exc = NormalizeTags(excludeTags);
        if (inc.Count == 0 && exc.Count == 0) return agents;

        var agentIds = agents.Select(a => a.Id).ToList();
        var rawLabelsList = await labelRepo.GetByAgentIdsAsync(agentIds);
        var labelsByAgent = rawLabelsList
            .GroupBy(l => l.AgentId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(l => l.Label.Trim().ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase));

        return agents.Where(a =>
        {
            var tags = labelsByAgent.TryGetValue(a.Id, out var set)
                ? set
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (inc.Count > 0 && !inc.All(t => tags.Contains(t)))
                return false;
            if (exc.Count > 0 && exc.Any(t => tags.Contains(t)))
                return false;
            return true;
        }).ToList();
    }

    private static HashSet<string> NormalizeTags(IReadOnlyList<string>? tags)
        => tags?
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public sealed class GetP2pPreloadStatusQueryHandler(
    DiscoveryDbContext db,
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IAppPackageRepository appPackageRepo,
    IScopeContext? scopeContext = null
) : IRequestHandler<GetP2pPreloadStatusQuery, Result<P2pPreloadStatusDto>>
{
    public async ValueTask<Result<P2pPreloadStatusDto>> Handle(GetP2pPreloadStatusQuery query, CancellationToken ct)
    {
        var packageId = query.PackageId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(packageId))
            return Result<P2pPreloadStatusDto>.Failure(Error.Validation("packageId", "Informe o packageId."));

        var isCustom = string.Equals(query.InstallationType, "custom", StringComparison.OrdinalIgnoreCase);
        var version = string.IsNullOrWhiteSpace(query.Version) ? null : query.Version.Trim();

        if (!string.Equals(query.InstallationType, "winget", StringComparison.OrdinalIgnoreCase))
        {
            var customPkg = await appPackageRepo.GetByInstallationTypeAndPackageIdAsync(
                AppInstallationType.Custom, packageId, cancellationToken: ct);
            if (customPkg is not null)
            {
                isCustom = true;
                packageId = customPkg.PackageId;
                version ??= customPkg.Version;
            }
        }

        var artifactKey = isCustom
            ? P2pArtifactIdHelper.CustomArtifactId(packageId, version)
            : P2pArtifactIdHelper.WingetArtifactId(packageId);

        var (presenceId, _) = P2pArtifactIdHelper.ResolveArtifactPresenceId(artifactKey);

        List<Agent> agents;
        if (query.AgentIds is { Count: > 0 })
        {
            var distinct = query.AgentIds.Where(id => id != Guid.Empty).Distinct().ToList();
            agents = (await agentRepo.GetByIdsAsync(distinct, ct)).Where(a => a.DeletedAt is null).ToList();
        }
        else if (query.SiteId.HasValue)
        {
            agents = (await agentRepo.GetBySiteIdAsync(query.SiteId.Value)).Where(a => a.DeletedAt is null).ToList();
        }
        else if (query.TenantId.HasValue)
        {
            agents = (await agentRepo.GetByClientIdAsync(query.TenantId.Value)).Where(a => a.DeletedAt is null).ToList();
        }
        else
        {
            agents = (await agentRepo.GetAllAsync()).Where(a => a.DeletedAt is null).ToList();
        }

        if (scopeContext is not null && agents.Count > 0)
        {
            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.View);
            var siteIds = agents.Select(a => a.SiteId).Distinct().ToList();
            var sitesById = new Dictionary<Guid, Site>(siteIds.Count);
            foreach (var sid in siteIds)
            {
                var site = await siteRepo.GetByIdAsync(sid);
                if (site is not null) sitesById[sid] = site;
            }
            agents = agents
                .Where(a => sitesById.TryGetValue(a.SiteId, out var site)
                    && TenantScopePolicy.Allows(access, site.ClientId, site.Id))
                .ToList();
        }

        var cutoff = DateTime.UtcNow.AddHours(-2);
        var agentIds = agents.Select(a => a.Id).ToList();

        var presences = presenceId != Guid.Empty && agentIds.Count > 0
            ? await db.P2pArtifactPresences
                .AsNoTracking()
                .Where(p => p.ArtifactId == presenceId && agentIds.Contains(p.AgentId) && p.LastSeenAt >= cutoff)
                .ToDictionaryAsync(p => p.AgentId, p => p.LastSeenAt, ct)
            : new Dictionary<Guid, DateTime>();

        var items = agents
            .OrderBy(a => a.Hostname, StringComparer.OrdinalIgnoreCase)
            .Select(a =>
            {
                var has = presences.TryGetValue(a.Id, out var seenAt);
                return new P2pPreloadAgentStatusItemDto(
                    a.Id,
                    a.Hostname,
                    a.EffectiveStatus == AgentStatus.Online,
                    has,
                    has ? seenAt : null);
            })
            .ToList();

        var cachedCount = items.Count(i => i.Cached);
        return Result<P2pPreloadStatusDto>.Success(new P2pPreloadStatusDto(
            PackageId: packageId,
            InstallationType: isCustom ? "custom" : "winget",
            Version: version,
            ArtifactKey: artifactKey,
            TotalAgents: items.Count,
            CachedCount: cachedCount,
            PendingCount: items.Count - cachedCount,
            Agents: items));
    }
}
