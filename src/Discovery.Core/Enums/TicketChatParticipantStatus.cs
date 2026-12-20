namespace Discovery.Core.Enums;

/// <summary>Ciclo de vida do vínculo de um usuário do suporte com a sessão de chat.</summary>
public enum TicketChatParticipantStatus
{
    Invited = 0,
    Active = 1,
    Declined = 2,
    Removed = 3,
    Expired = 4
}
