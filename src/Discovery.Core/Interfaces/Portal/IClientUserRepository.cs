using Discovery.Core.Entities.Portal;

namespace Discovery.Core.Interfaces.Portal;

public interface IClientUserRepository
{
    Task<ClientUser?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<ClientUser?> GetByIdForClientAsync(Guid id, Guid clientId, CancellationToken ct = default);
    Task<ClientUser?> GetByEmailAsync(Guid clientId, string normalizedEmail, CancellationToken ct = default);
    Task<ClientUser?> GetByAdSidAsync(Guid clientId, string adSid, CancellationToken ct = default);
    Task<ClientUser?> GetByAdUpnAsync(Guid clientId, string adUpn, CancellationToken ct = default);
    Task<(IReadOnlyList<ClientUser> Items, int TotalCount)> ListByClientAsync(
        Guid clientId,
        string? search = null,
        bool? isActive = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default);
    Task<ClientUserExternalIdentity?> GetExternalIdentityAsync(
        Guid clientId,
        Guid providerId,
        string externalSubject,
        CancellationToken ct = default);
    Task<IReadOnlyList<ClientUserExternalIdentity>> GetExternalIdentitiesByUserAsync(
        Guid clientUserId,
        CancellationToken ct = default);
    Task<ClientUser> CreateAsync(ClientUser user, CancellationToken ct = default);
    Task<ClientUser> UpdateAsync(ClientUser user, CancellationToken ct = default);
    Task<ClientUserExternalIdentity> AddExternalIdentityAsync(
        ClientUserExternalIdentity identity,
        CancellationToken ct = default);
    Task<ClientUserExternalIdentity> UpdateExternalIdentityAsync(
        ClientUserExternalIdentity identity,
        CancellationToken ct = default);
}
