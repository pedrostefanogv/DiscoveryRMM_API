using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;

namespace Discovery.Core.Cqrs.Tickets.Chat.Queries;

public sealed record GetTicketChatParticipantsQuery(Guid SessionId)
    : IQuery<Result<IReadOnlyList<TicketChatParticipantDto>>>;

public sealed record GetPendingTicketChatInvitesQuery(Guid UserId)
    : IQuery<Result<IReadOnlyList<TicketChatParticipantDto>>>;
