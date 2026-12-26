using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Clients.Commands;
using Discovery.Core.Cqrs.Clients.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Mediator;

namespace Discovery.Infrastructure.Cqrs.Clients;

public sealed class GetAllClientsQueryHandler(
    IClientRepository repo,
    IScopeContext scopeContext
) : IRequestHandler<GetAllClientsQuery, Result<IReadOnlyList<Client>>>
{
    public async ValueTask<Result<IReadOnlyList<Client>>> Handle(GetAllClientsQuery q, CancellationToken ct)
    {
        var scope = await scopeContext.GetAccessAsync(ResourceType.Clients, ActionType.View);
        List<Client> clients;
        if (scope.HasGlobalAccess)
        {
            clients = (await repo.GetAllAsync(q.IncludeInactive)).ToList();
        }
        else
        {
            var allowedIds = scope.AllowedClientIds.ToHashSet();
            clients = (await repo.GetAllAsync(q.IncludeInactive))
                .Where(c => allowedIds.Contains(c.Id))
                .ToList();
        }
        return Result<IReadOnlyList<Client>>.Success(clients);
    }
}

public sealed class GetClientByIdQueryHandler(
    IClientRepository repo,
    IScopeContext scopeContext
) : IRequestHandler<GetClientByIdQuery, Result<Client>>
{
    public async ValueTask<Result<Client>> Handle(GetClientByIdQuery q, CancellationToken ct)
    {
        var scope = await scopeContext.GetAccessAsync(ResourceType.Clients, ActionType.View);
        if (!scope.HasGlobalAccess && !scope.AllowedClientIds.Contains(q.Id))
            return Result<Client>.Failure(Error.NotFound("Client not found."));

        var client = await repo.GetByIdAsync(q.Id);
        return client is null
            ? Result<Client>.Failure(Error.NotFound("Client not found."))
            : Result<Client>.Success(client);
    }
}

public sealed class CreateClientCommandHandler(
    IClientRepository repo
) : IRequestHandler<CreateClientCommand, Result<Client>>
{
    public async ValueTask<Result<Client>> Handle(CreateClientCommand cmd, CancellationToken ct)
    {
        // Validação antes de qualquer escrita: um nome vazio/ausente não cria
        // linha nenhuma e responde 400 em vez de persistir um cliente sem nome.
        if (string.IsNullOrWhiteSpace(cmd.Name))
            return Result<Client>.Failure(Error.Validation("Name", "Client name is required."));

        var client = new Client { Name = cmd.Name, Notes = cmd.Notes };
        var created = await repo.CreateAsync(client);
        return Result<Client>.Success(created);
    }
}

public sealed class UpdateClientCommandHandler(
    IClientRepository repo,
    IScopeContext scopeContext
) : IRequestHandler<UpdateClientCommand, Result<Client>>
{
    public async ValueTask<Result<Client>> Handle(UpdateClientCommand cmd, CancellationToken ct)
    {
        var scope = await scopeContext.GetAccessAsync(ResourceType.Clients, ActionType.Edit);
        if (!TenantScopePolicy.Allows(scope, cmd.Id, Guid.Empty))
            return Result<Client>.Failure(Error.Forbidden("Você não tem acesso a este cliente."));

        var client = await repo.GetByIdAsync(cmd.Id);
        if (client is null)
            return Result<Client>.Failure(Error.NotFound("Client not found."));

        client.Name = cmd.Name;
        client.Notes = cmd.Notes;
        client.IsActive = cmd.IsActive;
        await repo.UpdateAsync(client);
        return Result<Client>.Success(client);
    }
}

public sealed class DeleteClientCommandHandler(
    IClientRepository repo,
    IScopeContext scopeContext
) : IRequestHandler<DeleteClientCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteClientCommand cmd, CancellationToken ct)
    {
        var scope = await scopeContext.GetAccessAsync(ResourceType.Clients, ActionType.Delete);
        if (!TenantScopePolicy.Allows(scope, cmd.Id, Guid.Empty))
            return Result<VoidResult>.Failure(Error.Forbidden("Você não tem acesso a este cliente."));

        await repo.DeleteAsync(cmd.Id);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class GetClientCustomFieldsQueryHandler(
    IClientRepository repo,
    IScopeContext scopeContext,
    ICustomFieldService customFieldService
) : IRequestHandler<GetClientCustomFieldsQuery, Result<IReadOnlyList<object>>>
{
    public async ValueTask<Result<IReadOnlyList<object>>> Handle(GetClientCustomFieldsQuery q, CancellationToken ct)
    {
        var scope = await scopeContext.GetAccessAsync(ResourceType.Clients, ActionType.View);
        if (!TenantScopePolicy.Allows(scope, q.ClientId, Guid.Empty))
            return Result<IReadOnlyList<object>>.Failure(Error.NotFound("Client not found."));

        var client = await repo.GetByIdAsync(q.ClientId);
        if (client is null)
            return Result<IReadOnlyList<object>>.Failure(Error.NotFound("Client not found."));

        var values = await customFieldService.GetValuesAsync(CustomFieldScopeType.Client, q.ClientId, q.IncludeSecrets, ct, q.IncludeHidden);
        return Result<IReadOnlyList<object>>.Success(values);
    }
}

public sealed class GetClientCustomFieldSchemaQueryHandler(
    IClientRepository repo,
    IScopeContext scopeContext,
    ICustomFieldService customFieldService
) : IRequestHandler<GetClientCustomFieldSchemaQuery, Result<IReadOnlyList<CustomFieldSchemaItemDto>>>
{
    public async ValueTask<Result<IReadOnlyList<CustomFieldSchemaItemDto>>> Handle(GetClientCustomFieldSchemaQuery q, CancellationToken ct)
    {
        var scope = await scopeContext.GetAccessAsync(ResourceType.Clients, ActionType.View);
        if (!TenantScopePolicy.Allows(scope, q.ClientId, Guid.Empty))
            return Result<IReadOnlyList<CustomFieldSchemaItemDto>>.Failure(Error.NotFound("Client not found."));

        var client = await repo.GetByIdAsync(q.ClientId);
        if (client is null)
            return Result<IReadOnlyList<CustomFieldSchemaItemDto>>.Failure(Error.NotFound("Client not found."));

        var schema = await customFieldService.GetSchemaAsync(
            CustomFieldScopeType.Client,
            q.ClientId,
            includeInactive: false,
            includeSecrets: q.IncludeSecrets,
            cancellationToken: ct,
            visibleOnly: true);

        return Result<IReadOnlyList<CustomFieldSchemaItemDto>>.Success(schema);
    }
}

public sealed class UpsertClientCustomFieldCommandHandler(
    IClientRepository repo,
    IScopeContext scopeContext,
    ICustomFieldService customFieldService
) : IRequestHandler<UpsertClientCustomFieldCommand, Result<object>>
{
    public async ValueTask<Result<object>> Handle(UpsertClientCustomFieldCommand cmd, CancellationToken ct)
    {
        var scope = await scopeContext.GetAccessAsync(ResourceType.Clients, ActionType.Edit);
        if (!TenantScopePolicy.Allows(scope, cmd.ClientId, Guid.Empty))
            return Result<object>.Failure(Error.Forbidden("Você não tem acesso a este cliente."));

        var client = await repo.GetByIdAsync(cmd.ClientId);
        if (client is null)
            return Result<object>.Failure(Error.NotFound("Client not found."));

        try
        {
            var value = await customFieldService.UpsertValueAsync(
                new Core.DTOs.UpsertCustomFieldValueInput(
                    cmd.DefinitionId, CustomFieldScopeType.Client, cmd.ClientId, cmd.ValueJson, cmd.Username),
                ct);
            return Result<object>.Success(value);
        }
        catch (InvalidOperationException ex)
        {
            return Result<object>.Failure(Error.Validation("Value", ex.Message));
        }
    }
}
