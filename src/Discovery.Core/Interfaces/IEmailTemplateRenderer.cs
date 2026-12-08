using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Template de e-mail já carregado do banco/configuração. Os três campos são
/// strings simples (não um motor de template externo) de propósito: o renderer
/// só precisa de substituição de variáveis {{chave}} escapada. Isso evita
/// dependência de biblioteca de template e mantém o escaping sob nosso controle.
/// </summary>
/// <param name="Subject">Assunto com variáveis {{chave}}.</param>
/// <param name="HtmlTemplate">Corpo HTML com variáveis; envolvido pelo layout do produto.</param>
/// <param name="TextTemplate">Corpo texto puro com variáveis (fallback/leitores simples).</param>
public sealed record EmailTemplate(string Subject, string HtmlTemplate, string TextTemplate);

/// <summary>
/// Renderiza templates de e-mail substituindo {{variavel}} pelos valores do
/// dicionário. Toda variável interpolada no HTML passa por escaping obrigatório.
/// </summary>
public interface IEmailTemplateRenderer
{
    /// <summary>
    /// Devolve o par (Html, Text) final. Variável ausente no dicionário vira
    /// string vazia (nunca lança, nunca deixa o "{{nome}}" cru no resultado).
    /// </summary>
    (string Html, string Text) RenderAsync(
        EmailTemplate template,
        IReadOnlyDictionary<string, object?> data,
        CancellationToken ct);

    /// <summary>
    /// Overload que recebe o branding global resolvido de forma assíncrona pelo
    /// chamador, preservando a pureza e sincronia do renderer.
    /// </summary>
    (string Html, string Text) RenderAsync(
        EmailTemplate template,
        IReadOnlyDictionary<string, object?> data,
        BrandingSettings? branding,
        CancellationToken ct)
        => RenderAsync(template, data, ct);
}
