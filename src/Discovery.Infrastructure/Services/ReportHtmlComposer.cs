using System.Globalization;
using System.Text;
using System.Text.Json;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services;

public class ReportHtmlComposer : IReportHtmlComposer
{
    private const int DefaultPortraitRowsPerPage = 32;
    private const int DefaultLandscapeRowsPerPage = 24;

    public string Compose(ReportRenderContext context, ReportQueryResult data)
    {
        var layout = ReportLayoutDefinitionParser.ParseOrDefault(context.LayoutJson);
        var columns = ResolveColumns(layout, data);
        var rowsPerPage = ResolveRowsPerPage(layout);
        var branding = context.Branding;
        var brandName = branding is not null
            ? FirstNonEmpty(branding.ApplicationName, branding.CompanyName, "Discovery RMM")!
            : "Discovery RMM";
        var brandLogoRaw = branding is not null ? FirstNonEmpty(branding.LogoLightUrl, branding.LogoUrl) : null;
        var brandLogo = BrandingSettingsValidator.IsSafeAssetOrExternalUrl(brandLogoRaw) ? brandLogoRaw : null;
        var brandPrimaryColor = branding is not null ? BrandingSettingsValidator.NormalizeHexOrNull(branding.PrimaryColor) : null;
        var brandSecondaryColor = branding is not null ? BrandingSettingsValidator.NormalizeHexOrNull(branding.SecondaryColor) : null;

        var generatedAtUtc = DateTime.UtcNow;
        var generatedFooterText = BuildGeneratedFooterText(data.Rows.Count, generatedAtUtc, brandName);
        var generatedFooterHtml = BuildGeneratedFooter(generatedFooterText);
        var rawLogoUrl = FirstNonEmpty(layout.LogoUrl, layout.Style?.LogoUrl, brandLogo);
        var logoUrl = BrandingSettingsValidator.IsSafeAssetOrExternalUrl(rawLogoUrl) ? rawLogoUrl : null;
        var style = layout.Style ?? new ReportLayoutStyleDefinition();
        var alternateRowBackground = ResolveAlternateRowBackground(style);

        // Computed fields — apply before anything else that reads data
        var enrichedRows = BuildComputedRows(layout, data.Rows);
        var enrichedData = new ReportQueryResult { Columns = data.Columns, Rows = enrichedRows };

        var content = string.IsNullOrWhiteSpace(layout.GroupBy)
            ? BuildUngroupedContent(layout, columns, enrichedRows, rowsPerPage)
            : BuildGroupedSections(layout, columns, enrichedRows, rowsPerPage);

        var subtitleHtml = string.IsNullOrWhiteSpace(context.Subtitle)
            ? string.Empty
            : $"<p class=\"report-subtitle\">{HtmlEscape(context.Subtitle)}</p>";

        var logoHtml = string.IsNullOrWhiteSpace(logoUrl)
            ? string.Empty
            : $"<img class=\"report-logo\" src=\"{HtmlAttributeEscape(logoUrl)}\" alt=\"logo\" />";

        // Cover page (before the shell)
        var coverPageHtml = BuildCoverPage(layout, context, enrichedRows.Count, logoUrl, style, brandName);

        // Table of Contents
        var tocHtml = BuildTableOfContents(layout);

        // Charts
        var chartsHtml = BuildChartsSection(layout, enrichedData);

        // Page header/footer
        var pageHeaderCssContent = BuildPageHeaderCssContent(layout);
        var pageFooterCssContent = BuildPageFooterCssContent(layout, generatedFooterText);

        // Watermark
        var watermarkHtml = BuildWatermark(layout, brandLogo);

        return $$"""
            <!DOCTYPE html>
            <html>
            <head>
                <meta charset="utf-8">
                <style>
                    :root {
                        --report-primary: {{CssValueOrDefault(style.PrimaryColor, brandPrimaryColor, "#0f4c81")}};
                        --report-header-bg: {{CssValueOrDefault(style.HeaderBackgroundColor, style.PrimaryColor, brandPrimaryColor, "#0f4c81")}};
                        --report-header-text: {{CssValueOrDefault(style.HeaderTextColor, "#ffffff")}};
                        --report-alt-row: {{alternateRowBackground}};
                        --report-border: {{CssValueOrDefault(style.BorderColor, "#d9e2ec")}};
                        --report-muted: {{CssValueOrDefault(style.SecondaryColor, brandSecondaryColor, "#52606d")}};
                        --report-font: {{CssValueOrDefault(style.FontFamily, "Arial, sans-serif")}};
                    }

                    @page {
                        size: A4 {{(string.Equals(layout.Orientation, "landscape", StringComparison.OrdinalIgnoreCase) ? "landscape" : "portrait")}};
                        margin: 12mm 8mm 13mm 8mm;
                        @top-center { content: {{pageHeaderCssContent}}; font-size: 9px; color: var(--report-muted); }
                        @bottom-center { content: {{pageFooterCssContent}}; font-size: 9px; color: var(--report-muted); }
                    }

                    * { box-sizing: border-box; }
                    body { font-family: var(--report-font); margin: 0; color: #1f2933; background: #ffffff; position: relative; }
                    .report-shell { width: 100%; padding: 0; margin: 0; }
                    .report-header { display:flex; justify-content:space-between; align-items:flex-start; gap:16px; border-bottom:2.5px solid var(--report-primary); padding-bottom:8px; margin-bottom:12px; }
                    .report-title { margin:0; color:var(--report-primary); font-size:20px; line-height:1.2; }
                    .report-subtitle { margin:4px 0 0; color:var(--report-muted); font-size:11.5px; }
                    .report-logo { max-height: {{Math.Clamp(style.LogoMaxHeightPx ?? 48, 24, 180)}}px; max-width:200px; object-fit:contain; }
                    .report-group { margin: 12px 0 16px; page-break-inside: auto; break-inside: auto; }
                    .report-group-title { margin: 0 0 6px; font-size: 15px; color: var(--report-primary); }
                    .report-group-meta { margin: 0 0 8px; color: var(--report-muted); font-size: 11px; }
                    .details-grid { display:grid; grid-template-columns: repeat(auto-fit, minmax(150px, 1fr)); gap: 8px; margin: 8px 0 10px; }
                    .detail-card { padding: 7px 10px; border:1px solid var(--report-border); border-radius:8px; background:#fff; }
                    .detail-label { font-size:10px; color:var(--report-muted); text-transform:uppercase; letter-spacing:0.04em; }
                    .detail-value { margin-top:4px; font-size:14px; font-weight:700; }
                    table { width:100%; border-collapse:collapse; table-layout:auto; margin-top:6px; }
                    thead { display: table-header-group; }
                    tfoot { display: table-footer-group; }
                    tr { break-inside: avoid; page-break-inside: avoid; }
                    th, td { border:1px solid var(--report-border); padding:5px 7px; font-size:10.5px; line-height:1.35; text-align:left; vertical-align:top; overflow-wrap:break-word; word-break:normal; }
                    th { background:var(--report-header-bg); color:var(--report-header-text); font-weight:700; white-space:nowrap; }
                    table.table-dense th, table.table-dense td { padding:4px 5px; font-size:9.5px; line-height:1.3; }
                    table.table-dense th { white-space:normal; overflow-wrap:normal; word-break:keep-all; }
                    tbody tr:nth-child(even) { background:var(--report-alt-row); }
                    .table-empty-cell { text-align:center; color:var(--report-muted); font-style:italic; padding:10px; }
                    .section-caption { margin: 12px 0 4px; color: var(--report-muted); font-size:10.5px; font-weight:700; text-transform:uppercase; letter-spacing:0.04em; break-after:avoid; page-break-after:avoid; }
                    .report-page-break { height: 0; margin: 0; border: 0; }
                    .report-generated-footer { margin-top: 12px; padding-top: 8px; border-top: 1px solid var(--report-border); color: var(--report-muted); font-size: 10px; font-style: italic; display: flex; justify-content: space-between; gap: 12px; flex-wrap: wrap; }

                    @media print {
                        .report-shell { max-width: none; width: 100%; padding: 0; margin: 0; }
                        .report-page-break { page-break-after: always; break-after: page; }
                    }

                    @media screen {
                        .report-shell { width: 100%; max-width: none; margin: 0; padding: 12px 16px; }
                        .report-page-break { border-top: 1px dashed var(--report-border); margin: 14px 0; }
                    }

                    /* Cover page */
                    .report-cover { page-break-after: always; display:flex; flex-direction:column; justify-content:center; align-items:center; min-height:90vh; text-align:center; }
                    .report-cover-title { font-size:36px; color:var(--report-primary); margin-bottom:16px; }
                    .report-cover-subtitle { font-size:16px; color:var(--report-muted); margin-bottom:40px; }
                    .report-cover-meta { font-size:12px; color:var(--report-muted); line-height:1.8; }
                    .report-cover-logo { max-height:80px; max-width:280px; margin-bottom:30px; }

                    /* TOC */
                    .report-toc { page-break-after: always; }
                    .report-toc-title { font-size:22px; color:var(--report-primary); border-bottom:2px solid var(--report-primary); padding-bottom:8px; margin-bottom:16px; }
                    .report-toc-item { display:flex; justify-content:space-between; padding:6px 0; font-size:13px; }
                    .report-toc-item-level1 { font-weight:700; }
                    .report-toc-item-level2 { padding-left:20px; }

                    /* Charts */
                    .report-charts { margin: 20px 0; page-break-inside: avoid; }
                    .report-chart { margin: 16px 0; text-align:center; }
                    .report-chart-title { font-size:14px; font-weight:700; margin-bottom:8px; color:var(--report-primary); }
                    .report-chart img { max-width:100%; height:auto; }

                    /* Watermark */
                    .report-watermark { position:fixed; top:0; left:0; width:100%; height:100%; pointer-events:none; z-index:-1; display:flex; align-items:center; justify-content:center; overflow:hidden; }
                    .report-watermark-text { font-size:{{layout.Watermark?.FontSize ?? 120}}px; color:{{CssValueOrDefault(layout.Watermark?.Color, "#000000")}}; transform:rotate({{layout.Watermark?.Angle ?? -45}}deg); white-space:nowrap; }
                    .report-watermark-image { width:70%; height:70%; object-fit:contain; }
                    .report-watermark-image-cover { width:100%; height:100%; object-fit:cover; }
                </style>
            </head>
            <body>
                {{coverPageHtml}}
                {{tocHtml}}
                {{watermarkHtml}}
                <div class="report-shell">
                    <div class="report-header">
                        <div>
                            <h1 class="report-title">{{HtmlEscape(context.Title)}}</h1>
                            {{subtitleHtml}}
                        </div>
                        {{logoHtml}}
                    </div>
                    {{chartsHtml}}
                    {{content}}
                    {{generatedFooterHtml}}
                </div>
            </body>
            </html>
            """;
    }

    private static string BuildGroupedSections(ReportLayoutDefinition layout, IReadOnlyList<ReportLayoutColumn> columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int rowsPerPage)
    {
        if (layout.GroupLevels is { Count: > 0 })
            return BuildNestedGroupedSections(layout, columns, rows, rowsPerPage, layout.GroupLevels, 0);

        var grouped = rows.GroupBy(row => GetGroupValue(row, layout.GroupBy!)).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);
        var builder = new StringBuilder();
        foreach (var group in grouped)
        {
            var groupRows = group.ToList();
            var title = BuildGroupTitle(layout, group.Key, groupRows.Count);
            builder.Append("<section class=\"report-group\">");
            builder.Append($"<h2 class=\"report-group-title\">{HtmlEscape(title)}</h2>");
            builder.Append($"<p class=\"report-group-meta\">{groupRows.Count} registro(s)</p>");
            builder.Append(BuildDetailsGrid(layout.GroupDetails, groupRows.FirstOrDefault()));
            if (layout.GroupSummaries is { Count: > 0 })
                builder.Append(BuildSummaryCards(layout.GroupSummaries, groupRows));
            AppendMainAndSectionTables(builder, layout, FilterColumnsForGrouping(columns, layout), groupRows, deduplicateMainRows: true, rowsPerPage);
            builder.Append("</section>");
        }

        return builder.ToString();
    }

    private static string BuildNestedGroupedSections(ReportLayoutDefinition layout, IReadOnlyList<ReportLayoutColumn> columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int rowsPerPage, IReadOnlyList<ReportLayoutGroupLevelDefinition> levels, int levelIndex)
    {
        if (levelIndex >= levels.Count)
        {
            return BuildUngroupedContent(layout, columns, rows, rowsPerPage);
        }

        var level = levels[levelIndex];
        var field = level.Field;
        if (string.IsNullOrWhiteSpace(field))
            return BuildUngroupedContent(layout, columns, rows, rowsPerPage);

        var grouped = rows.GroupBy(row => GetGroupValue(row, field))
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

        var builder = new StringBuilder();
        foreach (var group in grouped)
        {
            var groupRows = group.ToList();
            var titleTemplate = level.TitleTemplate ?? "{{value}} ({{count}})";
            var title = titleTemplate
                .Replace("{{value}}", group.Key ?? "Nao informado", StringComparison.OrdinalIgnoreCase)
                .Replace("{{count}}", groupRows.Count.ToString(), StringComparison.OrdinalIgnoreCase);

            builder.Append("<section class=\"report-group\">");
            builder.Append($"<h2 class=\"report-group-title\">{HtmlEscape(title)}</h2>");
            builder.Append($"<p class=\"report-group-meta\">{groupRows.Count} registro(s)</p>");

            // Show group details for the first level only (leaf levels use standard columns)
            if (levelIndex == 0 && layout.GroupDetails is { Count: > 0 })
                builder.Append(BuildDetailsGrid(layout.GroupDetails, groupRows.FirstOrDefault()));

            if (layout.GroupSummaries is { Count: > 0 })
                builder.Append(BuildSummaryCards(layout.GroupSummaries, groupRows));

            // Recurse or render leaf
            if (levelIndex + 1 < levels.Count)
            {
                builder.Append(BuildNestedGroupedSections(layout, columns, groupRows, rowsPerPage, levels, levelIndex + 1));
            }
            else
            {
                AppendMainAndSectionTables(builder, layout, FilterColumnsForGrouping(columns, layout), groupRows, deduplicateMainRows: true, rowsPerPage);
            }

            builder.Append("</section>");
        }

        return builder.ToString();
    }

    private static string BuildUngroupedContent(ReportLayoutDefinition layout, IReadOnlyList<ReportLayoutColumn> columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int rowsPerPage)
    {
        var builder = new StringBuilder();
        if (layout.Summaries is { Count: > 0 })
            builder.Append(BuildSummaryCards(layout.Summaries, rows));
        AppendMainAndSectionTables(builder, layout, columns, rows, deduplicateMainRows: false, rowsPerPage);
        return builder.ToString();
    }

    private static void AppendMainAndSectionTables(StringBuilder builder, ReportLayoutDefinition layout, IReadOnlyList<ReportLayoutColumn> mainColumns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, bool deduplicateMainRows, int rowsPerPage)
    {
        if (mainColumns.Count > 0)
        {
            var mainRows = deduplicateMainRows
                ? DistinctRowsForColumns(rows, mainColumns)
                : rows;
            builder.Append(BuildSingleTable(mainColumns, mainRows, rowsPerPage));
        }

        if (layout.Sections is { Count: > 0 })
            builder.Append(BuildSectionTables(layout, rows, rowsPerPage));
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> DistinctRowsForColumns(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, IReadOnlyList<ReportLayoutColumn> columns)
    {
        if (rows.Count <= 1 || columns.Count == 0)
            return rows;

        var deduplicated = new List<IReadOnlyDictionary<string, object?>>(rows.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            var key = BuildRowDistinctKey(row, columns);
            if (seen.Add(key))
                deduplicated.Add(row);
        }

        return deduplicated;
    }

    private static string BuildRowDistinctKey(IReadOnlyDictionary<string, object?> row, IReadOnlyList<ReportLayoutColumn> columns)
    {
        var builder = new StringBuilder();
        foreach (var column in columns)
        {
            row.TryGetValue(column.Field, out var value);
            var normalized = NormalizeDistinctValue(value);
            builder.Append(normalized.Length).Append(':').Append(normalized).Append('|');
        }

        return builder.ToString();
    }

    private static string NormalizeDistinctValue(object? value)
    {
        return value switch
        {
            null => "<null>",
            DateTime dt => dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty
        };
    }

    private static string BuildSectionTables(ReportLayoutDefinition layout, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int rowsPerPage)
    {
        if (layout.Sections is not { Count: > 0 })
            return string.Empty;

        var builder = new StringBuilder();
        foreach (var section in layout.Sections)
        {
            var columns = (section.Columns ?? [])
                .Where(column => !string.IsNullOrWhiteSpace(column.Field))
                .Select(column => new ReportLayoutColumn(column.Field!, ResolveDisplayHeader(column), column.Format, section.Title, column.ConditionalFormat))
                .ToList();

            if (columns.Count == 0)
                continue;

            var sectionRows = DistinctRowsForColumns(FilterNonEmptyRowsForColumns(rows, columns), columns);
            builder.Append(BuildSingleTable(columns, sectionRows, rowsPerPage));
        }

        return builder.ToString();
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> FilterNonEmptyRowsForColumns(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<ReportLayoutColumn> columns)
    {
        if (rows.Count == 0 || columns.Count == 0)
            return rows;

        var filtered = new List<IReadOnlyDictionary<string, object?>>(rows.Count);
        foreach (var row in rows)
        {
            var hasAnyValue = false;
            foreach (var column in columns)
            {
                if (row.TryGetValue(column.Field, out var value) && value is not null)
                {
                    if (value is not string s || !string.IsNullOrWhiteSpace(s))
                    {
                        hasAnyValue = true;
                        break;
                    }
                }
            }

            if (hasAnyValue)
                filtered.Add(row);
        }

        return filtered;
    }

    private static string BuildDetailsGrid(IReadOnlyList<ReportLayoutColumnDefinition>? details, IReadOnlyDictionary<string, object?>? row)
    {
        if (details is not { Count: > 0 } || row is null)
            return string.Empty;

        var cards = details
            .Where(detail => !string.IsNullOrWhiteSpace(detail.Field))
            .Select(detail =>
            {
                row.TryGetValue(detail.Field!, out var value);
                var header = ResolveDisplayHeader(detail);
                return $$"""
                    <div class="detail-card">
                        <div class="detail-label">{{HtmlEscape(header)}}</div>
                        <div class="detail-value">{{HtmlEscape(FormatValue(value, detail.Format))}}</div>
                    </div>
                    """;
            })
            .ToList();

        if (cards.Count == 0)
            return string.Empty;

        return $$"""
            <div class="details-grid">
                {{string.Join(string.Empty, cards)}}
            </div>
            """;
    }

    private static string BuildSingleTable(IReadOnlyList<ReportLayoutColumn> columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int rowsPerPage)
    {
        var safeRowsPerPage = Math.Clamp(rowsPerPage, 10, 200);
        var totalPages = rows.Count == 0 ? 1 : (int)Math.Ceiling(rows.Count / (double)safeRowsPerPage);
        var baseCaption = columns.Select(column => column.SectionTitle).FirstOrDefault(title => !string.IsNullOrWhiteSpace(title));
        var builder = new StringBuilder();

        if (rows.Count == 0)
        {
            builder.Append(BuildTablePage(columns, rows, baseCaption));
            return builder.ToString();
        }

        for (var pageIndex = 0; pageIndex < totalPages; pageIndex++)
        {
            var start = pageIndex * safeRowsPerPage;
            var pageSize = Math.Min(safeRowsPerPage, rows.Count - start);
            var chunk = new List<IReadOnlyDictionary<string, object?>>(pageSize);
            for (var i = 0; i < pageSize; i++)
                chunk.Add(rows[start + i]);
            var caption = baseCaption;
            if (totalPages > 1)
            {
                var pageLabel = $"Pagina {pageIndex + 1}/{totalPages}";
                caption = string.IsNullOrWhiteSpace(caption) ? pageLabel : $"{caption} - {pageLabel}";
            }

            builder.Append(BuildTablePage(columns, chunk, caption));
            if (pageIndex < totalPages - 1)
                builder.Append("<div class=\"report-page-break\"></div>");
        }

        return builder.ToString();
    }

    private static string BuildTablePage(IReadOnlyList<ReportLayoutColumn> columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, string? caption)
    {
        var tableClassAttr = columns.Count >= 9 ? " class=\"table-dense\"" : string.Empty;
        var headers = string.Join(string.Empty, columns.Select(column => $"<th>{HtmlEscape(column.Header)}</th>"));
        var captionHtml = string.IsNullOrWhiteSpace(caption) ? string.Empty : $"<div class=\"section-caption\">{HtmlEscape(caption)}</div>";
        var rowsHtml = rows.Count == 0
            ? $"<tr><td class=\"table-empty-cell\" colspan=\"{Math.Max(1, columns.Count)}\">Nenhum registro encontrado para esta seção.</td></tr>"
            : string.Join("\n", rows.Select(row =>
            {
                var cells = columns.Select(column =>
                {
                    row.TryGetValue(column.Field, out var value);
                    var formattedValue = FormatValue(value, column.Format);
                    var style = ResolveConditionalCellStyle(column.ConditionalFormat, value);
                    var icon = ResolveConditionalIcon(column.ConditionalFormat, value);
                    var displayValue = string.IsNullOrWhiteSpace(icon) ? formattedValue : $"{icon} {formattedValue}";
                    // styleAttr e construido a partir de cores do LayoutJson. Como o
                    // layout pode nao ter passado pelo ReportLayoutValidator, o valor e
                    // escapado para nao permitir quebra do atributo (XSS por atributo).
                    var styleAttr = string.IsNullOrWhiteSpace(style) ? "" : $" style=\"{HtmlAttributeEscape(style)}\"";
                    return $"<td{styleAttr}>{HtmlEscape(displayValue)}</td>";
                });
                return $"<tr>{string.Join(string.Empty, cells)}</tr>";
            }));

        return $$"""
            {{captionHtml}}
            <table{{tableClassAttr}}>
                <thead>
                    <tr>{{headers}}</tr>
                </thead>
                <tbody>
                    {{rowsHtml}}
                </tbody>
            </table>
            """;
    }

    private static IReadOnlyList<ReportLayoutColumn> ResolveColumns(ReportLayoutDefinition layout, ReportQueryResult data)
    {
        if (layout.Columns is { Count: > 0 })
        {
            var directColumns = layout.Columns
                .Where(column => !string.IsNullOrWhiteSpace(column.Field))
                .Select(column => new ReportLayoutColumn(column.Field!, ResolveDisplayHeader(column), column.Format, null, column.ConditionalFormat))
                .ToList();

            if (directColumns.Count > 0)
                return directColumns;
        }

        return data.Columns.Select(column => new ReportLayoutColumn(column, column, null, null)).ToList();
    }

    private static string BuildSummaryCards(IReadOnlyList<ReportLayoutSummaryDefinition> summaries, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        var items = summaries.Select(summary => BuildSummaryCard(summary, rows)).Where(item => item is not null).Cast<string>().ToList();
        if (items.Count == 0)
            return string.Empty;

        return $$"""
            <div style="display:flex;gap:12px;flex-wrap:wrap;margin:10px 0 16px;">
                {{string.Join(string.Empty, items)}}
            </div>
            """;
    }

    private static string? BuildSummaryCard(ReportLayoutSummaryDefinition summary, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        var label = string.IsNullOrWhiteSpace(summary.Label) ? summary.Aggregate ?? "Summary" : summary.Label;
        var value = ComputeSummaryValue(summary, rows);
        if (value is null)
            return null;

        return $$"""
            <div style="min-width:140px;padding:10px 12px;border:1px solid var(--report-border);border-radius:10px;background:#fff;">
                <div style="font-size:11px;color:var(--report-muted);text-transform:uppercase;letter-spacing:0.04em;">{{HtmlEscape(label)}}</div>
                <div style="margin-top:6px;font-size:20px;font-weight:700;color:var(--report-primary);">{{HtmlEscape(FormatValue(value, summary.Format))}}</div>
            </div>
            """;
    }

    // As agregacoes ficam em ReportAggregateCalculator (Core) para os tres
    // renderers compartilharem a mesma semantica.
    private static object? ComputeSummaryValue(ReportLayoutSummaryDefinition summary, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
        => ReportAggregateCalculator.Compute(summary.Aggregate, summary.Field, summary.Condition, rows);

    private static string? ResolveConditionalCellStyle(ReportLayoutConditionalFormat? conditionalFormat, object? value)
    {
        if (conditionalFormat?.Rules is not { Count: > 0 })
            return null;

        foreach (var rule in conditionalFormat.Rules)
        {
            if (EvaluateCondition(rule.Operator, value, rule.Value))
            {
                var parts = new List<string>();
                var bg = BrandingSettingsValidator.NormalizeHexOrNull(rule.BackgroundColor);
                if (bg is not null)
                    parts.Add($"background-color:{bg}");
                var fg = BrandingSettingsValidator.NormalizeHexOrNull(rule.TextColor);
                if (fg is not null)
                    parts.Add($"color:{fg}");
                return parts.Count > 0 ? string.Join(";", parts) : null;
            }
        }

        return null;
    }

    private static string? ResolveConditionalIcon(ReportLayoutConditionalFormat? conditionalFormat, object? value)
    {
        if (conditionalFormat?.Rules is not { Count: > 0 })
            return null;

        foreach (var rule in conditionalFormat.Rules)
        {
            if (EvaluateCondition(rule.Operator, value, rule.Value) && !string.IsNullOrWhiteSpace(rule.Icon))
                return rule.Icon;
        }

        return null;
    }

    private static bool EvaluateCondition(string? op, object? left, object? right)
    {
        if (op is null || left is null || right is null) return false;

        var rightStr = right is System.Text.Json.JsonElement je ? je.ToString() : right.ToString();
        if (string.Equals(op, "eq", StringComparison.OrdinalIgnoreCase))
            return string.Equals(left.ToString(), rightStr, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(op, "ne", StringComparison.OrdinalIgnoreCase))
            return !string.Equals(left.ToString(), rightStr, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(op, "contains", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrEmpty(rightStr) &&
                   (left.ToString()?.Contains(rightStr, StringComparison.OrdinalIgnoreCase) ?? false);

        if (TryConvertToDecimal(left, out var leftNum) && TryConvertToDecimal(right, out var rightNum))
        {
            return op.ToLowerInvariant() switch
            {
                "lt" => leftNum < rightNum,
                "lte" => leftNum <= rightNum,
                "gt" => leftNum > rightNum,
                "gte" => leftNum >= rightNum,
                _ => false
            };
        }

        return false;
    }

    private static IReadOnlyList<ReportLayoutColumn> FilterColumnsForGrouping(IReadOnlyList<ReportLayoutColumn> columns, ReportLayoutDefinition layout)
    {
        if (!layout.HideGroupColumn || string.IsNullOrWhiteSpace(layout.GroupBy))
            return columns;
        var filtered = columns.Where(column => !string.Equals(column.Field, layout.GroupBy, StringComparison.OrdinalIgnoreCase)).ToList();
        return filtered.Count == 0 ? columns : filtered;
    }

    private static bool TryConvertToDecimal(object value, out decimal decimalValue)
    {
        switch (value)
        {
            case decimal currentDecimal:
                decimalValue = currentDecimal;
                return true;
            case double currentDouble when !double.IsNaN(currentDouble) && !double.IsInfinity(currentDouble):
                decimalValue = Convert.ToDecimal(currentDouble);
                return true;
            case float currentFloat when !float.IsNaN(currentFloat) && !float.IsInfinity(currentFloat):
                decimalValue = Convert.ToDecimal(currentFloat);
                return true;
            case int currentInt:
                decimalValue = currentInt;
                return true;
            case long currentLong:
                decimalValue = currentLong;
                return true;
            case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetDecimal(out var jsonDecimal):
                decimalValue = jsonDecimal;
                return true;
            case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String &&
                decimal.TryParse(je.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var jsonStrDecimal):
                decimalValue = jsonStrDecimal;
                return true;
            case string currentString when decimal.TryParse(currentString, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsed):
                decimalValue = parsed;
                return true;
            default:
                decimalValue = 0;
                return false;
        }
    }

    private static string FormatValue(object? value, string? format)
    {
        if (value is null)
            return string.Empty;

        if (string.Equals(format, "bytes", StringComparison.OrdinalIgnoreCase) && TryConvertToDecimal(value, out var bytes))
            return FormatBytes(bytes);

        if (string.Equals(format, "percent", StringComparison.OrdinalIgnoreCase) && TryConvertToDecimal(value, out var pct))
            return $"{pct:F1}%";

        if (value is DateTime dateTime)
            return string.Equals(format, "datetime", StringComparison.OrdinalIgnoreCase) ? dateTime.ToString("yyyy-MM-dd HH:mm:ss") : dateTime.ToString("yyyy-MM-dd");
        if (value is DateTimeOffset dateTimeOffset)
            return string.Equals(format, "datetime", StringComparison.OrdinalIgnoreCase) ? dateTimeOffset.ToString("yyyy-MM-dd HH:mm:ss zzz") : dateTimeOffset.ToString("yyyy-MM-dd");
        if (value is decimal decimalValue && string.Equals(format, "number", StringComparison.OrdinalIgnoreCase))
            return decimalValue.ToString("0.##");
        if (value is double doubleValue && string.Equals(format, "number", StringComparison.OrdinalIgnoreCase))
            return doubleValue.ToString("0.##");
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

    private static string BuildGroupTitle(ReportLayoutDefinition layout, string? key, int count)
    {
        var value = string.IsNullOrWhiteSpace(key) ? "Nao informado" : key;
        if (!string.IsNullOrWhiteSpace(layout.GroupTitleTemplate))
        {
            return layout.GroupTitleTemplate!
                .Replace("{{value}}", value, StringComparison.OrdinalIgnoreCase)
                .Replace("{{count}}", count.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{value}", value, StringComparison.OrdinalIgnoreCase)
                .Replace("{count}", count.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        return string.IsNullOrWhiteSpace(layout.GroupTitlePrefix) ? value : $"{layout.GroupTitlePrefix} {value}";
    }

    private static string? GetGroupValue(IReadOnlyDictionary<string, object?> row, string groupBy)
        => row.TryGetValue(groupBy, out var value) ? value?.ToString() : null;

    private static string CssValueOrDefault(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return SanitizeCssValue(value);
        }

        return string.Empty;
    }

    /// <summary>
    /// Remove caracteres que permitiriam escapar do bloco &lt;style&gt;. O LayoutJson
    /// pode nao ter passado pelo ReportLayoutValidator, entao nenhum valor vindo
    /// dele pode ser injetado cru em CSS.
    /// </summary>
    private static string SanitizeCssValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var cleaned = value
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace("<", string.Empty, StringComparison.Ordinal)
            .Replace(">", string.Empty, StringComparison.Ordinal)
            .Replace(";", string.Empty, StringComparison.Ordinal)
            .Replace("{", string.Empty, StringComparison.Ordinal)
            .Replace("}", string.Empty, StringComparison.Ordinal);

        if (cleaned.Contains("url(", StringComparison.OrdinalIgnoreCase) ||
            cleaned.Contains("@import", StringComparison.OrdinalIgnoreCase) ||
            cleaned.Contains("expression(", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return cleaned.Trim();
    }

    private static string ResolveAlternateRowBackground(ReportLayoutStyleDefinition style)
    {
        if (style.ShowRowStripes is false)
            return "transparent";

        var rawColor = CssValueOrDefault(style.AlternateRowColor, "#f5f7fb");
        return TryParseHexColor(rawColor, out var red, out var green, out var blue)
            ? $"rgba({red}, {green}, {blue}, 0.35)"
            : rawColor;
    }

    private static bool TryParseHexColor(string? value, out int red, out int green, out int blue)
    {
        red = 0;
        green = 0;
        blue = 0;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var hex = value.Trim();
        if (!hex.StartsWith('#'))
            return false;

        if (hex.Length == 4)
        {
            hex = $"#{hex[1]}{hex[1]}{hex[2]}{hex[2]}{hex[3]}{hex[3]}";
        }

        if (hex.Length != 7)
            return false;

        return int.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out red)
            && int.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out green)
            && int.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out blue);
    }

    private static string HtmlAttributeEscape(string? text) => System.Net.WebUtility.HtmlEncode(text ?? string.Empty);
    private static string HtmlEscape(string? text) => System.Net.WebUtility.HtmlEncode(text ?? string.Empty);

    private static string ResolveDisplayHeader(ReportLayoutColumnDefinition column)
    {
        var display = column.DisplayHeader;
        return string.IsNullOrWhiteSpace(display) ? (column.Field ?? string.Empty) : display;
    }

    // Cover Page

    private static string BuildCoverPage(ReportLayoutDefinition layout, ReportRenderContext context, int rowCount, string? logoUrl, ReportLayoutStyleDefinition style, string brandName)
    {
        if (layout.CoverPage is not { Enabled: true })
            return string.Empty;

        var title = string.IsNullOrWhiteSpace(layout.CoverPage.Title) ? context.Title : layout.CoverPage.Title;
        var subtitle = layout.CoverPage.Subtitle ?? context.Subtitle ?? "";
        var rawCoverLogoUrl = FirstNonEmpty(layout.CoverPage.LogoUrl, logoUrl);
        var coverLogoUrl = BrandingSettingsValidator.IsSafeAssetOrExternalUrl(rawCoverLogoUrl) ? rawCoverLogoUrl : null;
        var logoHtml = string.IsNullOrWhiteSpace(coverLogoUrl)
            ? string.Empty
            : $"<img class=\"report-cover-logo\" src=\"{HtmlAttributeEscape(coverLogoUrl)}\" alt=\"logo\" />";

        var meta = new StringBuilder();
        if (layout.CoverPage.ShowGeneratedAt)
            meta.AppendLine($"<div>Gerado em: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC</div>");
        if (layout.CoverPage.ShowRowCount)
            meta.AppendLine($"<div>Registros: {rowCount}</div>");
        if (layout.CoverPage.ShowParameters && !string.IsNullOrWhiteSpace(context.LayoutJson))
            meta.AppendLine($"<div>Fonte: {HtmlEscape(brandName)} Reporting Engine</div>");

        return $$"""
            <div class="report-cover">
                {{logoHtml}}
                <h1 class="report-cover-title">{{HtmlEscape(title)}}</h1>
                <p class="report-cover-subtitle">{{HtmlEscape(subtitle)}}</p>
                <div class="report-cover-meta">
                    {{meta}}
                </div>
            </div>
            """;
    }

    // Table of Contents

    private static string BuildTableOfContents(ReportLayoutDefinition layout)
    {
        if (layout.TableOfContents is not { Enabled: true })
            return string.Empty;

        var tocTitle = string.IsNullOrWhiteSpace(layout.TableOfContents.Title) ? "Indice" : layout.TableOfContents.Title;

        // Build TOC from group titles
        var items = new List<(string Title, int Level)>();
        items.Add((layout.Title ?? "Relatorio", 1));

        if (layout.Sections is { Count: > 0 })
        {
            foreach (var section in layout.Sections)
            {
                if (!string.IsNullOrWhiteSpace(section.Title))
                    items.Add((section.Title, 2));
            }
        }

        var tocItems = string.Join("\n", items.Select(item =>
        {
            var cls = item.Level == 1 ? "report-toc-item report-toc-item-level1" : "report-toc-item report-toc-item-level2";
            return $"<div class=\"{cls}\"><span>{HtmlEscape(item.Title)}</span></div>";
        }));

        return $$"""
            <div class="report-toc">
                <h2 class="report-toc-title">{{HtmlEscape(tocTitle)}}</h2>
                {{tocItems}}
            </div>
            """;
    }

    // Computed Fields

    // Campos calculados ficam em ReportComputedFieldEvaluator (Core) para valerem
    // em TODOS os formatos — antes so o HTML os aplicava e Markdown/XLSX/CSV
    // exibiam a coluna calculada vazia.
    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> BuildComputedRows(ReportLayoutDefinition layout, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
        => ReportComputedFieldEvaluator.Enrich(layout, rows);

    // Charts (inline SVG renderer)

    private static string BuildChartsSection(ReportLayoutDefinition layout, ReportQueryResult data)
    {
        if (layout.Charts is not { Count: > 0 })
            return string.Empty;

        var charts = new StringBuilder();
        foreach (var chart in layout.Charts)
        {
            var chartTitle = string.IsNullOrWhiteSpace(chart.Title) ? (chart.Type ?? "Chart") : chart.Title;
            var chartSvg = BuildChartSvg(chart, data.Rows);
            if (string.IsNullOrWhiteSpace(chartSvg))
                continue;

            charts.AppendLine("<div class=\"report-chart\">");
            charts.AppendLine($"<div class=\"report-chart-title\">{HtmlEscape(chartTitle)}</div>");
            // SVG inline: auto-contido, sem requisicao a servico externo.
            charts.AppendLine(chartSvg);
            charts.AppendLine("</div>");
        }

        if (charts.Length == 0)
            return string.Empty;

        return $$"""
            <div class="report-charts">
                {{charts}}
            </div>
            """;
    }

    /// <summary>
    /// Gera o grafico como SVG inline. Antes era uma URL do quickchart.io com os
    /// dados do cliente embutidos na query string — o que enviava hostnames,
    /// sistemas operacionais e nomes de clientes para um terceiro a cada
    /// visualizacao/impressao, alem de nao funcionar offline/air-gapped.
    /// </summary>
    private static string? BuildChartSvg(ReportLayoutChartDefinition chart, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        if (string.IsNullOrWhiteSpace(chart.Type))
            return null;

        var w = Math.Clamp(chart.Width, 240, 1600);
        var h = Math.Clamp(chart.Height, 160, 1000);
        var title = string.IsNullOrWhiteSpace(chart.Title) ? "Dados" : chart.Title!;

        if (string.Equals(chart.Type, "gauge", StringComparison.OrdinalIgnoreCase))
        {
            var gaugeValue = ComputeGaugeValue(chart, rows);
            if (gaugeValue is null && chart.Thresholds is null)
                return null;

            return ReportChartSvgRenderer.RenderGauge(title, Convert.ToDouble(gaugeValue ?? 0), w, h);
        }

        var aggregate = string.IsNullOrWhiteSpace(chart.Aggregate) ? "count" : chart.Aggregate.ToLowerInvariant();
        var limit = chart.Limit > 0 ? chart.Limit : 15;
        var series = BuildChartDataSeries(rows, chart.GroupField, chart.ValueField, aggregate, limit, chart.BucketBy);
        if (series.Labels.Count == 0)
            return null;

        return ReportChartSvgRenderer.Render(chart.Type, series.Labels, series.Values, title, w, h);
    }

    private static object? ComputeGaugeValue(ReportLayoutChartDefinition chart, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        if (string.IsNullOrWhiteSpace(chart.GroupField) && string.IsNullOrWhiteSpace(chart.Aggregate))
            return null;

        if (!string.IsNullOrWhiteSpace(chart.GroupField) && !string.IsNullOrWhiteSpace(chart.Aggregate))
        {
            var aggregate = chart.Aggregate.ToLowerInvariant();
            var valueField = chart.ValueField;

            if (aggregate == "count" && !string.IsNullOrWhiteSpace(valueField))
            {
                var total = rows.Count;
                if (total == 0) return 0;
                var matching = rows.Count(r => r.TryGetValue(valueField, out var v) && v is bool b && b);
                return Math.Round((decimal)matching / total * 100, 1);
            }

            if (aggregate == "compliancepercent")
            {
                var total = 0;
                var compliant = 0;
                foreach (var r in rows)
                {
                    if (r.TryGetValue(chart.GroupField, out var v) && v is bool b)
                    {
                        total++;
                        if (!b) compliant++;
                    }
                }
                return total > 0 ? Math.Round((decimal)compliant / total * 100, 1) : 0;
            }

            if (aggregate is "avg" or "sum" && !string.IsNullOrWhiteSpace(valueField))
            {
                decimal sum = 0;
                int count = 0;
                foreach (var row in rows)
                {
                    if (row.TryGetValue(valueField, out var v) && v is not null && TryConvertToDecimal(v, out var dv))
                    {
                        sum += dv;
                        count++;
                    }
                }
                return count > 0 ? Math.Round(aggregate == "avg" ? sum / count : sum, 1) : null;
            }
        }

        return null;
    }

    private sealed record ChartDataSeries(List<string> Labels, List<double> Values);

    private static ChartDataSeries BuildChartDataSeries(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, string? groupField, string? valueField, string aggregate, int limit, string? bucketBy)
    {
        if (string.IsNullOrWhiteSpace(groupField))
            return new ChartDataSeries([], []);

        var grouped = rows
            .Where(r => r.TryGetValue(groupField, out var v) && v is not null)
            .GroupBy(r =>
            {
                r.TryGetValue(groupField, out var v);
                var raw = v?.ToString() ?? "N/A";

                if (!string.IsNullOrWhiteSpace(bucketBy) && v is DateTime dt)
                {
                    return bucketBy.ToLowerInvariant() switch
                    {
                        "hour" => dt.ToString("yyyy-MM-dd HH:00"),
                        "day" => dt.ToString("yyyy-MM-dd"),
                        "week" => $"Week {System.Globalization.ISOWeek.GetWeekOfYear(dt)}",
                        "month" => dt.ToString("yyyy-MM"),
                        _ => raw
                    };
                }
                return raw;
            })
            .Select(group => (
                Label: group.Key,
                Value: ComputeGroupAggregate(group.ToList(), valueField, aggregate)
            ))
            .Where(item => item.Value.HasValue)
            .OrderByDescending(item => item.Value!.Value)
            .Take(limit)
            .ToList();

        if (!string.IsNullOrWhiteSpace(bucketBy))
            grouped = grouped.OrderBy(item => item.Label, StringComparer.Ordinal).ToList();

        return new ChartDataSeries(
            grouped.Select(item => item.Label).ToList(),
            grouped.Select(item => (double)item.Value!.Value).ToList()
        );
    }

    private static double? ComputeGroupAggregate(IReadOnlyList<IReadOnlyDictionary<string, object?>> groupRows, string? valueField, string aggregate)
    {
        switch (aggregate.ToLowerInvariant())
        {
            case "count":
                return groupRows.Count;
            case "countdistinct":
                if (string.IsNullOrWhiteSpace(valueField))
                    return groupRows.Count;
                return groupRows
                    .Where(r => r.TryGetValue(valueField, out var v) && v is not null)
                    .Select(r => r[valueField]?.ToString())
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
            case "sum":
            case "avg":
                if (string.IsNullOrWhiteSpace(valueField))
                    return null;
                decimal total = 0;
                int count = 0;
                foreach (var row in groupRows)
                {
                    if (row.TryGetValue(valueField, out var v) && v is not null && TryConvertToDecimal(v, out var dv))
                    {
                        total += dv;
                        count++;
                    }
                }
                if (count == 0) return null;
                return aggregate == "avg" ? (double)(total / count) : (double)total;
            case "min":
                if (string.IsNullOrWhiteSpace(valueField)) return null;
                decimal? min = null;
                foreach (var row in groupRows)
                {
                    if (row.TryGetValue(valueField, out var v) && v is not null && TryConvertToDecimal(v, out var dv))
                        min = min is null ? dv : dv < min ? dv : min;
                }
                return min.HasValue ? (double)min.Value : null;
            case "max":
                if (string.IsNullOrWhiteSpace(valueField)) return null;
                decimal? max = null;
                foreach (var row in groupRows)
                {
                    if (row.TryGetValue(valueField, out var v) && v is not null && TryConvertToDecimal(v, out var dv))
                        max = max is null ? dv : dv > max ? dv : max;
                }
                return max.HasValue ? (double)max.Value : null;
            default:
                return groupRows.Count;
        }
    }

    // Page Header / Footer

    private static int ResolveRowsPerPage(ReportLayoutDefinition layout)
    {
        return string.Equals(layout.Orientation, "landscape", StringComparison.OrdinalIgnoreCase)
            ? DefaultLandscapeRowsPerPage
            : DefaultPortraitRowsPerPage;
    }

    private static string BuildPageHeaderCssContent(ReportLayoutDefinition layout)
    {
        return CssStringLiteral(BuildPageHeader(layout));
    }

    private static string BuildPageFooterCssContent(ReportLayoutDefinition layout, string generatedFooterText)
    {
        var footerParts = new List<string>();
        var footer = BuildPageFooter(layout);
        if (!string.IsNullOrWhiteSpace(footer))
            footerParts.Add(footer);

        if (!string.IsNullOrWhiteSpace(generatedFooterText))
            footerParts.Add(generatedFooterText);

        var prefix = footerParts.Count == 0
            ? "Pagina "
            : $"{string.Join(" | ", footerParts)} | Pagina ";

        return $"{CssStringLiteral(prefix)} counter(page) \" de \" counter(pages)";
    }

    private static string CssStringLiteral(string? value)
    {
        var escaped = SanitizeCssValue(value)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static string BuildGeneratedFooterText(int rowCount, DateTime generatedAtUtc, string brandName)
    {
        var timestamp = generatedAtUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return $"Gerado por {brandName} em {timestamp} UTC | {rowCount} registro(s)";
    }

    private static string BuildGeneratedFooter(string generatedFooterText)
    {
        return $$"""
            <div class="report-generated-footer">
                <span>{{HtmlEscape(generatedFooterText)}}</span>
            </div>
            """;
    }

    private static string BuildPageHeader(ReportLayoutDefinition layout)
    {
        var ph = layout.PageHeader;
        if (ph is null) return "";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(ph.Left)) parts.Add(ph.Left);
        if (!string.IsNullOrWhiteSpace(ph.Center)) parts.Add(ph.Center);
        if (!string.IsNullOrWhiteSpace(ph.Right)) parts.Add(ph.Right);
        return string.Join(" | ", parts);
    }

    private static string BuildPageFooter(ReportLayoutDefinition layout)
    {
        var pf = layout.PageFooter;
        if (pf is null) return "";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(pf.Left)) parts.Add(pf.Left);
        if (!string.IsNullOrWhiteSpace(pf.Center)) parts.Add(pf.Center);
        if (!string.IsNullOrWhiteSpace(pf.Right)) parts.Add(pf.Right);
        return string.Join(" | ", parts);
    }

    // Watermark

    private static string BuildWatermark(ReportLayoutDefinition layout, string? brandLogoUrl)
    {
        if (layout.Watermark is not { } wm)
            return string.Empty;

        var watermarkImageUrl = ResolveWatermarkImageUrl(layout, wm, brandLogoUrl);
        if (!string.IsNullOrWhiteSpace(watermarkImageUrl))
        {
            var cssClass = string.Equals(wm.ImageFit, "cover", StringComparison.OrdinalIgnoreCase)
                ? "report-watermark-image report-watermark-image-cover"
                : "report-watermark-image";

            var opacity = Math.Clamp(wm.ImageOpacity ?? 0.08, 0.01, 0.4)
                .ToString("0.##", CultureInfo.InvariantCulture);

            return $$"""
                <div class="report-watermark" style="opacity:{{opacity}};">
                    <img class="{{cssClass}}" src="{{HtmlAttributeEscape(watermarkImageUrl)}}" alt="watermark" />
                </div>
                """;
        }

        if (string.IsNullOrWhiteSpace(wm.Text))
            return string.Empty;

        return $$"""
            <div class="report-watermark" style="opacity:0.06;">
                <div class="report-watermark-text">{{HtmlEscape(wm.Text)}}</div>
            </div>
            """;
    }

    private static string? ResolveWatermarkImageUrl(ReportLayoutDefinition layout, ReportLayoutWatermarkDefinition watermark, string? brandLogoUrl)
    {
        string? candidate = null;
        if (!string.IsNullOrWhiteSpace(watermark.LogoUrl))
            candidate = watermark.LogoUrl;
        else if (!string.IsNullOrWhiteSpace(watermark.ImageUrl))
            candidate = watermark.ImageUrl;
        else if (watermark.UseLogo)
            candidate = FirstNonEmpty(layout.LogoUrl, layout.Style?.LogoUrl, brandLogoUrl);

        return BrandingSettingsValidator.IsSafeAssetOrExternalUrl(candidate) ? candidate : null;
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

    private sealed record ReportLayoutColumn(string Field, string Header, string? Format, string? SectionTitle, ReportLayoutConditionalFormat? ConditionalFormat = null);
}
