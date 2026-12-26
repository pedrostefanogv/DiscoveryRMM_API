using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Notifications.Commands;
using Discovery.Core.Cqrs.Notifications.Queries;
using Discovery.Core.Interfaces;
using Mediator;

namespace Discovery.Infrastructure.Cqrs.Notifications;

public sealed class ListNotificationsQueryHandler(
    INotificationService service
) : IRequestHandler<ListNotificationsQuery, Result<IReadOnlyList<NotificationDto>>>
{
    public async ValueTask<Result<IReadOnlyList<NotificationDto>>> Handle(
        ListNotificationsQuery q, CancellationToken ct)
    {
        var notifications = await service.GetRecentAsync(
            q.RecipientUserId, q.RecipientAgentId, null, q.Topic, null, q.IsRead, q.Limit);
        var items = notifications.Select(n => new NotificationDto(
            n.Id, n.EventType, n.Topic, n.Title, n.Message,
            n.Severity.ToString(), n.IsRead, n.CreatedAt, n.PayloadJson)).ToList().AsReadOnly();
        return Result<IReadOnlyList<NotificationDto>>.Success(items);
    }
}

public sealed class MarkNotificationReadCommandHandler(
    INotificationService service
) : IRequestHandler<MarkNotificationReadCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(MarkNotificationReadCommand cmd, CancellationToken ct)
    {
        var ok = await service.MarkAsReadAsync(cmd.Id, cmd.RecipientUserId, cmd.RecipientAgentId);
        return ok
            ? Result<VoidResult>.Success(VoidResult.Value)
            : Result<VoidResult>.Failure(Error.NotFound($"Notification {cmd.Id} not found"));
    }
}

public sealed class DeleteNotificationCommandHandler(
    INotificationService service
) : IRequestHandler<DeleteNotificationCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteNotificationCommand cmd, CancellationToken ct)
    {
        var ok = await service.DeleteAsync(cmd.Id, cmd.RecipientUserId, cmd.RecipientAgentId);
        return ok
            ? Result<VoidResult>.Success(VoidResult.Value)
            : Result<VoidResult>.Failure(Error.NotFound($"Notification {cmd.Id} not found"));
    }
}
