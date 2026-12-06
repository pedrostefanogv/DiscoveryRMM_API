namespace Discovery.Core.Enums;

/// <summary>
/// Tipos de atividades que podem ser registradas em um ticket
/// </summary>
public enum TicketActivityType
{
    Created = 0,
    StateChanged = 1,
    Assigned = 2,
    Commented = 3,
    SlaWarning = 4,
    SlaBreached = 5,
    Escalated = 6,
    Reopened = 7,
    DepartmentChanged = 8,
    PriorityChanged = 9,
    DescriptionUpdated = 10,
    CategoryChanged = 11,
    Deleted = 12,
    RemoteSessionStarted = 13,
    RemoteSessionEnded = 14,
    AutomationLinked = 15,
    AutomationApproved = 16,
    AutomationRejected = 17,
    AutoCreatedFromAlert = 18,
    TicketMerged = 19,
    TicketRelationAdded = 20,
    TicketRelationRemoved = 21,
    KnowledgeLinked = 22,
    KnowledgeUnlinked = 23,
    Rated = 24,
    /// <summary>Solicitante (quem abriu) definido/alterado/removido.</summary>
    RequesterChanged = 25,
    /// <summary>Agent (máquina) vinculado/alterado/removido do chamado.</summary>
    AgentChanged = 26,

    /// <summary>Responsável definido automaticamente pela triagem por IA.</summary>
    AiAssigned = 27,

    /// <summary>Triagem por IA gerou sugestão de responsável (modo assistido).</summary>
    AiAssignmentSuggested = 28,

    /// <summary>Chat de suporte do chamado iniciado pelo atendente (convite enviado à máquina).</summary>
    ChatStarted = 29,

    /// <summary>Chat de suporte encerrado (pelo usuário, pelo suporte ou pelo sistema).</summary>
    ChatEnded = 30,

    /// <summary>Comentário excluído (soft delete) — permanece legível no histórico.</summary>
    CommentDeleted = 31,

    /// <summary>
    /// Chamado RESTAURADO da lixeira. Existe porque a exclusão é reversível: o
    /// histórico (comentários, anexos, timeline) nunca sai do banco, então um
    /// engano ao excluir precisa poder ser desfeito — e ficar auditado.
    /// </summary>
    Restored = 32,

    /// <summary>Solicitação de aprovação criada (manual ou automática via modelo).</summary>
    ApprovalRequested = 33,

    /// <summary>Solicitação de aprovação concedida.</summary>
    ApprovalApproved = 34,

    /// <summary>Solicitação de aprovação rejeitada.</summary>
    ApprovalRejected = 35,

    /// <summary>Solicitação de aprovação cancelada.</summary>
    ApprovalCancelled = 36
}
