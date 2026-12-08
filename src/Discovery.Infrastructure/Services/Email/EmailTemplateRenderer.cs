using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Renderizador de template de e-mail do produto.
///
/// Decisões (por que não usar Razor/Scriban/Scriban-like):
/// - O template vem do BANCO (editável pelo operador), então o escaping tem que
///   ser garantido por NÓS. Com um motor externo seria fácil esquecer o encode
///   numa variável e abrir HTML injection dentro do e-mail.
/// - Só existe substituição de {{chave}}: não há laços, condicionais nem acesso a
///   membros — logo não há superfície para template injection.
///
/// Layout: tabela com atributos de apresentação (não CSS moderno/flex/grid),
/// porque Outlook (motor Word) e clientes web antigos ignoram &lt;style&gt; no &lt;head&gt;
/// e não entendem flex/grid. Tabela + estilo inline é o que renderiza igual em
/// Outlook, Gmail, Apple Mail e webmail corporativo. UTF-8 sempre.
/// </summary>
public sealed class EmailTemplateRenderer : IEmailTemplateRenderer
{
    /// <summary>{{chave}} — chave com letras/números/ponto/underscore/hífen.</summary>
    private static readonly Regex PlaceholderPattern = new(
        @"\{\{\s*([A-Za-z0-9_.\-]+)\s*\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Cores do produto para o e-mail. Não usamos var(--token): cliente de e-mail
    /// não tem CSS custom property. Valores fixos e neutros como fallback.
    /// </summary>
    private const string DefaultBrandName = "Discovery RMM";
    private const string DefaultBrandColor = "#1f6feb";
    private const string TextColor = "#1f2328";
    private const string MutedColor = "#59636e";
    private const string BorderColor = "#d1d9e0";
    private const string BackgroundColor = "#f6f8fa";

    public (string Html, string Text) RenderAsync(
        EmailTemplate template,
        IReadOnlyDictionary<string, object?> data,
        CancellationToken ct)
        => RenderAsync(template, data, branding: null, ct);

    public (string Html, string Text) RenderAsync(
        EmailTemplate template,
        IReadOnlyDictionary<string, object?> data,
        BrandingSettings? branding,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Template nulo não pode derrubar o envio: devolve vazio e o chamador
        // decide (o router/sender continua tratando "sem corpo").
        if (template is null)
            return (string.Empty, string.Empty);

        if (branding is null && data is not null && data.TryGetValue("brand", out var brandObj) && brandObj is BrandingSettings dictBranding)
            branding = dictBranding;

        var resolvedBrand = ResolveEmailBranding(branding);
        var values = BuildTemplateValues(data, resolvedBrand);

        var subject = SubstitutePlain(template.Subject ?? string.Empty, values);
        var bodyHtml = SubstituteHtml(template.HtmlTemplate ?? string.Empty, values);
        var bodyText = SubstitutePlain(template.TextTemplate ?? string.Empty, values);

        // Se o template não trouxe versão texto, deriva do HTML para que todo
        // e-mail tenha alternativa em texto puro (leitor simples, filtro de spam
        // e acessibilidade agradecem).
        if (string.IsNullOrWhiteSpace(bodyText))
            bodyText = HtmlToText(bodyHtml);

        var html = WrapInLayout(subject, bodyHtml, resolvedBrand);
        return (html, bodyText);
    }

    private sealed record ResolvedEmailBranding(
        string BrandName,
        string CompanyName,
        string? LogoUrl,
        string PrimaryColor,
        string SecondaryColor,
        string? SupportEmail,
        string? CompanyWebsite);

    private static ResolvedEmailBranding ResolveEmailBranding(BrandingSettings? branding)
    {
        if (branding is null)
        {
            return new ResolvedEmailBranding(
                BrandName: DefaultBrandName,
                CompanyName: DefaultBrandName,
                LogoUrl: null,
                PrimaryColor: DefaultBrandColor,
                SecondaryColor: BrandingSettings.DefaultSecondaryColor,
                SupportEmail: null,
                CompanyWebsite: null);
        }

        var brandName = FirstNonEmpty(branding.ApplicationName, branding.CompanyName, DefaultBrandName) ?? DefaultBrandName;
        var companyName = FirstNonEmpty(branding.CompanyName, branding.ApplicationName, DefaultBrandName) ?? DefaultBrandName;

        var rawLogo = FirstNonEmpty(branding.LogoLightUrl, branding.LogoUrl);
        var safeLogo = BrandingSettingsValidator.IsSafeAssetOrExternalUrl(rawLogo) ? rawLogo!.Trim() : null;

        var primaryColor = BrandingSettingsValidator.NormalizeHexOrNull(branding.PrimaryColor) ?? DefaultBrandColor;
        var secondaryColor = BrandingSettingsValidator.NormalizeHexOrNull(branding.SecondaryColor) ?? BrandingSettings.DefaultSecondaryColor;

        var safeWebsite = BrandingSettingsValidator.IsSafeExternalHttpUrl(branding.CompanyWebsite)
            ? branding.CompanyWebsite!.Trim()
            : null;

        var safeEmail = BrandingSettingsValidator.IsValidEmail(branding.SupportEmail)
            ? branding.SupportEmail!.Trim()
            : null;

        return new ResolvedEmailBranding(
            BrandName: brandName,
            CompanyName: companyName,
            LogoUrl: safeLogo,
            PrimaryColor: primaryColor,
            SecondaryColor: secondaryColor,
            SupportEmail: safeEmail,
            CompanyWebsite: safeWebsite);
    }

    private static Dictionary<string, object?> BuildTemplateValues(
        IReadOnlyDictionary<string, object?>? data,
        ResolvedEmailBranding brand)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (data is not null)
        {
            foreach (var kv in data)
                copy[kv.Key] = kv.Value;
        }

        copy.TryAdd("brand.applicationName", brand.BrandName);
        copy.TryAdd("brand.companyName", brand.CompanyName);
        copy.TryAdd("brand.logoUrl", brand.LogoUrl ?? string.Empty);
        copy.TryAdd("brand.primaryColor", brand.PrimaryColor);
        copy.TryAdd("brand.secondaryColor", brand.SecondaryColor);
        copy.TryAdd("brand.supportEmail", brand.SupportEmail ?? string.Empty);
        copy.TryAdd("brand.companyWebsite", brand.CompanyWebsite ?? string.Empty);

        return copy;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return null;
    }

    /// <summary>
    /// Substitui {{chave}} aplicando HTML-encode em CADA valor.
    /// Valor ausente vira string vazia: nunca deixamos "{{nome}}" cru no e-mail.
    /// </summary>
    internal static string SubstituteHtml(string template, IReadOnlyDictionary<string, object?> data)
        => PlaceholderPattern.Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            if (!data.TryGetValue(key, out var value) || value is null)
                return string.Empty;

            return WebUtility.HtmlEncode(Format(value));
        });

    /// <summary>
    /// Substitui {{chave}} sem encode (usado no texto puro e no assunto).
    /// Ainda remove quebras de linha do assunto para não permitir header
    /// injection (um valor com \r\n poderia injetar headers MIME).
    /// </summary>
    internal static string SubstitutePlain(string template, IReadOnlyDictionary<string, object?> data)
        => PlaceholderPattern.Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            if (!data.TryGetValue(key, out var value) || value is null)
                return string.Empty;

            return Format(value);
        });

    /// <summary>
    /// Versão de assunto: usa substituição sem encode e remove CR/LF. Existe
    /// porque o assunto é um HEADER MIME — qualquer \r\n vindo de dado do
    /// usuário permitiria injetar headers (Bcc, Content-Type) no e-mail.
    /// </summary>
    internal static string RenderSubject(string subjectTemplate, IReadOnlyDictionary<string, object?> data)
        => StripNewlines(SubstitutePlain(subjectTemplate ?? string.Empty, data));

    private static string StripNewlines(string value)
        => value.Replace("\r", " ").Replace("\n", " ").Trim();

    /// <summary>
    /// Formata o valor de forma estável e culture-invariant. Datas em formato
    /// brasileiro legível; cultura invariante para o resultado não mudar com o
    /// locale do servidor (o mesmo e-mail não pode sair diferente por host).
    /// </summary>
    private static string Format(object value) => value switch
    {
        null => string.Empty,
        string s => s,
        DateTimeOffset dto => dto.ToString("dd/MM/yyyy HH:mm"),
        DateTime dt => dt.ToString("dd/MM/yyyy HH:mm"),
        DateOnly d => d.ToString("dd/MM/yyyy"),
        bool b => b ? "Sim" : "Não",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>
    /// Envolve o corpo no layout do produto. Tabela centralizada com largura
    /// fixa (600px, padrão de e-mail transacional) e cabeçalho/rodapé.
    /// </summary>
    internal static string WrapInLayout(string subject, string bodyHtml)
        => WrapInLayout(subject, bodyHtml, ResolveEmailBranding(null));

    private static string WrapInLayout(string subject, string bodyHtml, ResolvedEmailBranding brand)
    {
        var encodedBrandName = WebUtility.HtmlEncode(brand.BrandName);
        var title = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(subject) ? brand.BrandName : subject);

        var sb = new StringBuilder(bodyHtml.Length + 1280);
        sb.Append("<!DOCTYPE html>\n");
        sb.Append("<html lang=\"pt-BR\"><head>\n");
        sb.Append("<meta charset=\"utf-8\" />\n");
        // viewport: sem isso o e-mail abre minúsculo no celular.
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />\n");
        sb.Append("<title>").Append(title).Append("</title>\n");
        sb.Append("</head>\n");
        sb.Append("<body style=\"margin:0;padding:0;background-color:").Append(BackgroundColor)
          .Append(";\">\n");
        sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" ")
          .Append("style=\"background-color:").Append(BackgroundColor).Append(";\">\n");
        sb.Append("<tr><td align=\"center\" style=\"padding:24px 12px;\">\n");

        // Cartão principal.
        sb.Append("<table role=\"presentation\" width=\"600\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" ")
          .Append("style=\"width:600px;max-width:100%;background-color:#ffffff;border:1px solid ")
          .Append(BorderColor).Append(";border-radius:6px;\">\n");

        // Cabeçalho com a marca.
        sb.Append("<tr><td style=\"padding:20px 24px;border-bottom:1px solid ").Append(BorderColor).Append(";\">\n");
        if (!string.IsNullOrWhiteSpace(brand.LogoUrl))
        {
            var encodedLogo = WebUtility.HtmlEncode(brand.LogoUrl);
            sb.Append("<img src=\"").Append(encodedLogo).Append("\" alt=\"").Append(encodedBrandName)
              .Append("\" style=\"max-height:32px;max-width:180px;vertical-align:middle;margin-right:10px;border:0;\" />");
        }
        sb.Append("<span style=\"font-family:Segoe UI,Arial,Helvetica,sans-serif;font-size:16px;font-weight:600;vertical-align:middle;color:")
          .Append(brand.PrimaryColor).Append(";\">").Append(encodedBrandName).Append("</span>\n");
        sb.Append("</td></tr>\n");

        // Corpo.
        sb.Append("<tr><td style=\"padding:24px;font-family:Segoe UI,Arial,Helvetica,sans-serif;font-size:14px;line-height:1.5;color:")
          .Append(TextColor).Append(";\">\n");
        sb.Append(bodyHtml);
        sb.Append("\n</td></tr>\n");

        // Rodapé.
        sb.Append("<tr><td style=\"padding:16px 24px;border-top:1px solid ").Append(BorderColor)
          .Append(";font-family:Segoe UI,Arial,Helvetica,sans-serif;font-size:12px;color:").Append(MutedColor).Append(";\">\n");
        sb.Append("Mensagem automática enviada pelo ").Append(encodedBrandName).Append(". Não responda a este e-mail.");

        if (!string.IsNullOrWhiteSpace(brand.SupportEmail) || !string.IsNullOrWhiteSpace(brand.CompanyWebsite))
        {
            sb.Append("<div style=\"margin-top:6px;\">");
            if (!string.IsNullOrWhiteSpace(brand.SupportEmail))
            {
                var encodedEmail = WebUtility.HtmlEncode(brand.SupportEmail);
                sb.Append("Suporte: <a href=\"mailto:").Append(encodedEmail)
                  .Append("\" style=\"color:").Append(brand.PrimaryColor).Append(";text-decoration:none;\">")
                  .Append(encodedEmail).Append("</a>");
            }
            if (!string.IsNullOrWhiteSpace(brand.SupportEmail) && !string.IsNullOrWhiteSpace(brand.CompanyWebsite))
            {
                sb.Append(" &middot; ");
            }
            if (!string.IsNullOrWhiteSpace(brand.CompanyWebsite))
            {
                var encodedSite = WebUtility.HtmlEncode(brand.CompanyWebsite);
                sb.Append("<a href=\"").Append(encodedSite)
                  .Append("\" style=\"color:").Append(brand.PrimaryColor).Append(";text-decoration:none;\">")
                  .Append(encodedSite).Append("</a>");
            }
            sb.Append("</div>");
        }

        sb.Append("\n</td></tr>\n");

        sb.Append("</table>\n");
        sb.Append("</td></tr></table>\n");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    /// <summary>
    /// Converte HTML em texto puro para a alternativa text/plain.
    /// Implementação proposital e simples (não é um parser): troca &lt;br&gt;/&lt;p&gt; por
    /// quebra de linha, remove o resto das tags, decodifica entidades e colapsa
    /// linhas em branco repetidas.
    /// </summary>
    internal static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var text = html;

        // Blocos que viram quebra de linha.
        text = Regex.Replace(text, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"</\s*(p|div|tr|li|h[1-6])\s*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<\s*(p|div|tr|h[1-6])[^>]*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<\s*li[^>]*>", "- ", RegexOptions.IgnoreCase);

        // Remove script/style inteiros antes de tirar as tags (senão o conteúdo
        // de um <style> viraria texto visível).
        text = Regex.Replace(text, @"<\s*(script|style)[^>]*>.*?</\s*\1\s*>", string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        text = Regex.Replace(text, @"<[^>]+>", string.Empty);

        text = WebUtility.HtmlDecode(text);

        // Normaliza espaços em branco preservando quebras.
        text = Regex.Replace(text, @"[ \t\f\v]+", " ");
        text = Regex.Replace(text, @"[ \t]*\n[ \t]*", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");

        return text.Trim();
    }
}
