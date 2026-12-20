using Discovery.Core.Enums;
using Discovery.Core.ValueObjects;

namespace Discovery.Core.Configuration;

/// <summary>
/// Resultado do gate da política de chamadas de voz/vídeo do suporte.
/// <see cref="PolicyEnabled"/> reflete a herança servidor → cliente → site e
/// <see cref="EmergencyDisabled"/> é a contenção global que vence qualquer
/// override. <see cref="Available"/> é a única condição que futuros endpoints
/// de chamada devem usar para autorizar início, convite ou ingresso.
/// </summary>
public sealed record SupportCallsAvailability(
    bool Available,
    bool PolicyEnabled,
    bool EmergencyDisabled,
    ConfigurationPriorityType PolicySource,
    string Reason)
{
    public const string AvailableReason = "available";
    public const string PolicyDisabledReason = "policy_disabled";
    public const string EmergencyDisabledReason = "emergency_disabled";

    /// <summary>
    /// Deriva o gate do snapshot já resolvido, sem consultar configuração de
    /// novo. A origem é a do campo herdável SupportCallsEnabled; quando não há
    /// origem registrada, cai em Global (fail-closed, pois o default é off).
    /// </summary>
    public static SupportCallsAvailability FromResolved(ResolvedConfiguration resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);

        var reason = resolved.SupportCallsEmergencyDisabled
            ? EmergencyDisabledReason
            : !resolved.SupportCallsEnabled
                ? PolicyDisabledReason
                : AvailableReason;

        var source = ConfigurationPriorityType.Global;
        if (resolved.Inheritance.TryGetValue("SupportCallsEnabled", out var rawSource)
            && Enum.IsDefined(typeof(ConfigurationPriorityType), rawSource))
        {
            source = (ConfigurationPriorityType)rawSource;
        }

        return new SupportCallsAvailability(
            Available: resolved.SupportCallsAvailable,
            PolicyEnabled: resolved.SupportCallsEnabled,
            EmergencyDisabled: resolved.SupportCallsEmergencyDisabled,
            PolicySource: source,
            Reason: reason);
    }
}

/// <summary>
/// Lançada pelo gate quando uma operação de chamada é recusada pela política
/// efetiva ou pela contenção global. Os futuros handlers devem traduzi-la para
/// 403/409 sem expor detalhes de configuração de outro escopo.
/// </summary>
public sealed class SupportCallsUnavailableException : InvalidOperationException
{
    public SupportCallsUnavailableException(SupportCallsAvailability availability)
        : base($"Chamadas de suporte indisponíveis neste escopo ({availability.Reason}).")
    {
        Availability = availability;
    }

    public SupportCallsAvailability Availability { get; }
}
