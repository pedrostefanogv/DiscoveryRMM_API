using System.Globalization;
using Discovery.Core.DTOs;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Agregacao SQL server-side para o Explorer de Relatorios (/reports/explorer).
/// Executa COUNT, COUNT DISTINCT, SUM, AVG, MIN, MAX, GROUP BY e buckets temporais
/// (hour|day|week|month) diretamente via EF Core AsNoTracking() sem trazer todas as linhas.
/// </summary>
public sealed class ReportExplorerAggregationService(DiscoveryDbContext db) : IReportExplorerAggregationService
{
    private const int DefaultBucketLimit = 20;
    private const int MaxBucketLimit = 50;

    private static readonly HashSet<string> PercentageFieldsInTechnicianMetrics = new(StringComparer.OrdinalIgnoreCase)
    {
        "slaBreachRate",
        "reopenRate",
        "csatAverage",
        "difficultyAverage",
        "avgFirstResponseMinutes",
        "avgResolutionMinutes",
        "p90ResolutionMinutes"
    };

    private static readonly HashSet<ReportDatasetType> SqlSupportedDatasets =
    [
        ReportDatasetType.Agents,
        ReportDatasetType.AgentHardware,
        ReportDatasetType.Tickets,
        ReportDatasetType.TicketWorklogs,
        ReportDatasetType.TicketCsat,
        ReportDatasetType.PatchCompliance,
        ReportDatasetType.WindowsUpdates,
        ReportDatasetType.SensorRollups,
        ReportDatasetType.AgentSensors,
        ReportDatasetType.RemoteSessions,
        ReportDatasetType.AutomationExecutions,
        ReportDatasetType.AgentMonitoringEvents,
        ReportDatasetType.AutoTicketExecutions,
        ReportDatasetType.AiCostUsage,
        ReportDatasetType.TechnicianMetrics
    ];

    public static bool SupportsSqlAggregation(ReportDatasetType datasetType)
        => SqlSupportedDatasets.Contains(datasetType);

    private static readonly HashSet<string> SupportedSqlFilterKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "state", "isOpen", "unassigned", "priority", "severity", "slaBreached",
        "pendingReboot", "maintenanceEnabled", "isPending", "isInstalled", "requiresReboot",
        "isBillable", "category", "osName", "operatingSystem", "workflowStateName", "source",
        "sourceType", "decision", "alertCode", "channel", "classification", "approvalState",
        "dedupHit", "kind", "modelVersion", "role", "clientName", "siteName", "agentHostname",
        "hostname", "departmentName", "assignedToUserName", "userName"
    };

    private static readonly HashSet<string> TimeSeriesWidgetTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "timeseries", "line", "area"
    };

    /// <summary>
    /// Indica se toda a consulta pode ser respondida exclusivamente via agregação SQL
    /// (sem precisar carregar a amostra de 100 linhas para tabela/fallback).
    /// </summary>
    public static bool CanRunPureSql(ReportExploreRequest request)
    {
        if (request.Widgets is null || request.Widgets.Count == 0)
            return false;

        if (HasUnhandledFilters(request.Filters))
            return false;

        var isMultiSource = request.DataSources is { Count: > 1 };
        foreach (var w in request.Widgets)
        {
            if (string.Equals(w.Type, "table", StringComparison.OrdinalIgnoreCase))
                return false;

            if (HasUnhandledFilters(w.Filters))
                return false;

            var target = w.DatasetType ?? request.DatasetType;
            if ((isMultiSource && !w.DatasetType.HasValue) || !SqlSupportedDatasets.Contains(target))
                return false;
        }

        return true;
    }

    public static bool HasUnhandledFilters(Dictionary<string, object?>? filters)
    {
        if (filters is null || filters.Count == 0)
            return false;

        foreach (var (key, value) in filters)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null || string.IsNullOrWhiteSpace(value.ToString()))
                continue;
            if (StandardScopeOrMetaKeys.Contains(key) || SupportedSqlFilterKeys.Contains(key))
                continue;
            return true;
        }

        return false;
    }

    public async Task<Dictionary<string, ReportExploreAggregationResult>> AggregateAsync(
        ReportExploreRequest request,
        ReportScopeResolution scope,
        DateTime? effectiveFrom,
        DateTime? effectiveTo,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> sampleRows,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, ReportExploreAggregationResult>(StringComparer.OrdinalIgnoreCase);
        var widgets = request.Widgets;
        if (widgets is null || widgets.Count == 0)
            return results;

        var isMultiSource = request.DataSources is { Count: > 1 };

        foreach (var widget in widgets)
        {
            var widgetId = string.IsNullOrWhiteSpace(widget.Id)
                ? $"widget_{results.Count + 1}"
                : widget.Id.Trim();

            if (string.Equals(widget.Type, "table", StringComparison.OrdinalIgnoreCase))
            {
                results[widgetId] = new ReportExploreAggregationResult
                {
                    WidgetId = widgetId,
                    Title = string.IsNullOrWhiteSpace(widget.Title) ? null : widget.Title.Trim(),
                    Type = "table",
                    AggregationMode = "sample",
                    Count = sampleRows.Count
                };
                continue;
            }

            var targetDataset = widget.DatasetType ?? request.DatasetType;

            if ((isMultiSource && !widget.DatasetType.HasValue) || !SqlSupportedDatasets.Contains(targetDataset))
            {
                var fallback = AggregateOverSample(widget, widgetId, targetDataset, sampleRows);
                if (isMultiSource)
                    fallback.Warnings.Add("Consulta multi-source sem datasetType explícito no widget: agregação executada sobre a amostra (aggregationMode = 'sample').");
                else
                    fallback.Warnings.Add($"Dataset '{targetDataset}' sem agregacao SQL dedicada; exibindo calculo sobre a amostra.");
                results[widgetId] = fallback;
                continue;
            }

            var sqlResult = await AggregateSingleDatasetSqlAsync(
                targetDataset, widget, widgetId, scope, effectiveFrom, effectiveTo, request.Filters, sampleRows, cancellationToken);
            results[widgetId] = sqlResult;
        }

        return results;
    }

    private async Task<ReportExploreAggregationResult> AggregateSingleDatasetSqlAsync(
        ReportDatasetType datasetType,
        ReportExploreWidgetSpec widget,
        string widgetId,
        ReportScopeResolution scope,
        DateTime? from,
        DateTime? to,
        Dictionary<string, object?>? filters,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> sampleRows,
        CancellationToken ct)
    {
        var agg = NormalizeAgg(widget.Aggregation);
        var groupBy = widget.GroupBy?.Trim();
        var metric = widget.MetricField?.Trim();
        var dateBucket = widget.DateBucket?.Trim().ToLowerInvariant();
        var limit = Math.Clamp(widget.Limit ?? DefaultBucketLimit, 1, MaxBucketLimit);
        var sortDesc = widget.SortDesc ?? true;
        var warnings = new List<string>();

        if (datasetType == ReportDatasetType.P2pTelemetry && !string.IsNullOrWhiteSpace(metric) &&
            metric.EndsWith("Cumulative", StringComparison.OrdinalIgnoreCase) &&
            agg is "sum")
        {
            warnings.Add($"Atencao: '{metric}' e um contador cumulativo; prefira MAX ou colunas incrementais em p2pTelemetry.");
        }

        if (datasetType == ReportDatasetType.TechnicianMetrics && !string.IsNullOrWhiteSpace(metric) &&
            PercentageFieldsInTechnicianMetrics.Contains(metric) &&
            agg is "avg" or "sum")
        {
            warnings.Add($"Média/soma simples sobre '{metric}' em technicianMetrics não é ponderada; use o valor individual por técnico/janela.");
            return new ReportExploreAggregationResult
            {
                WidgetId = widgetId,
                Title = string.IsNullOrWhiteSpace(widget.Title) ? null : widget.Title.Trim(),
                Type = widget.Type,
                AggregationMode = "sql",
                ScalarValue = null,
                Warnings = warnings
            };
        }

        var mergedFilters = MergeWidgetFilters(filters, widget.Filters);

        // Apenas cai para a amostra quando houver algum filtro customizado não suportado diretamente em SQL.
        // Filtros comuns (status, priority, severity, slaBreached, pendingReboot, isPending, isInstalled,
        // isBillable, category, osName, isOpen, unassigned, etc.) são aplicados em SQL sobre a tabela inteira!
        if (HasUnhandledFilters(mergedFilters))
        {
            var filteredSample = FilterSampleRows(sampleRows, widget.Filters);
            var sampleResult = AggregateOverSample(widget, widgetId, datasetType, filteredSample);
            if (warnings.Count > 0)
                sampleResult.Warnings.AddRange(warnings);
            return sampleResult;
        }

        var rows = await ProjectForAggregationAsync(datasetType, scope, from, to, mergedFilters, groupBy, metric, ct);

        if (datasetType == ReportDatasetType.TicketCsat)
        {
            warnings.Add("CSAT ignora avaliacoes nulas (null != 0).");
        }

        var isScalar = string.Equals(widget.Type, "kpi", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(groupBy);
        if (isScalar)
        {
            var count = rows.Count;
            var distinct = rows.Select(r => r.MetricKey).Where(v => v is not null).Distinct().Count();
            var numericValues = rows
                .Select(r => r.NumericValue)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .ToList();

            double? sum = numericValues.Count > 0 ? numericValues.Sum() : null;
            double? avg = numericValues.Count > 0 ? numericValues.Average() : null;
            double? min = numericValues.Count > 0 ? numericValues.Min() : null;
            double? max = numericValues.Count > 0 ? numericValues.Max() : null;

            double? scalar = agg switch
            {
                "count_distinct" => distinct,
                "sum" => sum,
                "avg" => avg,
                "min" => min,
                "max" => max,
                _ => count
            };

            return new ReportExploreAggregationResult
            {
                WidgetId = widgetId,
                Title = string.IsNullOrWhiteSpace(widget.Title) ? null : widget.Title.Trim(),
                Type = widget.Type,
                AggregationMode = "sql",
                ScalarValue = scalar.HasValue ? Math.Round(scalar.Value, 2) : null,
                Count = count,
                DistinctCount = distinct,
                Sum = sum.HasValue ? Math.Round(sum.Value, 2) : null,
                Avg = avg.HasValue ? Math.Round(avg.Value, 2) : null,
                Min = min.HasValue ? Math.Round(min.Value, 2) : null,
                Max = max.HasValue ? Math.Round(max.Value, 2) : null,
                Warnings = warnings
            };
        }

        var grouped = rows
            .GroupBy(r => FormatGroupLabel(r.GroupKey, r.GroupDate, dateBucket))
            .Select(g =>
            {
                var nums = g.Select(x => x.NumericValue).Where(v => v.HasValue).Select(v => v!.Value).ToList();
                var value = agg switch
                {
                    "count_distinct" => (double)g.Select(x => x.MetricKey).Where(v => v is not null).Distinct().Count(),
                    "sum" => nums.Count > 0 ? nums.Sum() : 0d,
                    "avg" => nums.Count > 0 ? nums.Average() : 0d,
                    "min" => nums.Count > 0 ? nums.Min() : 0d,
                    "max" => nums.Count > 0 ? nums.Max() : 0d,
                    _ => (double)g.Count()
                };
                return new ReportExploreAggregationBucket(
                    Label: g.Key,
                    Value: Math.Round(value, 2),
                    Count: g.Count());
            });

        var isTemporal = !string.IsNullOrWhiteSpace(dateBucket);
        List<ReportExploreAggregationBucket> buckets;
        if (isTemporal)
        {
            var rawBuckets = grouped.ToList();
            if (TimeSeriesWidgetTypes.Contains(widget.Type))
                rawBuckets = FillTemporalGapBuckets(rawBuckets, from, to, dateBucket!, limit);
            buckets = rawBuckets.OrderBy(b => b.Label, StringComparer.Ordinal).TakeLast(limit).ToList();
        }
        else
        {
            buckets = sortDesc
                ? grouped.OrderByDescending(b => b.Value).ThenBy(b => b.Label, StringComparer.OrdinalIgnoreCase).Take(limit).ToList()
                : grouped.OrderBy(b => b.Value).ThenBy(b => b.Label, StringComparer.OrdinalIgnoreCase).Take(limit).ToList();
        }

        return new ReportExploreAggregationResult
        {
            WidgetId = widgetId,
            Title = string.IsNullOrWhiteSpace(widget.Title) ? null : widget.Title.Trim(),
            Type = widget.Type,
            AggregationMode = "sql",
            Count = rows.Count,
            Buckets = buckets,
            Warnings = warnings
        };
    }

    private sealed record AggRow(string? GroupKey, DateTime? GroupDate, double? NumericValue, string? MetricKey);

    private static Dictionary<string, object?>? MergeWidgetFilters(
        Dictionary<string, object?>? globalFilters,
        Dictionary<string, object?>? widgetFilters)
    {
        if (widgetFilters is null || widgetFilters.Count == 0)
            return globalFilters;

        var merged = globalFilters is null
            ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(globalFilters, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in widgetFilters)
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;
            // Nunca permite que filtro de widget sobrescreva escopo de segurança ou limite
            if (string.Equals(key, "clientId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "siteId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "allRows", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "limit", StringComparison.OrdinalIgnoreCase))
                continue;

            merged[key] = value;
        }

        return merged;
    }

    private static readonly HashSet<string> StandardScopeOrMetaKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "clientId", "siteId", "from", "to", "limit", "allRows", "orderBy", "descending", "__exploreMode", "__userScope"
    };

    private static string? GetFilterString(Dictionary<string, object?>? filters, params string[] keys)
    {
        if (filters is null || filters.Count == 0)
            return null;

        foreach (var k in keys)
        {
            if (filters.TryGetValue(k, out var val) && val is not null)
            {
                var s = val.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s))
                    return s;
            }
        }
        return null;
    }

    private static bool? GetFilterBool(Dictionary<string, object?>? filters, params string[] keys)
    {
        var raw = GetFilterString(filters, keys);
        if (raw is null) return null;
        if (bool.TryParse(raw, out var b)) return b;
        return raw.ToLowerInvariant() switch
        {
            "1" or "sim" or "yes" or "violado" => true,
            "0" or "nao" or "não" or "no" or "ok" => false,
            _ => null
        };
    }

    private static bool MatchesEqualsOrContains(string? actual, string expected)
    {
        if (string.IsNullOrWhiteSpace(actual))
            return false;
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
               || actual.Contains(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static List<ReportExploreAggregationBucket> FillTemporalGapBuckets(
        List<ReportExploreAggregationBucket> existing,
        DateTime? from,
        DateTime? to,
        string dateBucket,
        int limit)
    {
        if (!from.HasValue || !to.HasValue || to.Value < from.Value)
            return existing;

        const int maxGeneratedBuckets = 120;
        var map = existing.ToDictionary(b => b.Label, StringComparer.Ordinal);
        var filled = new List<ReportExploreAggregationBucket>();

        var cursor = DateTime.SpecifyKind(from.Value, DateTimeKind.Utc);
        var end = DateTime.SpecifyKind(to.Value, DateTimeKind.Utc);
        var count = 0;

        cursor = dateBucket switch
        {
            "hour" => new DateTime(cursor.Year, cursor.Month, cursor.Day, cursor.Hour, 0, 0, DateTimeKind.Utc),
            "month" => new DateTime(cursor.Year, cursor.Month, 1, 0, 0, 0, DateTimeKind.Utc),
            _ => new DateTime(cursor.Year, cursor.Month, cursor.Day, 0, 0, 0, DateTimeKind.Utc)
        };

        while (cursor <= end)
        {
            if (++count > maxGeneratedBuckets)
                return existing;

            var label = FormatGroupLabel(null, cursor, dateBucket);
            if (filled.Count == 0 || !string.Equals(filled[^1].Label, label, StringComparison.Ordinal))
            {
                filled.Add(map.TryGetValue(label, out var found)
                    ? found
                    : new ReportExploreAggregationBucket(label, 0d, 0));
            }

            cursor = dateBucket switch
            {
                "hour" => cursor.AddHours(1),
                "week" => cursor.AddDays(7),
                "month" => cursor.AddMonths(1),
                _ => cursor.AddDays(1)
            };
        }

        // Garante que qualquer bucket existente fora da grade exata não seja perdido
        var filledLabels = filled.Select(b => b.Label).ToHashSet(StringComparer.Ordinal);
        foreach (var b in existing)
        {
            if (!filledLabels.Contains(b.Label))
                filled.Add(b);
        }

        return filled.Count > 0 ? filled : existing;
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> FilterSampleRows(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        Dictionary<string, object?>? widgetFilters)
    {
        if (widgetFilters is null || widgetFilters.Count == 0 || rows.Count == 0)
            return rows;

        var active = widgetFilters
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key)
                && !StandardScopeOrMetaKeys.Contains(kv.Key)
                && kv.Value is not null
                && !string.IsNullOrWhiteSpace(kv.Value.ToString()))
            .ToList();

        if (active.Count == 0)
            return rows;

        return rows.Where(row =>
        {
            foreach (var (key, expected) in active)
            {
                var actual = GetRowValueCaseInsensitive(row, key);
                var expectedStr = expected?.ToString()?.Trim() ?? string.Empty;
                var actualStr = actual?.ToString()?.Trim() ?? string.Empty;
                if (!string.Equals(actualStr, expectedStr, StringComparison.OrdinalIgnoreCase)
                    && !actualStr.Contains(expectedStr, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }).ToList();
    }

    private static object? GetRowValueCaseInsensitive(IReadOnlyDictionary<string, object?> row, string key)
    {
        if (row.TryGetValue(key, out var direct))
            return direct;
        foreach (var kv in row)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)
                || kv.Key.EndsWith("." + key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }

    private async Task<List<AggRow>> ProjectForAggregationAsync(
        ReportDatasetType datasetType,
        ReportScopeResolution scope,
        DateTime? from,
        DateTime? to,
        Dictionary<string, object?>? filters,
        string? groupBy,
        string? metric,
        CancellationToken ct)
    {
        var gKey = (groupBy ?? string.Empty).Trim().ToLowerInvariant();
        var mKey = (metric ?? string.Empty).Trim().ToLowerInvariant();
        var allowedClients = scope.AllowedClientIds;
        var hasClientFilter = !scope.IsGlobal && scope.ClientId.HasValue;
        var effectiveClientId = scope.ClientId;
        var effectiveSiteId = scope.SiteId;

        return datasetType switch
        {
            ReportDatasetType.Agents => await ProjectAgentsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.AgentHardware => await ProjectAgentHardwareAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, filters, gKey, mKey, ct),
            ReportDatasetType.Tickets => await ProjectTicketsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.TicketWorklogs => await ProjectTicketWorklogsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.TicketCsat => await ProjectTicketCsatAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.PatchCompliance => await ProjectPatchComplianceAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, filters, gKey, mKey, ct),
            ReportDatasetType.WindowsUpdates => await ProjectWindowsUpdatesAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.SensorRollups => await ProjectSensorRollupsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.AgentSensors => await ProjectAgentSensorsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, filters, gKey, mKey, ct),
            ReportDatasetType.RemoteSessions => await ProjectRemoteSessionsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.AutomationExecutions => await ProjectAutomationExecutionsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.AgentMonitoringEvents => await ProjectMonitoringEventsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.AutoTicketExecutions => await ProjectAutoTicketExecutionsAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.AiCostUsage => await ProjectAiCostUsageAsync(scope, effectiveClientId, effectiveSiteId, allowedClients, from, to, filters, gKey, mKey, ct),
            ReportDatasetType.TechnicianMetrics => await ProjectTechnicianMetricsAsync(scope, effectiveClientId, from, to, filters, gKey, mKey, ct),
            _ => []
        };
    }

    private async Task<List<AggRow>> ProjectAgentsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from a in db.Agents.AsNoTracking()
                join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id
                where a.DeletedAt == null
                select new { a, s, c };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.Id == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.a.LastSeenAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.a.LastSeenAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.a.Id,
            ClientName = x.c.Name,
            SiteName = x.s.Name,
            AgentHostname = x.a.DisplayName ?? x.a.Hostname,
            Status = x.a.Status.ToString(),
            OsName = x.a.OperatingSystem,
            OsVersion = x.a.OsVersion,
            AgentVersion = x.a.AgentVersion,
            PendingReboot = x.a.PendingReboot,
            MaintenanceEnabled = x.a.MaintenanceEnabled,
            LastSeenAt = x.a.LastSeenAt,
            CreatedAt = x.a.CreatedAt
        }).ToListAsync(ct);

        var statusFilter = GetFilterString(filters, "status", "state");
        var osFilter = GetFilterString(filters, "osName", "operatingSystem");
        var pendingRebootFilter = GetFilterBool(filters, "pendingReboot");
        var maintFilter = GetFilterBool(filters, "maintenanceEnabled");
        var clientNameFilter = GetFilterString(filters, "clientName");
        var siteNameFilter = GetFilterString(filters, "siteName");
        var hostFilter = GetFilterString(filters, "agentHostname", "hostname");

        if (statusFilter is not null)
            items = items.Where(x => string.Equals(x.Status, statusFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (osFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.OsName, osFilter)).ToList();
        if (pendingRebootFilter.HasValue)
            items = items.Where(x => x.PendingReboot == pendingRebootFilter.Value).ToList();
        if (maintFilter.HasValue)
            items = items.Where(x => x.MaintenanceEnabled == maintFilter.Value).ToList();
        if (clientNameFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.ClientName, clientNameFilter)).ToList();
        if (siteNameFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.SiteName, siteNameFilter)).ToList();
        if (hostFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.AgentHostname, hostFilter)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName,
                "sitename" or "siteid" => x.SiteName,
                "hostname" or "displayname" or "agenthostname" or "agentid" => x.AgentHostname,
                "osname" or "operatingsystem" => x.OsName ?? "Desconhecido",
                "osversion" => string.IsNullOrWhiteSpace(x.OsVersion) ? "Desconhecida" : x.OsVersion,
                "agentversion" => string.IsNullOrWhiteSpace(x.AgentVersion) ? "Desconhecida" : x.AgentVersion,
                "pendingreboot" => x.PendingReboot ? "Sim" : "Não",
                "maintenanceenabled" => x.MaintenanceEnabled ? "Em manutenção" : "Normal",
                _ => x.Status
            },
            GroupDate: g is "lastseenat" ? x.LastSeenAt : g is "createdat" ? x.CreatedAt : null,
            NumericValue: m is "pendingreboot" ? (x.PendingReboot ? 1d : 0d) : 1d,
            MetricKey: m is "clientid" or "clientname" ? x.ClientName : m is "siteid" or "sitename" ? x.SiteName : x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectAgentHardwareAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from hw in db.AgentHardwareInfos.AsNoTracking()
                join a in db.Agents.AsNoTracking() on hw.AgentId equals a.Id
                join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id
                where a.DeletedAt == null
                select new { hw, a, s, c };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.Id == siteId.Value);

        var items = await q.Select(x => new
        {
            x.hw.AgentId,
            ClientName = x.c.Name,
            SiteName = x.s.Name,
            AgentHostname = x.a.DisplayName ?? x.a.Hostname,
            x.hw.OsName,
            x.hw.Manufacturer,
            x.hw.Model,
            x.hw.MachineType,
            x.hw.IsServer,
            x.hw.IsLaptop,
            x.hw.TotalMemoryBytes,
            x.hw.ProcessorCores,
            x.hw.MachineScore,
            x.hw.CollectedAt
        }).ToListAsync(ct);

        var osFilter = GetFilterString(filters, "osName", "operatingSystem");
        var clientNameFilter = GetFilterString(filters, "clientName");
        var siteNameFilter = GetFilterString(filters, "siteName");
        var hostFilter = GetFilterString(filters, "agentHostname", "hostname");
        if (osFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.OsName, osFilter)).ToList();
        if (clientNameFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.ClientName, clientNameFilter)).ToList();
        if (siteNameFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.SiteName, siteNameFilter)).ToList();
        if (hostFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.AgentHostname, hostFilter)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName,
                "sitename" or "siteid" => x.SiteName,
                "agenthostname" or "agentid" => x.AgentHostname,
                "manufacturer" => x.Manufacturer ?? "Desconhecido",
                "model" => x.Model ?? "Desconhecido",
                "machinetype" => x.MachineType ?? "Desconhecido",
                "isserver" => x.IsServer == true ? "Servidor" : "Estação",
                "islaptop" => x.IsLaptop == true ? "Notebook" : "Desktop/Servidor",
                _ => x.OsName ?? "Desconhecido"
            },
            GroupDate: g is "collectedat" ? x.CollectedAt : null,
            NumericValue: m switch
            {
                "totalmemorybytes" => x.TotalMemoryBytes,
                "processorcores" => x.ProcessorCores,
                "machinescore" => x.MachineScore,
                _ => 1d
            },
            MetricKey: x.AgentId.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectTicketsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from t in db.Tickets.AsNoTracking().Where(t => t.DeletedAt == null)
                join c in db.Clients.AsNoTracking() on t.ClientId equals c.Id into cj
                from c in cj.DefaultIfEmpty()
                join s in db.Sites.AsNoTracking() on t.SiteId equals s.Id into sj
                from s in sj.DefaultIfEmpty()
                join a in db.Agents.AsNoTracking() on t.AgentId equals a.Id into aj
                from a in aj.DefaultIfEmpty()
                join d in db.Departments.AsNoTracking() on t.DepartmentId equals d.Id into dj
                from d in dj.DefaultIfEmpty()
                join ws in db.WorkflowStates.AsNoTracking() on t.WorkflowStateId equals ws.Id into wsj
                from ws in wsj.DefaultIfEmpty()
                join u in db.Users.AsNoTracking() on t.AssignedToUserId equals u.Id into uj
                from u in uj.DefaultIfEmpty()
                select new
                {
                    t,
                    ClientName = c != null ? c.Name : null,
                    SiteName = s != null ? s.Name : null,
                    AgentHostname = a != null ? (a.DisplayName ?? a.Hostname) : null,
                    DepartmentName = d != null ? d.Name : null,
                    WorkflowStateName = ws != null ? ws.Name : null,
                    AssignedToUserName = u != null ? (!string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login) : null
                };

        if (clientId.HasValue) q = q.Where(x => x.t.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.t.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.t.SiteId == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.t.CreatedAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.t.CreatedAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.t.Id,
            x.ClientName,
            x.SiteName,
            x.AgentHostname,
            x.DepartmentName,
            x.WorkflowStateName,
            x.AssignedToUserName,
            x.t.AssignedToUserId,
            x.t.Category,
            Priority = x.t.Priority.ToString(),
            x.t.SlaBreached,
            x.t.Rating,
            x.t.SlaPausedSeconds,
            x.t.CreatedAt,
            x.t.ClosedAt
        }).ToListAsync(ct);

        var isOpenFilter = GetFilterBool(filters, "isOpen");
        var unassignedFilter = GetFilterBool(filters, "unassigned");
        var statusFilter = GetFilterString(filters, "status", "state", "workflowStateName");
        var priorityFilter = GetFilterString(filters, "priority");
        var slaBreachedFilter = GetFilterBool(filters, "slaBreached");
        var categoryFilter = GetFilterString(filters, "category");
        var clientNameFilter = GetFilterString(filters, "clientName");
        var siteNameFilter = GetFilterString(filters, "siteName");
        var hostFilter = GetFilterString(filters, "agentHostname", "hostname");
        var deptFilter = GetFilterString(filters, "departmentName");
        var assigneeFilter = GetFilterString(filters, "assignedToUserName", "userName");

        if (isOpenFilter.HasValue)
            items = items.Where(x => isOpenFilter.Value ? x.ClosedAt == null : x.ClosedAt != null).ToList();
        if (unassignedFilter.HasValue)
            items = items.Where(x => unassignedFilter.Value ? x.AssignedToUserId == null : x.AssignedToUserId != null).ToList();
        if (statusFilter is not null)
        {
            var sl = statusFilter.ToLowerInvariant();
            if (sl is "open" or "aberto" or "abertos")
                items = items.Where(x => x.ClosedAt == null).ToList();
            else if (sl is "closed" or "fechado" or "fechados" or "resolved" or "resolvido")
                items = items.Where(x => x.ClosedAt != null).ToList();
            else if (sl is "unassigned" or "sem atribuicao" or "sem atribuição" or "nao atribuido" or "não atribuído")
                items = items.Where(x => x.ClosedAt == null && x.AssignedToUserId == null).ToList();
            else if (sl is "in_progress" or "inprogress" or "em atendimento")
                items = items.Where(x => x.ClosedAt == null && x.AssignedToUserId != null).ToList();
            else
                items = items.Where(x => MatchesEqualsOrContains(x.WorkflowStateName, statusFilter)).ToList();
        }
        if (priorityFilter is not null)
            items = items.Where(x => string.Equals(x.Priority, priorityFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (slaBreachedFilter.HasValue)
            items = items.Where(x => x.SlaBreached == slaBreachedFilter.Value).ToList();
        if (categoryFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.Category, categoryFilter)).ToList();
        if (clientNameFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.ClientName, clientNameFilter)).ToList();
        if (siteNameFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.SiteName, siteNameFilter)).ToList();
        if (hostFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.AgentHostname, hostFilter)).ToList();
        if (deptFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.DepartmentName, deptFilter)).ToList();
        if (assigneeFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.AssignedToUserName, assigneeFilter)).ToList();

        var nowUtc = DateTime.UtcNow;
        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientid" or "clientname" => x.ClientName ?? "Sem cliente",
                "siteid" or "sitename" => x.SiteName ?? "Sem site",
                "agentid" or "agenthostname" => x.AgentHostname ?? "Sem agente",
                "departmentid" or "departmentname" => x.DepartmentName ?? "Sem departamento",
                "workflowstateid" or "workflowstatename" => x.WorkflowStateName ?? "Sem status",
                "category" => string.IsNullOrWhiteSpace(x.Category) ? "Sem categoria" : x.Category,
                "slabreached" => x.SlaBreached ? "Violado" : "Dentro do SLA",
                "agingbucket" => ReportDatasetQueryService.ComputeAgingBucket(x.CreatedAt, x.ClosedAt, nowUtc),
                "assignedtouserid" or "assignedtousername" => x.AssignedToUserName ?? "Não atribuído",
                "rating" => x.Rating.HasValue ? $"{x.Rating.Value}★" : "Sem avaliação",
                _ => x.Priority
            },
            GroupDate: g is "createdat" ? x.CreatedAt : g is "closedat" ? x.ClosedAt : null,
            NumericValue: m switch
            {
                // CSAT null != 0: so inclui valores realmente avaliados.
                "rating" => x.Rating.HasValue ? (double?)x.Rating.Value : null,
                "slapausedseconds" => x.SlaPausedSeconds,
                "slabreached" => x.SlaBreached ? 1d : 0d,
                _ => 1d
            },
            MetricKey: m is "rating" ? x.Rating?.ToString() : x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectTicketWorklogsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from w in db.TicketWorklogs.AsNoTracking()
                join t in db.Tickets.AsNoTracking().Where(x => x.DeletedAt == null) on w.TicketId equals t.Id
                join c in db.Clients.AsNoTracking() on t.ClientId equals c.Id into cj
                from c in cj.DefaultIfEmpty()
                join st in db.Sites.AsNoTracking() on t.SiteId equals st.Id into stj
                from st in stj.DefaultIfEmpty()
                join u in db.Users.AsNoTracking() on w.UserId equals u.Id into uj
                from u in uj.DefaultIfEmpty()
                select new
                {
                    w,
                    t,
                    ClientName = c != null ? c.Name : "",
                    SiteName = st != null ? st.Name : "",
                    UserName = u != null ? (u.FullName ?? u.Login) : ""
                };

        if (clientId.HasValue) q = q.Where(x => x.t.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.t.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.t.SiteId == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.w.WorkDate >= from.Value);
        if (to.HasValue) q = q.Where(x => x.w.WorkDate <= to.Value);

        var items = await q.Select(x => new
        {
            x.w.Id,
            x.w.TicketId,
            x.w.Minutes,
            x.w.IsBillable,
            x.w.WorkDate,
            x.ClientName,
            x.SiteName,
            x.UserName
        }).ToListAsync(ct);

        var isBillableFilter = GetFilterBool(filters, "isBillable");
        var userFilter = GetFilterString(filters, "userName", "assignedToUserName");
        var clientNameFilter = GetFilterString(filters, "clientName");
        var siteNameFilter = GetFilterString(filters, "siteName");
        if (isBillableFilter.HasValue) items = items.Where(x => x.IsBillable == isBillableFilter.Value).ToList();
        if (userFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.UserName, userFilter)).ToList();
        if (clientNameFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.ClientName, clientNameFilter)).ToList();
        if (siteNameFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.SiteName, siteNameFilter)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => string.IsNullOrWhiteSpace(x.ClientName) ? "Sem cliente" : x.ClientName,
                "sitename" or "siteid" => string.IsNullOrWhiteSpace(x.SiteName) ? "Sem site" : x.SiteName,
                "username" or "userid" => string.IsNullOrWhiteSpace(x.UserName) ? "Desconhecido" : x.UserName,
                "isbillable" => x.IsBillable ? "Faturável" : "Não faturável",
                _ => string.IsNullOrWhiteSpace(x.ClientName) ? "Sem cliente" : x.ClientName
            },
            GroupDate: g is "workdate" or "createdat" ? x.WorkDate : null,
            NumericValue: m is "hours" ? x.Minutes / 60d : x.Minutes,
            MetricKey: m is "ticketid" ? x.TicketId.ToString() : x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectTicketCsatAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        // Estritamente Rating != null (null != 0)
        var q = from t in db.Tickets.AsNoTracking().Where(x => x.DeletedAt == null && x.Rating != null)
                join c in db.Clients.AsNoTracking() on t.ClientId equals c.Id into cj
                from c in cj.DefaultIfEmpty()
                join u in db.Users.AsNoTracking() on t.AssignedToUserId equals u.Id into uj
                from u in uj.DefaultIfEmpty()
                select new
                {
                    t,
                    ClientName = c != null ? c.Name : "",
                    UserName = u != null ? (u.FullName ?? u.Login) : ""
                };

        if (clientId.HasValue) q = q.Where(x => x.t.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.t.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.t.SiteId == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.t.RatedAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.t.RatedAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.t.Id,
            x.t.SiteId,
            x.t.AgentId,
            x.t.DepartmentId,
            Rating = x.t.Rating!.Value,
            x.t.RatedAt,
            Priority = x.t.Priority.ToString(),
            x.ClientName,
            x.UserName
        }).ToListAsync(ct);

        var priorityFilter = GetFilterString(filters, "priority");
        var clientNameFilter = GetFilterString(filters, "clientName");
        var userFilter = GetFilterString(filters, "assignedToUserName", "userName");
        if (priorityFilter is not null)
            items = items.Where(x => string.Equals(x.Priority, priorityFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (clientNameFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.ClientName, clientNameFilter)).ToList();
        if (userFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.UserName, userFilter)).ToList();

        Dictionary<Guid, string>? siteNames = null;
        Dictionary<Guid, string>? agentNames = null;
        Dictionary<Guid, string>? deptNames = null;

        if (g is "sitename" or "siteid")
        {
            var ids = items.Where(x => x.SiteId.HasValue).Select(x => x.SiteId!.Value).Distinct().ToList();
            if (ids.Count > 0)
                siteNames = await db.Sites.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        }
        else if (g is "agenthostname" or "agentid")
        {
            var ids = items.Where(x => x.AgentId.HasValue).Select(x => x.AgentId!.Value).Distinct().ToList();
            if (ids.Count > 0)
                agentNames = await db.Agents.AsNoTracking().Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.DisplayName ?? a.Hostname, ct);
        }
        else if (g is "departmentname" or "departmentid")
        {
            var ids = items.Where(x => x.DepartmentId.HasValue).Select(x => x.DepartmentId!.Value).Distinct().ToList();
            if (ids.Count > 0)
                deptNames = await db.Departments.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, ct);
        }

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => string.IsNullOrWhiteSpace(x.ClientName) ? "Sem cliente" : x.ClientName,
                "sitename" or "siteid" => x.SiteId.HasValue && siteNames is not null && siteNames.TryGetValue(x.SiteId.Value, out var sn) ? sn : "Sem site",
                "agenthostname" or "agentid" => x.AgentId.HasValue && agentNames is not null && agentNames.TryGetValue(x.AgentId.Value, out var an) ? an : "Sem agente",
                "departmentname" or "departmentid" => x.DepartmentId.HasValue && deptNames is not null && deptNames.TryGetValue(x.DepartmentId.Value, out var dn) ? dn : "Sem departamento",
                "assignedtousername" or "assignedtouserid" => string.IsNullOrWhiteSpace(x.UserName) ? "Não atribuído" : x.UserName,
                "priority" => x.Priority,
                _ => $"{x.Rating}★"
            },
            GroupDate: g is "ratedat" or "createdat" ? x.RatedAt : null,
            NumericValue: x.Rating,
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectPatchComplianceAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from u in db.AgentWindowsUpdates.AsNoTracking()
                join a in db.Agents.AsNoTracking() on u.AgentId equals a.Id
                join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id
                where u.IsPresent && a.DeletedAt == null
                select new { u, a, s, c };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.Id == siteId.Value);

        var items = await q.Select(x => new
        {
            x.u.AgentId,
            ClientName = x.c.Name,
            SiteName = x.s.Name,
            AgentHostname = x.a.DisplayName ?? x.a.Hostname,
            x.u.Severity,
            x.u.IsPending,
            x.u.IsInstalled,
            x.u.RequiresReboot,
            Status = x.u.Status.ToString()
        }).ToListAsync(ct);

        var sevFilter = GetFilterString(filters, "severity");
        var statusFilter = GetFilterString(filters, "status");
        var isPendingFilter = GetFilterBool(filters, "isPending");
        var isInstalledFilter = GetFilterBool(filters, "isInstalled");
        var reqRebootFilter = GetFilterBool(filters, "requiresReboot");
        if (sevFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.Severity, sevFilter)).ToList();
        if (statusFilter is not null) items = items.Where(x => string.Equals(x.Status, statusFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (isPendingFilter.HasValue) items = items.Where(x => x.IsPending == isPendingFilter.Value).ToList();
        if (isInstalledFilter.HasValue) items = items.Where(x => x.IsInstalled == isInstalledFilter.Value).ToList();
        if (reqRebootFilter.HasValue) items = items.Where(x => x.RequiresReboot == reqRebootFilter.Value).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "sitename" or "siteid" => x.SiteName,
                "agenthostname" or "agentid" => x.AgentHostname,
                "severity" => x.Severity ?? "Sem severidade",
                "status" => x.Status,
                "requiresreboot" => x.RequiresReboot ? "Requer reinício" : "OK",
                _ => x.ClientName
            },
            GroupDate: null,
            NumericValue: m switch
            {
                "ispending" or "pendingcount" => x.IsPending ? 1d : 0d,
                "isinstalled" or "installedcount" => x.IsInstalled ? 1d : 0d,
                "requiresreboot" => x.RequiresReboot ? 1d : 0d,
                _ => 1d
            },
            MetricKey: x.AgentId.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectWindowsUpdatesAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from u in db.AgentWindowsUpdates.AsNoTracking()
                join a in db.Agents.AsNoTracking() on u.AgentId equals a.Id
                join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id
                where u.IsPresent && a.DeletedAt == null
                select new { u, a, s, c };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.Id == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.u.ReportedAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.u.ReportedAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.u.AgentId,
            ClientName = x.c.Name,
            SiteName = x.s.Name,
            AgentHostname = x.a.DisplayName ?? x.a.Hostname,
            x.u.Severity,
            x.u.Classification,
            x.u.IsPending,
            x.u.IsInstalled,
            x.u.RequiresReboot,
            ApprovalState = x.u.ApprovalState.ToString(),
            Status = x.u.Status.ToString(),
            x.u.ReportedAt
        }).ToListAsync(ct);

        var sevFilter = GetFilterString(filters, "severity");
        var classFilter = GetFilterString(filters, "classification");
        var approvalFilter = GetFilterString(filters, "approvalState");
        var statusFilter = GetFilterString(filters, "status");
        var isPendingFilter = GetFilterBool(filters, "isPending");
        var isInstalledFilter = GetFilterBool(filters, "isInstalled");
        var reqRebootFilter = GetFilterBool(filters, "requiresReboot");
        if (sevFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.Severity, sevFilter)).ToList();
        if (classFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.Classification, classFilter)).ToList();
        if (approvalFilter is not null) items = items.Where(x => string.Equals(x.ApprovalState, approvalFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (statusFilter is not null) items = items.Where(x => string.Equals(x.Status, statusFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (isPendingFilter.HasValue) items = items.Where(x => x.IsPending == isPendingFilter.Value).ToList();
        if (isInstalledFilter.HasValue) items = items.Where(x => x.IsInstalled == isInstalledFilter.Value).ToList();
        if (reqRebootFilter.HasValue) items = items.Where(x => x.RequiresReboot == reqRebootFilter.Value).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName,
                "sitename" or "siteid" => x.SiteName,
                "agenthostname" or "agentid" => x.AgentHostname,
                "classification" => x.Classification ?? "Sem classificação",
                "approvalstate" => x.ApprovalState,
                "status" => x.Status,
                _ => x.Severity ?? "Sem severidade"
            },
            GroupDate: g is "reportedat" ? x.ReportedAt : null,
            NumericValue: m switch
            {
                "ispending" => x.IsPending ? 1d : 0d,
                "isinstalled" => x.IsInstalled ? 1d : 0d,
                "requiresreboot" => x.RequiresReboot ? 1d : 0d,
                _ => 1d
            },
            MetricKey: x.AgentId.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectSensorRollupsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from r in db.AgentSensorRollups.AsNoTracking()
                join a in db.Agents.AsNoTracking() on r.AgentId equals a.Id
                join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id
                where a.DeletedAt == null
                select new { r, a, s, c };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.Id == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.r.BucketStart >= from.Value);
        if (to.HasValue) q = q.Where(x => x.r.BucketStart <= to.Value);

        var items = await q.Select(x => new
        {
            x.r.Id,
            ClientName = x.c.Name,
            SiteName = x.s.Name,
            AgentHostname = x.a.DisplayName ?? x.a.Hostname,
            x.r.Channel,
            x.r.BucketStart,
            x.r.Avg,
            x.r.Min,
            x.r.Max,
            x.r.Last,
            x.r.Samples,
            x.r.Failures
        }).ToListAsync(ct);

        var chFilter = GetFilterString(filters, "channel");
        if (chFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.Channel, chFilter)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName,
                "sitename" or "siteid" => x.SiteName,
                "agenthostname" or "agentid" => x.AgentHostname,
                _ => x.Channel ?? "default"
            },
            GroupDate: g is "bucketstart" or "createdat" ? x.BucketStart : null,
            NumericValue: m switch
            {
                "avg" => x.Avg,
                "min" => x.Min,
                "max" => x.Max,
                "last" => x.Last,
                "samples" => x.Samples,
                "failures" => x.Failures,
                _ => x.Avg ?? x.Samples
            },
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectAgentSensorsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from st in db.AgentSensorStates.AsNoTracking()
                join a in db.Agents.AsNoTracking() on st.AgentId equals a.Id
                join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id
                where a.DeletedAt == null
                select new { st, a, s, c };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.Id == siteId.Value);

        var items = await q.Select(x => new
        {
            x.st.Id,
            ClientName = x.c.Name,
            SiteName = x.s.Name,
            AgentHostname = x.a.DisplayName ?? x.a.Hostname,
            Status = x.st.Status.ToString(),
            Severity = x.st.Severity.HasValue ? x.st.Severity.Value.ToString() : "Sem severidade"
        }).ToListAsync(ct);

        var statusFilter = GetFilterString(filters, "status");
        var sevFilter = GetFilterString(filters, "severity");
        if (statusFilter is not null) items = items.Where(x => string.Equals(x.Status, statusFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sevFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.Severity, sevFilter)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName,
                "sitename" or "siteid" => x.SiteName,
                "agenthostname" or "agentid" => x.AgentHostname,
                "severity" => x.Severity,
                _ => x.Status
            },
            GroupDate: null,
            NumericValue: 1d,
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectRemoteSessionsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from rs in db.RemoteSessions.AsNoTracking()
                join a in db.Agents.AsNoTracking() on rs.AgentId equals a.Id
                join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id
                join u in db.Users.AsNoTracking() on rs.UserId equals u.Id into uj
                from u in uj.DefaultIfEmpty()
                where a.DeletedAt == null
                select new { rs, a, s, c, UserName = u != null ? (u.FullName ?? u.Login) : "" };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.Id == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.rs.StartedAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.rs.StartedAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.rs.Id,
            ClientName = x.c.Name,
            SiteName = x.s.Name,
            AgentHostname = x.a.DisplayName ?? x.a.Hostname,
            x.UserName,
            Kind = x.rs.Kind.ToString(),
            x.rs.Status,
            x.rs.DurationSeconds,
            x.rs.BytesSent,
            x.rs.StartedAt
        }).ToListAsync(ct);

        var kindFilter = GetFilterString(filters, "kind");
        var statusFilter = GetFilterString(filters, "status");
        if (kindFilter is not null) items = items.Where(x => string.Equals(x.Kind, kindFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (statusFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.Status, statusFilter)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName,
                "sitename" or "siteid" => x.SiteName,
                "agenthostname" or "agentid" => x.AgentHostname,
                "username" or "userid" => string.IsNullOrWhiteSpace(x.UserName) ? "Desconhecido" : x.UserName,
                "status" => x.Status ?? "Desconhecido",
                _ => x.Kind
            },
            GroupDate: g is "startedat" or "createdat" ? x.StartedAt : null,
            NumericValue: m switch
            {
                "durationseconds" => x.DurationSeconds,
                "bytessent" => x.BytesSent,
                _ => 1d
            },
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectAutomationExecutionsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from aer in db.AutomationExecutionReports.AsNoTracking()
                join a in db.Agents.AsNoTracking() on aer.AgentId equals a.Id
                join s in db.Sites.AsNoTracking() on a.SiteId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id
                where a.DeletedAt == null
                select new { aer, a, s, c };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.Id == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.aer.CreatedAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.aer.CreatedAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.aer.Id,
            ClientName = x.c.Name,
            SiteName = x.s.Name,
            AgentHostname = x.a.DisplayName ?? x.a.Hostname,
            Status = x.aer.Status.ToString(),
            SourceType = x.aer.SourceType.ToString(),
            x.aer.ExitCode,
            x.aer.CreatedAt
        }).ToListAsync(ct);

        var statusFilter = GetFilterString(filters, "status");
        var srcFilter = GetFilterString(filters, "sourceType");
        if (statusFilter is not null) items = items.Where(x => string.Equals(x.Status, statusFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (srcFilter is not null) items = items.Where(x => string.Equals(x.SourceType, srcFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName,
                "sitename" or "siteid" => x.SiteName,
                "agenthostname" or "agentid" => x.AgentHostname,
                "sourcetype" => x.SourceType,
                "exitcode" => x.ExitCode?.ToString() ?? "N/A",
                _ => x.Status
            },
            GroupDate: g is "createdat" ? x.CreatedAt : null,
            NumericValue: m is "exitcode" ? x.ExitCode : 1d,
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectMonitoringEventsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from ev in db.AgentMonitoringEvents.AsNoTracking()
                join c in db.Clients.AsNoTracking() on ev.ClientId equals c.Id into cj
                from c in cj.DefaultIfEmpty()
                join s in db.Sites.AsNoTracking() on ev.SiteId equals s.Id into sj
                from s in sj.DefaultIfEmpty()
                join a in db.Agents.AsNoTracking() on ev.AgentId equals a.Id into aj
                from a in aj.DefaultIfEmpty()
                select new
                {
                    ev,
                    ClientName = c != null ? c.Name : null,
                    SiteName = s != null ? s.Name : null,
                    AgentHostname = a != null ? (a.DisplayName ?? a.Hostname) : null
                };

        if (clientId.HasValue) q = q.Where(x => x.ev.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.ev.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.ev.SiteId == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.ev.OccurredAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.ev.OccurredAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.ev.Id,
            x.ClientName,
            x.SiteName,
            x.AgentHostname,
            Severity = x.ev.Severity.ToString(),
            Source = x.ev.Source.ToString(),
            x.ev.AlertCode,
            x.ev.MetricValue,
            x.ev.OccurredAt
        }).ToListAsync(ct);

        var sevFilter = GetFilterString(filters, "severity");
        var sourceFilter = GetFilterString(filters, "source");
        var alertFilter = GetFilterString(filters, "alertCode");
        if (sevFilter is not null) items = items.Where(x => string.Equals(x.Severity, sevFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sourceFilter is not null) items = items.Where(x => string.Equals(x.Source, sourceFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (alertFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.AlertCode, alertFilter)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName ?? "Sem cliente",
                "sitename" or "siteid" => x.SiteName ?? "Sem site",
                "agenthostname" or "agentid" => x.AgentHostname ?? "Sem agente",
                "source" => x.Source,
                "alertcode" => x.AlertCode ?? "N/A",
                _ => x.Severity
            },
            GroupDate: g is "occurredat" or "createdat" ? x.OccurredAt : null,
            NumericValue: m is "metricvalue" ? (double?)x.MetricValue : 1d,
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectAutoTicketExecutionsAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from ex in db.AutoTicketRuleExecutions.AsNoTracking()
                join a in db.Agents.AsNoTracking() on ex.AgentId equals a.Id into aj
                from a in aj.DefaultIfEmpty()
                join s in db.Sites.AsNoTracking() on (a != null ? a.SiteId : (Guid?)null) equals s.Id into sj
                from s in sj.DefaultIfEmpty()
                join c in db.Clients.AsNoTracking() on (s != null ? s.ClientId : (Guid?)null) equals c.Id into cj
                from c in cj.DefaultIfEmpty()
                select new
                {
                    ex,
                    ClientId = s != null ? (Guid?)s.ClientId : null,
                    ClientName = c != null ? c.Name : null,
                    SiteId = s != null ? (Guid?)s.Id : null,
                    SiteName = s != null ? s.Name : null,
                    AgentHostname = a != null ? (a.DisplayName ?? a.Hostname) : null
                };

        if (clientId.HasValue) q = q.Where(x => x.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => x.ClientId != null && allowedClients.Contains(x.ClientId.Value));
        if (siteId.HasValue) q = q.Where(x => x.SiteId == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.ex.EvaluatedAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.ex.EvaluatedAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.ex.Id,
            x.ClientName,
            x.SiteName,
            x.AgentHostname,
            Decision = x.ex.Decision.ToString(),
            x.ex.DedupHit,
            x.ex.EvaluatedAt
        }).ToListAsync(ct);

        var decFilter = GetFilterString(filters, "decision");
        var dedupFilter = GetFilterBool(filters, "dedupHit");
        if (decFilter is not null) items = items.Where(x => string.Equals(x.Decision, decFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (dedupFilter.HasValue) items = items.Where(x => x.DedupHit == dedupFilter.Value).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName ?? "Sem cliente",
                "sitename" or "siteid" => x.SiteName ?? "Sem site",
                "agenthostname" or "agentid" => x.AgentHostname ?? "Sem agente",
                "deduphit" => x.DedupHit ? "Deduplicado" : "Avaliado",
                _ => x.Decision
            },
            GroupDate: g is "evaluatedat" or "createdat" ? x.EvaluatedAt : null,
            NumericValue: m is "deduphit" ? (x.DedupHit ? 1d : 0d) : 1d,
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectAiCostUsageAsync(ReportScopeResolution scope, Guid? clientId, Guid? siteId, IReadOnlyList<Guid> allowedClients, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from msg in db.AiChatMessages.AsNoTracking()
                join s in db.AiChatSessions.AsNoTracking().Where(x => x.DeletedAt == null) on msg.SessionId equals s.Id
                join c in db.Clients.AsNoTracking() on s.ClientId equals c.Id into cj
                from c in cj.DefaultIfEmpty()
                join st in db.Sites.AsNoTracking() on s.SiteId equals st.Id into stj
                from st in stj.DefaultIfEmpty()
                join ag in db.Agents.AsNoTracking() on s.AgentId equals ag.Id into agj
                from ag in agj.DefaultIfEmpty()
                select new
                {
                    msg,
                    s,
                    ClientName = c != null ? c.Name : null,
                    SiteName = st != null ? st.Name : null,
                    AgentHostname = ag != null ? (ag.DisplayName ?? ag.Hostname) : null
                };

        if (clientId.HasValue) q = q.Where(x => x.s.ClientId == clientId.Value);
        else if (!scope.IsGlobal && allowedClients.Count > 0) q = q.Where(x => allowedClients.Contains(x.s.ClientId));
        if (siteId.HasValue) q = q.Where(x => x.s.SiteId == siteId.Value);
        if (from.HasValue) q = q.Where(x => x.msg.CreatedAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.msg.CreatedAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.msg.Id,
            x.ClientName,
            x.SiteName,
            x.AgentHostname,
            x.msg.ModelVersion,
            x.msg.Role,
            x.msg.TokensUsed,
            x.msg.LatencyMs,
            x.msg.CreatedAt
        }).ToListAsync(ct);

        var modelFilter = GetFilterString(filters, "modelVersion");
        var roleFilter = GetFilterString(filters, "role");
        if (modelFilter is not null) items = items.Where(x => MatchesEqualsOrContains(x.ModelVersion, modelFilter)).ToList();
        if (roleFilter is not null) items = items.Where(x => string.Equals(x.Role, roleFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName ?? "Sem cliente",
                "sitename" or "siteid" => x.SiteName ?? "Sem site",
                "agenthostname" or "agentid" => x.AgentHostname ?? "Sem agente",
                "role" => x.Role ?? "unknown",
                _ => x.ModelVersion ?? "default"
            },
            GroupDate: g is "createdat" ? x.CreatedAt : null,
            NumericValue: m switch
            {
                "latencyms" => x.LatencyMs,
                _ => x.TokensUsed
            },
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private async Task<List<AggRow>> ProjectTechnicianMetricsAsync(ReportScopeResolution scope, Guid? clientId, DateTime? from, DateTime? to, Dictionary<string, object?>? filters, string g, string m, CancellationToken ct)
    {
        var q = from snap in db.TechnicianMetricsSnapshots.AsNoTracking()
                join u in db.Users.AsNoTracking() on snap.UserId equals u.Id into uj
                from u in uj.DefaultIfEmpty()
                join c in db.Clients.AsNoTracking() on snap.ClientId equals c.Id into cj
                from c in cj.DefaultIfEmpty()
                select new
                {
                    snap,
                    UserName = u != null ? (u.FullName ?? u.Login) : snap.UserId.ToString(),
                    ClientName = c != null ? c.Name : "Global"
                };

        if (clientId.HasValue) q = q.Where(x => x.snap.ClientId == clientId.Value);
        else if (scope.IsGlobal) q = q.Where(x => x.snap.ClientId == null);
        else return [];

        if (from.HasValue) q = q.Where(x => x.snap.ComputedAt >= from.Value);
        if (to.HasValue) q = q.Where(x => x.snap.ComputedAt <= to.Value);

        var items = await q.Select(x => new
        {
            x.snap.Id,
            x.UserName,
            x.ClientName,
            x.snap.WindowDays,
            x.snap.AssignedTotal,
            x.snap.ResolvedTotal,
            x.snap.OpenNow,
            x.snap.ComputedAt
        }).ToListAsync(ct);

        var clientNameFilter = GetFilterString(filters, "clientName");
        var userFilter = GetFilterString(filters, "userName", "assignedToUserName");
        if (clientNameFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.ClientName, clientNameFilter)).ToList();
        if (userFilter is not null)
            items = items.Where(x => MatchesEqualsOrContains(x.UserName, userFilter)).ToList();

        return items.Select(x => new AggRow(
            GroupKey: g switch
            {
                "clientname" or "clientid" => x.ClientName,
                "windowdays" => $"{x.WindowDays}d",
                _ => x.UserName
            },
            GroupDate: g is "computedat" ? x.ComputedAt : null,
            NumericValue: m switch
            {
                "assignedtotal" => x.AssignedTotal,
                "opennow" => x.OpenNow,
                _ => x.ResolvedTotal
            },
            MetricKey: x.Id.ToString()
        )).ToList();
    }

    private static ReportExploreAggregationResult AggregateOverSample(
        ReportExploreWidgetSpec widget,
        string widgetId,
        ReportDatasetType datasetType,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> sampleRows)
    {
        var agg = NormalizeAgg(widget.Aggregation);
        var groupBy = widget.GroupBy?.Trim();
        var metric = widget.MetricField?.Trim();
        var limit = Math.Clamp(widget.Limit ?? DefaultBucketLimit, 1, MaxBucketLimit);

        if (string.Equals(widget.Type, "kpi", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(groupBy))
        {
            var nums = ExtractNumbers(sampleRows, metric);
            double? scalar = agg switch
            {
                "count_distinct" => string.IsNullOrWhiteSpace(metric)
                    ? sampleRows.Count
                    : sampleRows.Select(r => GetValue(r, metric)?.ToString()).Where(s => s is not null).Distinct().Count(),
                "sum" => nums.Count > 0 ? nums.Sum() : null,
                "avg" => nums.Count > 0 ? nums.Average() : null,
                "min" => nums.Count > 0 ? nums.Min() : null,
                "max" => nums.Count > 0 ? nums.Max() : null,
                _ => sampleRows.Count
            };

            return new ReportExploreAggregationResult
            {
                WidgetId = widgetId,
                Title = string.IsNullOrWhiteSpace(widget.Title) ? null : widget.Title.Trim(),
                Type = widget.Type,
                AggregationMode = "sample",
                ScalarValue = scalar.HasValue ? Math.Round(scalar.Value, 2) : null,
                Count = sampleRows.Count,
                Sum = nums.Count > 0 ? Math.Round(nums.Sum(), 2) : null,
                Avg = nums.Count > 0 ? Math.Round(nums.Average(), 2) : null,
                Min = nums.Count > 0 ? Math.Round(nums.Min(), 2) : null,
                Max = nums.Count > 0 ? Math.Round(nums.Max(), 2) : null
            };
        }

        var buckets = sampleRows
            .GroupBy(r => GetValue(r, groupBy)?.ToString() ?? "N/A")
            .Select(g =>
            {
                var nums = ExtractNumbers(g, metric);
                var val = agg switch
                {
                    "count_distinct" => string.IsNullOrWhiteSpace(metric)
                        ? g.Count()
                        : g.Select(r => GetValue(r, metric)?.ToString()).Where(s => s is not null).Distinct().Count(),
                    "sum" => nums.Count > 0 ? nums.Sum() : 0d,
                    "avg" => nums.Count > 0 ? nums.Average() : 0d,
                    "min" => nums.Count > 0 ? nums.Min() : 0d,
                    "max" => nums.Count > 0 ? nums.Max() : 0d,
                    _ => g.Count()
                };
                return new ReportExploreAggregationBucket(g.Key, Math.Round(val, 2), g.Count());
            })
            .OrderByDescending(b => b.Value)
            .Take(limit)
            .ToList();

        return new ReportExploreAggregationResult
        {
            WidgetId = widgetId,
            Title = string.IsNullOrWhiteSpace(widget.Title) ? null : widget.Title.Trim(),
            Type = widget.Type,
            AggregationMode = "sample",
            Count = sampleRows.Count,
            Buckets = buckets
        };
    }

    private static string NormalizeAgg(string? aggregation)
        => (aggregation ?? "count").Trim().ToLowerInvariant() switch
        {
            "count_distinct" or "countdistinct" or "distinct" => "count_distinct",
            "sum" => "sum",
            "avg" or "average" => "avg",
            "min" => "min",
            "max" => "max",
            _ => "count"
        };

    private static string FormatGroupLabel(string? groupKey, DateTime? groupDate, string? dateBucket)
    {
        if (groupDate.HasValue && !string.IsNullOrWhiteSpace(dateBucket))
        {
            var dt = groupDate.Value;
            return dateBucket switch
            {
                "hour" => dt.ToString("yyyy-MM-dd HH:00", CultureInfo.InvariantCulture),
                "week" => $"{ISOWeek.GetYear(dt)}-W{ISOWeek.GetWeekOfYear(dt):00}",
                "month" => dt.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                _ => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            };
        }

        return string.IsNullOrWhiteSpace(groupKey) ? "N/A" : groupKey;
    }

    private static object? GetValue(IReadOnlyDictionary<string, object?> row, string key)
    {
        if (row.TryGetValue(key, out var val))
            return val;

        var kv = row.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        return kv.Key is null ? null : kv.Value;
    }

    private static List<double> ExtractNumbers(IEnumerable<IReadOnlyDictionary<string, object?>> rows, string? field)
    {
        var list = new List<double>();
        if (string.IsNullOrWhiteSpace(field))
            return list;

        foreach (var row in rows)
        {
            var raw = GetValue(row, field);
            if (raw is null) continue;
            if (raw is bool b) list.Add(b ? 1d : 0d);
            else if (raw is double d && !double.IsNaN(d) && !double.IsInfinity(d)) list.Add(d);
            else if (raw is float f && !float.IsNaN(f) && !float.IsInfinity(f)) list.Add(f);
            else if (raw is int i) list.Add(i);
            else if (raw is long l) list.Add(l);
            else if (raw is decimal dec) list.Add((double)dec);
            else if (double.TryParse(raw.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) && !double.IsNaN(parsed) && !double.IsInfinity(parsed))
                list.Add(parsed);
        }

        return list;
    }
}
