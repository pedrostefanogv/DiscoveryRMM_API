using System.Text.Json;
using Discovery.Api.Cqrs.RemoteSessions.CommandHandlers;
using Discovery.Api.Services;
using Discovery.Core.Enums;

namespace Discovery.Tests;

public sealed class RemoteSessionRunAsTests
{
    [TestCase(null, true, null)]
    [TestCase("", true, null)]
    [TestCase("  ", true, null)]
    [TestCase("user", true, "user")]
    [TestCase("USER", true, "user")]
    [TestCase("admin", true, "admin")]
    [TestCase("Admin", true, "admin")]
    [TestCase("system", true, "system")]
    [TestCase("SYSTEM", true, "system")]
    [TestCase("inherit", true, "inherit")]
    [TestCase("root", false, null)]
    public void NormalizeRunAs_ValidaValoresPadrao(string? raw, bool expectedOk, string? expectedNormalized)
    {
        var (ok, normalized, _) = StartRemoteSessionCommandHandler.NormalizeRunAs(raw);
        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.EqualTo(expectedOk));
            Assert.That(normalized, Is.EqualTo(expectedNormalized));
        });
    }

    [Test]
    public void NormalizeRunAs_CustomExigeUsuarioESenha()
    {
        var missingUser = StartRemoteSessionCommandHandler.NormalizeRunAs("custom", "", "secret");
        var missingPass = StartRemoteSessionCommandHandler.NormalizeRunAs("custom", "pedro", "");
        var valid = StartRemoteSessionCommandHandler.NormalizeRunAs("custom", "pedro", "secret");

        Assert.Multiple(() =>
        {
            Assert.That(missingUser.Ok, Is.False);
            Assert.That(missingPass.Ok, Is.False);
            Assert.That(valid.Ok, Is.True);
            Assert.That(valid.Normalized, Is.EqualTo("custom"));
        });
    }

    [TestCase("user")]
    [TestCase("admin")]
    [TestCase("system")]
    [TestCase("inherit")]
    public void PayloadValidator_AceitaRunAsValido(string runAs)
    {
        var validator = new SpecialCommandPayloadValidator();
        var raw = JsonSerializer.Serialize(new
        {
            action = "start",
            sessionId = Guid.NewGuid(),
            kind = "terminal",
            runAs
        });

        var ok = validator.TryNormalize(CommandType.RemoteSessionStart, raw, out var normalized, out var err);
        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.True, err);
            Assert.That(normalized, Does.Contain($"\"runAs\":\"{runAs}\""));
        });
    }

    [Test]
    public void PayloadValidator_AceitaCustomComCredenciaisERejeitaSemSenha()
    {
        var validator = new SpecialCommandPayloadValidator();

        var invalidRaw = JsonSerializer.Serialize(new
        {
            action = "start",
            sessionId = Guid.NewGuid(),
            kind = "terminal",
            runAs = "custom",
            runAsUsername = "pedro"
        });
        var invalidOk = validator.TryNormalize(CommandType.RemoteSessionStart, invalidRaw, out _, out var invalidErr);

        var validRaw = JsonSerializer.Serialize(new
        {
            action = "start",
            sessionId = Guid.NewGuid(),
            kind = "terminal",
            runAs = "custom",
            runAsUsername = "pedro",
            runAsPassword = "secret",
            runAsElevate = true
        });
        var validOk = validator.TryNormalize(CommandType.RemoteSessionStart, validRaw, out var normalized, out var validErr);

        Assert.Multiple(() =>
        {
            Assert.That(invalidOk, Is.False);
            Assert.That(invalidErr, Does.Contain("runAsPassword"));
            Assert.That(validOk, Is.True, validErr);
            Assert.That(normalized, Does.Contain("\"runAs\":\"custom\""));
        });
    }

    [Test]
    public void PayloadValidator_RejeitaRunAsInvalido()
    {
        var validator = new SpecialCommandPayloadValidator();
        var raw = JsonSerializer.Serialize(new
        {
            action = "start",
            sessionId = Guid.NewGuid(),
            kind = "terminal",
            runAs = "root"
        });

        var ok = validator.TryNormalize(CommandType.RemoteSessionStart, raw, out _, out var err);
        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.False);
            Assert.That(err, Does.Contain("runAs"));
        });
    }

    [Test]
    public void AgentCommandDispatcher_RedactSensitivePayload_RemoveRunAsPassword()
    {
        var raw = JsonSerializer.Serialize(new
        {
            action = "start",
            sessionId = Guid.NewGuid(),
            kind = "terminal",
            runAs = "custom",
            runAsUsername = "pedro",
            runAsPassword = "SuperSecretPassword123!"
        });

        var redacted = AgentCommandDispatcher.RedactSensitivePayload(CommandType.RemoteSessionStart, raw);

        Assert.Multiple(() =>
        {
            Assert.That(redacted, Does.Not.Contain("runAsPassword"));
            Assert.That(redacted, Does.Not.Contain("SuperSecretPassword123!"));
            Assert.That(redacted, Does.Contain("\"runAs\":\"custom\""));
            Assert.That(redacted, Does.Contain("\"runAsUsername\":\"pedro\""));
        });
    }
}
