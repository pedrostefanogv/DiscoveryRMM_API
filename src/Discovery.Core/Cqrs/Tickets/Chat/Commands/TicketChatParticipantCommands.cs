using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;

namespace Discovery.Core.Cqrs.Tickets.Chat.Commands;

/// <summary>Convida um usuário interno do suporte para acompanhar esta sessão.</summary>
public sealed record InviteTicketChatParticipantCommand(
    Guid SessionId,
    Guid TargetUserId,
    Guid? RequestedByUserId,
    string? RequestedByName) : ICommand<Result<TicketChatParticipantDto>>;

/// <summary>Aceite do convite pelo próprio usuário convidado.</summary>
public sealed record AcceptTicketChatParticipantInviteCommand(
    Guid ParticipantId,
    Guid UserId) : ICommand<Result<TicketChatParticipantDto>>;

/// <summary>Recusa do convite pelo próprio usuário convidado.</summary>
public sealed record DeclineTicketChatParticipantInviteCommand(
    Guid ParticipantId,
    Guid UserId) : ICommand<Result<TicketChatParticipantDto>>;

/// <summary>Remoção de um colaborador, feita somente pelo Owner ativo.</summary>
public sealed record RemoveTicketChatParticipantCommand(
    Guid SessionId,
    Guid TargetUserId,
    Guid? RequestedByUserId,
    string? RequestedByName) : ICommand<Result<TicketChatParticipantDto>>;
