using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Enums;

namespace Discovery.Core.Cqrs.Tickets.Chat.Commands;

/// <summary>
/// Inicia uma sessão de chat de suporte para o chamado. Somente o atendente
/// (endpoint user-auth) pode criar; valida agent presente/online, ausência de
/// sessão pendente/ativa no chamado e de chat ativo na mesma máquina.
/// </summary>
public sealed record StartTicketChatSessionCommand(
    Guid TicketId,
    Guid? StartedByUserId,
    string? StartedByName
) : ICommand<Result<TicketChatSessionDto>>;

/// <summary>
/// Inicia uma sessão de chat de suporte AVULSA (sem chamado) para a máquina.
/// Somente o atendente (endpoint user-auth) pode criar; valida agent
/// presente/online e ausência de chat pendente/ativo na mesma máquina.
/// </summary>
public sealed record StartAgentSupportChatSessionCommand(
    Guid AgentId,
    Guid? StartedByUserId,
    string? StartedByName
) : ICommand<Result<TicketChatSessionDto>>;

/// <summary>Reenvia o convite de uma sessão pendente ainda não expirada.</summary>
public sealed record RetryTicketChatInviteCommand(Guid SessionId)
    : ICommand<Result<TicketChatSessionDto>>;

/// <summary>
/// Resposta do agent ao convite (aceite/recusa). Somente agent-auth; a sessão
/// precisa pertencer ao agent autenticado.
/// </summary>
public sealed record RespondTicketChatInviteCommand(
    Guid SessionId,
    Guid AgentId,
    bool Accepted,
    string? Reason,
    Guid? ClientUserId = null
) : ICommand<Result<TicketChatSessionDto>>;

/// <summary>
/// Envia uma mensagem na sessão. `ClientMessageId` é a chave de idempotência
/// (gerada pelo servidor quando ausente).
/// </summary>
public sealed record SendTicketChatMessageCommand(
    Guid SessionId,
    Guid? AuthorUserId,
    string? AuthorName,
    string AuthorKind,
    string Body,
    IReadOnlyList<Guid>? AttachmentIds,
    Guid? ClientMessageId,
    Guid? AuthorClientUserId = null
) : ICommand<Result<TicketChatMessageDto>>;

/// <summary>
/// Encerra a sessão (suporte, usuário final via agent, ou sistema/job).
/// </summary>
public sealed record EndTicketChatSessionCommand(
    Guid SessionId,
    string EndedBy,
    string? Reason,
    Guid? EndedByUserId = null
) : ICommand<Result<TicketChatSessionDto>>;

/// <summary>
/// Solicita uma ação assistida ao usuário final dentro da sessão ativa
/// (ex.: captura de tela ou coleta de diagnóstico).
/// </summary>
public sealed record RequestTicketChatAssistedActionCommand(
    Guid SessionId,
    string ActionType,
    Guid? RequestedByUserId,
    string? RequestedByName
) : ICommand<Result<TicketChatMessageDto>>;

/// <summary>
/// Vincula uma sessão de chat avulsa a um chamado existente ou cria um novo chamado.
/// </summary>
public sealed record LinkSupportChatToTicketCommand(
    Guid SessionId,
    Guid? ExistingTicketId,
    string? Title,
    string? Description,
    TicketPriority Priority,
    Guid? DepartmentId,
    Guid? RequestedByUserId,
    string? RequestedByName
) : ICommand<Result<TicketChatSessionDto>>;

/// <summary>
/// Transfere a responsabilidade de uma sessão de chat para outro técnico.
/// </summary>
public sealed record TransferTicketChatSessionCommand(
    Guid SessionId,
    Guid TargetUserId,
    Guid? RequestedByUserId,
    string? RequestedByName
) : ICommand<Result<TicketChatSessionDto>>;
