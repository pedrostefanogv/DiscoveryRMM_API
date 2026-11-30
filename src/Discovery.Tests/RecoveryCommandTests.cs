using System.Text.Json;
using Discovery.Api.Services;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;

namespace Discovery.Tests;

/// <summary>
/// Recuperação de fábrica do agente (CommandType.Recovery): contrato wire,
/// validação do payload e o que NÃO deve mudar por causa dele.
///
/// O comando apaga a configuração local do agente (preservando token e
/// endereço do servidor), limpa o cache P2P e reinicia o serviço.
/// </summary>
[TestFixture]
public class RecoveryCommandTests
{
    [Test]
    public void Recovery_MapsToWireValue()
    {
        Assert.That(CommandTypeWireMapper.ToWireValue(CommandType.Recovery), Is.EqualTo("recovery"));
    }

    [Test]
    public void Recovery_IsSpecialCommand()
    {
        Assert.That(CommandTypeWireMapper.IsSpecialCommand(CommandType.Recovery), Is.True);
    }

    [Test]
    public void Validator_AcceptsEmptyPayloadAndKeepsNoFields()
    {
        // O caminho de OMISSÃO precisa ser válido: a origem é o painel e o
        // default do agente é o mais seguro (limpar tudo + reiniciar).
        var validator = new SpecialCommandPayloadValidator();

        var ok = validator.TryNormalize(CommandType.Recovery, "{}", out var normalized, out var error);

        Assert.That(ok, Is.True, error);
        using var json = JsonDocument.Parse(normalized);
        Assert.That(json.RootElement.EnumerateObject().Any(), Is.False,
            "nenhum campo deveria ser materializado quando ausente (o agente aplica o próprio default)");
    }

    [Test]
    public void Validator_EchoesAuditFields()
    {
        var validator = new SpecialCommandPayloadValidator();

        const string payload = """
            { "requestedBy": "operador@dominio", "reason": "agente travado apos update" }
            """;

        var ok = validator.TryNormalize(CommandType.Recovery, payload, out var normalized, out var error);

        Assert.That(ok, Is.True, error);
        using var json = JsonDocument.Parse(normalized);
        Assert.Multiple(() =>
        {
            Assert.That(json.RootElement.GetProperty("requestedBy").GetString(), Is.EqualTo("operador@dominio"));
            Assert.That(json.RootElement.GetProperty("reason").GetString(), Is.EqualTo("agente travado apos update"));
        });
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void Validator_PreservesExplicitBooleans(bool includeTempCache, bool restartService)
    {
        var validator = new SpecialCommandPayloadValidator();

        var payload = $$"""{ "includeTempCache": {{includeTempCache.ToString().ToLowerInvariant()}}, "restartService": {{restartService.ToString().ToLowerInvariant()}} }""";

        var ok = validator.TryNormalize(CommandType.Recovery, payload, out var normalized, out var error);

        Assert.That(ok, Is.True, error);
        using var json = JsonDocument.Parse(normalized);
        Assert.Multiple(() =>
        {
            Assert.That(json.RootElement.GetProperty("includeTempCache").GetBoolean(), Is.EqualTo(includeTempCache));
            Assert.That(json.RootElement.GetProperty("restartService").GetBoolean(), Is.EqualTo(restartService));
        });
    }

    // O literal é o VALOR JSON (strings usam aspas escapadas).
    [TestCase("\"true\"", "includeTempCache")]
    [TestCase("1", "includeTempCache")]
    [TestCase("\"false\"", "restartService")]
    [TestCase("null", "restartService")]
    [TestCase("[true]", "includeTempCache")]
    [TestCase("0", "restartService")]
    public void Validator_RejectsNonBooleanFlagTypes(string literal, string field)
    {
        // O bool é ESTRITO de propósito: aceitar a string "false" faria o
        // agente limpar o cache quando o operador pediu para não limpar.
        var validator = new SpecialCommandPayloadValidator();
        var payload = "{\"" + field + "\": " + literal + "}";

        var ok = validator.TryNormalize(CommandType.Recovery, payload, out _, out var error);

        // null é aceito (equivale a ausente); os demais tipos devem falhar.
        if (literal == "null")
        {
            Assert.That(ok, Is.True, "null deve ser tratado como campo ausente");
            return;
        }

        Assert.That(ok, Is.False);
        Assert.That(error, Does.Contain(field));
    }

    [Test]
    public void Validator_DropsUnknownFields()
    {
        var validator = new SpecialCommandPayloadValidator();

        const string payload = """
            { "requestedBy": "ops", "rm": "-rf /", "wipeEverything": true, "path": "C:\\Windows" }
            """;

        var ok = validator.TryNormalize(CommandType.Recovery, payload, out var normalized, out var error);

        Assert.That(ok, Is.True, error);
        using var json = JsonDocument.Parse(normalized);
        Assert.Multiple(() =>
        {
            Assert.That(json.RootElement.TryGetProperty("rm", out _), Is.False);
            Assert.That(json.RootElement.TryGetProperty("wipeEverything", out _), Is.False);
            Assert.That(json.RootElement.TryGetProperty("path", out _), Is.False);
            Assert.That(json.RootElement.GetProperty("requestedBy").GetString(), Is.EqualTo("ops"));
        });
    }

    [Test]
    public void Validator_RejectsNonObjectPayload()
    {
        var validator = new SpecialCommandPayloadValidator();

		// JSON string (não objeto) precisa ser recusado pelo validador.
		const string payload = "\"recovery\"";
		var ok = validator.TryNormalize(CommandType.Recovery, payload, out _, out var error);

        Assert.That(ok, Is.False);
        Assert.That(error, Does.Contain("JSON object"));
    }

    [Test]
    public void Validator_RejectsEmptyPayloadString()
    {
        var validator = new SpecialCommandPayloadValidator();

        var ok = validator.TryNormalize(CommandType.Recovery, "", out _, out var error);

        Assert.That(ok, Is.False);
        Assert.That(error, Is.Not.Empty);
    }

    [Test]
    public void RedeliveryGuard_DoesNotTreatRecoveryAsPower()
    {
        // Recovery reinicia só o serviço. Se entrasse na regra de energia, a
        // guarda PARARIA de reenviar após a primeira publicação — e um
        // reinício que falhou nunca seria retentado.
        Assert.That(Discovery.Infrastructure.Services.CommandRedeliveryGuard.IsPowerCommand(CommandType.Recovery), Is.False);
    }

    [Test]
    public void ResultClassifier_DoesNotTreatRecoveryAsManualPower()
    {
        // Sem entrar em isManualPower, um "deferred_to_window" textual NÃO é
        // promovido a Failed — e o caminho normal (exitCode 0 => Completed)
        // continua valendo para o agente que respondeu ok.
        var ok = PowerCommandResultClassifier.Classify(0, "{\"status\":\"ok\"}", CommandType.Recovery);
        Assert.That(ok.Status, Is.EqualTo(Discovery.Core.Enums.CommandStatus.Completed));

        var failed = PowerCommandResultClassifier.Classify(1, "falha ao remover", CommandType.Recovery);
        Assert.That(failed.Status, Is.EqualTo(Discovery.Core.Enums.CommandStatus.Failed));
    }

    [Test]
    public void WireValues_IncludeRecoveryUniquely()
    {
        var values = Enum.GetValues<CommandType>()
            .Select(CommandTypeWireMapper.ToWireValue)
            .ToList();

        Assert.That(values, Is.Unique);
        Assert.That(values, Does.Contain("recovery"));
    }
}