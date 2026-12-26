using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Mediator;

namespace Discovery.Infrastructure.Cqrs.Tickets.QueryHandlers;

public sealed class ListTicketSavedViewsQueryHandler(ITicketSavedViewRepository repo) : IRequestHandler<ListTicketSavedViewsQuery, Result<IReadOnlyList<TicketSavedView>>>
{ public async ValueTask<Result<IReadOnlyList<TicketSavedView>>> Handle(ListTicketSavedViewsQuery q, CancellationToken ct) => Result<IReadOnlyList<TicketSavedView>>.Success((await repo.GetByUserAsync(q.UserId, q.HasGlobalAccess, q.AllowedClientIds)).ToList()); }

public sealed class GetTicketSavedViewByIdQueryHandler(ITicketSavedViewRepository repo) : IRequestHandler<GetTicketSavedViewByIdQuery, Result<TicketSavedView>>
{
    public async ValueTask<Result<TicketSavedView>> Handle(GetTicketSavedViewByIdQuery q, CancellationToken ct)
    { var v = await repo.GetByIdAsync(q.Id); return v is null ? Result<TicketSavedView>.Failure(Error.NotFound("Saved view not found.")) : Result<TicketSavedView>.Success(v); }
}
