namespace Discovery.Core.Enums;

/// <summary>Papel de um usuário interno do suporte dentro de uma sessão de chat.</summary>
public enum TicketChatParticipantRole
{
    /// <summary>Responsável pela conversa; único que convida, remove e transfere.</summary>
    Owner = 0,

    /// <summary>Colaborador interno convidado para acompanhar e responder à conversa.</summary>
    Collaborator = 1
}
