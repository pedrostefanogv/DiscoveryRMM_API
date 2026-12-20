namespace Discovery.Core.Configuration;

/// <summary>
/// Capacidades efetivas de chamadas para um escopo. O frontend deve usar
/// CallAvailable para exibir Ligar/Entrar e CallUnavailableReason para explicar
/// por que o recurso está oculto. WebRtcSource/CallsSource identificam a origem
/// dos respectivos flags (Global, Client, Site ou Block).
/// </summary>
public sealed record SupportCallCapabilities(
    bool WebRtcEnabled,
    bool CallsEnabled,
    bool EmergencyDisabled,
    bool CallAvailable,
    string CallUnavailableReason,
    string WebRtcSource,
    string CallsSource,
    RemoteAccessWebRtcPolicy? WebRtcPolicy = null);
