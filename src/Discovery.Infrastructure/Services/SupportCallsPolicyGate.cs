using Discovery.Core.Configuration;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Gate de disponibilidade das chamadas de suporte. Toda a regra de herança e
/// contenção já vive no ConfigurationResolver; este serviço só escolhe o
/// snapshot do escopo (site → cliente → global) e expõe uma decisão única para
/// reutilização pelos handlers de chamada, evitando divergência entre telas e
/// backend.
/// </summary>
public sealed class SupportCallsPolicyGate(IConfigurationResolver resolver) : ISupportCallsPolicyGate
{
    public async Task<SupportCallsAvailability> GetAvailabilityAsync(
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct = default)
    {
        var resolved = await ResolveAsync(clientId, siteId);
        ct.ThrowIfCancellationRequested();
        return SupportCallsAvailability.FromResolved(resolved);
    }

    public async Task EnsureAvailableAsync(
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct = default)
    {
        var availability = await GetAvailabilityAsync(clientId, siteId, ct);
        if (!availability.Available)
            throw new SupportCallsUnavailableException(availability);
    }

    private async Task<ResolvedConfiguration> ResolveAsync(Guid? clientId, Guid? siteId)
    {
        if (siteId.HasValue)
            return await resolver.ResolveForSiteAsync(siteId.Value);
        if (clientId.HasValue)
            return await resolver.ResolveForClientAsync(clientId.Value);
        return await resolver.ResolveForServerAsync();
    }
}
