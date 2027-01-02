using Discovery.Core.Entities;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Avaliação de limiares SNMP/ICMP/UPS/Impressora e supressão anti-tempestade
/// quando o gateway do site ou o dispositivo pai (uplink) está Offline.
/// </summary>
public sealed class NetworkAlertEvaluationService
{
    public sealed record AlertDecision(
        string NextStatus,
        bool ShouldEmitAlert,
        string Severity,
        string EventType,
        string Message,
        Guid? SuppressedByParentId);

    public AlertDecision EvaluateDeviceSample(
        NetworkDevice device,
        bool isReachable,
        IReadOnlyDictionary<string, double> metrics,
        Guid? siteGatewayDeviceId,
        IReadOnlyDictionary<Guid, string> deviceStatusesById,
        bool isInFailoverGraceWindow)
    {
        if (isInFailoverGraceWindow)
        {
            return new AlertDecision(
                device.Status, false, "Info", "failover_grace",
                "Alerta suprimido durante janela de graça de failover do probe.", null);
        }

        // Checa dependência de uplink/gateway para supressão anti-tempestade APENAS quando inacessível.
        if (!isReachable)
        {
            var parentId = device.ParentDeviceId ?? (device.Id != siteGatewayDeviceId ? siteGatewayDeviceId : null);
            if (parentId.HasValue &&
                deviceStatusesById.TryGetValue(parentId.Value, out var parentStatus) &&
                string.Equals(parentStatus, NetworkDeviceStatus.Offline, StringComparison.OrdinalIgnoreCase))
            {
                return new AlertDecision(
                    NetworkDeviceStatus.Offline, false, "Info", "suppressed_by_parent",
                    $"Alerta suprimido porque o dispositivo pai/gateway ({parentId.Value}) está Offline.", parentId.Value);
            }
        }

        if (!isReachable)
        {
            var fails = device.ConsecutiveFailures + 1;
            var threshold = Math.Max(1, device.FailsBeforeAlert);
            var shouldAlert = fails >= threshold && !string.Equals(device.Status, NetworkDeviceStatus.Offline, StringComparison.OrdinalIgnoreCase);
            return new AlertDecision(
                fails >= threshold ? NetworkDeviceStatus.Offline : device.Status,
                shouldAlert, "Critical", "device_offline",
                $"Dispositivo {device.Name} ({device.IpAddress}) inacessível ({fails}/{threshold} falhas).", null);
        }

        // Avaliação específica: Impressora (toner < 15% Warning, < 5% Critical).
        foreach (var (key, val) in metrics)
        {
            if (key.StartsWith("printer.toner.", StringComparison.OrdinalIgnoreCase))
            {
                if (val < 5)
                {
                    return new AlertDecision(
                        NetworkDeviceStatus.Critical, true, "Critical", "toner_critical",
                        $"Toner crítico ({key}): {val:F0}% em {device.Name}.", null);
                }
                if (val < 15)
                {
                    return new AlertDecision(
                        NetworkDeviceStatus.Warning, true, "Warning", "toner_low",
                        $"Toner baixo ({key}): {val:F0}% em {device.Name}.", null);
                }
            }
        }

        // Avaliação específica: UPS em bateria.
        if (metrics.TryGetValue("ups.on_battery", out var onBattery) && onBattery >= 1.0)
        {
            return new AlertDecision(
                NetworkDeviceStatus.Critical, true, "Critical", "ups_on_battery",
                $"Nobreak {device.Name} operando em bateria.", null);
        }

        // Avaliação de perda de pacotes ICMP.
        if (metrics.TryGetValue("icmp.packet_loss_pct", out var loss) && loss >= 50.0)
        {
            return new AlertDecision(
                NetworkDeviceStatus.Warning, true, "Warning", "packet_loss_high",
                $"Perda de pacotes elevada ({loss:F0}%) em {device.Name}.", null);
        }

        var recovered = string.Equals(device.Status, NetworkDeviceStatus.Offline, StringComparison.OrdinalIgnoreCase);
        return new AlertDecision(
            NetworkDeviceStatus.Online,
            recovered,
            "Info",
            recovered ? "device_recovered" : "ok",
            recovered ? $"Dispositivo {device.Name} voltou a ficar Online." : "OK",
            null);
    }
}
