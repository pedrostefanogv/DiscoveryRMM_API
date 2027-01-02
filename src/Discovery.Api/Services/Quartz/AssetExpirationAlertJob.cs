using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Varre diariamente ativos CMDB com vencimento (expires_at ou warranty_expires_at)
/// nos marcos [60, 30, 15, 7, 0] dias e registra alertas deduplicados.
/// </summary>
[DisallowConcurrentExecution]
public sealed class AssetExpirationAlertJob : IJob
{
    public static readonly JobKey Key = new("asset-expiration-alerts", "cmdb");

    public static IReadOnlyList<int> ParseAlertDays(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [60, 30, 15, 7, 0];

        try
        {
            var parsed = JsonSerializer.Deserialize<int[]>(json);
            if (parsed is { Length: > 0 })
                return parsed.Append(0).Distinct().OrderByDescending(d => d).ToList();
        }
        catch
        {
            // fallback seguro
        }

        return [60, 30, 15, 7, 0];
    }

    public static int? MatchMilestone(DateOnly today, DateOnly targetDate, IReadOnlyList<int> milestones)
    {
        var daysRemaining = targetDate.DayNumber - today.DayNumber;
        if (daysRemaining < 0)
            return null;

        // Retorna o menor marco >= daysRemaining (ex.: se perdeu o dia 15 e hoje faltam 14, dispara o marco 15).
        return milestones.Where(m => daysRemaining <= m).OrderBy(m => m).Cast<int?>().FirstOrDefault();
    }

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var logger = context.GetLogger<AssetExpirationAlertJob>();
        var ct = context.CancellationToken;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();

        try
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var maxHorizon = today.AddDays(90);

            var assets = await db.Assets
                .AsNoTracking()
                .Where(a => a.DeletedAt == null &&
                            a.Status != "Retired" &&
                            ((a.ExpiresAt != null && a.ExpiresAt >= today && a.ExpiresAt <= maxHorizon) ||
                             (a.WarrantyExpiresAt != null && a.WarrantyExpiresAt >= today && a.WarrantyExpiresAt <= maxHorizon)))
                .ToListAsync(ct);

            if (assets.Count == 0)
                return;

            var created = 0;
            foreach (var asset in assets)
            {
                var milestones = ParseAlertDays(asset.AlertDaysJson);
                if (asset.ExpiresAt.HasValue)
                    created += await TryCreateAlertAsync(db, asset, "expiry", asset.ExpiresAt.Value, today, milestones, ct);
                if (asset.WarrantyExpiresAt.HasValue)
                    created += await TryCreateAlertAsync(db, asset, "warranty", asset.WarrantyExpiresAt.Value, today, milestones, ct);
            }

            if (created > 0)
            {
                await db.SaveChangesAsync(ct);
                logger.LogInformation("AssetExpirationAlertJob: {Count} novo(s) alerta(s) de vencimento registrado(s).", created);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "AssetExpirationAlertJob falhou.");
        }
    }

    private static async Task<int> TryCreateAlertAsync(
        DiscoveryDbContext db,
        Asset asset,
        string alertKind,
        DateOnly targetDate,
        DateOnly today,
        IReadOnlyList<int> milestones,
        CancellationToken ct)
    {
        var milestone = MatchMilestone(today, targetDate, milestones);
        if (!milestone.HasValue)
            return 0;

        var exists = await db.AssetExpirationAlerts.AnyAsync(e =>
            e.AssetId == asset.Id &&
            e.AlertKind == alertKind &&
            e.MilestoneDays == milestone.Value &&
            e.TargetDate == targetDate, ct);

        if (exists)
            return 0;

        Guid? ticketId = null;
        if (asset.AutoTicketOnExpiry)
        {
            var initialStateId = await db.WorkflowStates.AsNoTracking()
                .Where(s => s.IsInitial && (s.ClientId == asset.ClientId || s.ClientId == null))
                .OrderByDescending(s => s.ClientId != null)
                .Select(s => s.Id)
                .FirstOrDefaultAsync(ct);

            var kindLabel = alertKind == "warranty" ? "Garantia" : "Vencimento";
            var ticket = new Ticket
            {
                Id = Guid.NewGuid(),
                ClientId = asset.ClientId,
                SiteId = asset.SiteId,
                WorkflowStateId = initialStateId,
                Title = $"[{asset.AssetTag}] {kindLabel} em {milestone.Value} dia(s): {asset.Name}",
                Description = $"Alerta automático CMDB: o ativo '{asset.Name}' (tag {asset.AssetTag}) possui {kindLabel.ToLowerInvariant()} previsto para {targetDate:yyyy-MM-dd} (marco {milestone.Value}d).",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.Tickets.Add(ticket);
            db.AssetTicketLinks.Add(new AssetTicketLink
            {
                Id = Guid.NewGuid(),
                AssetId = asset.Id,
                TicketId = ticket.Id,
                CreatedAt = DateTime.UtcNow
            });
            ticketId = ticket.Id;
        }

        db.AssetExpirationAlerts.Add(new AssetExpirationAlert
        {
            Id = Guid.NewGuid(),
            AssetId = asset.Id,
            AlertKind = alertKind,
            MilestoneDays = milestone.Value,
            TargetDate = targetDate,
            TicketId = ticketId,
            CreatedAt = DateTime.UtcNow
        });

        return 1;
    }
}
