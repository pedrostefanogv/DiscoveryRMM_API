using Discovery.Core.Cqrs.Tickets.Chat.Dtos;

namespace Discovery.Core.Interfaces;

public interface ISupportChatCandidateDirectory
{
    /// <summary>
    /// Usuários ativos que podem receber um convite de apoio neste escopo: têm
    /// SupportChat.Edit por role ativa em grupo ativo, em Global/Cliente do chat/Site
    /// do chat. A busca é por nome, login ou email; o limite é aplicado no serviço.
    /// </summary>
    Task<IReadOnlyList<SupportChatCandidateDto>> FindEligibleAsync(
        Guid clientId,
        Guid? siteId,
        string? query,
        int limit,
        Guid? excludeUserId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Valida se um usuário específico está ativo e possui SupportChat.Edit efetivo
    /// no escopo do chat (Global, Cliente ou Site da sessão).
    /// </summary>
    Task<bool> IsEligibleAsync(
        Guid userId,
        Guid clientId,
        Guid? siteId,
        CancellationToken ct = default)
        => Task.FromResult(true);
}
