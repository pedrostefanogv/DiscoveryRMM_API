using System.Globalization;
using System.Net;
using System.Text;
using Discovery.Core.DTOs;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Compoe HTML A4 paisagem limpo (margens 12mm 8mm 13mm 8mm) com KPIs, graficos SVG
/// server-side e tabela de preview para renderizacao em PDF visual via Chromium/Playwright.
/// Zero recursos externos (offline/air-gapped e sem SSRF).
/// </summary>
public sealed class ReportExplorerHtmlComposer
{
    private static readonly HashSet<string> KnownTechnicalIdFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "clientId", "siteId", "agentId", "ticketId", "departmentId",
        "workflowStateId", "assignedToUserId", "requesterUserId", "ownerUserId",
        "createdByUserId", "updatedByUserId", "ruleId", "runId", "sensorId",
        "targetId", "parentId", "policyId", "approvalId", "templateId",
        "scheduleId", "executionId", "sessionId", "scriptId", "packageId",
        "userId", "groupId", "roleId", "externalId", "alertId", "eventId"
    };

    /// <summary>
    /// Identifica colunas técnicas de ID/GUID (ex.: clientId, siteId, agentId, workflowStateId)
    /// para ocultá-las por padrão na exibição/exportação — mantendo identificadores humanos como kbId (KB5066383).
    /// </summary>
    public static bool IsTechnicalIdColumn(
        ReportExploreColumnDto col,
        IReadOnlyList<IReadOnlyDictionary<string, object?>>? sampleRows = null)
    {
        var rawField = col.Field?.Trim() ?? string.Empty;
        var baseField = rawField.Contains('.') ? rawField[(rawField.LastIndexOf('.') + 1)..] : rawField;

        if (string.Equals(baseField, "kbId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(baseField, "kb_id", StringComparison.OrdinalIgnoreCase))
            return false;

        var typeLower = col.DataType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (typeLower is "guid" or "uuid")
            return true;

        if (KnownTechnicalIdFields.Contains(baseField))
            return true;

        if (baseField.EndsWith("Id", StringComparison.Ordinal) || baseField.EndsWith("_id", StringComparison.OrdinalIgnoreCase))
        {
            if (sampleRows is { Count: > 0 })
            {
                var nonEmpty = sampleRows
                    .Select(r => rawField.Length > 0 && r.TryGetValue(rawField, out var v) ? v?.ToString()?.Trim() : null)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Take(5)
                    .ToList();

                if (nonEmpty.Count > 0 && nonEmpty.All(s => Guid.TryParse(s, out _)))
                    return true;
                if (nonEmpty.Count == 0)
                    return true;
                return false;
            }
            return true;
        }

        // Mesmo sem sufixo "Id", se os valores forem GUIDs puros (ex.: coluna "agent" ou "client"), oculta
        if (sampleRows is { Count: > 0 })
        {
            var nonEmpty = sampleRows
                .Select(r => rawField.Length > 0 && r.TryGetValue(rawField, out var v) ? v?.ToString()?.Trim() : null)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Take(5)
                .ToList();

            if (nonEmpty.Count > 0 && nonEmpty.All(s => Guid.TryParse(s, out _)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Seleciona as colunas visíveis da tabela: se o widget 'table' definir explicitamente
    /// `options.columns`, respeita exatamente a escolha do usuário; caso contrário, oculta
    /// automaticamente colunas técnicas de ID/GUID.
    /// </summary>
    public static IReadOnlyList<ReportExploreColumnDto> SelectDisplayColumns(
        IReadOnlyList<ReportExploreColumnDto> columns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<ReportExploreWidgetSpec>? widgets = null)
    {
        var tableWidget = widgets?.FirstOrDefault(w => string.Equals(w.Type, "table", StringComparison.OrdinalIgnoreCase));
        if (tableWidget?.Options is not null
            && tableWidget.Options.TryGetValue("columns", out var rawCols)
            && rawCols is not null)
        {
            var explicitNames = ExtractStringList(rawCols);
            if (explicitNames.Count > 0)
            {
                var byField = columns.ToDictionary(c => c.Field, StringComparer.OrdinalIgnoreCase);
                var chosen = new List<ReportExploreColumnDto>(explicitNames.Count);
                foreach (var name in explicitNames)
                {
                    if (byField.TryGetValue(name, out var matched))
                        chosen.Add(matched);
                    else
                        chosen.Add(new ReportExploreColumnDto(name, name, "string"));
                }
                return chosen;
            }
        }

        var filtered = columns.Where(c => !IsTechnicalIdColumn(c, rows)).ToList();
        return filtered.Count > 0 ? filtered : columns;
    }

    private static List<string> ExtractStringList(object raw)
    {
        if (raw is IEnumerable<string> strEnum)
            return strEnum.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();

        if (raw is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
            return je.EnumerateArray()
                .Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                .Select(e => e.GetString()!.Trim())
                .ToList();

        if (raw is System.Collections.IEnumerable enumerable and not string)
            return enumerable.Cast<object?>()
                .Select(x => x?.ToString()?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Cast<string>()
                .ToList();

        return [];
    }

    public string Compose(
        string title,
        string? subtitle,
        ReportExploreResponse data,
        IReadOnlyList<ReportExploreWidgetSpec>? widgets = null)
    {
        var safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Consulta Interativa — Discovery RMM" : title.Trim());
        var safeSubtitle = !string.IsNullOrWhiteSpace(subtitle)
            ? WebUtility.HtmlEncode(subtitle.Trim())
            : $"Dataset: {data.DatasetType} • Amostra: {data.Meta.ReturnedRows}/{data.Meta.SampleLimit} linhas • Modo de agregação: {data.Meta.AggregationMode}";

        var sb = new StringBuilder(16 * 1024);
        sb.Append("""
            <!DOCTYPE html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8" />
              <title>
            """);
        sb.Append(safeTitle);
        sb.Append("""
            </title>
              <style>
                @page { size: A4 landscape; margin: 12mm 8mm 13mm 8mm; }
                * { box-sizing: border-box; }
                body {
                  margin: 0;
                  padding: 0;
                  font-family: "Segoe UI", Arial, Helvetica, sans-serif;
                  color: #1e293b;
                  background: #ffffff;
                  font-size: 10px;
                }
                .header {
                  display: flex;
                  justify-content: space-between;
                  align-items: flex-end;
                  border-bottom: 2px solid #0f4c81;
                  padding-bottom: 6px;
                  margin-bottom: 10px;
                }
                .header h1 {
                  margin: 0;
                  font-size: 16px;
                  color: #0f4c81;
                }
                .header .subtitle {
                  margin: 2px 0 0 0;
                  font-size: 9px;
                  color: #475569;
                }
                .badge {
                  display: inline-block;
                  background: #f1f5f9;
                  color: #334155;
                  border: 1px solid #cbd5e1;
                  border-radius: 4px;
                  padding: 2px 6px;
                  font-size: 8px;
                  font-weight: 600;
                }
                .kpi-grid {
                  display: grid;
                  grid-template-columns: repeat(4, 1fr);
                  gap: 8px;
                  margin-bottom: 10px;
                }
                .kpi-card {
                  border: 1px solid #cbd5e1;
                  border-left: 3px solid #0f4c81;
                  border-radius: 4px;
                  padding: 6px 8px;
                  background: #f8fafc;
                  break-inside: avoid;
                }
                .kpi-label {
                  font-size: 8px;
                  color: #64748b;
                  text-transform: uppercase;
                  letter-spacing: 0.03em;
                }
                .kpi-value {
                  font-size: 18px;
                  font-weight: 700;
                  color: #0f172a;
                  margin-top: 2px;
                }
                .charts-grid {
                  display: grid;
                  grid-template-columns: repeat(2, 1fr);
                  gap: 8px;
                  margin-bottom: 10px;
                }
                .chart-card {
                  border: 1px solid #cbd5e1;
                  border-radius: 4px;
                  padding: 6px;
                  background: #ffffff;
                  text-align: center;
                  break-inside: avoid;
                }
                .section-title {
                  font-size: 11px;
                  font-weight: 700;
                  color: #0f4c81;
                  margin: 8px 0 4px 0;
                }
                table {
                  width: 100%;
                  border-collapse: collapse;
                  font-size: 8px;
                }
                th, td {
                  border: 1px solid #cbd5e1;
                  padding: 3px 5px;
                  text-align: left;
                  vertical-align: top;
                  max-width: 180px;
                  overflow: hidden;
                  text-overflow: ellipsis;
                  white-space: nowrap;
                }
                th {
                  background: #0f4c81;
                  color: #ffffff;
                  font-weight: 600;
                }
                tr:nth-child(even) td {
                  background: #f8fafc;
                }
                .footer-note {
                  margin-top: 6px;
                  font-size: 8px;
                  color: #64748b;
                  text-align: right;
                }
              </style>
            </head>
            <body>
              <div class="header">
                <div>
                  <h1>
            """);
        sb.Append(safeTitle);
        sb.Append("</h1><p class=\"subtitle\">");
        sb.Append(safeSubtitle);
        sb.Append("</p></div><div><span class=\"badge\">Gerado em ");
        sb.Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        sb.Append(" UTC</span></div></div>");

        var widgetMap = (widgets ?? [])
            .Where(w => !string.IsNullOrWhiteSpace(w.Id))
            .ToDictionary(w => w.Id, StringComparer.OrdinalIgnoreCase);

        var kpis = data.Aggregations.Values
            .Where(a => string.Equals(a.Type, "kpi", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (kpis.Count > 0)
        {
            sb.Append("<div class=\"kpi-grid\">");
            foreach (var kpi in kpis)
            {
                var label = widgetMap.TryGetValue(kpi.WidgetId, out var spec) && !string.IsNullOrWhiteSpace(spec.Title)
                    ? spec.Title
                    : kpi.WidgetId;
                var val = kpi.ScalarValue.HasValue
                    ? kpi.ScalarValue.Value.ToString("N2", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.')
                    : "—";

                sb.Append("<div class=\"kpi-card\"><div class=\"kpi-label\">");
                sb.Append(WebUtility.HtmlEncode(label));
                sb.Append("</div><div class=\"kpi-value\">");
                sb.Append(WebUtility.HtmlEncode(val));
                sb.Append("</div></div>");
            }
            sb.Append("</div>");
        }

        var charts = data.Aggregations.Values
            .Where(a => !string.Equals(a.Type, "kpi", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(a.Type, "table", StringComparison.OrdinalIgnoreCase)
                     && a.Buckets.Count > 0)
            .ToList();

        if (charts.Count > 0)
        {
            sb.Append("<div class=\"charts-grid\">");
            foreach (var chart in charts)
            {
                var chartTitle = widgetMap.TryGetValue(chart.WidgetId, out var spec) && !string.IsNullOrWhiteSpace(spec.Title)
                    ? spec.Title
                    : chart.WidgetId;
                var svgType = chart.Type.ToLowerInvariant() switch
                {
                    "donut" => "doughnut",
                    "area" => "line",
                    "pie" => "pie",
                    "line" => "line",
                    _ => "bar"
                };

                var labels = chart.Buckets.Select(b => b.Label).ToList();
                var values = chart.Buckets.Select(b => b.Value).ToList();
                var svg = ReportChartSvgRenderer.Render(svgType, labels, values, chartTitle, 520, 240);

                sb.Append("<div class=\"chart-card\">");
                sb.Append(svg);
                sb.Append("</div>");
            }
            sb.Append("</div>");
        }

        sb.Append("<div class=\"section-title\">Amostra de Dados (até ");
        sb.Append(data.Meta.SampleLimit);
        sb.Append(" linhas)</div>");

        var displayColumns = SelectDisplayColumns(data.Columns, data.Rows, widgets).Take(16).ToList();
        if (displayColumns.Count > 0)
        {
            sb.Append("<table><thead><tr>");
            foreach (var col in displayColumns)
            {
                sb.Append("<th>");
                sb.Append(WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(col.Label) ? col.Field : col.Label));
                sb.Append("</th>");
            }
            sb.Append("</tr></thead><tbody>");

            foreach (var row in data.Rows.Take(100))
            {
                sb.Append("<tr>");
                foreach (var col in displayColumns)
                {
                    row.TryGetValue(col.Field, out var rawVal);
                    var text = FormatCell(rawVal);
                    sb.Append("<td>");
                    sb.Append(WebUtility.HtmlEncode(text));
                    sb.Append("</td>");
                }
                sb.Append("</tr>");
            }

            sb.Append("</tbody></table>");
        }
        else
        {
            sb.Append("<p>Nenhum registro retornado para os filtros informados.</p>");
        }

        if (!string.IsNullOrWhiteSpace(data.Meta.DateWindowApplied))
        {
            sb.Append("<div class=\"footer-note\">Janela aplicada: ");
            sb.Append(WebUtility.HtmlEncode(data.Meta.DateWindowApplied));
            if (data.Meta.Truncated)
                sb.Append(" • Amostra truncada no limite de preview.");
            sb.Append("</div>");
        }

        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static string FormatCell(object? value) => value switch
    {
        null => string.Empty,
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        bool b => b ? "Sim" : "Não",
        double d => d.ToString("0.##", CultureInfo.InvariantCulture),
        decimal dec => dec.ToString("0.##", CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };
}
