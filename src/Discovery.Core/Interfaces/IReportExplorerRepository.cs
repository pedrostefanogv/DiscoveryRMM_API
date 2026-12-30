using Discovery.Core.Entities;

namespace Discovery.Core.Interfaces;

public interface IReportExplorerRepository
{
    Task<ReportExplorer> CreateAsync(ReportExplorer explorer, CancellationToken cancellationToken = default);
    Task<ReportExplorer?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ReportExplorer>> ListVisibleToUserAsync(
        Guid userId,
        bool includeArchived = false,
        string? visibility = null,
        string? kind = null,
        CancellationToken cancellationToken = default);
    Task<ReportExplorer> UpdateAsync(ReportExplorer explorer, CancellationToken cancellationToken = default);
    Task<bool> ArchiveAsync(Guid id, Guid actorUserId, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
