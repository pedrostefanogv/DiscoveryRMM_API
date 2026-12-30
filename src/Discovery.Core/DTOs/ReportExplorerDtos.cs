using System.Text.Json;
using Discovery.Core.Enums;

namespace Discovery.Core.DTOs;

public sealed record ReportExploreRequest
{
    public ReportDatasetType DatasetType { get; init; }
    public List<ReportExploreDataSourceDto>? DataSources { get; init; }
    public Dictionary<string, object?>? Filters { get; init; }
    public Guid? ClientId { get; init; }
    public Guid? SiteId { get; init; }
    public DateTime? DateFrom { get; init; }
    public DateTime? DateTo { get; init; }
    /// <summary>Amostra estrita para tabela de preview (sempre clamped &lt;= 100, padrao 100).</summary>
    public int? Limit { get; init; }
    /// <summary>Nunca permitido no Explorer interativo; se true e ignorado com warning.</summary>
    public bool? AllRows { get; init; }
    public string? SortBy { get; init; }
    public bool? SortDesc { get; init; }
    public List<ReportExploreWidgetSpec>? Widgets { get; init; }
}

public sealed record ReportExploreDataSourceDto
{
    public string Alias { get; init; } = string.Empty;
    public ReportDatasetType DatasetType { get; init; }
    public string? JoinType { get; init; }
    public string? JoinKey { get; init; }
    public Dictionary<string, string>? JoinOn { get; init; }
    public Dictionary<string, object?>? Filters { get; init; }
}

public sealed record ReportExploreWidgetSpec
{
    public string Id { get; init; } = string.Empty;
    /// <summary>kpi | bar | line | area | pie | donut | table</summary>
    public string Type { get; init; } = "kpi";
    public string Title { get; init; } = string.Empty;
    public ReportDatasetType? DatasetType { get; init; }
    public string? GroupBy { get; init; }
    /// <summary>hour | day | week | month (quando GroupBy for temporal).</summary>
    public string? DateBucket { get; init; }
    public string? MetricField { get; init; }
    /// <summary>count | count_distinct | sum | avg | min | max</summary>
    public string? Aggregation { get; init; }
    public int? Limit { get; init; }
    public bool? SortDesc { get; init; }
    public int? ColSpan { get; init; }
    public int? RowSpan { get; init; }
    public int? Order { get; init; }
    /// <summary>Filtros individuais do widget (mesclados sobre os globais; nunca sobrescrevem clientId/siteId de segurança).</summary>
    public Dictionary<string, object?>? Filters { get; init; }
    public Dictionary<string, object?>? Options { get; init; }
}

public sealed record ReportExploreColumnDto(
    string Field,
    string Label,
    string DataType);

public sealed record ReportExploreAggregationBucket(
    string Label,
    double Value,
    long Count,
    Dictionary<string, double?>? Extra = null);

public sealed record ReportExploreAggregationResult
{
    public string WidgetId { get; init; } = string.Empty;
    public string? Title { get; init; }
    public string Type { get; init; } = "kpi";
    /// <summary>"sql" quando agregado server-side no PostgreSQL; "sample" quando em fallback sobre a amostra.</summary>
    public string AggregationMode { get; init; } = "sql";
    public double? ScalarValue { get; init; }
    public long? Count { get; init; }
    public long? DistinctCount { get; init; }
    public double? Sum { get; init; }
    public double? Avg { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public List<ReportExploreAggregationBucket> Buckets { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}

public sealed record ReportExploreMeta
{
    public bool Sampled { get; init; } = true;
    public int SampleLimit { get; init; } = 100;
    public int ReturnedRows { get; init; }
    public bool Truncated { get; init; }
    /// <summary>"sql" | "sample"</summary>
    public string AggregationMode { get; init; } = "sql";
    public string? DateWindowApplied { get; init; }
    public long ExecutionMs { get; init; }
    public bool CacheHit { get; init; }
    public List<string> Warnings { get; init; } = [];
}

public sealed record ReportExploreResponse
{
    public ReportDatasetType DatasetType { get; init; }
    public List<ReportExploreColumnDto> Columns { get; init; } = [];
    public List<IReadOnlyDictionary<string, object?>> Rows { get; init; } = [];
    public Dictionary<string, ReportExploreAggregationResult> Aggregations { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ReportExploreWidgetSpec>? Widgets { get; init; }
    public ReportExploreMeta Meta { get; init; } = new();
}

public sealed record ReportExploreExportRequest
{
    /// <summary>csv | xlsx | pdf</summary>
    public string Format { get; init; } = "csv";
    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public ReportExploreRequest Query { get; init; } = new();
}

public sealed record ReportExploreExportResult(
    byte[] Content,
    string ContentType,
    string FileName);

// ── CRUD de modelos salvos (report_explorers) ────────────────────────────────

public sealed record ReportExplorerDto
{
    public Guid Id { get; init; }
    public Guid OwnerUserId { get; init; }
    public string Visibility { get; init; } = "private";
    /// <summary>report | dashboard</summary>
    public string Kind { get; init; } = "report";
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string QueryDefinitionJson { get; init; } = "{}";
    public string WidgetsJson { get; init; } = "[]";
    public Guid? LinkedTemplateId { get; init; }
    /// <summary>True quando o explorer foi editado após a última sincronização com o template vinculado.</summary>
    public bool IsTemplateOutdated { get; init; }
    public bool IsArchived { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public Guid? UpdatedByUserId { get; init; }
}

public sealed record CreateReportExplorerRequest
{
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    /// <summary>private | team</summary>
    public string Visibility { get; init; } = "private";
    /// <summary>report | dashboard</summary>
    public string Kind { get; init; } = "report";
    public string QueryDefinitionJson { get; init; } = "{}";
    public string WidgetsJson { get; init; } = "[]";
}

public sealed record UpdateReportExplorerRequest
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    /// <summary>private | team</summary>
    public string? Visibility { get; init; }
    /// <summary>report | dashboard</summary>
    public string? Kind { get; init; }
    public string? QueryDefinitionJson { get; init; }
    public string? WidgetsJson { get; init; }
    public bool? IsArchived { get; init; }
}

public sealed record SaveExplorerAsTemplateRequest
{
    public string? TemplateName { get; init; }
    public string? Description { get; init; }
    public Guid? ClientId { get; init; }
    public ReportFormat Format { get; init; } = ReportFormat.PdfV2;
    public bool IsActive { get; init; } = true;
}

public sealed record SaveExplorerAsTemplateResponse(
    Guid ExplorerId,
    Guid TemplateId,
    string TemplateName,
    bool UpdatedExisting = false);

// ── Assistente de IA Metadata-Only ───────────────────────────────────────────

public sealed record ReportExplorerAiStatusResponse
{
    public bool Enabled { get; init; }
    public string? Reason { get; init; }
    public string? Model { get; init; }
    public bool BudgetExceeded { get; init; }
}

public sealed record ReportExplorerAiFilterCandidate(
    Guid Id,
    string Name);

public sealed record ReportExplorerAiUnresolvedFilter
{
    public string Intent { get; init; } = string.Empty;
    public string EntityType { get; init; } = string.Empty;
    public string Query { get; init; } = string.Empty;
    public List<ReportExplorerAiFilterCandidate> Candidates { get; init; } = [];
    public string Message { get; init; } = string.Empty;
}

public sealed record ReportExplorerAiHistoryTurn(
    string Role,
    string Summary,
    DateTime? Timestamp = null);

public sealed record ReportExplorerAiAssistRequest
{
    public string Prompt { get; init; } = string.Empty;
    public Guid? ClientId { get; init; }
    public Guid? SiteId { get; init; }
    public List<ReportDatasetType>? ActiveDatasets { get; init; }
    public List<ReportExploreWidgetSpec>? CurrentWidgets { get; init; }
    public ReportExploreRequest? CurrentQuery { get; init; }
    /// <summary>Últimos turnos (máx. 6) da conversa atual — estritamente Metadata-Only.</summary>
    public List<ReportExplorerAiHistoryTurn>? ConversationHistory { get; init; }
    /// <summary>auto | refine | replace (default: auto).</summary>
    public string? Mode { get; init; }
}

public sealed record ReportExplorerAiProposal
{
    public string Title { get; init; } = string.Empty;
    public string Explanation { get; init; } = string.Empty;
    public ReportDatasetType PrimaryDatasetType { get; init; }
    public List<ReportExploreDataSourceDto> DataSources { get; init; } = [];
    public Dictionary<string, object?> Filters { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ReportExploreWidgetSpec> Widgets { get; init; } = [];
    public string? SuggestedGroupBy { get; init; }
    public string? DateWindow { get; init; }
    public List<string> ChangeSummary { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}

public sealed record ReportExplorerAiAssistResponse
{
    public bool Success { get; init; }
    public string Explanation { get; init; } = string.Empty;
    public ReportExplorerAiProposal? Proposal { get; init; }
    public List<ReportExplorerAiUnresolvedFilter> UnresolvedFilters { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public int? TokensUsed { get; init; }
    public long? LatencyMs { get; init; }
}
