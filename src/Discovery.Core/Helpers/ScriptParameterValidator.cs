using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Discovery.Core.DTOs;

namespace Discovery.Core.Helpers;

/// <summary>
/// Normaliza e valida definições e valores de parâmetros de scripts de automação.
/// </summary>
public static partial class ScriptParameterValidator
{
    public const int MaxParameters = 50;

    private static readonly HashSet<string> AllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "string",
        "number",
        "boolean",
        "select",
        "secret"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled)]
    private static partial Regex NameRegex();

    public static IReadOnlyList<ScriptParameterDefinitionDto> ParseDefinitions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            var items = JsonSerializer.Deserialize<List<ScriptParameterDefinitionDto>>(json, JsonOptions);
            return items is null ? [] : items;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string? SerializeDefinitions(IReadOnlyList<ScriptParameterDefinitionDto>? definitions)
    {
        var normalized = NormalizeAndValidate(definitions);
        return normalized.Count == 0 ? null : JsonSerializer.Serialize(normalized, JsonOptions);
    }

    public static IReadOnlyList<ScriptParameterDefinitionDto> NormalizeAndValidate(
        IReadOnlyList<ScriptParameterDefinitionDto>? definitions)
    {
        if (definitions is null || definitions.Count == 0)
            return [];

        if (definitions.Count > MaxParameters)
            throw new InvalidOperationException($"At most {MaxParameters} script parameters are allowed.");

        var result = new List<ScriptParameterDefinitionDto>(definitions.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in definitions)
        {
            if (raw is null)
                continue;

            var name = (raw.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name) || !NameRegex().IsMatch(name))
                throw new InvalidOperationException($"Invalid parameter name '{raw.Name}'. Use letters, digits or underscore, starting with a letter or underscore.");

            if (!seen.Add(name))
                throw new InvalidOperationException($"Duplicate parameter name '{name}'.");

            var type = string.IsNullOrWhiteSpace(raw.Type) ? "string" : raw.Type.Trim().ToLowerInvariant();
            if (!AllowedTypes.Contains(type))
                throw new InvalidOperationException($"Unsupported parameter type '{raw.Type}' for '{name}'.");

            var label = string.IsNullOrWhiteSpace(raw.Label) ? name : raw.Label.Trim();
            if (label.Length > 120)
                throw new InvalidOperationException($"Label for parameter '{name}' exceeds 120 characters.");

            var description = string.IsNullOrWhiteSpace(raw.Description) ? null : raw.Description.Trim();
            if (description is { Length: > 500 })
                throw new InvalidOperationException($"Description for parameter '{name}' exceeds 500 characters.");

            List<string>? options = null;
            if (type == "select")
            {
                options = (raw.Options ?? [])
                    .Select(o => (o ?? string.Empty).Trim())
                    .Where(o => o.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (options.Count == 0)
                    throw new InvalidOperationException($"Parameter '{name}' of type 'select' requires at least one option.");
            }

            var defaultValue = string.IsNullOrEmpty(raw.DefaultValue) ? null : raw.DefaultValue;
            if (defaultValue is not null)
                _ = CoerceValue(name, type, defaultValue, options);

            result.Add(new ScriptParameterDefinitionDto
            {
                Name = name,
                Label = label,
                Type = type,
                Required = raw.Required,
                DefaultValue = defaultValue,
                Description = description,
                Options = options
            });
        }

        return result;
    }

    public static ResolvedScriptParameters ResolveExecutionParameters(
        IReadOnlyList<ScriptParameterDefinitionDto> definitions,
        IDictionary<string, object?>? provided)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var secretNames = new List<string>();
        var providedLookup = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        if (provided is not null)
        {
            foreach (var kv in provided)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    providedLookup[kv.Key.Trim()] = kv.Value;
            }
        }

        foreach (var def in definitions)
        {
            if (string.Equals(def.Type, "secret", StringComparison.OrdinalIgnoreCase))
                secretNames.Add(def.Name);

            var hasProvided = providedLookup.TryGetValue(def.Name, out var rawVal) && !IsEmptyValue(rawVal);
            if (!hasProvided)
            {
                if (!string.IsNullOrEmpty(def.DefaultValue))
                {
                    values[def.Name] = CoerceValue(def.Name, def.Type, def.DefaultValue, def.Options);
                    continue;
                }

                if (def.Required)
                    throw new InvalidOperationException($"Required script parameter '{def.Label}' ({def.Name}) was not provided.");

                continue;
            }

            values[def.Name] = CoerceValue(def.Name, def.Type, rawVal, def.Options);
        }

        return new ResolvedScriptParameters(values, secretNames);
    }

    private static bool IsEmptyValue(object? raw)
    {
        if (raw is null) return true;
        if (raw is JsonElement je)
        {
            return je.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => true,
                JsonValueKind.String => string.IsNullOrWhiteSpace(je.GetString()),
                _ => false
            };
        }
        return raw is string s && string.IsNullOrWhiteSpace(s);
    }

    private static object CoerceValue(string name, string type, object? raw, IReadOnlyList<string>? options)
    {
        var text = ExtractString(raw);
        switch (type.ToLowerInvariant())
        {
            case "number":
                if (raw is JsonElement jeNum && jeNum.ValueKind == JsonValueKind.Number && jeNum.TryGetDecimal(out var decNum))
                    return decNum;
                if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedNum))
                    return parsedNum;
                throw new InvalidOperationException($"Parameter '{name}' expects a valid number.");

            case "boolean":
                if (raw is bool b) return b;
                if (raw is JsonElement jeBool && (jeBool.ValueKind == JsonValueKind.True || jeBool.ValueKind == JsonValueKind.False))
                    return jeBool.GetBoolean();
                if (bool.TryParse(text, out var parsedBool))
                    return parsedBool;
                if (text == "1") return true;
                if (text == "0") return false;
                throw new InvalidOperationException($"Parameter '{name}' expects a boolean (true/false).");

            case "select":
                if (options is not null && options.Count > 0 && !options.Contains(text, StringComparer.Ordinal))
                    throw new InvalidOperationException($"Parameter '{name}' value '{text}' is not in allowed options.");
                return text;

            default:
                return text;
        }
    }

    private static string ExtractString(object? raw)
    {
        if (raw is null) return string.Empty;
        if (raw is JsonElement je)
        {
            return je.ValueKind switch
            {
                JsonValueKind.String => je.GetString() ?? string.Empty,
                JsonValueKind.Number => je.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                _ => je.GetRawText()
            };
        }
        return Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
    }
}

public sealed record ResolvedScriptParameters(
    Dictionary<string, object?> Values,
    IReadOnlyList<string> SecretParameterNames);
