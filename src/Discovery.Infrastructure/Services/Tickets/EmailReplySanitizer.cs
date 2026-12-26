using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Discovery.Infrastructure.Services.Tickets;

public sealed record SanitizedEmailReply(
    string CleanText,
    bool HiddenHtmlDetected,
    bool SuspiciousUnicodeDetected,
    bool WasTruncated);

/// <summary>
/// Sanitizador determinístico de respostas de e-mail:
/// - Remove HTML perigoso ou oculto (display:none, visibility:hidden, opacity:0, font-size:0)
///   sinalizando possível tentativa de prompt injection escondido.
/// - Remove caracteres Unicode invisíveis / BiDi overrides.
/// - Remove histórico citado, delimitadores e assinaturas padrão.
/// </summary>
public static class EmailReplySanitizer
{
    public const string ReplyDelimiter = "--- Responda acima desta linha ---";
    public const int MaxCommentLength = 16_000;

    private static readonly Regex HtmlCommentRegex = new(@"<!--[\s\S]*?-->", RegexOptions.Compiled);
    private static readonly Regex DangerousBlockRegex = new(
        @"<(script|style|noscript|template|iframe|object|embed|svg)\b[^>]*>[\s\S]*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HiddenStyleRegex = new(
        @"<(?<tag>[a-z][a-z0-9]*)\b[^>]*\bstyle\s*=\s*[""'][^""']*(display\s*:\s*none|visibility\s*:\s*hidden|opacity\s*:\s*0(?:\.0+)?(?:\s|;|$)|font-size\s*:\s*0(?:px|pt|em|rem|%)?(?:\s|;|$)|color\s*:\s*(?:#fff(?:fff)?|white|transparent)(?:\s|;|$))[^""']*[""'][^>]*>[\s\S]*?</\k<tag>\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HiddenAttrRegex = new(
        @"<(?<tag>[a-z][a-z0-9]*)\b[^>]*\bhidden\b[^>]*>[\s\S]*?</\k<tag>\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BreakTagRegex = new(@"<\s*(br|/p|/div|/li|/tr|/h[1-6])\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnyTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex MultiBlankLinesRegex = new(@"\n{3,}", RegexOptions.Compiled);

    private static readonly Regex QuoteHeaderRegex = new(
        @"^(Em\s.+escreveu:|On\s.+wrote:|-----Original Message-----|-----+Mensagem original-----|_{10,}|De:\s.+|From:\s.+|Enviado:\s.+|Sent:\s.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static SanitizedEmailReply Sanitize(string? textBody, string? htmlBody, int maxLength = MaxCommentLength)
    {
        var hiddenHtmlDetected = false;
        string raw;

        if (!string.IsNullOrWhiteSpace(htmlBody))
        {
            if (HtmlCommentRegex.IsMatch(htmlBody) || HiddenStyleRegex.IsMatch(htmlBody) || HiddenAttrRegex.IsMatch(htmlBody))
                hiddenHtmlDetected = true;
        }

        if (!string.IsNullOrWhiteSpace(textBody))
        {
            raw = textBody;
        }
        else if (!string.IsNullOrWhiteSpace(htmlBody))
        {
            var (converted, detectedHidden) = ConvertHtmlToPlainText(htmlBody);
            raw = converted;
            hiddenHtmlDetected |= detectedHidden;
        }
        else
        {
            return new SanitizedEmailReply(string.Empty, hiddenHtmlDetected, false, false);
        }

        var (withoutInvisible, suspiciousUnicode) = EmailPromptInjectionGuard.StripInvisibleUnicode(raw);
        var normalized = withoutInvisible.Replace("\r\n", "\n").Replace('\r', '\n');
        var stripped = StripQuotedHistoryAndSignature(normalized);

        var truncated = false;
        if (stripped.Length > maxLength)
        {
            stripped = stripped[..maxLength];
            truncated = true;
        }

        return new SanitizedEmailReply(
            CleanText: stripped.Trim(),
            HiddenHtmlDetected: hiddenHtmlDetected,
            SuspiciousUnicodeDetected: suspiciousUnicode,
            WasTruncated: truncated);
    }

    public static (string Text, bool HiddenDetected) ConvertHtmlToPlainText(string html)
    {
        var hiddenDetected = false;
        var working = html;

        if (HtmlCommentRegex.IsMatch(working))
        {
            hiddenDetected = true;
            working = HtmlCommentRegex.Replace(working, string.Empty);
        }

        working = DangerousBlockRegex.Replace(working, string.Empty);

        if (HiddenStyleRegex.IsMatch(working))
        {
            hiddenDetected = true;
            working = HiddenStyleRegex.Replace(working, string.Empty);
        }

        if (HiddenAttrRegex.IsMatch(working))
        {
            hiddenDetected = true;
            working = HiddenAttrRegex.Replace(working, string.Empty);
        }

        working = BreakTagRegex.Replace(working, "\n");
        working = AnyTagRegex.Replace(working, string.Empty);
        working = WebUtility.HtmlDecode(working);
        working = MultiBlankLinesRegex.Replace(working, "\n\n");

        return (working, hiddenDetected);
    }

    private static string StripQuotedHistoryAndSignature(string text)
    {
        var delimiterIdx = text.IndexOf(ReplyDelimiter, StringComparison.OrdinalIgnoreCase);
        if (delimiterIdx >= 0)
            text = text[..delimiterIdx];

        var lines = text.Split('\n');
        var output = new List<string>(lines.Length);

        foreach (var line in lines)
        {
            var trimmed = line.TrimEnd();

            // Assinatura padrão RFC 3676
            if (trimmed == "--" || trimmed == "-- ")
                break;

            // Linha de citação inline
            if (trimmed.TrimStart().StartsWith('>'))
                break;

            // Cabeçalho de resposta citada (Gmail/Outlook/PT-BR/EN)
            if (output.Count > 0 && QuoteHeaderRegex.IsMatch(trimmed.Trim()))
                break;

            output.Add(trimmed);
        }

        var joined = string.Join('\n', output);
        return MultiBlankLinesRegex.Replace(joined, "\n\n").Trim();
    }
}
