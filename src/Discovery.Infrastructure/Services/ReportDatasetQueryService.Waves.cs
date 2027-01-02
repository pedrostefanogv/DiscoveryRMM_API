using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

public partial class ReportDatasetQueryService
{
    private async Task<ReportQueryResult> QueryAssetsAsync(Guid? clientId, JsonElement filters, CancellationToken ct)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var category = GetString(filters, "category");
        var status = GetString(filters, "status");

        var q = _db.Assets.AsNoTracking().Where(a => a.DeletedAt == null);
        if (clientId.HasValue) q = q.Where(a => a.ClientId == clientId.Value);
        if (siteId.HasValue) q = q.Where(a => a.SiteId == siteId.Value);
        if (!string.IsNullOrWhiteSpace(category)) q = q.Where(a => a.Category == category);
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(a => a.Status == status);

        var items = await q.OrderBy(a => a.Name).Take(limit).ToListAsync(ct);
        var rows = items.Select(a => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = a.Id,
            ["clientId"] = a.ClientId,
            ["siteId"] = a.SiteId,
            ["assetTag"] = a.AssetTag,
            ["name"] = a.Name,
            ["category"] = a.Category,
            ["status"] = a.Status,
            ["manufacturer"] = a.Manufacturer,
            ["model"] = a.Model,
            ["serialNumber"] = a.SerialNumber,
            ["assignedToName"] = a.AssignedToName,
            ["warrantyExpiresAt"] = a.WarrantyExpiresAt,
            ["expiresAt"] = a.ExpiresAt,
            ["updatedAt"] = a.UpdatedAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "siteId", "assetTag", "name", "category", "status", "manufacturer", "model", "serialNumber", "assignedToName", "warrantyExpiresAt", "expiresAt", "updatedAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryBillingClosingsAsync(Guid? clientId, JsonElement filters, CancellationToken ct)
    {
        var limit = GetLimit(filters);
        var status = GetString(filters, "status");

        var q = _db.WorklogClosings.AsNoTracking();
        if (clientId.HasValue) q = q.Where(w => w.ClientId == clientId.Value);
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(w => w.Status == status);

        var items = await q.OrderByDescending(w => w.PeriodYear).ThenByDescending(w => w.PeriodMonth).Take(limit).ToListAsync(ct);
        var rows = items.Select(w => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = w.Id,
            ["clientId"] = w.ClientId,
            ["contractId"] = w.ContractId,
            ["periodYear"] = w.PeriodYear,
            ["periodMonth"] = w.PeriodMonth,
            ["status"] = w.Status,
            ["totalWorkedMinutes"] = w.TotalWorkedMinutes,
            ["billableMinutes"] = w.BillableMinutes,
            ["includedConsumedMinutes"] = w.IncludedConsumedMinutes,
            ["bankConsumedMinutes"] = w.BankConsumedMinutes,
            ["packConsumedMinutes"] = w.PackConsumedMinutes,
            ["overageMinutes"] = w.OverageMinutes,
            ["currency"] = w.Currency,
            ["snapshotSha256"] = w.SnapshotSha256,
            ["lockedAt"] = w.LockedAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "contractId", "periodYear", "periodMonth", "status", "totalWorkedMinutes", "billableMinutes", "includedConsumedMinutes", "bankConsumedMinutes", "packConsumedMinutes", "overageMinutes", "currency", "snapshotSha256", "lockedAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryNetworkDevicesAsync(Guid? clientId, JsonElement filters, CancellationToken ct)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var category = GetString(filters, "category");
        var status = GetString(filters, "status");

        var q = _db.NetworkDevices.AsNoTracking().Where(d => d.DeletedAt == null);
        if (clientId.HasValue) q = q.Where(d => d.ClientId == clientId.Value);
        if (siteId.HasValue) q = q.Where(d => d.SiteId == siteId.Value);
        if (!string.IsNullOrWhiteSpace(category)) q = q.Where(d => d.Category == category);
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(d => d.Status == status);

        var items = await q.OrderBy(d => d.Name).Take(limit).ToListAsync(ct);
        var rows = items.Select(d => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = d.Id,
            ["clientId"] = d.ClientId,
            ["siteId"] = d.SiteId,
            ["name"] = d.Name,
            ["ipAddress"] = d.IpAddress,
            ["category"] = d.Category,
            ["vendor"] = d.Vendor,
            ["model"] = d.Model,
            ["profileKey"] = d.ProfileKey,
            ["status"] = d.Status,
            ["lastLatencyMs"] = d.LastLatencyMs,
            ["packetLossPct"] = d.PacketLossPct,
            ["uptimeSeconds"] = d.UptimeSeconds,
            ["lastSeenAt"] = d.LastSeenAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "siteId", "name", "ipAddress", "category", "vendor", "model", "profileKey", "status", "lastLatencyMs", "packetLossPct", "uptimeSeconds", "lastSeenAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryNetworkMetricRollupsAsync(Guid? clientId, JsonElement filters, CancellationToken ct)
    {
        var limit = GetLimit(filters);
        var deviceId = GetGuid(filters, "networkDeviceId");
        var metricKey = GetString(filters, "metricKey");
        var granularity = GetString(filters, "granularity");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");

        var q = _db.NetworkMetricRollups.AsNoTracking();
        if (clientId.HasValue)
        {
            var deviceIds = _db.NetworkDevices.AsNoTracking()
                .Where(d => d.ClientId == clientId.Value && d.DeletedAt == null)
                .Select(d => d.Id);
            q = q.Where(r => deviceIds.Contains(r.NetworkDeviceId));
        }
        if (deviceId.HasValue) q = q.Where(r => r.NetworkDeviceId == deviceId.Value);
        if (!string.IsNullOrWhiteSpace(metricKey)) q = q.Where(r => r.MetricKey == metricKey);
        if (!string.IsNullOrWhiteSpace(granularity)) q = q.Where(r => r.Granularity == granularity);
        if (from.HasValue) q = q.Where(r => r.BucketStartUtc >= from.Value);
        if (to.HasValue) q = q.Where(r => r.BucketStartUtc <= to.Value);

        var items = await q.OrderByDescending(r => r.BucketStartUtc).Take(limit).ToListAsync(ct);
        var rows = items.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = r.Id,
            ["networkDeviceId"] = r.NetworkDeviceId,
            ["interfaceIndex"] = r.InterfaceIndex,
            ["metricKey"] = r.MetricKey,
            ["granularity"] = r.Granularity,
            ["bucketStartUtc"] = r.BucketStartUtc,
            ["minVal"] = r.MinVal,
            ["avgVal"] = r.AvgVal,
            ["maxVal"] = r.MaxVal,
            ["sampleCount"] = r.SampleCount
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "networkDeviceId", "interfaceIndex", "metricKey", "granularity", "bucketStartUtc", "minVal", "avgVal", "maxVal", "sampleCount"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryPatchRingsAsync(Guid? clientId, JsonElement filters, CancellationToken ct)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");

        var q = _db.PatchRings.AsNoTracking();
        if (clientId.HasValue) q = q.Where(r => r.ClientId == clientId.Value || r.ClientId == null);
        if (siteId.HasValue) q = q.Where(r => r.SiteId == siteId.Value || r.SiteId == null);

        var items = await q.OrderBy(r => r.ScopeType).ThenBy(r => r.RingOrder).Take(limit).ToListAsync(ct);
        var rows = items.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = r.Id,
            ["scopeType"] = r.ScopeType.ToString(),
            ["clientId"] = r.ClientId,
            ["siteId"] = r.SiteId,
            ["name"] = r.Name,
            ["ringOrder"] = r.RingOrder,
            ["isDefault"] = r.IsDefault,
            ["deferralDays"] = r.DeferralDays,
            ["soakHours"] = r.SoakHours,
            ["maxFailureRatePercent"] = r.MaxFailureRatePercent,
            ["requireManualPromotion"] = r.RequireManualPromotion,
            ["isActive"] = r.IsActive,
            ["updatedAt"] = r.UpdatedAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "scopeType", "clientId", "siteId", "name", "ringOrder", "isDefault", "deferralDays", "soakHours", "maxFailureRatePercent", "requireManualPromotion", "isActive", "updatedAt"],
            Rows = rows
        };
    }
}
