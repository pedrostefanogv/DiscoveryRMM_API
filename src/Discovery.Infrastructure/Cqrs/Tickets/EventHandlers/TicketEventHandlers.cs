using Discovery.Core.Cqrs.Tickets.Events;
using Discovery.Core.Interfaces;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Cqrs.Tickets.EventHandlers;

public sealed class TicketCreatedLogHandler(
    ILogger<TicketCreatedLogHandler> logger,
    ITicketKpiCacheService? kpiCache = null) : INotificationHandler<TicketCreatedEvent>
{
    public async ValueTask Handle(TicketCreatedEvent e, CancellationToken ct)
    {
        logger.LogInformation("Ticket {Id}: {Title}", e.TicketId, e.Title);
        if (kpiCache is not null)
            await kpiCache.InvalidateAsync(e.ClientId, ct);
    }
}

public sealed class TicketStateChangedLogHandler(
    ILogger<TicketStateChangedLogHandler> logger,
    ITicketKpiCacheService? kpiCache = null) : INotificationHandler<TicketStateChangedEvent>
{
    public async ValueTask Handle(TicketStateChangedEvent e, CancellationToken ct)
    {
        logger.LogInformation("Ticket {Id}: {Prev}->{New}", e.TicketId, e.PreviousStateId, e.NewStateId);
        if (kpiCache is not null)
            await kpiCache.InvalidateAllAsync(ct);
    }
}

public sealed class SlaBreachLogHandler(
    ILogger<SlaBreachLogHandler> logger,
    ITicketKpiCacheService? kpiCache = null) : INotificationHandler<SlaBreachEvent>
{
    public async ValueTask Handle(SlaBreachEvent e, CancellationToken ct)
    {
        logger.LogWarning("SLA breached: ticket {Id}", e.TicketId);
        if (kpiCache is not null)
            await kpiCache.InvalidateAllAsync(ct);
    }
}

public sealed class TicketAssignedLogHandler(
    ILogger<TicketAssignedLogHandler> logger,
    ITicketKpiCacheService? kpiCache = null) : INotificationHandler<TicketAssignedEvent>
{
    public async ValueTask Handle(TicketAssignedEvent e, CancellationToken ct)
    {
        logger.LogInformation("Ticket {Id} assigned: {Prev}->{New}", e.TicketId, e.PreviousAssigneeId, e.NewAssigneeId);
        if (kpiCache is not null)
            await kpiCache.InvalidateAllAsync(ct);
    }
}

public sealed class TicketCommentAddedLogHandler(
    ILogger<TicketCommentAddedLogHandler> logger) : INotificationHandler<TicketCommentAddedEvent>
{
    public ValueTask Handle(TicketCommentAddedEvent e, CancellationToken ct)
    {
        logger.LogInformation("Ticket {Id} comment {CommentId} added (internal={IsInternal})", e.TicketId, e.CommentId, e.IsInternal);
        return ValueTask.CompletedTask;
    }
}
