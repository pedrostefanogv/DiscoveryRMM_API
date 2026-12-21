using Discovery.Core.DTOs;
using Discovery.Core.Helpers;

namespace Discovery.Tests;

public class DeployScriptPolicyTests
{
    [Test]
    public void Resolve_NullSettings_ReturnsCanonicalDefaults()
    {
        var result = DeployScriptPolicy.Resolve(null);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value, Is.EqualTo(DeployScriptPolicy.Defaults));
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Channel, Is.EqualTo("online"));
            Assert.That(result.Value.InstallDir, Is.EqualTo(string.Empty));
            Assert.That(result.Value.DownloadTimeoutSec, Is.EqualTo(600));
            Assert.That(result.Value.InstallTimeoutSec, Is.EqualTo(1800));
            Assert.That(result.Value.RetryCount, Is.EqualTo(3));
            Assert.That(result.Value.RetryIntervalSec, Is.EqualTo(10));
            Assert.That(result.Value.VerboseLog, Is.False);
        });
    }

    [Test]
    public void Resolve_PartialSettings_MergesWithDefaults()
    {
        var result = DeployScriptPolicy.Resolve(new DeployTokenDeliverySettings
        {
            Channel = "OFFLINE",
            InstallDir = @"  D:\Apps\Discovery  ",
            RetryCount = 0,
            VerboseLog = true,
        });

        Assert.That(result.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Channel, Is.EqualTo("offline"));
            Assert.That(result.Value.InstallDir, Is.EqualTo(@"D:\Apps\Discovery"));
            Assert.That(result.Value!.DownloadTimeoutSec, Is.EqualTo(600));
            Assert.That(result.Value.InstallTimeoutSec, Is.EqualTo(1800));
            Assert.That(result.Value.RetryCount, Is.EqualTo(0));
            Assert.That(result.Value.RetryIntervalSec, Is.EqualTo(10));
            Assert.That(result.Value.VerboseLog, Is.True);
        });
    }

    [TestCase("")]
    [TestCase("ftp")]
    [TestCase("online2")]
    public void Resolve_InvalidChannel_ReturnsValidationError(string channel)
    {
        var result = DeployScriptPolicy.Resolve(new DeployTokenDeliverySettings { Channel = channel });

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors.Single().Code, Is.EqualTo("Validation"));
        Assert.That(result.Errors.Single().Field, Is.EqualTo("settings.channel"));
    }

    [TestCase(29, "settings.downloadTimeoutSec")]
    [TestCase(3601, "settings.downloadTimeoutSec")]
    [TestCase(59, "settings.installTimeoutSec")]
    [TestCase(7201, "settings.installTimeoutSec")]
    [TestCase(-1, "settings.retryCount")]
    [TestCase(21, "settings.retryCount")]
    [TestCase(0, "settings.retryIntervalSec")]
    [TestCase(301, "settings.retryIntervalSec")]
    public void Resolve_OutOfRangeInteger_ReturnsValidationError(int value, string expectedField)
    {
        var result = DeployScriptPolicy.Resolve(BuildWithNumeric(expectedField, value));

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors.Any(e => e.Code == "Validation" && e.Field == expectedField), Is.True,
            $"Expected validation error for {expectedField}; got: {string.Join(" | ", result.Errors.Select(e => e.Field + ":" + e.Message))}");
    }

    [TestCase(30, 60, 0, 1)]
    [TestCase(3600, 7200, 20, 300)]
    public void Resolve_LimitBoundaries_AreAccepted(int download, int install, int retry, int interval)
    {
        var result = DeployScriptPolicy.Resolve(new DeployTokenDeliverySettings
        {
            DownloadTimeoutSec = download,
            InstallTimeoutSec = install,
            RetryCount = retry,
            RetryIntervalSec = interval,
        });

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.DownloadTimeoutSec, Is.EqualTo(download));
        Assert.That(result.Value.InstallTimeoutSec, Is.EqualTo(install));
        Assert.That(result.Value.RetryCount, Is.EqualTo(retry));
        Assert.That(result.Value.RetryIntervalSec, Is.EqualTo(interval));
    }

    [TestCase("relative\\dir")]
    [TestCase("\\\\server")]
    [TestCase("C:")]
    [TestCase("C:\\")]
    [TestCase("C:\\bad<dir>")]
    [TestCase("C:\\bad?dir")]
    [TestCase("C:\\bad\"dir")]
    [TestCase("C:\\Apps\\$(whoami)")]
    [TestCase("C:\\Apps\\`calc")]
    [TestCase("C:\\Apps\\%TEMP%")]
    [TestCase("C:\\Apps\\Discovery;calc")]
    public void Resolve_InvalidInstallDir_ReturnsValidationError(string installDir)
    {
        var result = DeployScriptPolicy.Resolve(new DeployTokenDeliverySettings { InstallDir = installDir });

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors.Any(e => e.Field == "settings.installDir"), Is.True);
    }

    [Test]
    public void Resolve_InstallDirLongerThanLimit_ReturnsValidationError()
    {
        var dir = "C:\\" + new string('a', DeployScriptPolicy.InstallDirMaxLength);

        var result = DeployScriptPolicy.Resolve(new DeployTokenDeliverySettings { InstallDir = dir });

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors.Any(e => e.Field == "settings.installDir"), Is.True);
    }

    [TestCase(@"C:\Program Files\Discovery")]
    [TestCase(@"D:\RMM\Agent")]
    [TestCase(@"\\fileserver\share\Discovery")]
    public void Resolve_ValidAbsoluteInstallDir_IsAccepted(string installDir)
    {
        var result = DeployScriptPolicy.Resolve(new DeployTokenDeliverySettings { InstallDir = installDir });

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.InstallDir, Is.EqualTo(installDir));
    }

    [Test]
    public void Resolve_InstallDirWithForwardSlashes_NormalizesToBackslashes()
    {
        var result = DeployScriptPolicy.Resolve(new DeployTokenDeliverySettings { InstallDir = "C:/Program Files/Discovery" });

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.InstallDir, Is.EqualTo(@"C:\Program Files\Discovery"));
    }

    [Test]
    public void BuildLimits_MatchesThePolicyConstants()
    {
        var limits = DeployScriptPolicy.BuildLimits();

        Assert.Multiple(() =>
        {
            Assert.That(limits.Channel.Values, Is.EqualTo(new[] { "online", "offline" }));
            Assert.That(limits.DownloadTimeoutSec.Min, Is.EqualTo(30));
            Assert.That(limits.DownloadTimeoutSec.Max, Is.EqualTo(3600));
            Assert.That(limits.InstallTimeoutSec.Min, Is.EqualTo(60));
            Assert.That(limits.InstallTimeoutSec.Max, Is.EqualTo(7200));
            Assert.That(limits.RetryCount.Min, Is.EqualTo(0));
            Assert.That(limits.RetryCount.Max, Is.EqualTo(20));
            Assert.That(limits.RetryIntervalSec.Min, Is.EqualTo(1));
            Assert.That(limits.RetryIntervalSec.Max, Is.EqualTo(300));
        });
    }

    private static DeployTokenDeliverySettings BuildWithNumeric(string field, int value) => field switch
    {
        "settings.downloadTimeoutSec" => new() { DownloadTimeoutSec = value },
        "settings.installTimeoutSec" => new() { InstallTimeoutSec = value },
        "settings.retryCount" => new() { RetryCount = value },
        "settings.retryIntervalSec" => new() { RetryIntervalSec = value },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };
}
