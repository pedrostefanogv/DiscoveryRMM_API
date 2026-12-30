using System.Globalization;
using System.Text.RegularExpressions;
using Discovery.Core.ValueObjects;

namespace Discovery.Core.Helpers;

/// <summary>
/// Formata titulos de grupos em relatorios suportando {{value}}, {{count}} e
/// tokens de qualquer campo da linha representativa do grupo (ex.: {{hw.agentHostname}}).
/// </summary>
public static partial class ReportGroupTitleFormatter
{
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_.]+)\s*\}\}")]
    private static partial Regex TokenRegex();

    public static string Format(
        string? template,
        string? prefix,
        string? groupKey,
        int count,
        IReadOnlyDictionary<string, object?>? sampleRow,
        string fallbackWhenEmpty = "Nao informado",
        string? defaultWithoutTemplate = null)
    {
        var safeValue = string.IsNullOrWhiteSpace(groupKey) ? fallbackWhenEmpty : groupKey;

        if (!string.IsNullOrWhiteSpace(template))
        {
            var resolved = TokenRegex().Replace(template, match =>
            {
                var token = match.Groups[1].Value;
                if (string.Equals(token, "value", StringComparison.OrdinalIgnoreCase))
                    return safeValue;
                if (string.Equals(token, "count", StringComparison.OrdinalIgnoreCase))
                    return count.ToString(CultureInfo.InvariantCulture);

                if (sampleRow is not null && TryResolveFieldValue(sampleRow, token, out var fieldValue))
                {
                    var text = FormatTokenValue(fieldValue);
                    return string.IsNullOrWhiteSpace(text) ? fallbackWhenEmpty : text;
                }

                return match.Value;
            });

            return resolved
                .Replace("{value}", safeValue, StringComparison.OrdinalIgnoreCase)
                .Replace("{count}", count.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
        }

        if (defaultWithoutTemplate is not null)
            return defaultWithoutTemplate;

        return string.IsNullOrWhiteSpace(prefix) ? safeValue : $"{prefix} {safeValue}";
    }

    public static bool TryResolveFieldValue(
        IReadOnlyDictionary<string, object?> row,
        string fieldName,
        out object? value)
    {
        if (row.TryGetValue(fieldName, out value))
            return true;

        var matchedKey = row.Keys.FirstOrDefault(k =>
            string.Equals(k, fieldName, StringComparison.OrdinalIgnoreCase) ||
            k.EndsWith($".{fieldName}", StringComparison.OrdinalIgnoreCase));

        if (matchedKey is not null)
            return row.TryGetValue(matchedKey, out value);

        value = null;
        return false;
    }

    private static string FormatTokenValue(object? value) => value switch
    {
        null => string.Empty,
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => value.ToString() ?? string.Empty
    };
}
