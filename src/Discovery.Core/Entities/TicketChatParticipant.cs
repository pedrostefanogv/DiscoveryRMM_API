using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

/// <summary>
/// Vínculo explícito de um usuário interno do suporte com uma sessão de chat.
/// O Owner nasce junto com a sessão; colaboradores entram somente por convite
/// aceito. A presença desse vínculo ativo — e não StartedByUserId — é o que
/// autoriza o atendente a ler, escrever, anexar ou gerenciar a conversa.
/// </summary>
public class TicketChatParticipant
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public Guid UserId { get; set; }
    public TicketChatParticipantRole Role { get; set; } = TicketChatParticipantRole.Collaborator;
    public TicketChatParticipantStatus Status { get; set; } = TicketChatParticipantStatus.Invited;
    public Guid? InvitedByUserId { get; set; }
    public string? InvitedByName { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? AcceptedAt { get; set; }
    public DateTime? DeclinedAt { get; set; }
    public DateTime? RemovedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }

    public TicketChatSession? Session { get; set; }

    public bool IsActive => Status == TicketChatParticipantStatus.Active;
    public bool IsOwner => Role == TicketChatParticipantRole.Owner;
}
