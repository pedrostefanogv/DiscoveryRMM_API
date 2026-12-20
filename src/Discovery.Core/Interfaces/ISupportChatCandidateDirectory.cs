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
}
