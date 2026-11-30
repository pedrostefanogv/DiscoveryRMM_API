using System;
using System.Collections.Generic;
using System.Linq;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;

namespace Discovery.Tests;

/// <summary>
/// Contrato wire dos tipos de comando: o valor enviado ao agent precisa ser
/// estável (é o que o router do agent compara). O descomissionamento remoto
/// usa "decommissionagent" e é um comando "special" (payload validado).
/// </summary>
[TestFixture]
public class CommandTypeWireMapperTests
{
    [Test]
    public void DecommissionAgent_MapsToWireValue()
    {
        Assert.That(
            CommandTypeWireMapper.ToWireValue(CommandType.DecommissionAgent),
            Is.EqualTo("decommissionagent"));
    }

    [Test]
    public void DecommissionAgent_IsSpecialCommand()
    {
        Assert.That(CommandTypeWireMapper.IsSpecialCommand(CommandType.DecommissionAgent), Is.True);
    }

    [Test]
    public void SoftwareInstall_MapsToWireValue()
    {
        Assert.That(
            CommandTypeWireMapper.ToWireValue(CommandType.SoftwareInstall),
            Is.EqualTo("softwareinstall"));
    }

    [Test]
    public void SoftwareInstall_IsSpecialCommand()
    {
        Assert.That(CommandTypeWireMapper.IsSpecialCommand(CommandType.SoftwareInstall), Is.True);
    }

    [Test]
    public void Recovery_MapsToWireValue()
    {
        Assert.That(
            CommandTypeWireMapper.ToWireValue(CommandType.Recovery),
            Is.EqualTo("recovery"));
    }

    [Test]
    public void Recovery_IsSpecialCommand()
    {
        // "special" é o que liga a validação de payload no dispatcher. Sem isto
        // o comando sairia sem normalização nenhuma.
        Assert.That(CommandTypeWireMapper.IsSpecialCommand(CommandType.Recovery), Is.True);
    }

    [Test]
    public void Recovery_WireValueIsLowercaseAndStable()
    {
        // Guarda de regressão do contrato de wire: o valor PRECISA ser
        // minúsculo e estável, porque é o que o router do agente compara.
        // (O fallback do mapper produziria o mesmo texto por acidente — o
        // mapeamento explícito existe para um rename do identificador C# não
        // virar mudança silenciosa de protocolo; isso é revisão de código, não
        // algo que um teste consiga distinguir.)
        var wire = CommandTypeWireMapper.ToWireValue(CommandType.Recovery);

        Assert.Multiple(() =>
        {
            Assert.That(wire, Is.EqualTo("recovery"));
            Assert.That(wire, Is.EqualTo(wire.ToLowerInvariant()));
            Assert.That(wire, Does.Not.Contain(" "));
        });
    }

    [Test]
    public void Recovery_IsNotAPowerCommand()
    {
        // Recovery reinicia apenas o SERVIÇO do agente, nunca o SO. Tratá-lo
        // como energia desligaria a confirmação prévia que o handler precisa
        // (ele responde ANTES de reiniciar) e o classificador de resultado
        // passaria a promover status textuais indevidamente.
        Assert.That(
            CommandTypeWireMapper.ToWireValue(CommandType.Recovery),
            Is.Not.EqualTo(CommandTypeWireMapper.ToWireValue(CommandType.PowerAction)));
    }

    [Test]
    public void WireValues_AreUnique()
    {
        var values = Enum.GetValues<CommandType>()
            .Select(CommandTypeWireMapper.ToWireValue)
            .ToList();

        Assert.That(values, Is.Unique);
    }
}
