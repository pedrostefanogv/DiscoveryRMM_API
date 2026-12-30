using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Discovery.Core.Cqrs.Reports.Queries;
using Discovery.Core.Helpers;
using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Intenção estruturada de filtro por entidade (nome de cliente, site, agente ou técnico)
/// retornada pela IA para resolução local segura no PostgreSQL dentro do escopo do operador.
/// </summary>
public sealed record AiEntityFilterIntent(
    string EntityType,
    string SearchTerm,
    string TargetFilterKey);

/// <summary>
/// Proposta de widget validada e sanitizada produzida pelo Assistente de IA.
/// </summary>
public sealed record AiValidatedWidget(
    string Id,
    string Type,
    string Title,
    string? Field,
    string? GroupField,
    string? ValueField,
    string? Aggregate,
    string? BucketBy,
    string? Format,
    int ColSpan,
    IReadOnlyDictionary<string, object?>? Filters = null,
    int? DatasetType = null,
    string? Unit = null,
    string? ColorMode = null,
    IReadOnlyDictionary<string, object?>? Thresholds = null);

/// <summary>
/// Resultado da validação determinística de um plano retornado pelo LLM.
/// </summary>
public sealed record ReportExplorerAiPlanValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    string? Explanation,
    JsonElement? SanitizedLayout,
    JsonElement? SanitizedQueryDefinition,
    IReadOnlyList<AiValidatedWidget> Widgets,
    IReadOnlyList<AiEntityFilterIntent> EntityFilterIntents,
    IReadOnlyList<string>? ChangeSummary = null);

/// <summary>
/// Validador determinístico e sanitizador de planos JSON gerados pelo Assistente de IA
/// do Report Explorer. Garante:
/// - Parse JSON estrito &lt;= 32 KB (objeto raiz)
/// - Bloqueio de logoUrl / style.logoUrl / coverPage.logoUrl / watermark.imageUrl (anti-SSRF/exfil)
/// - Strip de clientId / siteId / allRows em todos os níveis de filtro
/// - Amostra estrita limit &lt;= 100
/// - Máx. 3 fontes / 2 joins no modo interativo
/// - Allowlist de datasets conforme escopo do operador
/// - Validação estrutural e semântica via ReportLayoutValidator + ReportLayoutFieldResolver
/// - Sanitização contra HTML/XSS em todos os textos
/// </summary>
public sealed partial class ReportExplorerAiPlanValidator
{
    public const int MaxPlanBytes = 32 * 1024; // 32 KB
    public const int MaxInteractiveSampleLimit = 100;
    public const int MaxInteractiveDataSources = 3;
    public const int MaxWidgets = 12;

    private static readonly HashSet<string> ForbiddenFilterKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "clientId",
        "client_id",
        "siteId",
        "site_id",
        "allRows",
        "all_rows"
    };

    private static readonly HashSet<string> AllowedWidgetTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "kpi", "bar", "horizontalbar", "line", "area", "pie", "doughnut", "donut", "table", "stackedbar",
        "gauge", "bargauge", "timeseries", "statusmatrix"
    };

    private static readonly HashSet<string> AllowedAggregates = new(StringComparer.OrdinalIgnoreCase)
    {
        "count", "countDistinct", "sum", "avg", "min", "max", "compliancePercent"
    };

    private static readonly HashSet<string> AllowedBucketBy = new(StringComparer.OrdinalIgnoreCase)
    {
        "hour", "day", "week", "month"
    };

    private static readonly HashSet<string> AllowedEntityTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "client", "site", "agent", "technician"
    };

    private static readonly JsonDocumentOptions StrictDocOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16
    };

    private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"<\s*(script|style|iframe|object|embed|svg|math)[^>]*>[\s\S]*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled, 200)]
    private static partial Regex DangerousBlockTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled, 200)]
    private static partial Regex AnyHtmlTagRegex();

    [GeneratedRegex(@"(?:javascript|vbscript|data)\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled, 200)]
    private static partial Regex DangerousSchemeRegex();

    [GeneratedRegex(@"\bon[a-z]+\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled, 200)]
    private static partial Regex InlineEventHandlerRegex();

    public ReportExplorerAiPlanValidationResult ValidateAndSanitize(
        string? rawJson,
        IReadOnlyList<ReportDatasetCatalogItemDto> allowedCatalog)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(rawJson))
            return Invalid(["Resposta da IA vazia."], warnings);

        var cleanedJson = UnwrapJsonFence(rawJson.Trim());
        var byteCount = Encoding.UTF8.GetByteCount(cleanedJson);
        if (byteCount > MaxPlanBytes)
            return Invalid([$"Plano JSON excede o limite máximo de {MaxPlanBytes} bytes (atual: {byteCount})."], warnings);

        JsonNode? rootNode;
        try
        {
            using var _ = JsonDocument.Parse(cleanedJson, StrictDocOptions);
            rootNode = JsonNode.Parse(cleanedJson);
        }
        catch (JsonException ex)
        {
            return Invalid([$"JSON inválido retornado pela IA: {ex.Message}"], warnings);
        }

        if (rootNode is not JsonObject rootObj)
            return Invalid(["O plano JSON da IA deve ser um objeto JSON."], warnings);

        var allowedDatasetTypes = allowedCatalog
            .Select(c => c.DatasetType)
            .ToHashSet();

        // 1. Explicação sanitizada
        var explanation = SanitizeText(GetString(rootObj, "explanation"), 1000);

        // 2. Extrai/valida queryDefinition
        var queryObj = rootObj["queryDefinition"] as JsonObject ?? new JsonObject();
        StripForbiddenKeys(queryObj, "queryDefinition", warnings);

        // Se datasetType veio na raiz mas não em queryDefinition, propaga
        var rootDatasetType = GetInt(rootObj, "datasetType");
        if (GetInt(queryObj, "datasetType") is null && rootDatasetType.HasValue)
            queryObj["datasetType"] = rootDatasetType.Value;

        // Enforce limit <= 100
        var requestedLimit = GetInt(queryObj, "limit");
        if (requestedLimit is null || requestedLimit <= 0)
        {
            queryObj["limit"] = MaxInteractiveSampleLimit;
        }
        else if (requestedLimit > MaxInteractiveSampleLimit)
        {
            warnings.Add($"limit ajustado de {requestedLimit} para {MaxInteractiveSampleLimit}.");
            queryObj["limit"] = MaxInteractiveSampleLimit;
        }

        // Remove allRows também da raiz se o LLM tiver colocado lá
        if (rootObj.ContainsKey("allRows"))
        {
            rootObj.Remove("allRows");
            warnings.Add("Campo 'allRows' removido por política de amostragem interativa.");
        }

        // 3. Extrai/valida layout
        var layoutObj = rootObj["layout"] as JsonObject;
        if (layoutObj is null)
        {
            // Permite que a IA devolva o layout diretamente na raiz se não aninhar em "layout"
            if (rootObj.ContainsKey("columns") || rootObj.ContainsKey("charts") || rootObj.ContainsKey("dataSources") || rootObj.ContainsKey("summaries"))
            {
                layoutObj = BuildLayoutFromRoot(rootObj);
            }
            else
            {
                layoutObj = new JsonObject();
            }
        }

        // 4. Bloqueio estrito anti-SSRF/exfil de logoUrl / style.logoUrl / coverPage.logoUrl / watermark.imageUrl
        CheckForbiddenImageFields(rootObj, "plan", errors);
        if (!ReferenceEquals(layoutObj, rootObj))
            CheckForbiddenImageFields(layoutObj, "layout", errors);

        // 5. Strip de clientId / siteId / allRows dentro de layout e queryDefinition.dataSources
        StripForbiddenKeys(layoutObj, "layout", warnings);

        // 6. Sanitiza strings do layout
        SanitizeLayoutTexts(layoutObj);
        if (GetString(layoutObj, "title") is null)
        {
            var fallbackTitle = SanitizeText(GetString(rootObj, "title"), 200);
            if (!string.IsNullOrWhiteSpace(fallbackTitle))
                layoutObj["title"] = fallbackTitle;
        }

        // 7. Garante orientação válida (default landscape para Explorer BI)
        if (string.IsNullOrWhiteSpace(GetString(layoutObj, "orientation")))
            layoutObj["orientation"] = "landscape";

        // 8. Sincroniza dataSources entre queryDefinition e layout
        EnsureDataSourcesAllowlist(queryObj, layoutObj, allowedDatasetTypes, errors);

        // 9. Validação estrutural e semântica reutilizando ReportLayoutValidator + ReportLayoutFieldResolver
        if (layoutObj.Count > 0)
        {
            var layoutJson = layoutObj.ToJsonString(WriteOptions);
            var structErrors = ReportLayoutValidator.ValidateJson(layoutJson);
            foreach (var err in structErrors)
                errors.Add($"layout: {err}");

            if (structErrors.Count == 0)
            {
                var parsedLayout = ReportLayoutDefinitionParser.ParseOrDefault(layoutJson);
                var fieldErrors = ReportLayoutFieldResolver.Resolve(parsedLayout, allowedCatalog);
                foreach (var err in fieldErrors)
                    errors.Add($"field: {err}");
            }
        }

        // 10. Valida e sanitiza widgets
        var widgets = ParseAndSanitizeWidgets(rootObj["widgets"] as JsonArray, allowedCatalog, warnings);

        // 11. Valida e sanitiza entityFilterIntents
        var intents = ParseEntityFilterIntents(rootObj["entityFilterIntents"] as JsonArray, warnings);

        // 12. Se não houver datasetType válido em queryDefinition nem dataSources, sinaliza erro
        var qDatasetType = GetInt(queryObj, "datasetType");
        var qSources = queryObj["dataSources"] as JsonArray;
        if (!qDatasetType.HasValue && (qSources is null || qSources.Count == 0))
        {
            errors.Add("É obrigatório informar ao menos um datasetType válido em queryDefinition ou dataSources.");
        }
        else if (qDatasetType.HasValue && !allowedDatasetTypes.Contains(qDatasetType.Value))
        {
            errors.Add($"Dataset {qDatasetType.Value} não é permitido no escopo atual ou não existe no catálogo.");
        }

        if (errors.Count > 0)
            return Invalid(errors, warnings);

        var sanitizedLayoutElement = JsonSerializer.SerializeToElement(layoutObj, WriteOptions);
        var sanitizedQueryElement = JsonSerializer.SerializeToElement(queryObj, WriteOptions);

        // Extrai e sanitiza changeSummary (máx. 8 itens curtos em texto plano)
        var changeSummary = new List<string>();
        if (rootObj["changeSummary"] is JsonArray changeArr)
        {
            foreach (var item in changeArr.Take(8))
            {
                var cleaned = SanitizeText(item?.GetValue<string>(), 160);
                if (!string.IsNullOrWhiteSpace(cleaned))
                    changeSummary.Add(cleaned);
            }
        }

        return new ReportExplorerAiPlanValidationResult(
            IsValid: true,
            Errors: [],
            Warnings: warnings,
            Explanation: explanation,
            SanitizedLayout: sanitizedLayoutElement,
            SanitizedQueryDefinition: sanitizedQueryElement,
            Widgets: widgets,
            EntityFilterIntents: intents,
            ChangeSummary: changeSummary);
    }

    private static ReportExplorerAiPlanValidationResult Invalid(IReadOnlyList<string> errors, IReadOnlyList<string> warnings)
        => new(false, errors, warnings, null, null, null, [], []);

    private static string UnwrapJsonFence(string input)
    {
        if (!input.StartsWith("```", StringComparison.Ordinal))
            return input;

        var firstNewLine = input.IndexOf('\n');
        if (firstNewLine < 0)
            return input;

        var body = input[(firstNewLine + 1)..];
        var lastFence = body.LastIndexOf("```", StringComparison.Ordinal);
        return lastFence >= 0 ? body[..lastFence].Trim() : body.Trim();
    }

    private static JsonObject BuildLayoutFromRoot(JsonObject rootObj)
    {
        var layout = new JsonObject();
        string[] layoutKeys =
        [
            "title", "subtitle", "orientation", "groupBy", "groupTitleTemplate", "groupTitlePrefix",
            "columns", "sections", "summaries", "groupSummaries", "dataSources", "charts",
            "computedFields", "groupLevels", "style", "watermark", "coverPage", "logoUrl"
        ];

        foreach (var key in layoutKeys)
        {
            if (rootObj.TryGetPropertyValue(key, out var val) && val is not null)
                layout[key] = val.DeepClone();
        }
        return layout;
    }

    private static void CheckForbiddenImageFields(JsonObject obj, string prefix, List<string> errors)
    {
        if (HasNonEmptyValue(obj, "logoUrl"))
            errors.Add($"{prefix}.logoUrl não é permitido em planos gerados por IA.");

        if (obj["style"] is JsonObject styleObj && HasNonEmptyValue(styleObj, "logoUrl"))
            errors.Add($"{prefix}.style.logoUrl não é permitido em planos gerados por IA.");

        if (obj["coverPage"] is JsonObject coverObj && HasNonEmptyValue(coverObj, "logoUrl"))
            errors.Add($"{prefix}.coverPage.logoUrl não é permitido em planos gerados por IA.");

        if (obj["watermark"] is JsonObject wmObj)
        {
            if (HasNonEmptyValue(wmObj, "imageUrl"))
                errors.Add($"{prefix}.watermark.imageUrl não é permitido em planos gerados por IA.");
            if (HasNonEmptyValue(wmObj, "url"))
                errors.Add($"{prefix}.watermark.url não é permitido em planos gerados por IA.");
        }
    }

    private static void StripForbiddenKeys(JsonObject obj, string path, List<string> warnings)
    {
        foreach (var key in obj.Select(kv => kv.Key).ToList())
        {
            if (ForbiddenFilterKeys.Contains(key))
            {
                obj.Remove(key);
                warnings.Add($"Campo '{path}.{key}' removido automaticamente por segurança de escopo/amostragem.");
            }
        }

        if (obj["filters"] is JsonObject filtersObj)
        {
            StripForbiddenKeys(filtersObj, $"{path}.filters", warnings);
        }

        if (obj["dataSources"] is JsonArray sources)
        {
            for (var i = 0; i < sources.Count; i++)
            {
                if (sources[i] is JsonObject srcObj)
                {
                    StripForbiddenKeys(srcObj, $"{path}.dataSources[{i}]", warnings);
                }
            }
        }
    }

    private static void EnsureDataSourcesAllowlist(
        JsonObject queryObj,
        JsonObject layoutObj,
        HashSet<int> allowedDatasetTypes,
        List<string> errors)
    {
        var querySources = queryObj["dataSources"] as JsonArray;
        var layoutSources = layoutObj["dataSources"] as JsonArray;

        var activeSources = querySources ?? layoutSources;
        if (activeSources is not null)
        {
            if (activeSources.Count > MaxInteractiveDataSources)
            {
                errors.Add($"Modo interativo suporta no máximo {MaxInteractiveDataSources} fontes de dados (2 joins).");
            }

            for (var i = 0; i < activeSources.Count; i++)
            {
                if (activeSources[i] is not JsonObject src)
                    continue;

                var dsType = GetInt(src, "datasetType");
                if (dsType.HasValue && !allowedDatasetTypes.Contains(dsType.Value))
                {
                    errors.Add($"dataSources[{i}].datasetType ({dsType.Value}) não é permitido no escopo atual ou não existe no catálogo.");
                }
            }

            // Sincroniza se um deles estava ausente
            if (querySources is null && layoutSources is not null)
                queryObj["dataSources"] = layoutSources.DeepClone();
            else if (layoutSources is null && querySources is not null)
                layoutObj["dataSources"] = querySources.DeepClone();

            // Se datasetType principal não está preenchido, copia da base ou primeira fonte
            if (GetInt(queryObj, "datasetType") is null && activeSources.Count > 0)
            {
                var baseSrc = activeSources
                    .OfType<JsonObject>()
                    .FirstOrDefault(s => s["base"]?.GetValue<bool>() == true)
                    ?? activeSources.OfType<JsonObject>().FirstOrDefault();

                var baseType = baseSrc is not null ? GetInt(baseSrc, "datasetType") : null;
                if (baseType.HasValue)
                    queryObj["datasetType"] = baseType.Value;
            }
        }
    }

    private static void SanitizeLayoutTexts(JsonObject layoutObj)
    {
        SanitizeStringProp(layoutObj, "title", 200);
        SanitizeStringProp(layoutObj, "subtitle", 500);
        SanitizeStringProp(layoutObj, "groupTitleTemplate", 200);
        SanitizeStringProp(layoutObj, "groupTitlePrefix", 200);

        SanitizeObjectArrayStrings(layoutObj["columns"] as JsonArray, "header", "label");
        SanitizeObjectArrayStrings(layoutObj["groupDetails"] as JsonArray, "header", "label");
        SanitizeObjectArrayStrings(layoutObj["summaries"] as JsonArray, "label");
        SanitizeObjectArrayStrings(layoutObj["groupSummaries"] as JsonArray, "label");
        SanitizeObjectArrayStrings(layoutObj["charts"] as JsonArray, "title");

        if (layoutObj["sections"] is JsonArray sections)
        {
            foreach (var sec in sections.OfType<JsonObject>())
            {
                SanitizeStringProp(sec, "title", 200);
                SanitizeObjectArrayStrings(sec["columns"] as JsonArray, "header", "label");
            }
        }
    }

    private static IReadOnlyList<AiValidatedWidget> ParseAndSanitizeWidgets(
        JsonArray? rawWidgets,
        IReadOnlyList<ReportDatasetCatalogItemDto> allowedCatalog,
        List<string> warnings)
    {
        if (rawWidgets is null || rawWidgets.Count == 0)
            return [];

        var result = new List<AiValidatedWidget>();
        var count = Math.Min(rawWidgets.Count, MaxWidgets);
        if (rawWidgets.Count > MaxWidgets)
            warnings.Add($"Lista de widgets truncada para {MaxWidgets} itens.");

        for (var i = 0; i < count; i++)
        {
            if (rawWidgets[i] is not JsonObject w)
                continue;

            var type = GetString(w, "type")?.Trim().ToLowerInvariant() ?? "kpi";
            if (!AllowedWidgetTypes.Contains(type))
            {
                warnings.Add($"Widget[{i}] tipo '{type}' não suportado; ignorado.");
                continue;
            }

            var id = SanitizeIdentifier(GetString(w, "id"), $"w-{i + 1}");
            var title = SanitizeText(GetString(w, "title"), 120) ?? $"Widget {i + 1}";
            var field = SanitizeFieldRef(GetString(w, "field"));
            var groupField = SanitizeFieldRef(GetString(w, "groupField"));
            var valueField = SanitizeFieldRef(GetString(w, "valueField"));
            var aggregate = GetString(w, "aggregate");
            if (!string.IsNullOrWhiteSpace(aggregate) && !AllowedAggregates.Contains(aggregate))
                aggregate = "count";

            var bucketBy = GetString(w, "bucketBy")?.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(bucketBy) && !AllowedBucketBy.Contains(bucketBy))
                bucketBy = null;

            var format = SanitizeText(GetString(w, "format"), 30);
            var colSpan = Math.Clamp(GetInt(w, "colSpan") ?? (type == "kpi" ? 4 : type == "table" ? 12 : 6), 2, 12);

            int? widgetDatasetType = null;
            var rawWidgetDs = GetInt(w, "datasetType");
            if (rawWidgetDs.HasValue && allowedCatalog.Any(c => c.DatasetType == rawWidgetDs.Value))
            {
                widgetDatasetType = rawWidgetDs.Value;
            }
            else
            {
                var rawWidgetDsKey = GetString(w, "datasetType")?.Trim();
                if (!string.IsNullOrWhiteSpace(rawWidgetDsKey))
                {
                    var matched = allowedCatalog.FirstOrDefault(c =>
                        string.Equals(c.Key, rawWidgetDsKey, StringComparison.OrdinalIgnoreCase));
                    if (matched is not null)
                        widgetDatasetType = matched.DatasetType;
                }
            }

            var unit = SanitizeText(GetString(w, "unit"), 16);
            var colorModeRaw = GetString(w, "colorMode")?.Trim().ToLowerInvariant();
            var colorMode = colorModeRaw is "background" or "value" ? colorModeRaw : null;

            Dictionary<string, object?>? thresholds = null;
            if (w["thresholds"] is JsonObject thObj)
            {
                var dirRaw = GetString(thObj, "direction")?.Trim().ToLowerInvariant();
                var direction = dirRaw is "desc" or "asc" ? dirRaw : "asc";
                double? warn = thObj["warn"] is JsonValue wv && wv.TryGetValue<double>(out var wd) ? wd : null;
                double? critical = thObj["critical"] is JsonValue cv && cv.TryGetValue<double>(out var cd) ? cd : null;
                if (warn.HasValue || critical.HasValue)
                {
                    thresholds = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["direction"] = direction,
                        ["warn"] = warn ?? critical ?? 1,
                        ["critical"] = critical ?? warn ?? 3
                    };
                }
            }

            Dictionary<string, object?>? widgetFilters = null;
            if (w["filters"] is JsonObject wfObj && wfObj.Count > 0)
            {
                var sanitizedFilters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in wfObj)
                {
                    if (sanitizedFilters.Count >= 8) break;
                    var key = SanitizeFieldRef(kv.Key);
                    if (string.IsNullOrWhiteSpace(key) ||
                        ForbiddenFilterKeys.Contains(key) ||
                        string.Equals(key, "limit", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (kv.Value is JsonValue jv)
                    {
                        if (jv.TryGetValue<string>(out var s))
                        {
                            var clean = SanitizeText(s, 120);
                            if (!string.IsNullOrWhiteSpace(clean))
                                sanitizedFilters[key] = clean;
                        }
                        else if (jv.TryGetValue<bool>(out var b))
                            sanitizedFilters[key] = b;
                        else if (jv.TryGetValue<long>(out var l))
                            sanitizedFilters[key] = l;
                        else if (jv.TryGetValue<double>(out var d))
                            sanitizedFilters[key] = d;
                    }
                }
                if (sanitizedFilters.Count > 0)
                    widgetFilters = sanitizedFilters;
            }

            result.Add(new AiValidatedWidget(
                Id: id,
                Type: type,
                Title: title,
                Field: field,
                GroupField: groupField,
                ValueField: valueField,
                Aggregate: aggregate,
                BucketBy: bucketBy,
                Format: format,
                ColSpan: colSpan,
                Filters: widgetFilters,
                DatasetType: widgetDatasetType,
                Unit: unit,
                ColorMode: colorMode,
                Thresholds: thresholds));
        }

        return result;
    }

    private static IReadOnlyList<AiEntityFilterIntent> ParseEntityFilterIntents(
        JsonArray? rawIntents,
        List<string> warnings)
    {
        if (rawIntents is null || rawIntents.Count == 0)
            return [];

        var intents = new List<AiEntityFilterIntent>();
        var max = Math.Min(rawIntents.Count, 8);

        for (var i = 0; i < max; i++)
        {
            if (rawIntents[i] is not JsonObject item)
                continue;

            var entityType = GetString(item, "entityType")?.Trim().ToLowerInvariant();
            var searchTerm = SanitizeText(GetString(item, "searchTerm"), 120);
            var targetKey = SanitizeIdentifier(GetString(item, "targetFilterKey"), string.Empty);

            if (string.IsNullOrWhiteSpace(entityType) || !AllowedEntityTypes.Contains(entityType))
            {
                warnings.Add($"entityFilterIntents[{i}] com entityType inválido ignorado.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(searchTerm) || searchTerm.Length < 2)
                continue;

            if (string.IsNullOrWhiteSpace(targetKey))
            {
                targetKey = entityType switch
                {
                    "client" => "clientId",
                    "site" => "siteId",
                    "agent" => "agentId",
                    "technician" => "assignedToUserId",
                    _ => entityType + "Id"
                };
            }

            intents.Add(new AiEntityFilterIntent(entityType, searchTerm, targetKey));
        }

        return intents;
    }

    public static string? SanitizeText(string? input, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var decoded = WebUtility.HtmlDecode(input);
        var cleaned = DangerousBlockTagRegex().Replace(decoded, string.Empty);
        cleaned = AnyHtmlTagRegex().Replace(cleaned, string.Empty);
        cleaned = DangerousSchemeRegex().Replace(cleaned, string.Empty);
        cleaned = InlineEventHandlerRegex().Replace(cleaned, string.Empty);
        cleaned = cleaned.Trim();

        if (cleaned.Length > maxLength)
            cleaned = cleaned[..maxLength].TrimEnd();

        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static string SanitizeIdentifier(string? input, string fallback)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;

        var chars = input.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length > 0 ? new string(chars) : fallback;
    }

    private static string? SanitizeFieldRef(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var chars = input.Trim().Where(c => char.IsLetterOrDigit(c) || c is '.' or '_').ToArray();
        return chars.Length > 0 ? new string(chars) : null;
    }

    private static void SanitizeStringProp(JsonObject obj, string key, int maxLen)
    {
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue<string>(out var str))
        {
            var sanitized = SanitizeText(str, maxLen);
            if (sanitized is null)
                obj.Remove(key);
            else
                obj[key] = sanitized;
        }
    }

    private static void SanitizeObjectArrayStrings(JsonArray? arr, params string[] keys)
    {
        if (arr is null) return;
        foreach (var item in arr.OfType<JsonObject>())
        {
            foreach (var key in keys)
                SanitizeStringProp(item, key, 200);
        }
    }

    private static bool HasNonEmptyValue(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
            return false;

        if (node is JsonValue val && val.TryGetValue<string>(out var str))
            return !string.IsNullOrWhiteSpace(str);

        return true;
    }

    private static string? GetString(JsonObject obj, string key)
    {
        foreach (var kv in obj)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)
                && kv.Value is JsonValue val
                && val.TryGetValue<string>(out var str))
            {
                return str;
            }
        }
        return null;
    }

    private static int? GetInt(JsonObject obj, string key)
    {
        foreach (var kv in obj)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value is JsonValue val)
            {
                if (val.TryGetValue<int>(out var i)) return i;
                if (val.TryGetValue<double>(out var d) && Math.Abs(d % 1) < double.Epsilon) return (int)d;
                if (val.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
            }
        }
        return null;
    }
}
