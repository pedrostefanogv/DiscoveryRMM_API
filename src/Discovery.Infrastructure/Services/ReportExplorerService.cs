using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Discovery.Infrastructure.Services;

public sealed class ReportExplorerService(
    IReportDatasetQueryService queryService,
    IReportExplorerAggregationService aggregationService,
    IReportExplorerRepository explorerRepository,
    IReportDatasetCatalogProvider catalogProvider,
    ReportExplorerHtmlComposer htmlComposer,
    DiscoveryDbContext db,
    IOptions<ReportingOptions> reportingOptions,
    ILogger<ReportExplorerService> logger) : IReportExplorerService
{
    public const int MaxSampleLimit = 100;
    public const int DefaultSampleLimit = 100;
    public const int MaxInteractiveDataSources = 3;
    public const int MaxInteractiveDateWindowDays = 90;
    private static readonly TimeSpan InteractiveQueryTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Datasets marcados como GlobalOnly (internos/plataforma) que não podem ser
    /// consultados por usuários com escopo restrito a clientes específicos.
    /// </summary>
    private static readonly HashSet<ReportDatasetType> GlobalOnlyDatasets =
    [
        ReportDatasetType.TechnicianMetrics,
        ReportDatasetType.AiCostUsage,
        ReportDatasetType.ConfigurationAudit,
        ReportDatasetType.Logs,
        ReportDatasetType.P2pTelemetry,
        ReportDatasetType.AutomaticLabelRules,
        ReportDatasetType.AutomationScripts,
        ReportDatasetType.SoftwareCatalog,
        ReportDatasetType.AppPackages,
        ReportDatasetType.AutoTicketExecutions,
        ReportDatasetType.KnowledgeBase
    ];

    private static readonly HashSet<ReportDatasetType> ShortWindowDatasets =
    [
        ReportDatasetType.Logs,
        ReportDatasetType.SensorEvents,
        ReportDatasetType.P2pTelemetry
    ];

    private static readonly HashSet<ReportDatasetType> MediumWindowDatasets =
    [
        ReportDatasetType.SensorRollups,
        ReportDatasetType.Tickets,
        ReportDatasetType.RemoteSessions,
        ReportDatasetType.AutomationExecutions
    ];

    public static bool IsGlobalOnly(ReportDatasetType datasetType)
        => GlobalOnlyDatasets.Contains(datasetType);

    public async Task<ReportExploreResponse> ExploreAsync(
        ReportExploreRequest request,
        ReportScopeResolution scope,
        Guid? userId,
        CancellationToken cancellationToken = default)
    {
        if (!scope.Allowed)
            throw new UnauthorizedAccessException(scope.Error ?? "Acesso negado.");

        // Defesa em profundidade: operador restrito (nao global) nunca pode consultar sem clientId resolvido.
        if (!scope.IsGlobal && !scope.ClientId.HasValue)
            throw new UnauthorizedAccessException("Selecione um cliente dentro do seu escopo para executar a consulta.");

        var sw = Stopwatch.StartNew();
        var warnings = new List<string>();

        // 1. Validacao de datasets GlobalOnly (raiz, multi-source e por widget)
        ValidateDatasetScope(request.DatasetType, scope);
        if (request.DataSources is { Count: > 0 })
        {
            if (request.DataSources.Count > MaxInteractiveDataSources)
                throw new ArgumentException($"O Explorer interativo suporta no máximo {MaxInteractiveDataSources} fontes de dados simultâneas.");

            foreach (var ds in request.DataSources)
                ValidateDatasetScope(ds.DatasetType, scope);
        }
        if (request.Widgets is { Count: > 0 })
        {
            foreach (var w in request.Widgets)
            {
                if (w.DatasetType.HasValue)
                    ValidateDatasetScope(w.DatasetType.Value, scope);
            }
        }

        // 2. Amostra estrita <= 100 (nunca allRows: true)
        if (request.AllRows == true)
            warnings.Add("allRows não é permitido no Explorer interativo; aplicado limite máximo de 100 linhas.");

        var sampleLimit = request.Limit.HasValue
            ? Math.Clamp(request.Limit.Value, 1, MaxSampleLimit)
            : DefaultSampleLimit;

        if (request.Limit.HasValue && request.Limit.Value > MaxSampleLimit)
            warnings.Add($"Limite solicitado ({request.Limit.Value}) excede o máximo interativo; ajustado para {MaxSampleLimit}.");

        // 3. Janela de datas padrao obrigatoria (7d / 30d / teto 90d)
        var (effectiveFrom, effectiveTo, windowLabel) = ResolveInteractiveDateWindow(
            request.DatasetType, request.DateFrom, request.DateTo, warnings);

        // 4. Hardening multi-tenant: strip/sobrescrita de clientId/siteId na raiz e em dataSources[i].filters
        var sanitizedFilters = SanitizeFilters(request.Filters, scope, effectiveFrom, effectiveTo, sampleLimit + 1, request.SortBy, request.SortDesc);
        var layoutJson = BuildInteractiveLayoutJson(request, scope, effectiveFrom, effectiveTo, sampleLimit + 1);
        var syntheticTemplate = new ReportTemplate
        {
            Id = Guid.Empty,
            Name = "Explorer Query",
            DatasetType = request.DatasetType,
            ClientId = scope.IsGlobal ? request.ClientId : scope.ClientId,
            LayoutJson = layoutJson ?? "{}"
        };

        var filtersJson = JsonSerializer.Serialize(sanitizedFilters);

        // 5. Timeout de 8s propagando CancellationToken
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(InteractiveQueryTimeout);

        // Otimização TV/Wallboard: se não há widget de tabela e todos os widgets executam em SQL puro,
        // pula o carregamento da amostra de 100 linhas para aliviar o banco de dados em polling 24/7.
        var skipSampleLoad = ReportExplorerAggregationService.CanRunPureSql(request);
        List<IReadOnlyDictionary<string, object?>> previewRows;
        bool truncated;
        IReadOnlyList<string> queryColumns;

        if (skipSampleLoad)
        {
            previewRows = [];
            truncated = false;
            queryColumns = [];
        }
        else
        {
            ReportQueryResult queryResult;
            try
            {
                queryResult = await queryService.QueryAsync(syntheticTemplate, filtersJson, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("A consulta interativa excedeu o tempo limite de 8 segundos. Refine os filtros ou reduza a janela de datas.");
            }

            // 6. Trunca estritamente em sampleLimit usando limit+1 para sinalizar truncated
            var rawRows = queryResult.Rows ?? [];
            truncated = rawRows.Count > sampleLimit;
            previewRows = rawRows.Take(sampleLimit).ToList();
            queryColumns = queryResult.Columns;
        }

        // 7. Agregacao SQL server-side (passa sampleRows para fallback/filtros dinamicos/widget)
        Dictionary<string, ReportExploreAggregationResult> aggregations;
        try
        {
            aggregations = await aggregationService.AggregateAsync(
                request, scope, effectiveFrom, effectiveTo, previewRows, timeoutCts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Falha na agregacao SQL do Explorer; usando fallback sobre a amostra.");
            aggregations = new Dictionary<string, ReportExploreAggregationResult>(StringComparer.OrdinalIgnoreCase);
            warnings.Add("Não foi possível executar agregação SQL completa; exibindo dados da amostra.");
        }

        var overallAggMode = aggregations.Count > 0 && aggregations.Values.All(a => a.AggregationMode == "sql")
            ? "sql"
            : (request.DataSources is { Count: > 1 } ? "sample" : (aggregations.Count == 0 ? "sql" : "sample"));

        // 8. Colunas tipadas a partir do catalogo
        var columns = BuildColumnDtos(request.DatasetType, queryColumns);

        sw.Stop();

        logger.LogInformation(
            "ExplorerQuery dataset={Dataset} multiSource={IsMulti} sourceCount={SourceCount} scope={Scope} durationMs={DurationMs} rows={Rows} sampleLimit={SampleLimit} aggMode={AggMode} truncated={Truncated} window={Window}",
            request.DatasetType,
            request.DataSources is { Count: > 1 },
            request.DataSources?.Count ?? 1,
            scope.IsGlobal ? "global" : "restricted",
            sw.ElapsedMilliseconds,
            previewRows.Count,
            sampleLimit,
            overallAggMode,
            truncated,
            windowLabel ?? "none");

        return new ReportExploreResponse
        {
            DatasetType = request.DatasetType,
            Columns = columns,
            Rows = previewRows,
            Aggregations = aggregations,
            Widgets = request.Widgets,
            Meta = new ReportExploreMeta
            {
                Sampled = true,
                SampleLimit = sampleLimit,
                ReturnedRows = previewRows.Count,
                Truncated = truncated,
                AggregationMode = overallAggMode,
                DateWindowApplied = windowLabel,
                ExecutionMs = sw.ElapsedMilliseconds,
                CacheHit = false,
                Warnings = warnings
            }
        };
    }

    public async Task<ReportExploreExportResult> ExportAsync(
        ReportExploreExportRequest request,
        ReportScopeResolution scope,
        Guid? userId,
        CancellationToken cancellationToken = default)
    {
        var format = (request.Format ?? "csv").Trim().ToLowerInvariant();
        var title = string.IsNullOrWhiteSpace(request.Title)
            ? $"Consulta Interativa — {request.Query.DatasetType}"
            : request.Title.Trim();
        var safeFileBase = SanitizeFileName(title);

        var data = await ExploreAsync(request.Query, scope, userId, cancellationToken);

        return format switch
        {
            "xlsx" => new ReportExploreExportResult(
                BuildXlsx(title, data, request.Query.Widgets),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"{safeFileBase}.xlsx"),
            "pdf" => new ReportExploreExportResult(
                await BuildPdfAsync(title, request.Subtitle, data, request.Query.Widgets, cancellationToken),
                "application/pdf",
                $"{safeFileBase}.pdf"),
            _ => new ReportExploreExportResult(
                BuildCsv(data, request.Query.Widgets),
                "text/csv; charset=utf-8",
                $"{safeFileBase}.csv")
        };
    }

    public async Task<IReadOnlyList<ReportExplorerDto>> ListAsync(
        Guid userId,
        string? visibility,
        bool includeArchived,
        string? kind = null,
        CancellationToken cancellationToken = default)
    {
        var items = await explorerRepository.ListVisibleToUserAsync(userId, includeArchived, visibility, kind, cancellationToken);
        var linkedIds = items
            .Where(i => i.LinkedTemplateId.HasValue)
            .Select(i => i.LinkedTemplateId!.Value)
            .Distinct()
            .ToList();

        Dictionary<Guid, DateTime> templateUpdatedMap = [];
        if (linkedIds.Count > 0)
        {
            templateUpdatedMap = await db.ReportTemplates.AsNoTracking()
                .Where(t => linkedIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.UpdatedAt, cancellationToken);
        }

        return items.Select(e =>
        {
            var outdated = e.LinkedTemplateId.HasValue
                && templateUpdatedMap.TryGetValue(e.LinkedTemplateId.Value, out var tUpdated)
                && e.UpdatedAt > tUpdated.AddSeconds(1);
            return MapDto(e, outdated);
        }).ToList();
    }

    public async Task<ReportExplorerDto?> GetByIdAsync(
        Guid id,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var entity = await explorerRepository.GetByIdAsync(id, cancellationToken);
        if (entity is null)
            return null;

        if (!string.Equals(entity.Visibility, ReportExplorer.VisibilityTeam, StringComparison.OrdinalIgnoreCase)
            && entity.OwnerUserId != userId)
            return null;

        var outdated = false;
        if (entity.LinkedTemplateId.HasValue)
        {
            var templateUpdated = await db.ReportTemplates.AsNoTracking()
                .Where(t => t.Id == entity.LinkedTemplateId.Value)
                .Select(t => (DateTime?)t.UpdatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (templateUpdated.HasValue)
                outdated = entity.UpdatedAt > templateUpdated.Value.AddSeconds(1);
        }

        return MapDto(entity, outdated);
    }

    public async Task<ReportExplorerDto> CreateAsync(
        CreateReportExplorerRequest request,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("O nome do modelo é obrigatório.");

        var visibility = NormalizeVisibility(request.Visibility);
        var kind = NormalizeKind(request.Kind);
        var now = DateTime.UtcNow;

        var entity = new ReportExplorer
        {
            Id = Guid.NewGuid(),
            OwnerUserId = userId,
            Visibility = visibility,
            Kind = kind,
            Name = request.Name.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            QueryDefinitionJson = string.IsNullOrWhiteSpace(request.QueryDefinitionJson) ? "{}" : request.QueryDefinitionJson,
            WidgetsJson = string.IsNullOrWhiteSpace(request.WidgetsJson) ? "[]" : request.WidgetsJson,
            IsArchived = false,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedByUserId = userId
        };

        var created = await explorerRepository.CreateAsync(entity, cancellationToken);
        return MapDto(created);
    }

    public async Task<ReportExplorerDto?> UpdateAsync(
        Guid id,
        UpdateReportExplorerRequest request,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var entity = await explorerRepository.GetByIdAsync(id, cancellationToken);
        if (entity is null)
            return null;

        if (entity.OwnerUserId != userId)
            throw new UnauthorizedAccessException("Apenas o proprietário pode editar este modelo.");

        if (!string.IsNullOrWhiteSpace(request.Name))
            entity.Name = request.Name.Trim();
        if (request.Description is not null)
            entity.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        if (!string.IsNullOrWhiteSpace(request.Visibility))
            entity.Visibility = NormalizeVisibility(request.Visibility);
        if (!string.IsNullOrWhiteSpace(request.Kind))
            entity.Kind = NormalizeKind(request.Kind);
        if (!string.IsNullOrWhiteSpace(request.QueryDefinitionJson))
            entity.QueryDefinitionJson = request.QueryDefinitionJson;
        if (!string.IsNullOrWhiteSpace(request.WidgetsJson))
            entity.WidgetsJson = request.WidgetsJson;
        if (request.IsArchived.HasValue)
            entity.IsArchived = request.IsArchived.Value;

        entity.UpdatedAt = DateTime.UtcNow;
        entity.UpdatedByUserId = userId;

        var updated = await explorerRepository.UpdateAsync(entity, cancellationToken);
        return MapDto(updated);
    }

    public async Task<bool> DeleteAsync(
        Guid id,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var entity = await explorerRepository.GetByIdAsync(id, cancellationToken);
        if (entity is null)
            return false;

        if (entity.OwnerUserId != userId)
            throw new UnauthorizedAccessException("Apenas o proprietário pode excluir este modelo.");

        return await explorerRepository.DeleteAsync(id, cancellationToken);
    }

    public async Task<SaveExplorerAsTemplateResponse?> SaveAsTemplateAsync(
        Guid id,
        SaveExplorerAsTemplateRequest request,
        ReportScopeResolution scope,
        Guid userId,
        string? userName,
        CancellationToken cancellationToken = default)
    {
        var explorer = await explorerRepository.GetByIdAsync(id, cancellationToken);
        if (explorer is null)
            return null;

        if (!string.Equals(explorer.Visibility, ReportExplorer.VisibilityTeam, StringComparison.OrdinalIgnoreCase)
            && explorer.OwnerUserId != userId)
            return null;

        var datasetType = ExtractDatasetType(explorer.QueryDefinitionJson);
        ValidateDatasetScope(datasetType, scope);

        var templateName = !string.IsNullOrWhiteSpace(request.TemplateName)
            ? request.TemplateName.Trim()
            : explorer.Name;

        var extractedFiltersJson = ExtractFiltersOnlyJson(explorer.QueryDefinitionJson);
        var layoutPayload = BuildTemplateLayoutJson(
            templateName,
            request.Description ?? explorer.Description,
            explorer.Id,
            explorer.QueryDefinitionJson,
            explorer.WidgetsJson);

        var now = DateTime.UtcNow;
        var actor = userName ?? userId.ToString();

        // Recomendação CTO: se já existe um template vinculado (não built-in), atualiza-o in-place
        // em vez de criar uma cópia duplicada e deixar o anterior órfão.
        if (explorer.LinkedTemplateId.HasValue)
        {
            var existing = await db.ReportTemplates
                .FirstOrDefaultAsync(t => t.Id == explorer.LinkedTemplateId.Value, cancellationToken);
            if (existing is not null
                && !existing.IsBuiltIn
                && (scope.IsGlobal || existing.ClientId == scope.ClientId))
            {
                existing.Name = templateName;
                existing.Description = request.Description ?? explorer.Description;
                existing.DatasetType = datasetType;
                existing.DefaultFormat = request.Format;
                if (scope.IsGlobal && request.ClientId.HasValue)
                    existing.ClientId = request.ClientId;
                else if (!scope.IsGlobal)
                    existing.ClientId = scope.ClientId;
                existing.FiltersJson = extractedFiltersJson;
                existing.LayoutJson = layoutPayload;
                existing.IsActive = request.IsActive;
                existing.Version += 1;
                existing.UpdatedAt = now;
                existing.UpdatedBy = actor;

                explorer.UpdatedAt = now;
                explorer.UpdatedByUserId = userId;
                await db.SaveChangesAsync(cancellationToken);

                return new SaveExplorerAsTemplateResponse(explorer.Id, existing.Id, existing.Name, UpdatedExisting: true);
            }
        }

        var template = new ReportTemplate
        {
            Id = Guid.NewGuid(),
            Name = templateName,
            Description = request.Description ?? explorer.Description,
            DatasetType = datasetType,
            DefaultFormat = request.Format,
            ClientId = scope.IsGlobal ? request.ClientId : scope.ClientId,
            FiltersJson = extractedFiltersJson,
            LayoutJson = layoutPayload,
            IsActive = request.IsActive,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = actor,
            UpdatedBy = actor
        };

        db.ReportTemplates.Add(template);
        explorer.LinkedTemplateId = template.Id;
        explorer.UpdatedAt = now;
        explorer.UpdatedByUserId = userId;
        await db.SaveChangesAsync(cancellationToken);

        return new SaveExplorerAsTemplateResponse(explorer.Id, template.Id, template.Name, UpdatedExisting: false);
    }

    // ── Helpers internos ─────────────────────────────────────────────────────

    private static void ValidateDatasetScope(ReportDatasetType datasetType, ReportScopeResolution scope)
    {
        if (!scope.IsGlobal && IsGlobalOnly(datasetType))
            throw new UnauthorizedAccessException($"O dataset '{datasetType}' é restrito a usuários com escopo global.");
    }

    private static string NormalizeVisibility(string? visibility)
        => string.Equals(visibility?.Trim(), ReportExplorer.VisibilityTeam, StringComparison.OrdinalIgnoreCase)
            ? ReportExplorer.VisibilityTeam
            : ReportExplorer.VisibilityPrivate;

    private static string NormalizeKind(string? kind)
        => string.Equals(kind?.Trim(), ReportExplorer.KindDashboard, StringComparison.OrdinalIgnoreCase)
            ? ReportExplorer.KindDashboard
            : ReportExplorer.KindReport;

    private static (DateTime? From, DateTime? To, string? WindowLabel) ResolveInteractiveDateWindow(
        ReportDatasetType datasetType,
        DateTime? requestedFrom,
        DateTime? requestedTo,
        List<string> warnings)
    {
        var now = DateTime.UtcNow;

        if (!requestedFrom.HasValue && !requestedTo.HasValue)
        {
            if (ShortWindowDatasets.Contains(datasetType))
                return (now.AddDays(-7), now, "7d (padrão)");

            if (MediumWindowDatasets.Contains(datasetType))
                return (now.AddDays(-30), now, "30d (padrão)");

            return (null, null, null);
        }

        var to = requestedTo ?? now;
        var from = requestedFrom ?? to.AddDays(-30);

        if ((to - from).TotalDays > MaxInteractiveDateWindowDays)
        {
            from = to.AddDays(-MaxInteractiveDateWindowDays);
            warnings.Add($"Janela de datas limitada ao máximo interativo de {MaxInteractiveDateWindowDays} dias.");
            return (from, to, $"{MaxInteractiveDateWindowDays}d (clamped)");
        }

        var days = Math.Max(1, (int)Math.Ceiling((to - from).TotalDays));
        return (from, to, $"{days}d");
    }

    private static Dictionary<string, object?> SanitizeFilters(
        Dictionary<string, object?>? incoming,
        ReportScopeResolution scope,
        DateTime? effectiveFrom,
        DateTime? effectiveTo,
        int fetchLimit,
        string? sortBy,
        bool? sortDesc)
    {
        var clean = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (incoming is not null)
        {
            foreach (var (k, v) in incoming)
            {
                if (string.Equals(k, "clientId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "siteId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "allRows", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "limit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "__exploreMode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "__userScope", StringComparison.OrdinalIgnoreCase))
                    continue;

                clean[k] = v;
            }
        }

        // Forca clientId/siteId a partir do escopo resolvido (respeitando tambem ClientId/SiteId de topo para admin global)
        var effectiveClientId = scope.IsGlobal
            ? (scope.ClientId ?? TryGetGuid(incoming, "clientId"))
            : scope.ClientId;
        var effectiveSiteId = scope.IsGlobal
            ? (scope.SiteId ?? TryGetGuid(incoming, "siteId"))
            : scope.SiteId;

        if (effectiveClientId.HasValue)
            clean["clientId"] = effectiveClientId.Value;
        if (effectiveSiteId.HasValue)
            clean["siteId"] = effectiveSiteId.Value;
        if (effectiveFrom.HasValue)
            clean["from"] = effectiveFrom.Value;
        if (effectiveTo.HasValue)
            clean["to"] = effectiveTo.Value;

        clean["limit"] = fetchLimit;
        clean["__exploreMode"] = true;
        clean["__userScope"] = BuildScopeCacheTag(scope, effectiveClientId, effectiveSiteId);
        if (!string.IsNullOrWhiteSpace(sortBy))
            clean["orderBy"] = sortBy.Trim();
        if (sortDesc.HasValue)
            clean["descending"] = sortDesc.Value;

        return clean;
    }

    private static string BuildScopeCacheTag(ReportScopeResolution scope, Guid? effectiveClientId, Guid? effectiveSiteId)
    {
        if (scope.IsGlobal)
            return $"global:{effectiveClientId?.ToString("N") ?? "all"}:{effectiveSiteId?.ToString("N") ?? "all"}";

        var allowed = scope.AllowedClientIds.Count > 0
            ? string.Join(",", scope.AllowedClientIds.OrderBy(id => id).Select(id => id.ToString("N")))
            : "none";
        return $"scoped:{effectiveClientId?.ToString("N") ?? "none"}:{effectiveSiteId?.ToString("N") ?? "all"}:{allowed}";
    }

    private static string? BuildInteractiveLayoutJson(
        ReportExploreRequest request,
        ReportScopeResolution scope,
        DateTime? effectiveFrom,
        DateTime? effectiveTo,
        int fetchLimit)
    {
        if (request.DataSources is not { Count: > 1 })
            return null;

        var baseAlias = string.IsNullOrWhiteSpace(request.DataSources[0].Alias)
            ? "s1"
            : request.DataSources[0].Alias.Trim();

        var sanitizedSources = request.DataSources.Select((ds, idx) =>
        {
            var alias = string.IsNullOrWhiteSpace(ds.Alias) ? $"s{idx + 1}" : ds.Alias.Trim();
            object? joinObj = null;
            if (idx > 0)
            {
                string? sourceKey = ds.JoinKey;
                string? targetKey = ds.JoinKey;
                var withAlias = baseAlias;

                if (ds.JoinOn is { Count: > 0 })
                {
                    if (ds.JoinOn.TryGetValue("withAlias", out var wa) && !string.IsNullOrWhiteSpace(wa))
                        withAlias = wa.Trim();
                    if (ds.JoinOn.TryGetValue("sourceKey", out var sk) && !string.IsNullOrWhiteSpace(sk))
                        sourceKey = sk.Trim();
                    if (ds.JoinOn.TryGetValue("targetKey", out var tk) && !string.IsNullOrWhiteSpace(tk))
                        targetKey = tk.Trim();
                    else if (string.IsNullOrWhiteSpace(sourceKey))
                    {
                        var first = ds.JoinOn.First();
                        sourceKey = first.Key;
                        targetKey = first.Value;
                    }
                }

                joinObj = new
                {
                    withAlias,
                    sourceKey = string.IsNullOrWhiteSpace(sourceKey) ? "agentId" : sourceKey,
                    targetKey = string.IsNullOrWhiteSpace(targetKey) ? (string.IsNullOrWhiteSpace(sourceKey) ? "agentId" : sourceKey) : targetKey,
                    joinType = string.IsNullOrWhiteSpace(ds.JoinType) ? "left" : ds.JoinType.Trim()
                };
            }

            return new
            {
                alias,
                datasetType = (int)ds.DatasetType,
                @base = idx == 0,
                join = joinObj,
                filters = SanitizeFilters(ds.Filters, scope, effectiveFrom, effectiveTo, fetchLimit, null, null)
            };
        }).ToList();

        return JsonSerializer.Serialize(new { dataSources = sanitizedSources });
    }

    private static string ExtractFiltersOnlyJson(string queryJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(queryJson) ? "{}" : queryJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("filters", out var filtersEl)
                && filtersEl.ValueKind == JsonValueKind.Object)
            {
                return filtersEl.GetRawText();
            }
        }
        catch { /* fallback */ }

        return "{}";
    }

    private static string BuildTemplateLayoutJson(
        string title,
        string? subtitle,
        Guid explorerId,
        string queryJson,
        string widgetsJson)
    {
        var dataSources = new List<object>();
        string? groupBy = null;
        var summaries = new List<object>();
        var charts = new List<object>();

        try
        {
            using var qDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(queryJson) ? "{}" : queryJson);
            if (qDoc.RootElement.ValueKind == JsonValueKind.Object
                && qDoc.RootElement.TryGetProperty("dataSources", out var dsArr)
                && dsArr.ValueKind == JsonValueKind.Array
                && dsArr.GetArrayLength() > 1)
            {
                var idx = 0;
                var baseAlias = "s1";
                foreach (var src in dsArr.EnumerateArray())
                {
                    if (src.ValueKind != JsonValueKind.Object) continue;
                    var alias = src.TryGetProperty("alias", out var a) && !string.IsNullOrWhiteSpace(a.GetString())
                        ? a.GetString()!.Trim()
                        : $"s{idx + 1}";
                    if (idx == 0) baseAlias = alias;
                    var dsType = src.TryGetProperty("datasetType", out var t) && t.TryGetInt32(out var ti) ? ti : 0;
                    var joinKey = src.TryGetProperty("joinKey", out var jk) ? jk.GetString() : null;
                    var joinType = src.TryGetProperty("joinType", out var jt) ? jt.GetString() : "left";

                    object? joinObj = idx == 0 ? null : new
                    {
                        withAlias = baseAlias,
                        sourceKey = string.IsNullOrWhiteSpace(joinKey) ? "agentId" : joinKey,
                        targetKey = string.IsNullOrWhiteSpace(joinKey) ? "agentId" : joinKey,
                        joinType = string.IsNullOrWhiteSpace(joinType) ? "left" : joinType
                    };

                    dataSources.Add(new { alias, datasetType = dsType, @base = idx == 0, join = joinObj });
                    idx++;
                }
            }
        }
        catch { /* ignore malformed queryJson */ }

        try
        {
            using var wDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(widgetsJson) ? "[]" : widgetsJson);
            if (wDoc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in wDoc.RootElement.EnumerateArray())
                {
                    if (w.ValueKind != JsonValueKind.Object) continue;
                    var wType = (w.TryGetProperty("type", out var tp) ? tp.GetString() : null)?.Trim().ToLowerInvariant();
                    var wTitle = (w.TryGetProperty("title", out var tt) ? tt.GetString() : null)?.Trim();
                    var wMetric = w.TryGetProperty("metricField", out var mf) ? mf.GetString() : null;
                    var wGroup = w.TryGetProperty("groupBy", out var gb) ? gb.GetString()
                        : (w.TryGetProperty("groupByField", out var gbf) ? gbf.GetString() : null);
                    var wAgg = (w.TryGetProperty("aggregation", out var ag) ? ag.GetString() : "count")?.Trim().ToLowerInvariant();

                    if (groupBy is null && !string.IsNullOrWhiteSpace(wGroup))
                        groupBy = wGroup;

                    if (wType == "kpi")
                    {
                        summaries.Add(new
                        {
                            label = string.IsNullOrWhiteSpace(wTitle) ? "Total" : wTitle,
                            field = string.IsNullOrWhiteSpace(wMetric) ? "id" : wMetric,
                            aggregate = wAgg == "count_distinct" ? "countDistinct" : (string.IsNullOrWhiteSpace(wAgg) ? "count" : wAgg)
                        });
                    }
                    else if (wType is "bar" or "line" or "area" or "pie" or "donut" && !string.IsNullOrWhiteSpace(wGroup))
                    {
                        charts.Add(new
                        {
                            type = wType == "donut" ? "doughnut" : (wType == "area" ? "line" : wType),
                            title = string.IsNullOrWhiteSpace(wTitle) ? "Gráfico" : wTitle,
                            groupField = wGroup,
                            valueField = wMetric,
                            aggregate = wAgg == "count_distinct" ? "countDistinct" : (string.IsNullOrWhiteSpace(wAgg) ? "count" : wAgg)
                        });
                    }
                }
            }
        }
        catch { /* ignore malformed widgetsJson */ }

        var payload = new Dictionary<string, object?>
        {
            ["title"] = title,
            ["subtitle"] = subtitle,
            ["orientation"] = "landscape",
            ["sourceExplorerId"] = explorerId
        };
        if (dataSources.Count > 1) payload["dataSources"] = dataSources;
        if (!string.IsNullOrWhiteSpace(groupBy)) payload["groupBy"] = groupBy;
        if (summaries.Count > 0) payload["summaries"] = summaries;
        if (charts.Count > 0) payload["charts"] = charts;

        return JsonSerializer.Serialize(payload);
    }

    private List<ReportExploreColumnDto> BuildColumnDtos(ReportDatasetType datasetType, IReadOnlyList<string> columns)
    {
        var catalogItem = catalogProvider.GetAll().FirstOrDefault(c => c.DatasetType == (int)datasetType);
        var metaList = catalogItem?.FieldMetadata ?? [];
        var metaByField = metaList.ToDictionary(f => f.Field, StringComparer.OrdinalIgnoreCase);

        // Quando skipSampleLoad=true (SQL puro sem tabela), devolve as colunas do catálogo
        // para que o Inspetor e a Barra de Filtros continuem populados sem consultar a tabela.
        if (columns.Count == 0)
        {
            if (metaList.Count > 0)
            {
                return metaList
                    .Select(meta => new ReportExploreColumnDto(meta.Field, meta.Label ?? meta.Field, meta.DataType ?? "string"))
                    .ToList();
            }

            if (catalogItem?.Fields is { Count: > 0 })
            {
                return catalogItem.Fields
                    .Select(f => new ReportExploreColumnDto(f, f, "string"))
                    .ToList();
            }

            return [];
        }

        return columns.Select(col =>
        {
            if (metaByField.TryGetValue(col, out var meta))
                return new ReportExploreColumnDto(meta.Field, meta.Label ?? meta.Field, meta.DataType ?? "string");

            return new ReportExploreColumnDto(col, col, "string");
        }).ToList();
    }

    private static Guid? TryGetGuid(Dictionary<string, object?>? dict, string key)
    {
        if (dict is null) return null;
        var kv = dict.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (kv.Key is null || kv.Value is null) return null;
        if (kv.Value is Guid g) return g;
        if (kv.Value is JsonElement je && je.ValueKind == JsonValueKind.String && Guid.TryParse(je.GetString(), out var parsed))
            return parsed;
        return Guid.TryParse(kv.Value.ToString(), out var fallback) ? fallback : null;
    }

    private static ReportDatasetType ExtractDatasetType(string queryJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(queryJson) ? "{}" : queryJson);
            if (doc.RootElement.TryGetProperty("datasetType", out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num) && Enum.IsDefined(typeof(ReportDatasetType), num))
                    return (ReportDatasetType)num;
                if (prop.ValueKind == JsonValueKind.String && Enum.TryParse<ReportDatasetType>(prop.GetString(), true, out var parsed))
                    return parsed;
            }
        }
        catch { /* fallback */ }

        return ReportDatasetType.Agents;
    }

    private static JsonElement SafeParseElement(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            return doc.RootElement.Clone();
        }
        catch
        {
            using var fallback = JsonDocument.Parse("[]");
            return fallback.RootElement.Clone();
        }
    }

    private static ReportExplorerDto MapDto(ReportExplorer e) => MapDto(e, isTemplateOutdated: false);

    private static ReportExplorerDto MapDto(ReportExplorer e, bool isTemplateOutdated) => new()
    {
        Id = e.Id,
        OwnerUserId = e.OwnerUserId,
        Visibility = e.Visibility,
        Kind = string.IsNullOrWhiteSpace(e.Kind) ? ReportExplorer.KindReport : e.Kind,
        Name = e.Name,
        Description = e.Description,
        QueryDefinitionJson = e.QueryDefinitionJson,
        WidgetsJson = e.WidgetsJson,
        LinkedTemplateId = e.LinkedTemplateId,
        IsTemplateOutdated = isTemplateOutdated,
        IsArchived = e.IsArchived,
        CreatedAt = e.CreatedAt,
        UpdatedAt = e.UpdatedAt,
        UpdatedByUserId = e.UpdatedByUserId
    };

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "consulta-interativa" : cleaned[..Math.Min(cleaned.Length, 80)];
    }

    public static byte[] BuildCsv(ReportExploreResponse data, IReadOnlyList<ReportExploreWidgetSpec>? widgets = null)
    {
        var displayColumns = ReportExplorerHtmlComposer.SelectDisplayColumns(data.Columns, data.Rows, widgets);
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", displayColumns.Select(c => EscapeCsvCell(c.Label ?? c.Field))));
        foreach (var row in data.Rows)
        {
            sb.AppendLine(string.Join(",", displayColumns.Select(c =>
            {
                row.TryGetValue(c.Field, out var val);
                return EscapeCsvCell(val?.ToString() ?? string.Empty);
            })));
        }

        // UTF-8 BOM para compatibilidade com Excel
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    private static string EscapeCsvCell(string value)
    {
        // Neutraliza CSV formula injection (=, +, -, @)
        var safe = value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? "'" + value
            : value;
        return $"\"{safe.Replace("\"", "\"\"")}\"";
    }

    public static byte[] BuildXlsx(string title, ReportExploreResponse data, IReadOnlyList<ReportExploreWidgetSpec>? widgets = null)
    {
        var displayColumns = ReportExplorerHtmlComposer.SelectDisplayColumns(data.Columns, data.Rows, widgets);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Dados");

        for (var c = 0; c < displayColumns.Count; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = string.IsNullOrWhiteSpace(displayColumns[c].Label) ? displayColumns[c].Field : displayColumns[c].Label;
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f4c81");
            cell.Style.Font.FontColor = XLColor.White;
        }

        for (var r = 0; r < data.Rows.Count; r++)
        {
            var row = data.Rows[r];
            for (var c = 0; c < displayColumns.Count; c++)
            {
                row.TryGetValue(displayColumns[c].Field, out var val);
                var cell = ws.Cell(r + 2, c + 1);
                if (val is null) continue;
                if (val is int i) cell.Value = i;
                else if (val is long l) cell.Value = l;
                else if (val is double d) cell.Value = d;
                else if (val is decimal dec) cell.Value = dec;
                else if (val is bool b) cell.Value = b ? "Sim" : "Não";
                else if (val is DateTime dt) cell.Value = dt;
                else cell.Value = val.ToString();
            }
        }

        ws.Columns().AdjustToContents(1, Math.Min(data.Rows.Count + 1, 101));

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private async Task<byte[]> BuildPdfAsync(
        string title,
        string? subtitle,
        ReportExploreResponse data,
        IReadOnlyList<ReportExploreWidgetSpec>? widgets,
        CancellationToken cancellationToken)
    {
        var html = htmlComposer.Compose(title, subtitle, data, widgets);

        using var playwright = await Playwright.CreateAsync();
        var launchOptions = new BrowserTypeLaunchOptions
        {
            Headless = true,
            Args = ["--no-sandbox", "--disable-setuid-sandbox", "--disable-dev-shm-usage", "--disable-gpu"]
        };

        if (!string.IsNullOrWhiteSpace(reportingOptions.Value.PdfChromiumExecutablePath))
            launchOptions.ExecutablePath = reportingOptions.Value.PdfChromiumExecutablePath.Trim();

        await using var browser = await playwright.Chromium.LaunchAsync(launchOptions);
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            JavaScriptEnabled = false,
            IgnoreHTTPSErrors = true
        });

        await context.RouteAsync("**/*", async route =>
        {
            if (PlaywrightPdfReportRenderer.IsAllowedRequestUrl(route.Request.Url))
                await route.ContinueAsync();
            else
                await route.AbortAsync();
        });

        var page = await context.NewPageAsync();
        await page.SetContentAsync(html, new PageSetContentOptions
        {
            WaitUntil = WaitUntilState.Load,
            Timeout = 30_000
        });

        return await page.PdfAsync(new PagePdfOptions
        {
            Format = "A4",
            Landscape = true,
            PrintBackground = true,
            PreferCSSPageSize = true,
            Margin = new Margin { Top = "12mm", Bottom = "13mm", Left = "8mm", Right = "8mm" }
        });
    }
}
