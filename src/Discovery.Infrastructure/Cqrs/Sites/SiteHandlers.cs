using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Sites.Commands;
using Discovery.Core.Cqrs.Sites.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Mediator;

namespace Discovery.Infrastructure.Cqrs.Sites;

public sealed class GetSitesByClientQueryHandler(
    ISiteRepository repo
) : IRequestHandler<GetSitesByClientQuery, Result<IReadOnlyList<Site>>>
{
    public async ValueTask<Result<IReadOnlyList<Site>>> Handle(GetSitesByClientQuery q, CancellationToken ct)
    {
        var sites = await repo.GetByClientIdAsync(q.ClientId, q.IncludeInactive);
        return Result<IReadOnlyList<Site>>.Success(sites.ToList());
    }
}

public sealed class GetAllSitesQueryHandler(
    ISiteRepository repo,
    IClientRepository clientRepo,
    IScopeContext scopeContext,
    ISiteAgentCountService agentCountService
) : IRequestHandler<GetAllSitesQuery, Result<IReadOnlyList<SiteWithClientDto>>>
{
    public async ValueTask<Result<IReadOnlyList<SiteWithClientDto>>> Handle(GetAllSitesQuery q, CancellationToken ct)
    {
        var scope = await scopeContext.GetAccessAsync(ResourceType.Sites, ActionType.View);

        List<Site> sites;
        if (scope.HasGlobalAccess)
        {
            sites = (await repo.GetAllAsync(q.IncludeInactive)).ToList();
        }
        else
        {
            // Acesso pode ser por cliente ou apenas por sites específicos: une as
            // duas origens e remove duplicatas.
            sites = [];
            if (scope.AllowedClientIds.Count > 0)
                sites.AddRange(await repo.GetByClientIdsAsync(scope.AllowedClientIds, q.IncludeInactive));
            if (scope.AllowedSiteIds.Count > 0)
                sites.AddRange(await repo.GetByIdsAsync(scope.AllowedSiteIds, q.IncludeInactive));
        }

        var distinct = sites
            .GroupBy(site => site.Id)
            .Select(group => group.First())
            .OrderBy(site => site.Name)
            .ToList();

        // Resolve nome/estado do cliente no servidor (o usuário pode não ter
        // permissão de listar clientes).
        var clientMap = (await clientRepo.GetAllAsync(includeInactive: true))
            .ToDictionary(client => client.Id);

        // Contagem de agentes por site em uma única query (evita N+1 na tela /sites).
        var agentCounts = await agentCountService.GetCountsBySiteIdsAsync(
            distinct.Select(site => site.Id).ToList(), ct);

        var result = distinct
            .Select(site =>
            {
                clientMap.TryGetValue(site.ClientId, out var client);
                agentCounts.TryGetValue(site.Id, out var count);
                return new SiteWithClientDto(
                    site.Id,
                    site.ClientId,
                    site.Name,
                    site.Notes,
                    site.IsActive,
                    site.CreatedAt,
                    site.UpdatedAt,
                    client?.Name,
                    client?.IsActive ?? true,
                    count.Total,
                    count.Online,
                    count.Maintenance);
            })
            .ToList();

        return Result<IReadOnlyList<SiteWithClientDto>>.Success(result);
    }
}

public sealed class GetSiteByIdQueryHandler(
    ISiteRepository repo
) : IRequestHandler<GetSiteByIdQuery, Result<Site>>
{
    public async ValueTask<Result<Site>> Handle(GetSiteByIdQuery q, CancellationToken ct)
    {
        var site = await repo.GetByIdAsync(q.SiteId);
        if (site is null || site.ClientId != q.ClientId)
            return Result<Site>.Failure(Error.NotFound("Site not found."));
        return Result<Site>.Success(site);
    }
}

public sealed class CreateSiteCommandHandler(
    ISiteRepository repo
) : IRequestHandler<CreateSiteCommand, Result<Site>>
{
    public async ValueTask<Result<Site>> Handle(CreateSiteCommand cmd, CancellationToken ct)
    {
        var site = new Site { ClientId = cmd.ClientId, Name = cmd.Name, Notes = cmd.Notes };
        var created = await repo.CreateAsync(site);
        return Result<Site>.Success(created);
    }
}

public sealed class UpdateSiteCommandHandler(
    ISiteRepository repo
) : IRequestHandler<UpdateSiteCommand, Result<Site>>
{
    public async ValueTask<Result<Site>> Handle(UpdateSiteCommand cmd, CancellationToken ct)
    {
        var site = await repo.GetByIdAsync(cmd.SiteId);
        if (site is null || site.ClientId != cmd.ClientId)
            return Result<Site>.Failure(Error.NotFound("Site not found."));

        site.Name = cmd.Name;
        site.Notes = cmd.Notes;
        site.IsActive = cmd.IsActive;
        await repo.UpdateAsync(site);
        return Result<Site>.Success(site);
    }
}

public sealed class DeleteSiteCommandHandler(
    ISiteRepository repo
) : IRequestHandler<DeleteSiteCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteSiteCommand cmd, CancellationToken ct)
    {
        var site = await repo.GetByIdAsync(cmd.SiteId);
        if (site is null || site.ClientId != cmd.ClientId)
            return Result<VoidResult>.Failure(Error.NotFound("Site not found."));
        await repo.DeleteAsync(cmd.SiteId);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class GetSiteCustomFieldsQueryHandler(
    ISiteRepository repo,
    ICustomFieldService customFieldService
) : IRequestHandler<GetSiteCustomFieldsQuery, Result<IReadOnlyList<object>>>
{
    public async ValueTask<Result<IReadOnlyList<object>>> Handle(GetSiteCustomFieldsQuery q, CancellationToken ct)
    {
        var site = await repo.GetByIdAsync(q.SiteId);
        if (site is null || site.ClientId != q.ClientId)
            return Result<IReadOnlyList<object>>.Failure(Error.NotFound("Site not found."));

        var values = await customFieldService.GetValuesAsync(CustomFieldScopeType.Site, q.SiteId, q.IncludeSecrets, ct, q.IncludeHidden);
        return Result<IReadOnlyList<object>>.Success(values);
    }
}

public sealed class GetSiteCustomFieldSchemaQueryHandler(
    ISiteRepository repo,
    ICustomFieldService customFieldService
) : IRequestHandler<GetSiteCustomFieldSchemaQuery, Result<IReadOnlyList<CustomFieldSchemaItemDto>>>
{
    public async ValueTask<Result<IReadOnlyList<CustomFieldSchemaItemDto>>> Handle(GetSiteCustomFieldSchemaQuery q, CancellationToken ct)
    {
        var site = await repo.GetByIdAsync(q.SiteId);
        if (site is null || site.ClientId != q.ClientId)
            return Result<IReadOnlyList<CustomFieldSchemaItemDto>>.Failure(Error.NotFound("Site not found."));

        var schema = await customFieldService.GetSchemaAsync(
            CustomFieldScopeType.Site,
            q.SiteId,
            includeInactive: false,
            includeSecrets: q.IncludeSecrets,
            cancellationToken: ct,
            visibleOnly: true);

        return Result<IReadOnlyList<CustomFieldSchemaItemDto>>.Success(schema);
    }
}

public sealed class UpsertSiteCustomFieldCommandHandler(
    ISiteRepository repo,
    ICustomFieldService customFieldService
) : IRequestHandler<UpsertSiteCustomFieldCommand, Result<object>>
{
    public async ValueTask<Result<object>> Handle(UpsertSiteCustomFieldCommand cmd, CancellationToken ct)
    {
        var site = await repo.GetByIdAsync(cmd.SiteId);
        if (site is null || site.ClientId != cmd.ClientId)
            return Result<object>.Failure(Error.NotFound("Site not found."));

        try
        {
            var value = await customFieldService.UpsertValueAsync(
                new Core.DTOs.UpsertCustomFieldValueInput(
                    cmd.DefinitionId, CustomFieldScopeType.Site, cmd.SiteId, cmd.ValueJson, cmd.Username),
                ct);
            return Result<object>.Success(value);
        }
        catch (InvalidOperationException ex)
        {
            return Result<object>.Failure(Error.Validation("Value", ex.Message));
        }
    }
}
