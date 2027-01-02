using System.Security.Cryptography;
using Discovery.Core.Configuration;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Discovery.Tests.Security;

[TestFixture]
public class SecretProtectorFailClosedTests
{
    private static SecretProtector CreateProtector(bool enabled, string? keyBase64)
        => new(Options.Create(new SecretEncryptionOptions
        {
            Enabled = enabled,
            KeyId = "v1",
            MasterKeyBase64 = keyBase64
        }), NullLogger<SecretProtector>.Instance);

    [Test]
    public void ProtectRequired_WhenDisabled_Throws()
    {
        var protector = CreateProtector(enabled: false, keyBase64: null);

        Assert.Throws<InvalidOperationException>(() =>
            protector.ProtectRequired("public-community", "tenant-a:site-1"));
    }

    [Test]
    public void ProtectRequired_AndUnprotectRequired_EnforcesAadBinding()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var protector = CreateProtector(enabled: true, keyBase64: key);

        var cipher = protector.ProtectRequired("s3cr3t-v3-pass", "client-1:site-a");
        Assert.That(cipher, Does.StartWith("enc:v1:"));
        Assert.That(protector.UnprotectRequired(cipher, "client-1:site-a"), Is.EqualTo("s3cr3t-v3-pass"));

        Assert.Throws<AuthenticationTagMismatchException>(() =>
            protector.UnprotectRequired(cipher, "client-2:site-b"));
    }

    [Test]
    public void UnprotectRequired_RejectsPlaintext()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var protector = CreateProtector(enabled: true, keyBase64: key);

        Assert.Throws<InvalidOperationException>(() =>
            protector.UnprotectRequired("plaintext-value", "client-1:site-a"));
    }
}
