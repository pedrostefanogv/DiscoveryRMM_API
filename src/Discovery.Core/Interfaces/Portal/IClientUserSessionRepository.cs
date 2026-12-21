using Discovery.Core.Entities.Portal;

namespace Discovery.Core.Interfaces.Portal;

public interface IClientUserSessionRepository
{
    Task<ClientUserSession?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<ClientUserSession?> GetByRefreshTokenHashAsync(string refreshTokenHash, CancellationToken ct = default);
    Task<ClientUserSession?> GetByRefreshTokenHashWithGracePeriodAsync(string refreshTokenHash, CancellationToken ct = default);
    Task<IReadOnlyList<ClientUserSession>> GetActiveByClientUserIdAsync(Guid clientUserId, CancellationToken ct = default);
    Task<ClientUserSession> CreateAsync(ClientUserSession session, CancellationToken ct = default);
    Task<bool> RevokeAsync(Guid sessionId, CancellationToken ct = default);
    Task<bool> RevokeWithGracePeriodAsync(Guid sessionId, TimeSpan gracePeriod, CancellationToken ct = default);
    Task<int> RevokeAllByClientUserIdAsync(Guid clientUserId, CancellationToken ct = default);
    Task<bool> UpdateTokensAsync(
        Guid sessionId,
        string newAccessTokenHash,
        string newRefreshTokenHash,
        DateTime newExpiresAt,
        CancellationToken ct = default);
}
