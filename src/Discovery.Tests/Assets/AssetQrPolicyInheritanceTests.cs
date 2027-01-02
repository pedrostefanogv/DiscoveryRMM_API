using Discovery.Core.Entities;
using NUnit.Framework;

namespace Discovery.Tests.Assets;

[TestFixture]
public class AssetQrPolicyInheritanceTests
{
    [Test]
    public void ResolveEffective_DefaultsToAuthenticatedOnly()
    {
        Assert.That(AssetQrPublicModes.ResolveEffective(null, null),
            Is.EqualTo(AssetQrPublicModes.AuthenticatedOnly));
    }

    [Test]
    public void ResolveEffective_InheritsServerPublicMinimalTicket()
    {
        Assert.That(AssetQrPublicModes.ResolveEffective(null, AssetQrPublicModes.PublicMinimalTicket),
            Is.EqualTo(AssetQrPublicModes.PublicMinimalTicket));
    }

    [Test]
    public void ResolveEffective_ClientOverrideWinsOverServer()
    {
        Assert.That(AssetQrPublicModes.ResolveEffective(AssetQrPublicModes.PublicMinimalTicket, AssetQrPublicModes.AuthenticatedOnly),
            Is.EqualTo(AssetQrPublicModes.PublicMinimalTicket));

        Assert.That(AssetQrPublicModes.ResolveEffective(AssetQrPublicModes.AuthenticatedOnly, AssetQrPublicModes.PublicMinimalTicket),
            Is.EqualTo(AssetQrPublicModes.AuthenticatedOnly));
    }
}
