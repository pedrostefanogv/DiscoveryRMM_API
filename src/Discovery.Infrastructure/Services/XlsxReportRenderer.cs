using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services;

public class XlsxReportRenderer : IReportRenderer
{
    public ReportFormat Format => ReportFormat.Xlsx;

    public Task<ReportDocument> RenderAsync(ReportRenderContext context, ReportQueryResult data, CancellationToken cancellationToken = default)
    {
        var columns = ResolveColumns(context.LayoutJson, data.Columns);
        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("Report");

        worksheet.Cell(1, 1).Value = context.Title;
        worksheet.Cell(1, 1).Style.Font.Bold = true;
        worksheet.Cell(1, 1).Style.Font.FontSize = 14;

        if (!string.IsNullOrWhiteSpace(context.Subtitle))
        {
            worksheet.Cell(2, 1).Value = context.Subtitle;
            worksheet.Cell(2, 1).Style.Font.Italic = true;
            worksheet.Cell(2, 1).Style.Font.FontSize = 11;
        }

        var headerRow = string.IsNullOrWhiteSpace(context.Subtitle) ? 3 : 4;
        var primaryHex = BrandingSettingsValidator.NormalizeHexOrNull(context.Branding?.PrimaryColor) ?? "#0F4C81";
        XLColor headerFill;
        try { headerFill = XLColor.FromHtml(primaryHex); }
        catch { headerFill = XLColor.FromHtml("#0F4C81"); }

        for (var columnIndex = 0; columnIndex < columns.Count; columnIndex++)
        {
            var cell = worksheet.Cell(headerRow, columnIndex + 1);
            cell.Value = SanitizeExcelText(columns[columnIndex].Header);
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = headerFill;
        }

        // Freeze header rows and enable AutoFilter for executive usability.
        worksheet.SheetView.FreezeRows(headerRow);

        var rowNumber = headerRow + 1;
        foreach (var row in data.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            for (var columnIndex = 0; columnIndex < columns.Count; columnIndex++)
            {
                var col = columns[columnIndex];
                row.TryGetValue(col.Field, out var value);
                var formatted = FormatCellValue(value, col.Format);
                var cell = worksheet.Cell(rowNumber, columnIndex + 1);

                // bytes/percent nao existem como formato padrao simples quando texto;
                // demais formatos ficam como valor nativo para soma/ordenacao/pivo.
                if (string.Equals(col.Format, "percent", StringComparison.OrdinalIgnoreCase) && value is not null && TryConvertToDecimal(value, out var pctVal))
                {
                    cell.Value = (double)(pctVal / 100m);
                    cell.Style.NumberFormat.Format = "0.0%";
                }
                else if (UsesTextualFormat(col.Format))
                    cell.Value = SanitizeExcelText(formatted);
                else if (value is DateTime dt)
                    cell.Value = dt;
                else if (value is DateTimeOffset dto)
                    cell.Value = dto.DateTime;
                else if (value is decimal or double or float or int or long)
                    cell.Value = Convert.ToDouble(value);
                else
                    cell.Value = SanitizeExcelText(value?.ToString() ?? string.Empty);

                // Apply conditional formatting
                if (col.ConditionalFormat?.Rules is { Count: > 0 })
                {
                    foreach (var rule in col.ConditionalFormat.Rules)
                    {
                        if (!EvaluateCondition(rule.Operator, value, rule.Value))
                            continue;

                        if (!string.IsNullOrWhiteSpace(rule.BackgroundColor))
                        {
                            try { cell.Style.Fill.BackgroundColor = XLColor.FromHtml(rule.BackgroundColor); }
                            catch { /* ignore invalid color */ }
                        }
                        if (!string.IsNullOrWhiteSpace(rule.TextColor))
                        {
                            try { cell.Style.Font.FontColor = XLColor.FromHtml(rule.TextColor); }
                            catch { /* ignore invalid color */ }
                        }
                        break; // first match wins
                    }
                }
            }

            rowNumber++;
        }

        // Largura calculada a partir de uma amostra. AdjustToContents() mede
        // TODAS as celulas e fica caro (CPU/memoria) em inventarios grandes.
        const int widthSampleRows = 200;
        var lastDataRow = rowNumber - 1;
        var lastSampledRow = Math.Min(lastDataRow, headerRow + widthSampleRows);

        for (var colIndex = 0; colIndex < columns.Count; colIndex++)
        {
            var maxLength = columns[colIndex].Header?.Length ?? 0;
            for (var sampleRow = headerRow + 1; sampleRow <= lastSampledRow; sampleRow++)
            {
                var text = worksheet.Cell(sampleRow, colIndex + 1).GetFormattedString();
                if (text.Length > maxLength)
                    maxLength = text.Length;
            }

            worksheet.Column(colIndex + 1).Width = Math.Clamp(maxLength + 2, 10, 60);
        }

        if (columns.Count > 0 && lastDataRow >= headerRow)
        {
            worksheet.Range(headerRow, 1, lastDataRow, columns.Count).SetAutoFilter();
        }

        // Aba "Resumo" executiva com metadados e KPIs do layout (quando houver).
        var layout = ReportLayoutDefinitionParser.ParseOrDefault(context.LayoutJson);
        if (layout.Summaries is { Count: > 0 })
        {
            var summarySheet = workbook.Worksheets.Add("Resumo");
            summarySheet.Cell(1, 1).Value = SanitizeExcelText(context.Title);
            summarySheet.Cell(1, 1).Style.Font.Bold = true;
            summarySheet.Cell(1, 1).Style.Font.FontSize = 14;
            summarySheet.Cell(2, 1).Value = "Total de registros";
            summarySheet.Cell(2, 2).Value = data.Rows.Count;
            summarySheet.Cell(3, 1).Value = "Gerado em (UTC)";
            summarySheet.Cell(3, 2).Value = DateTime.UtcNow;

            summarySheet.Cell(5, 1).Value = "Indicador";
            summarySheet.Cell(5, 2).Value = "Valor";
            summarySheet.Range(5, 1, 5, 2).Style.Font.Bold = true;
            summarySheet.Range(5, 1, 5, 2).Style.Fill.BackgroundColor = headerFill;
            summarySheet.Range(5, 1, 5, 2).Style.Font.FontColor = XLColor.White;

            var sRow = 6;
            foreach (var summary in layout.Summaries)
            {
                var label = string.IsNullOrWhiteSpace(summary.Label) ? summary.Aggregate ?? "Métrica" : summary.Label;
                var computed = ReportAggregateCalculator.Compute(summary.Aggregate, summary.Field, summary.Condition, data.Rows);
                summarySheet.Cell(sRow, 1).Value = SanitizeExcelText(label);
                if (computed is decimal d) summarySheet.Cell(sRow, 2).Value = (double)d;
                else if (computed is double dbl) summarySheet.Cell(sRow, 2).Value = dbl;
                else if (computed is int i) summarySheet.Cell(sRow, 2).Value = i;
                else if (computed is long l) summarySheet.Cell(sRow, 2).Value = l;
                else summarySheet.Cell(sRow, 2).Value = SanitizeExcelText(computed?.ToString() ?? "-");
                sRow++;
            }

            summarySheet.Column(1).Width = 36;
            summarySheet.Column(2).Width = 24;
            summarySheet.Position = 1;
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        return Task.FromResult(new ReportDocument
        {
            Content = stream.ToArray(),
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            FileExtension = "xlsx"
        });
    }

    private static bool UsesTextualFormat(string? format)
        => string.Equals(format, "bytes", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Remove caracteres de controle XML invalidos (evita XLSX corrompido) e
    /// neutraliza formula injection em celulas texto.
    /// </summary>
    private static string SanitizeExcelText(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var buffer = new char[value.Length];
        var idx = 0;
        foreach (var ch in value)
        {
            if (ch is '\t' or '\n' or '\r' || (ch >= 0x20 && ch != 0xFFFE && ch != 0xFFFF))
                buffer[idx++] = ch;
        }

        var cleaned = idx == value.Length ? value : new string(buffer, 0, idx);
        if (cleaned.Length == 0)
            return string.Empty;

        var trimmed = cleaned.TrimStart();
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '@')
            return "'" + cleaned;
        if (trimmed.Length > 0 && trimmed[0] == '-' && !decimal.TryParse(
            trimmed,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out _))
            return "'" + cleaned;

        return cleaned;
    }

    private static string FormatCellValue(object? value, string? format)
    {
        if (value is null) return string.Empty;
        if (string.Equals(format, "datetime", StringComparison.OrdinalIgnoreCase) && value is DateTime dt)
            return dt.ToString("yyyy-MM-dd HH:mm:ss");
        if (string.Equals(format, "bytes", StringComparison.OrdinalIgnoreCase) && TryConvertToDecimal(value, out var b))
            return FormatBytes(b);
        if (string.Equals(format, "percent", StringComparison.OrdinalIgnoreCase) && TryConvertToDecimal(value, out var p))
            return $"{p:F1}%";
        return value.ToString() ?? string.Empty;
    }

    private static string FormatBytes(decimal bytes)
    {
        if (bytes >= 1_099_511_627_776m) return $"{bytes / 1_099_511_627_776m:F1} TB";
        if (bytes >= 1_073_741_824m) return $"{bytes / 1_073_741_824m:F1} GB";
        if (bytes >= 1_048_576m) return $"{bytes / 1_048_576m:F1} MB";
        if (bytes >= 1_024m) return $"{bytes / 1_024m:F1} KB";
        return $"{bytes:F0} B";
    }

    private static bool TryConvertToDecimal(object value, out decimal decimalValue)
    {
        switch (value)
        {
            case decimal d: decimalValue = d; return true;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d): decimalValue = (decimal)d; return true;
            case float f when !float.IsNaN(f) && !float.IsInfinity(f): decimalValue = (decimal)f; return true;
            case int i: decimalValue = i; return true;
            case long l: decimalValue = l; return true;
            case JsonElement je when je.ValueKind == JsonValueKind.Number && je.TryGetDecimal(out var jd):
                decimalValue = jd;
                return true;
            case JsonElement je when je.ValueKind == JsonValueKind.String &&
                decimal.TryParse(je.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var js):
                decimalValue = js;
                return true;
            case string s when decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed):
                decimalValue = parsed;
                return true;
            default: decimalValue = 0; return false;
        }
    }

    private static bool EvaluateCondition(string? op, object? left, object? right)
    {
        if (op is null || left is null || right is null) return false;
        var rightStr = right is JsonElement je ? je.ToString() : right.ToString();
        if (string.Equals(op, "eq", StringComparison.OrdinalIgnoreCase))
            return string.Equals(left.ToString(), rightStr, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(op, "ne", StringComparison.OrdinalIgnoreCase))
            return !string.Equals(left.ToString(), rightStr, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(op, "contains", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrEmpty(rightStr) &&
                   (left.ToString()?.Contains(rightStr, StringComparison.OrdinalIgnoreCase) ?? false);
        if (TryConvertToDecimal(left, out var ln) && TryConvertToDecimal(right, out var rn))
        {
            return op.ToLowerInvariant() switch
            {
                "lt" => ln < rn, "lte" => ln <= rn,
                "gt" => ln > rn, "gte" => ln >= rn,
                _ => false
            };
        }
        return false;
    }

    private static IReadOnlyList<ReportColumnProjection> ResolveColumns(string? layoutJson, IReadOnlyList<string> fallbackColumns)
    {
        var layout = ReportLayoutDefinitionParser.ParseOrDefault(layoutJson);

        if (layout.Columns is { Count: > 0 })
        {
            var directColumns = layout.Columns
                .Where(column => !string.IsNullOrWhiteSpace(column.Field))
                .Select(column => new ReportColumnProjection(column.Field!, ResolveHeader(column), column.Format, column.ConditionalFormat))
                .ToList();

            if (directColumns.Count > 0)
                return directColumns;
        }

        if (layout.Sections is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sectionColumns = new List<ReportColumnProjection>();

            foreach (var section in layout.Sections)
            {
                if (section.Columns is not { Count: > 0 })
                    continue;

                foreach (var column in section.Columns)
                {
                    if (string.IsNullOrWhiteSpace(column.Field) || !seen.Add(column.Field))
                        continue;

                    sectionColumns.Add(new ReportColumnProjection(column.Field, ResolveHeader(column), column.Format, column.ConditionalFormat));
                }
            }

            if (sectionColumns.Count > 0)
                return sectionColumns;
        }

        return fallbackColumns.Select(column => new ReportColumnProjection(column, column, null, null)).ToList();
    }

    private static string ResolveHeader(ReportLayoutColumnDefinition column)
    {
        var header = string.IsNullOrWhiteSpace(column.DisplayHeader) ? column.Field : column.DisplayHeader;
        return string.IsNullOrWhiteSpace(header) ? string.Empty : header;
    }

    private sealed record ReportColumnProjection(string Field, string Header, string? Format = null, ReportLayoutConditionalFormat? ConditionalFormat = null);
}
