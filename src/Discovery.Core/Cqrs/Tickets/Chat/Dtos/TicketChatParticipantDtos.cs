namespace Discovery.Core.Cqrs.Tickets.Chat.Dtos;

/// <summary>Participante interno de uma conversa, sem expor dados sensíveis do usuário.</summary>
public sealed record TicketChatParticipantDto(
    Guid Id,
    Guid SessionId,
    Guid? TicketId,
    Guid? AgentId,
    Guid UserId,
    string? DisplayName,
    string Role,
    string Status,
    Guid? InvitedByUserId,
    string? InvitedByName,
    DateTime CreatedAt,
    DateTime? AcceptedAt,
    DateTime? ExpiresAt);

public sealed record InviteTicketChatParticipantRequest(Guid UserId);
