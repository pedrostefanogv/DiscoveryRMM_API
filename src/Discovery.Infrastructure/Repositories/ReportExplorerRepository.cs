using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories;

public sealed class ReportExplorerRepository : IReportExplorerRepository
{
    private readonly DiscoveryDbContext _db;

    public ReportExplorerRepository(DiscoveryDbContext db) => _db = db;

    public async Task<ReportExplorer> CreateAsync(ReportExplorer explorer, CancellationToken cancellationToken = default)
    {
        if (explorer.Id == Guid.Empty)
            explorer.Id = IdGenerator.NewId();

        var now = DateTime.UtcNow;
        explorer.CreatedAt = now;
        explorer.UpdatedAt = now;
        explorer.Visibility = NormalizeVisibility(explorer.Visibility);
        explorer.Kind = NormalizeKind(explorer.Kind);

        _db.ReportExplorers.Add(explorer);
        await _db.SaveChangesAsync(cancellationToken);
        return explorer;
    }

    public async Task<ReportExplorer?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _db.ReportExplorers
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<ReportExplorer>> ListVisibleToUserAsync(
        Guid userId,
        bool includeArchived = false,
        string? visibility = null,
        string? kind = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.ReportExplorers.AsNoTracking();

        if (!includeArchived)
            query = query.Where(e => !e.IsArchived);

        if (!string.IsNullOrWhiteSpace(kind))
        {
            var normalizedKind = NormalizeKind(kind);
            query = query.Where(e => e.Kind == normalizedKind);
        }

        if (!string.IsNullOrWhiteSpace(visibility))
        {
            var normalized = NormalizeVisibility(visibility);
            query = normalized == ReportExplorer.VisibilityTeam
                ? query.Where(e => e.Visibility == ReportExplorer.VisibilityTeam)
                : query.Where(e => e.Visibility == ReportExplorer.VisibilityPrivate && e.OwnerUserId == userId);
        }
        else
        {
            query = query.Where(e =>
                e.OwnerUserId == userId || e.Visibility == ReportExplorer.VisibilityTeam);
        }

        return await query
            .OrderByDescending(e => e.UpdatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<ReportExplorer> UpdateAsync(ReportExplorer explorer, CancellationToken cancellationToken = default)
    {
        var current = await _db.ReportExplorers
            .FirstOrDefaultAsync(e => e.Id == explorer.Id, cancellationToken)
            ?? throw new InvalidOperationException($"ReportExplorer {explorer.Id} not found.");

        current.Name = explorer.Name;
        current.Description = explorer.Description;
        current.Visibility = NormalizeVisibility(explorer.Visibility);
        current.Kind = NormalizeKind(explorer.Kind);
        current.QueryDefinitionJson = explorer.QueryDefinitionJson;
        current.WidgetsJson = explorer.WidgetsJson;
        current.LinkedTemplateId = explorer.LinkedTemplateId;
        current.IsArchived = explorer.IsArchived;
        current.UpdatedAt = DateTime.UtcNow;
        current.UpdatedByUserId = explorer.UpdatedByUserId;

        await _db.SaveChangesAsync(cancellationToken);
        return current;
    }

    public async Task<bool> ArchiveAsync(Guid id, Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var current = await _db.ReportExplorers
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

        if (current is null)
            return false;

        current.IsArchived = true;
        current.UpdatedAt = DateTime.UtcNow;
        current.UpdatedByUserId = actorUserId;
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var current = await _db.ReportExplorers
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

        if (current is null)
            return false;

        _db.ReportExplorers.Remove(current);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static string NormalizeVisibility(string? visibility) =>
        string.Equals(visibility, ReportExplorer.VisibilityTeam, StringComparison.OrdinalIgnoreCase)
            ? ReportExplorer.VisibilityTeam
            : ReportExplorer.VisibilityPrivate;

    private static string NormalizeKind(string? kind) =>
        string.Equals(kind, ReportExplorer.KindDashboard, StringComparison.OrdinalIgnoreCase)
            ? ReportExplorer.KindDashboard
            : ReportExplorer.KindReport;
}
