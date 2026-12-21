using Discovery.Core.Entities.Portal;

namespace Discovery.Core.Interfaces.Portal;

public interface IClientIdentityProviderRepository
{
    Task<IReadOnlyList<ClientIdentityProvider>> GetByClientAsync(Guid clientId, CancellationToken ct = default);
    Task<IReadOnlyList<ClientIdentityProvider>> GetEnabledByClientAsync(Guid clientId, CancellationToken ct = default);
    Task<ClientIdentityProvider?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<ClientIdentityProvider?> GetByIdForClientAsync(Guid id, Guid clientId, CancellationToken ct = default);
    Task<IReadOnlyList<ClientIdentityProvider>> FindEnabledByEmailDomainAsync(string emailDomain, CancellationToken ct = default);
    Task<int> CountLinkedIdentitiesAsync(Guid providerId, CancellationToken ct = default);
    Task<ClientIdentityProvider> CreateAsync(ClientIdentityProvider provider, CancellationToken ct = default);
    Task<ClientIdentityProvider> UpdateAsync(ClientIdentityProvider provider, CancellationToken ct = default);
    Task ClearDefaultExceptAsync(Guid clientId, Guid providerId, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, bool force = false, CancellationToken ct = default);
}
