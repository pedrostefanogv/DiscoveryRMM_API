using Discovery.Core.Entities.Portal;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories.Portal;

public class ClientUserRepository(DiscoveryDbContext db) : IClientUserRepository
{
    public Task<ClientUser?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => db.ClientUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == id, ct);

    public Task<ClientUser?> GetByIdForClientAsync(Guid id, Guid clientId, CancellationToken ct = default)
        => db.ClientUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == id && u.ClientId == clientId, ct);

    public Task<ClientUser?> GetByEmailAsync(Guid clientId, string normalizedEmail, CancellationToken ct = default)
    {
        var norm = normalizedEmail.Trim().ToLowerInvariant();
        return db.ClientUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.ClientId == clientId && u.NormalizedEmail == norm, ct);
    }

    public Task<ClientUser?> GetByAdSidAsync(Guid clientId, string adSid, CancellationToken ct = default)
        => db.ClientUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.ClientId == clientId && u.AdSid == adSid, ct);

    public Task<ClientUser?> GetByAdUpnAsync(Guid clientId, string adUpn, CancellationToken ct = default)
    {
        var norm = adUpn.Trim().ToLowerInvariant();
        return db.ClientUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.ClientId == clientId && u.AdUpn != null && u.AdUpn.ToLower() == norm, ct);
    }

    public async Task<(IReadOnlyList<ClientUser> Items, int TotalCount)> ListByClientAsync(
        Guid clientId,
        string? search = null,
        bool? isActive = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        var query = db.ClientUsers
            .AsNoTracking()
            .Where(u => u.ClientId == clientId);

        if (isActive.HasValue)
            query = query.Where(u => u.IsActive == isActive.Value);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(u =>
                u.NormalizedEmail.Contains(term) ||
                u.FullName.ToLower().Contains(term) ||
                (u.AdUpn != null && u.AdUpn.ToLower().Contains(term)));
        }

        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, 200);
        var total = await query.CountAsync(ct);

        var items = await query
            .OrderBy(u => u.FullName)
            .ThenBy(u => u.Email)
            .Skip((safePage - 1) * safePageSize)
            .Take(safePageSize)
            .ToListAsync(ct);

        return (items, total);
    }

    public Task<ClientUserExternalIdentity?> GetExternalIdentityAsync(
        Guid clientId,
        Guid providerId,
        string externalSubject,
        CancellationToken ct = default)
        => db.ClientUserExternalIdentities
            .AsNoTracking()
            .FirstOrDefaultAsync(
                e => e.ClientId == clientId && e.ProviderId == providerId && e.ExternalSubject == externalSubject,
                ct);

    public async Task<IReadOnlyList<ClientUserExternalIdentity>> GetExternalIdentitiesByUserAsync(
        Guid clientUserId,
        CancellationToken ct = default)
        => await db.ClientUserExternalIdentities
            .AsNoTracking()
            .Where(e => e.ClientUserId == clientUserId)
            .OrderByDescending(e => e.LastAuthenticatedAt)
            .ToListAsync(ct);

    public async Task<ClientUser> CreateAsync(ClientUser user, CancellationToken ct = default)
    {
        if (user.Id == Guid.Empty)
            user.Id = IdGenerator.NewId();

        var now = DateTime.UtcNow;
        user.NormalizedEmail = user.Email.Trim().ToLowerInvariant();
        user.CreatedAt = now;
        user.UpdatedAt = now;

        db.ClientUsers.Add(user);
        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task<ClientUser> UpdateAsync(ClientUser user, CancellationToken ct = default)
    {
        user.NormalizedEmail = user.Email.Trim().ToLowerInvariant();
        user.UpdatedAt = DateTime.UtcNow;

        var tracked = db.ChangeTracker.Entries<ClientUser>()
            .FirstOrDefault(e => e.Entity.Id == user.Id && !ReferenceEquals(e.Entity, user));
        if (tracked is not null)
            tracked.State = EntityState.Detached;

        db.ClientUsers.Update(user);
        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task<ClientUserExternalIdentity> AddExternalIdentityAsync(
        ClientUserExternalIdentity identity,
        CancellationToken ct = default)
    {
        if (identity.Id == Guid.Empty)
            identity.Id = IdGenerator.NewId();

        var now = DateTime.UtcNow;
        if (identity.CreatedAt == default)
            identity.CreatedAt = now;
        if (identity.LastAuthenticatedAt == default)
            identity.LastAuthenticatedAt = now;

        db.ClientUserExternalIdentities.Add(identity);
        await db.SaveChangesAsync(ct);
        return identity;
    }

    public async Task<ClientUserExternalIdentity> UpdateExternalIdentityAsync(
        ClientUserExternalIdentity identity,
        CancellationToken ct = default)
    {
        identity.LastAuthenticatedAt = DateTime.UtcNow;

        var tracked = db.ChangeTracker.Entries<ClientUserExternalIdentity>()
            .FirstOrDefault(e => e.Entity.Id == identity.Id && !ReferenceEquals(e.Entity, identity));
        if (tracked is not null)
            tracked.State = EntityState.Detached;

        db.ClientUserExternalIdentities.Update(identity);
        await db.SaveChangesAsync(ct);
        return identity;
    }
}
