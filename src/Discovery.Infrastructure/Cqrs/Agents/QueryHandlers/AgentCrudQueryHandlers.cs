using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Crud.Commands;
using Discovery.Core.Cqrs.Agents.Crud.Queries;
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

namespace Discovery.Infrastructure.Cqrs.Agents.QueryHandlers;

public sealed class GetAgentByIdQueryHandler(
    IAgentRepository agentRepo,
    IAgentHardwareRepository hardwareRepo,
    IHeartbeatCacheService heartbeatCache,
    IConfigurationResolver configResolver,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    DiscoveryDbContext? db = null
) : IRequestHandler<GetAgentByIdQuery, Result<AgentDto>>
{
    public async ValueTask<Result<AgentDto>> Handle(GetAgentByIdQuery q, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(q.Id);
        if (agent is null)
            return Result<AgentDto>.Failure(Error.NotFound("Agent not found."));

        // IDOR: o filtro AccessList no endpoint só prova que o usuário possui
        // Agents.View em ALGUM escopo. O recorte de tenant acontece aqui: um
        // técnico escopado ao cliente A não pode LER o agente do cliente B —
        // responde NotFound (sem revelar existência).
        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.View);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<AgentDto>.Failure(Error.NotFound("Agent not found."));

        var heartbeat = await heartbeatCache.GetHeartbeatAsync(agent.Id);
        AgentQueryHelper.ApplyRealtimeHeartbeat(agent, heartbeat);
        var grace = await AgentQueryHelper.GetOnlineGraceSecondsAsync(configResolver, agent.SiteId);
        var isStale = AgentQueryHelper.IsAgentStale(agent, grace);
        AgentQueryHelper.ApplyEffectiveStatus(agent, grace);

        var machineByAgent = await AgentQueryHelper.GetMachineIdentityByAgentAsync(
            hardwareRepo, [agent.Id], ct);
        var dto = AgentQueryHelper.MapToDto(agent, heartbeat, machineByAgent.GetValueOrDefault(agent.Id))
            with { IsStale = isStale };

        // Preferência do usuário logado: valor ao vivo do heartbeat (Redis) →
        // último persistido. O MapToDto de 1 argumento devolve só o persistido.
        dto = AgentQueryHelper.WithLiveLoggedUser(dto, agent, heartbeat);

        // Popula o ClientId do agente (o site guarda a associação ao cliente).
        // Necessário para o frontend resolver a cadeia Cliente → Site → Hostname
        // na interface de acesso remoto.
        if (site is not null)
            dto = dto with { ClientId = site.ClientId };

        if (agent.PatchRingId.HasValue)
        {
            string? ringName = null;
            if (db is not null)
            {
                ringName = await db.PatchRings.AsNoTracking()
                    .Where(r => r.Id == agent.PatchRingId.Value)
                    .Select(r => r.Name)
                    .FirstOrDefaultAsync(ct);
            }

            dto = dto with
            {
                PatchRingId = agent.PatchRingId,
                PatchRingName = ringName,
                PatchRingManualOverride = agent.PatchRingManualOverride
            };
        }

        return Result<AgentDto>.Success(dto);
    }
}

public sealed class GetAgentsBySiteQueryHandler(
    IAgentRepository agentRepo,
    IAgentHardwareRepository hardwareRepo,
    IHeartbeatCacheService heartbeatCache,
    IConfigurationResolver configResolver,
    ISiteRepository siteRepo,
    IScopeContext scopeContext
) : IRequestHandler<GetAgentsBySiteQuery, Result<IReadOnlyList<AgentDto>>>
{
    public async ValueTask<Result<IReadOnlyList<AgentDto>>> Handle(GetAgentsBySiteQuery q, CancellationToken ct)
    {
        // Recorte de tenant: o site tem de pertencer a um cliente/site permitido
        // do usuário. Fora do escopo -> Forbidden (o controller devolve 403).
        var site = await siteRepo.GetByIdAsync(q.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.View);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, q.SiteId))
            return Result<IReadOnlyList<AgentDto>>.Failure(Error.Forbidden("Você não tem acesso a este site."));

        var agents = (await agentRepo.GetBySiteIdAsync(q.SiteId)).ToList();
        var heartbeatByAgent = await AgentQueryHelper.GetHeartbeatSnapshotAsync(heartbeatCache, agents.Select(a => a.Id));
        var grace = await AgentQueryHelper.GetOnlineGraceSecondsAsync(configResolver, q.SiteId);
        // Identidade da máquina (servidor + formato físico) em UMA consulta.
        var machineByAgent = await AgentQueryHelper.GetMachineIdentityByAgentAsync(
            hardwareRepo, agents.Select(a => a.Id).ToList(), ct);

        var dtos = new List<AgentDto>(agents.Count);
        foreach (var agent in agents)
        {
            var heartbeat = heartbeatByAgent.GetValueOrDefault(agent.Id);
            AgentQueryHelper.ApplyRealtimeHeartbeat(agent, heartbeat);
            var isStale = AgentQueryHelper.IsAgentStale(agent, grace);
            AgentQueryHelper.ApplyEffectiveStatus(agent, grace);
            dtos.Add(AgentQueryHelper.WithLiveLoggedUser(
                AgentQueryHelper.MapToDto(agent, heartbeat, machineByAgent.GetValueOrDefault(agent.Id)), agent, heartbeat)
                with { IsStale = isStale });
        }
        return Result<IReadOnlyList<AgentDto>>.Success(dtos);
    }
}

public sealed class GetAgentsByClientQueryHandler(
    IAgentRepository agentRepo,
    IAgentHardwareRepository hardwareRepo,
    IHeartbeatCacheService heartbeatCache,
    IConfigurationResolver configResolver,
    IScopeContext scopeContext
) : IRequestHandler<GetAgentsByClientQuery, Result<IReadOnlyList<AgentDto>>>
{
    public async ValueTask<Result<IReadOnlyList<AgentDto>>> Handle(GetAgentsByClientQuery q, CancellationToken ct)
    {
        // Recorte de tenant: cliente fora do escopo do usuário -> Forbidden.
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.View);
        if (!TenantScopePolicy.Allows(access, q.ClientId, Guid.Empty))
            return Result<IReadOnlyList<AgentDto>>.Failure(Error.Forbidden("Você não tem acesso a este cliente."));

        var agents = (await agentRepo.GetByClientIdAsync(q.ClientId)).ToList();
        var heartbeatByAgent = await AgentQueryHelper.GetHeartbeatSnapshotAsync(heartbeatCache, agents.Select(a => a.Id));
        var graceBySite = await AgentQueryHelper.GetOnlineGraceSecondsBySiteAsync(configResolver, agents.Select(a => a.SiteId).Distinct());
        // Identidade da máquina (servidor + formato físico) em UMA consulta.
        var machineByAgent = await AgentQueryHelper.GetMachineIdentityByAgentAsync(
            hardwareRepo, agents.Select(a => a.Id).ToList(), ct);

        var dtos = new List<AgentDto>(agents.Count);
        foreach (var agent in agents)
        {
            var heartbeat = heartbeatByAgent.GetValueOrDefault(agent.Id);
            AgentQueryHelper.ApplyRealtimeHeartbeat(agent, heartbeat);
            var grace = graceBySite.GetValueOrDefault(agent.SiteId, 60);
            var isStale = AgentQueryHelper.IsAgentStale(agent, grace);
            AgentQueryHelper.ApplyEffectiveStatus(agent, grace);
            dtos.Add(AgentQueryHelper.WithLiveLoggedUser(
                AgentQueryHelper.MapToDto(agent, heartbeat, machineByAgent.GetValueOrDefault(agent.Id)), agent, heartbeat)
                with { IsStale = isStale });
        }
        return Result<IReadOnlyList<AgentDto>>.Success(dtos);
    }
}

/// <summary>
/// Lixeira de agentes: página de soft-deleted com o clientId resolvido.
/// Não aplica heartbeat/status online — um agente excluído é sempre offline.
/// </summary>
public sealed class GetDeletedAgentsQueryHandler(
    DiscoveryDbContext db,
    ISiteRepository siteRepo
) : IRequestHandler<GetDeletedAgentsQuery, Result<DeletedAgentsPageDto>>
{
    public async ValueTask<Result<DeletedAgentsPageDto>> Handle(GetDeletedAgentsQuery q, CancellationToken ct)
    {
        var safePage = q.Page < 1 ? 1 : q.Page;
        var safePageSize = Math.Clamp(q.PageSize, 1, 200);

        var query = db.Agents
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(agent => agent.DeletedAt != null);

        if (q.SiteId.HasValue)
            query = query.Where(agent => agent.SiteId == q.SiteId.Value);

        if (q.ClientId.HasValue)
        {
            var targetClientId = q.ClientId.Value;
            query = query.Where(agent => db.Sites.Any(site => site.Id == agent.SiteId && site.ClientId == targetClientId));
        }

        // Row-level security: usuário sem acesso global só enxerga clientes/sites permitidos.
        if (!q.HasGlobalAccess)
        {
            var allowedClientIds = q.AllowedClientIds?.Distinct().ToArray() ?? [];
            var allowedSiteIds = q.AllowedSiteIds?.Distinct().ToArray() ?? [];
            if (allowedClientIds.Length == 0 && allowedSiteIds.Length == 0)
                return Result<DeletedAgentsPageDto>.Success(new DeletedAgentsPageDto([], 0, safePage, safePageSize));

            query = query.Where(agent =>
                allowedSiteIds.Contains(agent.SiteId) ||
                db.Sites.Any(site => site.Id == agent.SiteId && allowedClientIds.Contains(site.ClientId)));
        }

        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var term = q.Search.Trim().ToLowerInvariant();
            query = query.Where(agent =>
                agent.Hostname.ToLower().Contains(term) ||
                (agent.DisplayName != null && agent.DisplayName.ToLower().Contains(term)) ||
                (agent.LastIpAddress != null && agent.LastIpAddress.ToLower().Contains(term)) ||
                (agent.LoggedUser != null && agent.LoggedUser.ToLower().Contains(term)) ||
                (agent.OperatingSystem != null && agent.OperatingSystem.ToLower().Contains(term)) ||
                // Nome do site/cliente: a UI promete buscar por "cliente".
                db.Sites.Any(site => site.Id == agent.SiteId &&
                    (site.Name.ToLower().Contains(term) ||
                     db.Clients.Any(client => client.Id == site.ClientId && client.Name.ToLower().Contains(term)))));
        }

        var total = await query.CountAsync(ct);
        var agents = await query
            .OrderByDescending(agent => agent.DeletedAt)
            .ThenBy(agent => agent.Hostname)
            .Skip((safePage - 1) * safePageSize)
            .Take(safePageSize)
            .ToListAsync(ct);

        // Uma única consulta de sites (includeInactive: o site pode ter sido
        // desativado depois da exclusão do agente).
        var siteIds = agents.Select(a => a.SiteId).Distinct().ToList();
        var clientIdBySite = new Dictionary<Guid, Guid>();
        if (siteIds.Count > 0)
        {
            foreach (var site in await siteRepo.GetByIdsAsync(siteIds, includeInactive: true))
                clientIdBySite[site.Id] = site.ClientId;
        }

        var items = agents
            .Select(a => AgentQueryHelper.MapToDto(a) with
            {
                ClientId = clientIdBySite.GetValueOrDefault(a.SiteId),
                Status = "Offline",
                IsOnline = false,
                DeletedAt = a.DeletedAt
            })
            .ToList()
            .AsReadOnly();

        return Result<DeletedAgentsPageDto>.Success(new DeletedAgentsPageDto(items, total, safePage, safePageSize));
    }
}

public sealed class GetAgentCustomFieldsQueryHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    ICustomFieldService customFieldService
) : IRequestHandler<GetAgentCustomFieldsQuery, Result<IReadOnlyList<CustomFieldValueDto>>>
{
    public async ValueTask<Result<IReadOnlyList<CustomFieldValueDto>>> Handle(GetAgentCustomFieldsQuery q, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(q.AgentId);
        if (agent is null)
            return Result<IReadOnlyList<CustomFieldValueDto>>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.View);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<IReadOnlyList<CustomFieldValueDto>>.Failure(Error.NotFound("Agent not found."));

        var values = await customFieldService.GetValuesAsync(CustomFieldScopeType.Agent, q.AgentId, q.IncludeSecrets, ct, q.IncludeHidden);
        var dtos = values.Select(v => new CustomFieldValueDto(v.DefinitionId, v.Name, v.Label, v.ValueJson)).ToList();
        return Result<IReadOnlyList<CustomFieldValueDto>>.Success(dtos);
    }
}

public sealed class GetAgentCustomFieldSchemaQueryHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    ICustomFieldService customFieldService
) : IRequestHandler<GetAgentCustomFieldSchemaQuery, Result<IReadOnlyList<CustomFieldSchemaItemDto>>>
{
    public async ValueTask<Result<IReadOnlyList<CustomFieldSchemaItemDto>>> Handle(GetAgentCustomFieldSchemaQuery q, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(q.AgentId);
        if (agent is null)
            return Result<IReadOnlyList<CustomFieldSchemaItemDto>>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.View);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<IReadOnlyList<CustomFieldSchemaItemDto>>.Failure(Error.NotFound("Agent not found."));

        var schema = await customFieldService.GetSchemaAsync(
            CustomFieldScopeType.Agent,
            q.AgentId,
            includeInactive: false,
            includeSecrets: q.IncludeSecrets,
            cancellationToken: ct,
            visibleOnly: true);

        return Result<IReadOnlyList<CustomFieldSchemaItemDto>>.Success(schema);
    }
}

public sealed class GetAgentCustomFieldMapQueryHandler(
    DiscoveryDbContext db,
    IScopeContext scopeContext
) : IRequestHandler<GetAgentCustomFieldMapQuery, Result<AgentCustomFieldMapDto>>
{
    public async ValueTask<Result<AgentCustomFieldMapDto>> Handle(GetAgentCustomFieldMapQuery q, CancellationToken ct)
    {
        var definitionsQuery = db.CustomFieldDefinitions
            .AsNoTracking()
            .Where(definition =>
                definition.ScopeType == CustomFieldScopeType.Agent
                && definition.AllowWebRead
                && !definition.IsSecret);

        if (!q.IncludeInactive)
            definitionsQuery = definitionsQuery.Where(definition => definition.IsActive);

        var definitions = await definitionsQuery
            .OrderByDescending(definition => definition.IsPinned)
            .ThenBy(definition => definition.Label)
            .Select(definition => new AgentCustomFieldMapDefinitionDto(
                definition.Id,
                definition.Name,
                definition.Label,
                definition.DataType,
                definition.AllowAgentWrite))
            .ToListAsync(ct);

        var definitionIds = definitions.Select(definition => definition.DefinitionId).ToList();
        if (definitionIds.Count == 0)
            return Result<AgentCustomFieldMapDto>.Success(new AgentCustomFieldMapDto(definitions, []));

        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.View);
        List<AgentCustomFieldMapValueDto> values;
        if (access.HasGlobalAccess)
        {
            values = await db.CustomFieldValues
                .AsNoTracking()
                .Where(value =>
                    definitionIds.Contains(value.DefinitionId)
                    && value.ScopeType == CustomFieldScopeType.Agent
                    && value.EntityId != null)
                .Select(value => new AgentCustomFieldMapValueDto(
                    value.DefinitionId,
                    value.EntityId!.Value,
                    value.ValueJson))
                .ToListAsync(ct);
        }
        else
        {
            var allowedClientIds = access.AllowedClientIds.Distinct().ToArray();
            var allowedSiteIds = access.AllowedSiteIds.Distinct().ToArray();
            if (allowedClientIds.Length == 0 && allowedSiteIds.Length == 0)
            {
                values = [];
            }
            else
            {
                var allowedAgentIds = await db.Agents
                    .AsNoTracking()
                    .Where(a => allowedSiteIds.Contains(a.SiteId)
                                || db.Sites.Any(s => s.Id == a.SiteId && allowedClientIds.Contains(s.ClientId)))
                    .Select(a => a.Id)
                    .ToListAsync(ct);

                values = allowedAgentIds.Count == 0
                    ? []
                    : await db.CustomFieldValues
                        .AsNoTracking()
                        .Where(value =>
                            definitionIds.Contains(value.DefinitionId)
                            && value.ScopeType == CustomFieldScopeType.Agent
                            && value.EntityId != null
                            && allowedAgentIds.Contains(value.EntityId.Value))
                        .Select(value => new AgentCustomFieldMapValueDto(
                            value.DefinitionId,
                            value.EntityId!.Value,
                            value.ValueJson))
                        .ToListAsync(ct);
            }
        }

        return Result<AgentCustomFieldMapDto>.Success(new AgentCustomFieldMapDto(definitions, values));
    }
}

public sealed class UpsertAgentCustomFieldCommandHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    ICustomFieldService customFieldService
) : IRequestHandler<UpsertAgentCustomFieldCommand, Result<CustomFieldValueDto>>
{
    public async ValueTask<Result<CustomFieldValueDto>> Handle(UpsertAgentCustomFieldCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null)
            return Result<CustomFieldValueDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Edit);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<CustomFieldValueDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        try
        {
            var result = await customFieldService.UpsertValueAsync(
                new UpsertCustomFieldValueInput(cmd.DefinitionId, CustomFieldScopeType.Agent, cmd.AgentId, cmd.ValueJson, cmd.UpdatedBy ?? "api"), ct);
            return Result<CustomFieldValueDto>.Success(new CustomFieldValueDto(result.DefinitionId, result.Name, result.Label, result.ValueJson));
        }
        catch (InvalidOperationException ex)
        {
            return Result<CustomFieldValueDto>.Failure(Error.Validation("ValueJson", ex.Message));
        }
    }
}