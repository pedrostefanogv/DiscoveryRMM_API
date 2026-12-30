using System.Globalization;
using System.Text.Json;
using Discovery.Core.Enums;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

public partial class ReportDatasetQueryService
{
    public const int ExploreMaxSources = 3;
    public const int ExploreMaxJoins = 2;
    public const int ExploreJoinHardLimit = 5_000;
    public const int ExploreMaxDateWindowDays = 90;
    public static readonly TimeSpan ExploreCacheTtl = TimeSpan.FromSeconds(45);

    private static readonly HashSet<ReportDatasetType> SevenDayWindowDatasets =
    [
        ReportDatasetType.Logs,
        ReportDatasetType.SensorEvents,
        ReportDatasetType.P2pTelemetry,
    ];

    private static readonly HashSet<ReportDatasetType> ThirtyDayWindowDatasets =
    [
        ReportDatasetType.SensorRollups,
        ReportDatasetType.Tickets,
        ReportDatasetType.RemoteSessions,
        ReportDatasetType.AutomationExecutions,
    ];

    /// <summary>
    /// Retorna a janela de data padrão (em dias) para datasets temporais no modo interativo/explore,
    /// ou <c>null</c> quando o dataset não é temporal.
    /// </summary>
    public static int? GetDefaultExploreWindowDays(ReportDatasetType datasetType)
    {
        if (SevenDayWindowDatasets.Contains(datasetType))
            return 7;
        if (ThirtyDayWindowDatasets.Contains(datasetType))
            return 30;
        return null;
    }

    /// <summary>
    /// Aplica janela de data padrão obrigatória (7d ou 30d) e teto máximo de 90d
    /// quando `from`/`to` estiverem ausentes ou excederem o limite interativo.
    /// Retorna o JSON atualizado e se a janela foi aplicada/ajustada.
    /// </summary>
    public static (string? FiltersJson, bool WindowApplied, DateTime? EffectiveFrom, DateTime? EffectiveTo)
        ApplyDefaultExploreDateWindow(ReportDatasetType datasetType, string? filtersJson, DateTime? utcNow = null)
    {
        var defaultDays = GetDefaultExploreWindowDays(datasetType);
        var now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
        var obj = ParseJsonObject(filtersJson) ?? new System.Text.Json.Nodes.JsonObject();

        DateTime? ParseNode(string key)
        {
            if (!obj.TryGetPropertyValue(key, out var node) || node is null)
                return null;
            var raw = node.GetValue<string?>();
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            return DateTime.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed
                : null;
        }

        var from = ParseNode("from");
        var to = ParseNode("to");
        var applied = false;

        if (!from.HasValue && !to.HasValue)
        {
            if (!defaultDays.HasValue)
                return (filtersJson, false, null, null);

            to = now;
            from = now.AddDays(-defaultDays.Value);
            applied = true;
        }
        else if (from.HasValue && !to.HasValue)
        {
            to = now;
            applied = true;
        }
        else if (!from.HasValue && to.HasValue)
        {
            from = to.Value.AddDays(-(defaultDays ?? 30));
            applied = true;
        }

        if (from.HasValue && to.HasValue)
        {
            if (from.Value > to.Value)
            {
                (from, to) = (to, from);
                applied = true;
            }

            if ((to.Value - from.Value).TotalDays > ExploreMaxDateWindowDays)
            {
                from = to.Value.AddDays(-ExploreMaxDateWindowDays);
                applied = true;
            }

            if (applied)
            {
                obj["from"] = from.Value.ToString("O", CultureInfo.InvariantCulture);
                obj["to"] = to.Value.ToString("O", CultureInfo.InvariantCulture);
            }
        }

        return (applied ? obj.ToJsonString() : filtersJson, applied, from, to);
    }

    /// <summary>
    /// Monta uma chave canônica de cache incluindo escopo do usuário + JSON normalizado
    /// (chaves ordenadas alfabeticamente), evitando colisões ou vazamento cross-tenant.
    /// </summary>
    public static string BuildCanonicalCacheKey(
        ReportDatasetType datasetType,
        Guid? clientId,
        string? filtersJson,
        string? userScopeKey = null)
    {
        var normalizedFilters = NormalizeJsonCanonical(filtersJson);
        var scopePart = string.IsNullOrWhiteSpace(userScopeKey) ? "default" : userScopeKey.Trim();
        return $"report_query:{(int)datasetType}:{scopePart}:{clientId?.ToString("D") ?? "all"}:{normalizedFilters}";
    }

    private static string NormalizeJsonCanonical(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "{}";

        try
        {
            using var doc = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using var writer = new Utf8JsonWriter(stream);
            WriteCanonicalElement(writer, doc.RootElement);
            writer.Flush();
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
        catch
        {
            return json.Trim();
        }
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalElement(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonicalElement(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static string? ResolveUserScopeCacheKey(JsonElement filters)
    {
        var explicitScope = GetString(filters, "__scopeKey");
        if (!string.IsNullOrWhiteSpace(explicitScope))
            return explicitScope;

        var isGlobal = GetBool(filters, "__isGlobalScope");
        var siteId = GetGuid(filters, "siteId");
        var clientId = GetGuid(filters, "clientId");
        return $"g:{isGlobal?.ToString() ?? "?"}|c:{clientId?.ToString("D") ?? "*"}|s:{siteId?.ToString("D") ?? "*"}";
    }

    private static JsonElement ParseFilters(string? filtersJson)
    {
        if (string.IsNullOrWhiteSpace(filtersJson))
            return default;

        using var doc = JsonDocument.Parse(filtersJson);
        return doc.RootElement.Clone();
    }

    private static int GetLimit(JsonElement filters)
    {
        // allRows nao pode virar Take(int.MaxValue): o EF remove o LIMIT e a
        // consulta materializa tudo em memoria (pico/DoS). O teto duro mantem o
        // comportamento "todos os registros" com um limite de seguranca.
        if (GetBool(filters, "allRows") is true)
            return HardLimit;

        var value = GetInt(filters, "limit");
        if (value is null)
            return DefaultLimit;

        // limit <= 0 e entrada invalida: usa o default, nao "sem limite".
        if (value.Value <= 0)
            return DefaultLimit;

        return Math.Clamp(value.Value, 1, MaxLimit);
    }

    private static bool? GetBool(JsonElement filters, string property)
    {
        if (filters.ValueKind != JsonValueKind.Object)
            return null;

        if (!filters.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out var number) => number != 0,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static int? GetInt(JsonElement filters, string property)
    {
        if (filters.ValueKind != JsonValueKind.Object)
            return null;

        if (!filters.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed)
            ? parsed
            : null;
    }

    private static string? GetString(JsonElement filters, string property)
    {
        if (filters.ValueKind != JsonValueKind.Object)
            return null;

        if (!filters.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static Guid? GetGuid(JsonElement filters, string property)
    {
        var value = GetString(filters, property);
        return Guid.TryParse(value, out var guid) ? guid : null;
    }

    private static DateTime? GetDateTime(JsonElement filters, string property)
    {
        var value = GetString(filters, property);
        if (string.IsNullOrWhiteSpace(value))
            return null;

        // Cultura invariante + UTC: DateTime com Kind=Unspecified estoura no
        // Npgsql ao comparar com colunas timestamptz, e a cultura do servidor
        // mudava a interpretacao de datas ambiguas.
        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var dateTime)
            ? dateTime
            : null;
    }

    private static bool GetSortDescending(JsonElement filters, bool defaultValue)
    {
        var direction = GetString(filters, "orderDirection");
        if (string.IsNullOrWhiteSpace(direction))
            return defaultValue;

        return direction.Equals("desc", StringComparison.OrdinalIgnoreCase);
    }

    private static TEnum GetEnum<TEnum>(JsonElement filters, string property, TEnum defaultValue) where TEnum : struct, Enum
    {
        var value = GetString(filters, property);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        return Enum.TryParse<TEnum>(value, ignoreCase: true, out var result) ? result : defaultValue;
    }

    private async Task<Dictionary<Guid, string>> GetAutomaticLabelsByAgentAsync(IEnumerable<Guid> agentIds, CancellationToken cancellationToken)
    {
        var uniqueAgentIds = agentIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (uniqueAgentIds.Count == 0)
            return new Dictionary<Guid, string>();

        var labels = new List<Discovery.Core.Entities.AgentLabel>();
        foreach (var chunk in uniqueAgentIds.Chunk(1000))
        {
            var chunkLabels = await _db.AgentLabels
                .AsNoTracking()
                .Where(item => chunk.Contains(item.AgentId) && item.SourceType == AgentLabelSourceType.Automatic)
                .ToListAsync(cancellationToken);
            labels.AddRange(chunkLabels);
        }

        return labels
            .GroupBy(item => item.AgentId)
            .ToDictionary(
                group => group.Key,
                group => string.Join(", ", group
                    .Select(item => item.Label)
                    .Where(label => !string.IsNullOrWhiteSpace(label))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(label => label, StringComparer.OrdinalIgnoreCase)));
    }
}
