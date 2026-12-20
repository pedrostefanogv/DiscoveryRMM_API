namespace Discovery.Core.Interfaces;

/// <summary>
/// Fonte única da autorização por vínculo para os endpoints user-auth do chat.
/// A ACL do chamado continua sendo verificada separadamente e também é obrigatória.
/// O caminho agent-auth não usa este guard: ele é vinculado ao AgentId autenticado.
/// </summary>
public interface ITicketChatAccessGuard
{
    Task<bool> HasActiveMembershipAsync(Guid sessionId, Guid? userId, CancellationToken cancellationToken = default);
    Task<bool> IsActiveOwnerAsync(Guid sessionId, Guid? userId, CancellationToken cancellationToken = default);
}
