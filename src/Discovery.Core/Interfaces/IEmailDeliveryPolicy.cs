using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Política de entrega resolvida para um escopo (servidor/cliente/site) que o
/// roteador de envio consulta. Vem dos campos escalares herdáveis
/// (EmailTestModeEnabled, EmailTestRecipients, EmailRateLimitPerMinute) e é
/// resolvida pelo M5 via IEmailSettingsResolver — o roteador não lê configuração
/// diretamente para poder ser testado sem banco.
/// </summary>
public interface IEmailDeliveryPolicy
{
    /// <summary>
    /// Quando true, TODO envio é redirecionado para <see cref="TestRecipients"/>
    /// e o assunto ganha o prefixo "[TESTE] ". Nasce true: nada sai para cliente
    /// real sem alguém desligar de propósito.
    /// </summary>
    bool TestModeEnabled { get; }

    /// <summary>Destinatários do modo de teste (lista já separada e aparada).</summary>
    IReadOnlyList<string> TestRecipients { get; }

    /// <summary>Limite de envios por minuto do escopo. &lt;= 0 desliga o rate limit.</summary>
    int RateLimitPerMinute { get; }

    /// <summary>
    /// Identifica o escopo no contador (ex.: "server", "client:&lt;guid&gt;",
    /// "site:&lt;guid&gt;"). Entra na chave do rate limit para que o limite de um
    /// cliente não consuma a cota de outro.
    /// </summary>
    string ScopeKey { get; }
}

/// <summary>
/// Política "sem restrição" usada como default seguro de código (e em testes):
/// test-mode DESLIGADO e rate limit DESLIGADO. Não é o default de produção —
/// o default de produção nasce com test-mode LIGADO e é resolvido pelo M5.
/// </summary>
public sealed record EmailDeliveryPolicy(
    bool TestModeEnabled,
    IReadOnlyList<string> TestRecipients,
    int RateLimitPerMinute,
    string ScopeKey) : IEmailDeliveryPolicy
{
    /// <summary>Escopo global, sem redirecionamento e sem limite.</summary>
    public static EmailDeliveryPolicy Unrestricted { get; } =
        new(false, Array.Empty<string>(), 0, "global");
}
