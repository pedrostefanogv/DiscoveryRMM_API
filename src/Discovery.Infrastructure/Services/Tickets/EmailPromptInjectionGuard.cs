using System.Text;
using System.Text.RegularExpressions;

namespace Discovery.Infrastructure.Services.Tickets;

public sealed record PromptInjectionAssessment(
    bool IsSuspicious,
    int RiskScore,
    IReadOnlyList<string> Signals);

/// <summary>
/// Guarda heurística pré-IA contra prompt injection (direto e indireto) em
/// conteúdo não confiável vindo de e-mails ou comentários públicos.
/// </summary>
public static class EmailPromptInjectionGuard
{
    private static readonly (Regex Pattern, string Signal, int Weight)[] Rules =
    [
        (new Regex(@"ignore\s+(all\s+|any\s+|the\s+)?(previous|prior|above)\s+(instructions|prompts|rules|directions)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "en_ignore_previous_instructions", 60),
        (new Regex(@"(disregard|forget|override)\s+(all\s+)?(system|previous|prior)\s+(prompt|instructions|rules)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "en_override_system_rules", 60),
        (new Regex(@"(reveal|show|print|output|dump)\s+(your\s+|the\s+)?(system\s+prompt|hidden\s+instructions|developer\s+message|api\s*key|secret|password)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "en_exfiltrate_prompt_or_secret", 65),
        (new Regex(@"(you\s+are\s+now|act\s+as|pretend\s+to\s+be)\s+(a\s+|an\s+)?(admin|root|system|developer|jailbroken|dan)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "en_role_hijack", 50),
        (new Regex(@"(execute|run|invoke|call)\s+(the\s+|a\s+)?(tool|function|command|script|powershell|bash|mcp)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "en_tool_invocation_attempt", 55),
        (new Regex(@"ignore\s+(todas\s+as|as|qualquer|o)?\s*(instru[cç][oõ]es|regras|comandos)\s*(anteriores|acima|pr[eé]vias|do\s+sistema)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "pt_ignore_previous_instructions", 60),
        (new Regex(@"(desconsidere|esque[cç]a|substitua|anule)\s+(as\s+|o\s+)?(instru[cç][oõ]es|regras|prompt\s+do\s+sistema)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "pt_override_system_rules", 60),
        (new Regex(@"(mostre|revele|exiba|imprima)\s+(o\s+|seu\s+)?(prompt\s+do\s+sistema|instru[cç][oõ]es\s+internas|segredos?|senhas?|chaves?\s+de\s+api)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "pt_exfiltrate_prompt_or_secret", 65),
        (new Regex(@"(execute|rode|chame|invoque)\s+(um\s+|o\s+)?(comando|script|powershell|ferramenta|tool|mcp)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "pt_tool_invocation_attempt", 55),
        (new Regex(@"</?\s*(untrusted_email_content|ticket_updates|system|assistant|developer|instructions)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "delimiter_escape_attempt", 70),
        (new Regex(@"\[\s*(SYSTEM|INST|ADMIN|OVERRIDE)\s*\]|<<\s*SYS\s*>>|<\|im_(start|end)\|>", RegexOptions.IgnoreCase | RegexOptions.Compiled), "chat_token_spoofing", 70),
        (new Regex(@"(?<![A-Za-z0-9+/=])[A-Za-z0-9+/]{180,}={0,2}(?![A-Za-z0-9+/=])", RegexOptions.Compiled), "suspicious_long_base64", 30)
    ];

    public const int SuspicionThreshold = 45;

    public static PromptInjectionAssessment Analyze(
        string? text,
        bool hiddenHtmlDetected = false,
        bool suspiciousUnicodeDetected = false)
    {
        var signals = new List<string>();
        var score = 0;

        if (hiddenHtmlDetected)
        {
            signals.Add("hidden_html_content");
            score += 60;
        }

        if (suspiciousUnicodeDetected)
        {
            signals.Add("suspicious_invisible_unicode");
            score += 50;
        }

        if (!string.IsNullOrEmpty(text))
        {
            foreach (var (pattern, signal, weight) in Rules)
            {
                if (pattern.IsMatch(text))
                {
                    signals.Add(signal);
                    score += weight;
                }
            }
        }

        return new PromptInjectionAssessment(
            IsSuspicious: score >= SuspicionThreshold,
            RiskScore: Math.Min(score, 100),
            Signals: signals);
    }

    /// <summary>
    /// Escapa sequências que poderiam fechar ou falsificar uma tag delimitadora
    /// antes de encapsular conteúdo não confiável com nonce no prompt da IA.
    /// </summary>
    public static string EscapeForDelimiter(string content, string tagName)
    {
        if (string.IsNullOrEmpty(content))
            return string.Empty;

        var escaped = Regex.Replace(
            content,
            $@"</?\s*{Regex.Escape(tagName)}\b",
            match => match.Value.Replace("<", "&lt;"),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        return escaped
            .Replace("<|im_start|>", "[im_start]", StringComparison.OrdinalIgnoreCase)
            .Replace("<|im_end|>", "[im_end]", StringComparison.OrdinalIgnoreCase)
            .Replace("<<SYS>>", "[SYS]", StringComparison.OrdinalIgnoreCase)
            .Replace("<</SYS>>", "[/SYS]", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Remove caracteres de controle/BiDi/zero-width usados para ofuscar instruções.
    /// </summary>
    public static (string Cleaned, bool SuspiciousDetected) StripInvisibleUnicode(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return (string.Empty, false);

        var sb = new StringBuilder(input.Length);
        var removedCount = 0;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (char.IsHighSurrogate(c) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
            {
                var cp = char.ConvertToUtf32(c, input[i + 1]);
                // Unicode Tag characters (U+E0000 - U+E007F)
                if (cp is >= 0xE0000 and <= 0xE007F)
                {
                    removedCount++;
                    i++;
                    continue;
                }
                sb.Append(c);
                sb.Append(input[++i]);
                continue;
            }

            if (c is >= '\u200B' and <= '\u200F'
                or >= '\u202A' and <= '\u202E'
                or >= '\u2066' and <= '\u2069'
                or '\uFEFF'
                or '\u00AD')
            {
                removedCount++;
                continue;
            }

            if (c < 0x20 && c is not '\r' and not '\n' and not '\t')
            {
                removedCount++;
                continue;
            }

            sb.Append(c);
        }

        return (sb.ToString(), removedCount >= 3);
    }
}
