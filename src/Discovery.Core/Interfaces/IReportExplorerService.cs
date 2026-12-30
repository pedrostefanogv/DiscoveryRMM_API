using Discovery.Core.DTOs;
using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

public interface IReportExplorerService
{
    Task<ReportExploreResponse> ExploreAsync(
        ReportExploreRequest request,
        ReportScopeResolution scope,
        Guid? userId,
        CancellationToken cancellationToken = default);

    Task<ReportExploreExportResult> ExportAsync(
        ReportExploreExportRequest request,
        ReportScopeResolution scope,
        Guid? userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ReportExplorerDto>> ListAsync(
        Guid userId,
        string? visibility,
        bool includeArchived,
        string? kind = null,
        CancellationToken cancellationToken = default);

    Task<ReportExplorerDto?> GetByIdAsync(
        Guid id,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<ReportExplorerDto> CreateAsync(
        CreateReportExplorerRequest request,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<ReportExplorerDto?> UpdateAsync(
        Guid id,
        UpdateReportExplorerRequest request,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        Guid id,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<SaveExplorerAsTemplateResponse?> SaveAsTemplateAsync(
        Guid id,
        SaveExplorerAsTemplateRequest request,
        ReportScopeResolution scope,
        Guid userId,
        string? userName,
        CancellationToken cancellationToken = default);
}
