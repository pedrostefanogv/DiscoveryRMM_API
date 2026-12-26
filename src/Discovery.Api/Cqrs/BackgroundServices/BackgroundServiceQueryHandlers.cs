using Discovery.Api.Services.BackgroundServices;
using Discovery.Core.Cqrs;
using Mediator;

namespace Discovery.Api.Cqrs.BackgroundServices;

public sealed class ListBackgroundServicesQueryHandler(BackgroundServiceRegistry registry)
    : IRequestHandler<ListBackgroundServicesQuery, Result<IReadOnlyList<BackgroundServiceSnapshot>>>
{
    public ValueTask<Result<IReadOnlyList<BackgroundServiceSnapshot>>> Handle(ListBackgroundServicesQuery q, CancellationToken ct)
    {
        var snapshot = registry.Snapshot();
        return ValueTask.FromResult(Result<IReadOnlyList<BackgroundServiceSnapshot>>.Success(snapshot));
    }
}

public sealed class GetBackgroundServiceByNameQueryHandler(BackgroundServiceRegistry registry)
    : IRequestHandler<GetBackgroundServiceByNameQuery, Result<BackgroundServiceSnapshot>>
{
    public ValueTask<Result<BackgroundServiceSnapshot>> Handle(GetBackgroundServiceByNameQuery q, CancellationToken ct)
    {
        var snapshot = registry.Get(q.Name);
        if (snapshot is null)
            return ValueTask.FromResult(Result<BackgroundServiceSnapshot>.Failure(Error.NotFound($"Background service '{q.Name}' not found")));
        return ValueTask.FromResult(Result<BackgroundServiceSnapshot>.Success(snapshot));
    }
}
