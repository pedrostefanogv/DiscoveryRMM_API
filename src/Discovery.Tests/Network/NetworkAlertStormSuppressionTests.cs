using Discovery.Core.Entities;
using Discovery.Infrastructure.Services;
using NUnit.Framework;

namespace Discovery.Tests.Network;

[TestFixture]
public class NetworkAlertStormSuppressionTests
{
    private readonly NetworkAlertEvaluationService _svc = new();

    [Test]
    public void EvaluateDeviceSample_GatewayOffline_SuppressesChildAlerts()
    {
        var gwId = Guid.NewGuid();
        var child = new NetworkDevice
        {
            Id = Guid.NewGuid(),
            Name = "Impressora Recepção",
            IpAddress = "10.0.0.50",
            ParentDeviceId = gwId,
            FailsBeforeAlert = 1,
            Status = NetworkDeviceStatus.Online
        };

        var statuses = new Dictionary<Guid, string> { [gwId] = NetworkDeviceStatus.Offline };
        var decision = _svc.EvaluateDeviceSample(child, false, new Dictionary<string, double>(), gwId, statuses, false);

        Assert.That(decision.ShouldEmitAlert, Is.False);
        Assert.That(decision.SuppressedByParentId, Is.EqualTo(gwId));
        Assert.That(decision.EventType, Is.EqualTo("suppressed_by_parent"));
    }

    [Test]
    public void EvaluateDeviceSample_FailoverGraceWindow_SuppressesAlerts()
    {
        var dev = new NetworkDevice { Id = Guid.NewGuid(), Name = "SW-01", Status = NetworkDeviceStatus.Online };
        var decision = _svc.EvaluateDeviceSample(dev, false, new Dictionary<string, double>(), null, new Dictionary<Guid, string>(), true);

        Assert.That(decision.ShouldEmitAlert, Is.False);
        Assert.That(decision.EventType, Is.EqualTo("failover_grace"));
    }

    [Test]
    public void EvaluateDeviceSample_PrinterTonerLow_ReturnsWarningAndCritical()
    {
        var printer = new NetworkDevice { Id = Guid.NewGuid(), Name = "HP-01", Status = NetworkDeviceStatus.Online };

        var low = _svc.EvaluateDeviceSample(printer, true, new Dictionary<string, double> { ["printer.toner.black"] = 12 }, null, new Dictionary<Guid, string>(), false);
        Assert.That(low.NextStatus, Is.EqualTo(NetworkDeviceStatus.Warning));
        Assert.That(low.ShouldEmitAlert, Is.True);

        var crit = _svc.EvaluateDeviceSample(printer, true, new Dictionary<string, double> { ["printer.toner.cyan"] = 3 }, null, new Dictionary<Guid, string>(), false);
        Assert.That(crit.NextStatus, Is.EqualTo(NetworkDeviceStatus.Critical));
        Assert.That(crit.ShouldEmitAlert, Is.True);
    }

    [Test]
    public void EvaluateDeviceSample_UpsOnBattery_ReturnsCritical()
    {
        var ups = new NetworkDevice { Id = Guid.NewGuid(), Name = "APC-01", Status = NetworkDeviceStatus.Online };
        var decision = _svc.EvaluateDeviceSample(ups, true, new Dictionary<string, double> { ["ups.on_battery"] = 1.0 }, null, new Dictionary<Guid, string>(), false);

        Assert.That(decision.NextStatus, Is.EqualTo(NetworkDeviceStatus.Critical));
        Assert.That(decision.EventType, Is.EqualTo("ups_on_battery"));
    }
}
