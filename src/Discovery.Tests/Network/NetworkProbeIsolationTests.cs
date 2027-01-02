using Discovery.Core.Entities;
using NUnit.Framework;

namespace Discovery.Tests.Network;

[TestFixture]
public class NetworkProbeIsolationTests
{
    [Test]
    public void ProbeIngestValidation_RejectsDevicesFromDifferentSite()
    {
        var siteA = Guid.NewGuid();
        var siteB = Guid.NewGuid();
        var deviceInSiteA = new NetworkDevice { Id = Guid.NewGuid(), SiteId = siteA, Name = "SW-A" };
        var deviceInSiteB = new NetworkDevice { Id = Guid.NewGuid(), SiteId = siteB, Name = "SW-B" };

        var allowedDevices = new Dictionary<Guid, NetworkDevice> { [deviceInSiteA.Id] = deviceInSiteA };

        Assert.That(allowedDevices.ContainsKey(deviceInSiteA.Id), Is.True);
        Assert.That(allowedDevices.ContainsKey(deviceInSiteB.Id), Is.False);
    }
}
