using Discovery.Core.Entities.Portal;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories.Portal;

public class ClientUserSessionRepository(DiscoveryDbContext db) : IClientUserSessionRepository
{
    public Task<ClientUserSession?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => db.ClientUserSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, ct);

    public Task<ClientUserSession?> GetByRefreshTokenHashAsync(string refreshTokenHash, CancellationToken ct = default)
        => db.ClientUserSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.RefreshTokenHash == refreshTokenHash && s.RevokedAt == null, ct);

    public Task<ClientUserSession?> GetByRefreshTokenHashWithGracePeriodAsync(string refreshTokenHash, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return db.ClientUserSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(
                s => s.RefreshTokenHash == refreshTokenHash
                     && (s.RevokedAt == null
                         || (s.RefreshTokenGracePeriodUntil.HasValue && s.RefreshTokenGracePeriodUntil.Value > now)),
                ct);
    }

    public async Task<IReadOnlyList<ClientUserSession>> GetActiveByClientUserIdAsync(Guid clientUserId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return await db.ClientUserSessions
            .AsNoTracking()
            .Where(s => s.ClientUserId == clientUserId && s.RevokedAt == null && s.ExpiresAt > now)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<ClientUserSession> CreateAsync(ClientUserSession session, CancellationToken ct = default)
    {
        if (session.Id == Guid.Empty)
            session.Id = IdGenerator.NewId();
        if (session.CreatedAt == default)
            session.CreatedAt = DateTime.UtcNow;

        db.ClientUserSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return session;
    }

    public async Task<bool> RevokeAsync(Guid sessionId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (db.Database.IsRelational())
        {
            var rows = await db.ClientUserSessions
                .Where(s => s.Id == sessionId && s.RevokedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.RevokedAt, _ => now)
                    .SetProperty(x => x.RefreshTokenGracePeriodUntil, _ => (DateTime?)null), ct);
            return rows > 0;
        }

        var session = await db.ClientUserSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.RevokedAt == null, ct);
        if (session is null)
            return false;

        session.RevokedAt = now;
        session.RefreshTokenGracePeriodUntil = null;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> RevokeWithGracePeriodAsync(Guid sessionId, TimeSpan gracePeriod, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var graceUntil = now + gracePeriod;
        if (db.Database.IsRelational())
        {
            var rows = await db.ClientUserSessions
                .Where(s => s.Id == sessionId && s.RevokedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.RevokedAt, _ => now)
                    .SetProperty(x => x.RefreshTokenGracePeriodUntil, _ => graceUntil), ct);
            return rows > 0;
        }

        var session = await db.ClientUserSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.RevokedAt == null, ct);
        if (session is null)
            return false;

        session.RevokedAt = now;
        session.RefreshTokenGracePeriodUntil = graceUntil;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<int> RevokeAllByClientUserIdAsync(Guid clientUserId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (db.Database.IsRelational())
        {
            return await db.ClientUserSessions
                .Where(s => s.ClientUserId == clientUserId
                    && (s.RevokedAt == null
                        || (s.RefreshTokenGracePeriodUntil != null && s.RefreshTokenGracePeriodUntil > now)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.RevokedAt, x => x.RevokedAt ?? now)
                    .SetProperty(x => x.RefreshTokenGracePeriodUntil, _ => (DateTime?)null), ct);
        }

        var sessions = await db.ClientUserSessions
            .Where(s => s.ClientUserId == clientUserId
                && (s.RevokedAt == null
                    || (s.RefreshTokenGracePeriodUntil != null && s.RefreshTokenGracePeriodUntil > now)))
            .ToListAsync(ct);
        if (sessions.Count == 0)
            return 0;

        foreach (var s in sessions)
        {
            s.RevokedAt ??= now;
            s.RefreshTokenGracePeriodUntil = null;
        }

        await db.SaveChangesAsync(ct);
        return sessions.Count;
    }

    public async Task<bool> UpdateTokensAsync(
        Guid sessionId,
        string newAccessTokenHash,
        string newRefreshTokenHash,
        DateTime newExpiresAt,
        CancellationToken ct = default)
    {
        if (db.Database.IsRelational())
        {
            var rows = await db.ClientUserSessions
                .Where(s => s.Id == sessionId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.AccessTokenHash, _ => newAccessTokenHash)
                    .SetProperty(x => x.RefreshTokenHash, _ => newRefreshTokenHash)
                    .SetProperty(x => x.ExpiresAt, _ => newExpiresAt), ct);
            return rows > 0;
        }

        var session = await db.ClientUserSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null)
            return false;

        session.AccessTokenHash = newAccessTokenHash;
        session.RefreshTokenHash = newRefreshTokenHash;
        session.ExpiresAt = newExpiresAt;
        await db.SaveChangesAsync(ct);
        return true;
    }
}
