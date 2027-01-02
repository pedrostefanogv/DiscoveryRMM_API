using Discovery.Api.Services.Quartz;
using Discovery.Core.Entities;
using NUnit.Framework;

namespace Discovery.Tests.Network;

[TestFixture]
public class NetworkMetricRollupTests
{
    [Test]
    public void AggregateBuckets_ComputesMinAvgMaxCountPerHour()
    {
        var devId = Guid.NewGuid();
        var samples = new List<NetworkMetricSample>
        {
            new() { NetworkDeviceId = devId, MetricKey = "icmp.latency_ms", ValueDouble = 10, CollectedAt = new DateTime(2027, 1, 1, 12, 5, 0, DateTimeKind.Utc) },
            new() { NetworkDeviceId = devId, MetricKey = "icmp.latency_ms", ValueDouble = 20, CollectedAt = new DateTime(2027, 1, 1, 12, 30, 0, DateTimeKind.Utc) },
            new() { NetworkDeviceId = devId, MetricKey = "icmp.latency_ms", ValueDouble = 30, CollectedAt = new DateTime(2027, 1, 1, 12, 55, 0, DateTimeKind.Utc) },
        };

        var rollups = NetworkMetricRollupJob.AggregateBuckets(
            samples, "1h", dt => new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, 0, 0, DateTimeKind.Utc));

        Assert.That(rollups, Has.Count.EqualTo(1));
        Assert.That(rollups[0].MinVal, Is.EqualTo(10));
        Assert.That(rollups[0].AvgVal, Is.EqualTo(20));
        Assert.That(rollups[0].MaxVal, Is.EqualTo(30));
        Assert.That(rollups[0].SampleCount, Is.EqualTo(3));
        Assert.That(rollups[0].Granularity, Is.EqualTo("1h"));
    }
}
