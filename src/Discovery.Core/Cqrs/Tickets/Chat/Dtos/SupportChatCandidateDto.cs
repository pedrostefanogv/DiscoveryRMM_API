namespace Discovery.Core.Cqrs.Tickets.Chat.Dtos;

/// <summary>Identidade mínima de um candidato a apoio no chat (nunca inclui segredos).</summary>
public sealed record SupportChatCandidateDto(
    Guid Id,
    string DisplayName,
    string Email,
    string Username);
