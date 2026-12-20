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

    public async Task<SupportCallCapabilities> GetCapabilitiesAsync(
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct = default)
    {
        var resolved = await ResolveAsync(clientId, siteId);
        ct.ThrowIfCancellationRequested();

        var calls = SupportCallsAvailability.FromResolved(resolved);
        var webRtcEnabled = resolved.RemoteAccessWebRtcEnabled;
        var callsEnabled = calls.PolicyEnabled && !calls.EmergencyDisabled;
        var available = webRtcEnabled && callsEnabled;
        var reason = calls.EmergencyDisabled ? SupportCallsAvailability.EmergencyDisabledReason
            : !calls.PolicyEnabled ? "calls_disabled"
            : !webRtcEnabled ? "webrtc_disabled"
            : SupportCallsAvailability.AvailableReason;

        return new SupportCallCapabilities(
            WebRtcEnabled: webRtcEnabled,
            CallsEnabled: calls.PolicyEnabled,
            EmergencyDisabled: calls.EmergencyDisabled,
            CallAvailable: available,
            CallUnavailableReason: reason,
            // Origem da decisão EFETIVA: se a policy blob está Enabled=false ela
            // bloqueia mesmo com a flag ligada; a origem reportada deve ser a da
            // policy, não a do flag. Com a policy ligada, a flag decide e sua
            // origem é a relevante.
            WebRtcSource: !resolved.RemoteAccessWebRtc.Enabled
                ? SourceOf(resolved, "RemoteAccessWebRtcPolicyJson")
                : SourceOf(resolved, "RemoteAccessWebRtcEnabled"),
            CallsSource: SourceOf(resolved, "SupportCallsEnabled"),
            WebRtcPolicy: resolved.RemoteAccessWebRtc);
    }

    private static string SourceOf(Discovery.Core.ValueObjects.ResolvedConfiguration resolved, string key)
    {
        if (resolved.Inheritance.TryGetValue(key, out var raw)
            && Enum.IsDefined(typeof(Discovery.Core.Enums.ConfigurationPriorityType), raw))
            return ((Discovery.Core.Enums.ConfigurationPriorityType)raw).ToString();
        return Discovery.Core.Enums.ConfigurationPriorityType.Global.ToString();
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
