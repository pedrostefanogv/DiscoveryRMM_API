using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Resolve a configuração EFETIVA de envio de e-mail para um escopo, com a
/// herança já aplicada (Servidor → Cliente → Site) e os SEGREDOS já
/// descriptografados.
///
/// Existe separado de <see cref="IConfigurationResolver"/> de propósito: quem
/// precisa enviar e-mail (recuperação de senha, OTP, alertas, notificações) roda
/// em contexto NÃO-HTTP — job em background, consumidor NATS, hosted service —
/// e não tem HttpContext nem escopo de tenant. Uma interface enxuta evita que
/// esses consumidores carreguem o resolvedor completo (e o grafo de DI que ele
/// arrasta) só para saber o host SMTP.
///
/// Invariantes:
/// <list type="bullet">
/// <item>O retorno NUNCA é nulo: escopo sem configuração cai nos defaults do
/// produto (<see cref="EmailSettings.Default"/>, com Enabled=false).</item>
/// <item>Password/ApiToken vêm DESCRIPTOGRAFADOS (prontos para o AUTH do SMTP) e
/// NUNCA devem ser serializados para o browser, log ou export.</item>
/// <item>Se o envio estiver desligado em QUALQUER nível da cadeia, o resultado
/// vem com Enabled=false — desligar em cima desliga todo mundo abaixo.</item>
/// </list>
/// </summary>
public interface IEmailSettingsResolver
{
    /// <summary>
    /// Configuração efetiva no escopo do SERVIDOR (base da herança).
    /// </summary>
    Task<EmailSettings> ResolveServerAsync(CancellationToken ct = default);

    /// <summary>
    /// Configuração efetiva para um cliente: servidor mesclado com o override do
    /// cliente. Cliente inexistente ou sem override herda o servidor integralmente.
    /// </summary>
    Task<EmailSettings> ResolveForClientAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>
    /// Configuração efetiva para um site: servidor → cliente → site, com merge
    /// campo a campo. O cliente é descoberto a partir do próprio site, então o
    /// chamador só precisa do id do site (é o que o agent conhece).
    /// </summary>
    Task<EmailSettings> ResolveForSiteAsync(Guid siteId, CancellationToken ct = default);
}
