using System.Text.Json;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories.Portal;

public class ClientIdentityProviderRepository(DiscoveryDbContext db) : IClientIdentityProviderRepository
{
    public async Task<IReadOnlyList<ClientIdentityProvider>> GetByClientAsync(Guid clientId, CancellationToken ct = default)
        => await db.ClientIdentityProviders
            .AsNoTracking()
            .Where(p => p.ClientId == clientId)
            .OrderByDescending(p => p.IsDefault)
            .ThenBy(p => p.DisplayName)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ClientIdentityProvider>> GetEnabledByClientAsync(Guid clientId, CancellationToken ct = default)
        => await db.ClientIdentityProviders
            .AsNoTracking()
            .Where(p => p.ClientId == clientId && p.IsEnabled)
            .OrderByDescending(p => p.IsDefault)
            .ThenBy(p => p.DisplayName)
            .ToListAsync(ct);

    public Task<ClientIdentityProvider?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => db.ClientIdentityProviders
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task<ClientIdentityProvider?> GetByIdForClientAsync(Guid id, Guid clientId, CancellationToken ct = default)
        => db.ClientIdentityProviders
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id && p.ClientId == clientId, ct);

    public async Task<IReadOnlyList<ClientIdentityProvider>> FindEnabledByEmailDomainAsync(string emailDomain, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(emailDomain))
            return [];

        var normalized = emailDomain.Trim().ToLowerInvariant();
        var enabled = await db.ClientIdentityProviders
            .AsNoTracking()
            .Where(p => p.IsEnabled)
            .ToListAsync(ct);

        return enabled
            .Where(p => ParseDomains(p.AllowedEmailDomainsJson).Contains(normalized, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    public Task<int> CountLinkedIdentitiesAsync(Guid providerId, CancellationToken ct = default)
        => db.ClientUserExternalIdentities
            .AsNoTracking()
            .CountAsync(e => e.ProviderId == providerId, ct);

    public async Task<ClientIdentityProvider> CreateAsync(ClientIdentityProvider provider, CancellationToken ct = default)
    {
        if (provider.Id == Guid.Empty)
            provider.Id = IdGenerator.NewId();

        var now = DateTime.UtcNow;
        provider.CreatedAt = now;
        provider.UpdatedAt = now;

        db.ClientIdentityProviders.Add(provider);
        await db.SaveChangesAsync(ct);
        return provider;
    }

    public async Task<ClientIdentityProvider> UpdateAsync(ClientIdentityProvider provider, CancellationToken ct = default)
    {
        provider.UpdatedAt = DateTime.UtcNow;
        db.ClientIdentityProviders.Update(provider);
        await db.SaveChangesAsync(ct);
        return provider;
    }

    public async Task ClearDefaultExceptAsync(Guid clientId, Guid providerId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (db.Database.IsRelational())
        {
            await db.ClientIdentityProviders
                .Where(p => p.ClientId == clientId && p.Id != providerId && p.IsDefault)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.IsDefault, _ => false)
                    .SetProperty(p => p.UpdatedAt, _ => now), ct);
            return;
        }

        var others = await db.ClientIdentityProviders
            .Where(p => p.ClientId == clientId && p.Id != providerId && p.IsDefault)
            .ToListAsync(ct);
        if (others.Count == 0)
            return;

        foreach (var other in others)
        {
            other.IsDefault = false;
            other.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteAsync(Guid id, bool force = false, CancellationToken ct = default)
    {
        var existing = await db.ClientIdentityProviders.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (existing is null)
            return false;

        if (force)
        {
            if (db.Database.IsRelational())
            {
                await db.ClientUserExternalIdentities
                    .Where(e => e.ProviderId == id)
                    .ExecuteDeleteAsync(ct);
            }
            else
            {
                var linked = await db.ClientUserExternalIdentities
                    .Where(e => e.ProviderId == id)
                    .ToListAsync(ct);
                if (linked.Count > 0)
                    db.ClientUserExternalIdentities.RemoveRange(linked);
            }
        }

        db.ClientIdentityProviders.Remove(existing);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static string[] ParseDomains(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
