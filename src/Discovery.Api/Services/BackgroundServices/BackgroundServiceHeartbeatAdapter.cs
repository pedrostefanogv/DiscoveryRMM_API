using Discovery.Core.Interfaces;

namespace Discovery.Api.Services.BackgroundServices;

/// <summary>
/// Adaptador que conecta workers de Discovery.Infrastructure ao
/// BackgroundServiceRegistry da API sem acoplamento circular.
/// </summary>
public sealed class BackgroundServiceHeartbeatAdapter(
    BackgroundServiceRegistry registry) : IBackgroundServiceHeartbeat
{
    public void MarkStarted(string serviceName) => registry.MarkStarted(serviceName);
    public void Heartbeat(string serviceName) => registry.Heartbeat(serviceName);
    public void MarkStopped(string serviceName) => registry.MarkStopped(serviceName);
}
