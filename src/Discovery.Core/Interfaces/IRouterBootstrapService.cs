namespace Discovery.Core.Interfaces;

public sealed record RouterBootstrapIssueResult(
    string Ticket,
    int ExpiresInSeconds,
    DateTime ExpiresAtUtc);

public sealed record RouterBootstrapPrincipal(
    Guid UserId,
    Guid AgentId,
    Guid SessionId,
    string AgentHostname,
    DateTime ExpiresAtUtc);

/// <summary>
/// Emite e consome tickets opacos de uso único e TTL curto para bootstrap do
/// aplicativo desktop Discovery Router (URI discovery-router:// ou arquivo .drouter),
/// evitando expor JWT de usuário ou NATS credentials fora da sessão.
/// </summary>
public interface IRouterBootstrapService
{
    Task<RouterBootstrapIssueResult> IssueAsync(
        Guid userId,
        Guid agentId,
        Guid sessionId,
        string agentHostname,
        CancellationToken ct = default);

    Task<RouterBootstrapPrincipal?> ConsumeAsync(
        string ticket,
        CancellationToken ct = default);
}
