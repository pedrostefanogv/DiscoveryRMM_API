using Discovery.Api.Services.Quartz;
using NUnit.Framework;

namespace Discovery.Tests.Assets;

[TestFixture]
public class AssetExpirationAlertTests
{
    [Test]
    public void ParseAlertDays_FallsBackToDefaultAndIncludesZero()
    {
        var days = AssetExpirationAlertJob.ParseAlertDays(null);
        Assert.That(days, Is.SupersetOf(new[] { 60, 30, 15, 7, 0 }));
    }

    [TestCase(60, 60)]
    [TestCase(30, 30)]
    [TestCase(15, 15)]
    [TestCase(7, 7)]
    [TestCase(0, 0)]
    [TestCase(12, 15)]
    [TestCase(61, null)]
    [TestCase(-1, null)]
    public void MatchMilestone_MatchesNearestUpcomingMilestone(int offsetDays, int? expected)
    {
        var today = new DateOnly(2027, 1, 1);
        var target = today.AddDays(offsetDays);
        var milestones = new[] { 60, 30, 15, 7, 0 };

        Assert.That(AssetExpirationAlertJob.MatchMilestone(today, target, milestones), Is.EqualTo(expected));
    }
}
