using Discovery.Core.Entities;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Retenção e agregação FinOps de séries temporais SNMP:
/// Raw (7 dias) -> Rollup 1h (90 dias) -> Rollup 1d (365 dias).
/// </summary>
[DisallowConcurrentExecution]
public sealed class NetworkMetricRollupJob : IJob
{
    public static readonly JobKey Key = new("network-metric-rollup", "network");

    public static IReadOnlyList<NetworkMetricRollup> AggregateBuckets(
        IReadOnlyList<NetworkMetricSample> samples,
        string granularity,
        Func<DateTime, DateTime> floorBucket)
    {
        return samples
            .GroupBy(s => new
            {
                s.NetworkDeviceId,
                s.InterfaceIndex,
                s.MetricKey,
                Bucket = floorBucket(s.CollectedAt)
            })
            .Select(g => new NetworkMetricRollup
            {
                NetworkDeviceId = g.Key.NetworkDeviceId,
                InterfaceIndex = g.Key.InterfaceIndex,
                MetricKey = g.Key.MetricKey,
                Granularity = granularity,
                BucketStartUtc = g.Key.Bucket,
                MinVal = g.Min(x => x.ValueDouble),
                AvgVal = g.Average(x => x.ValueDouble),
                MaxVal = g.Max(x => x.ValueDouble),
                SampleCount = g.Count()
            })
            .ToList();
    }

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var logger = context.GetLogger<NetworkMetricRollupJob>();
        var ct = context.CancellationToken;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();

        try
        {
            var now = DateTime.UtcNow;
            var rawCutoff = now.AddDays(-7);
            var hourlyCutoff = now.AddDays(-90);
            var dailyCutoff = now.AddDays(-365);

            // 1. Agrega amostras das últimas 3 horas em buckets de 1h.
            var windowStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddHours(-3);
            var recentSamples = await db.NetworkMetricSamples
                .AsNoTracking()
                .Where(s => s.CollectedAt >= windowStart)
                .ToListAsync(ct);

            if (recentSamples.Count > 0)
            {
                var hourlyBuckets = AggregateBuckets(
                    recentSamples,
                    "1h",
                    dt => new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, 0, 0, DateTimeKind.Utc));

                foreach (var bucket in hourlyBuckets)
                {
                    var existing = await db.NetworkMetricRollups.FirstOrDefaultAsync(r =>
                        r.NetworkDeviceId == bucket.NetworkDeviceId &&
                        r.InterfaceIndex == bucket.InterfaceIndex &&
                        r.MetricKey == bucket.MetricKey &&
                        r.Granularity == "1h" &&
                        r.BucketStartUtc == bucket.BucketStartUtc, ct);

                    if (existing is null)
                    {
                        db.NetworkMetricRollups.Add(bucket);
                    }
                    else
                    {
                        existing.MinVal = bucket.MinVal;
                        existing.AvgVal = bucket.AvgVal;
                        existing.MaxVal = bucket.MaxVal;
                        existing.SampleCount = bucket.SampleCount;
                    }
                }

                await db.SaveChangesAsync(ct);
            }

            // 1b. Agrega rollups 1h dos últimos 2 dias em buckets diários (1d).
            var dailyWindowStart = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(-2);
            var hourlyForDaily = await db.NetworkMetricRollups
                .AsNoTracking()
                .Where(r => r.Granularity == "1h" && r.BucketStartUtc >= dailyWindowStart)
                .ToListAsync(ct);

            if (hourlyForDaily.Count > 0)
            {
                var dailyGroups = hourlyForDaily
                    .GroupBy(r => new
                    {
                        r.NetworkDeviceId,
                        r.InterfaceIndex,
                        r.MetricKey,
                        Bucket = new DateTime(r.BucketStartUtc.Year, r.BucketStartUtc.Month, r.BucketStartUtc.Day, 0, 0, 0, DateTimeKind.Utc)
                    });

                var existingDaily = (await db.NetworkMetricRollups
                    .Where(r => r.Granularity == "1d" && r.BucketStartUtc >= dailyWindowStart)
                    .ToListAsync(ct))
                    .ToDictionary(r => (r.NetworkDeviceId, r.InterfaceIndex, r.MetricKey, r.BucketStartUtc));

                foreach (var g in dailyGroups)
                {
                    var key = (g.Key.NetworkDeviceId, g.Key.InterfaceIndex, g.Key.MetricKey, g.Key.Bucket);
                    var minV = g.Min(x => x.MinVal);
                    var maxV = g.Max(x => x.MaxVal);
                    var totalCount = g.Sum(x => x.SampleCount);
                    var avgV = totalCount > 0 ? g.Sum(x => x.AvgVal * x.SampleCount) / totalCount : 0;

                    if (existingDaily.TryGetValue(key, out var row))
                    {
                        row.MinVal = minV;
                        row.AvgVal = avgV;
                        row.MaxVal = maxV;
                        row.SampleCount = totalCount;
                    }
                    else
                    {
                        db.NetworkMetricRollups.Add(new NetworkMetricRollup
                        {
                            NetworkDeviceId = g.Key.NetworkDeviceId,
                            InterfaceIndex = g.Key.InterfaceIndex,
                            MetricKey = g.Key.MetricKey,
                            Granularity = "1d",
                            BucketStartUtc = g.Key.Bucket,
                            MinVal = minV,
                            AvgVal = avgV,
                            MaxVal = maxV,
                            SampleCount = totalCount
                        });
                    }
                }

                await db.SaveChangesAsync(ct);
            }

            // 2. Retenção obrigatória (PostgreSQL FinOps).
            await db.NetworkMetricSamples.Where(s => s.CollectedAt < rawCutoff).ExecuteDeleteAsync(ct);
            await db.NetworkMetricRollups.Where(r => r.Granularity == "1h" && r.BucketStartUtc < hourlyCutoff).ExecuteDeleteAsync(ct);
            await db.NetworkMetricRollups.Where(r => r.Granularity == "1d" && r.BucketStartUtc < dailyCutoff).ExecuteDeleteAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "NetworkMetricRollupJob falhou.");
        }
    }
}
