using Discovery.Core.DTOs;
using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Executa agregacoes reais (COUNT, COUNT DISTINCT, SUM, AVG, MIN, MAX, GROUP BY e buckets temporais)
/// diretamente no banco via EF Core AsNoTracking() para o Consulta Interativa / BI.
/// </summary>
public interface IReportExplorerAggregationService
{
    Task<Dictionary<string, ReportExploreAggregationResult>> AggregateAsync(
        ReportExploreRequest request,
        ReportScopeResolution scope,
        DateTime? effectiveFrom,
        DateTime? effectiveTo,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> sampleRows,
        CancellationToken cancellationToken = default);
}
