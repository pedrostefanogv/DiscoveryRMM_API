using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Agregação horária das amostras (avg/min/max/last por canal) para gráficos de
/// longo prazo. Idempotente: apaga e regrava o bucket da hora informada.
/// Processa a hora em lotes paginados para manter o consumo de RAM limitado em
/// frotas grandes (evita ToListAsync() de milhões de linhas por hora).
/// </summary>
public sealed class SensorRollupService(
    DiscoveryDbContext db,
    ILogger<SensorRollupService> logger) : ISensorRollupService
{
    private const int SampleBatchSize = 5_000;

    public async Task<int> RollupAsync(DateTime utcHourStart, CancellationToken cancellationToken = default)
    {
        var hour = new DateTime(utcHourStart.ToUniversalTime().Year, utcHourStart.ToUniversalTime().Month,
            utcHourStart.ToUniversalTime().Day, utcHourStart.ToUniversalTime().Hour, 0, 0, DateTimeKind.Utc);
        var hourEnd = hour.AddHours(1);

        // Idempotência: recalcular a mesma hora substitui o bucket.
        await db.AgentSensorRollups
            .Where(r => r.BucketStart == hour)
            .ExecuteDeleteAsync(cancellationToken);

        var accumulators = new Dictionary<(Guid AgentId, Guid SensorId, string TargetKey), GroupAccumulator>();
        var rollupAllowedCache = new Dictionary<Guid, HashSet<string>>();
        long lastId = 0;
        var totalSamples = 0;

        while (true)
        {
            var batch = await db.AgentSensorSamples.AsNoTracking()
                .Where(s => s.CapturedAt >= hour && s.CapturedAt < hourEnd && s.Id > lastId)
                .OrderBy(s => s.Id)
                .Take(SampleBatchSize)
                .Select(s => new
                {
                    s.Id,
                    s.AgentId,
                    s.SensorId,
                    s.TargetKey,
                    s.CapturedAt,
                    s.Status,
                    s.ChannelsJson
                })
                .ToListAsync(cancellationToken);

            if (batch.Count == 0) break;
            lastId = batch[^1].Id;
            totalSamples += batch.Count;

            var missingSensorIds = batch
                .Select(s => s.SensorId)
                .Distinct()
                .Where(id => !rollupAllowedCache.ContainsKey(id))
                .ToList();

            if (missingSensorIds.Count > 0)
            {
                var definitions = await db.SensorDefinitions.AsNoTracking()
                    .Where(d => missingSensorIds.Contains(d.Id))
                    .ToListAsync(cancellationToken);

                foreach (var d in definitions)
                {
                    var resolved = SensorChannelCatalog.Resolve(d);
                    var effectivePrimary = SensorChannelCatalog.EffectiveChannel(d);
                    var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var ch in resolved)
                    {
                        if (ch.DataType is not (SensorFieldDataType.Number or SensorFieldDataType.Boolean))
                            continue;
                        if (!ch.Store)
                            continue;
                        var isDefaultRollup = ch.Rollup is null
                            && (ch.IsPrimary || (effectivePrimary is not null && ch.Key.Equals(effectivePrimary, StringComparison.OrdinalIgnoreCase)));
                        if (ch.Rollup == true || isDefaultRollup)
                            allowed.Add(ch.Key);
                    }
                    rollupAllowedCache[d.Id] = allowed;
                }

                // Garante cache negativo para definições removidas/não encontradas.
                foreach (var id in missingSensorIds)
                    rollupAllowedCache.TryAdd(id, []);
            }

            foreach (var sample in batch)
            {
                var groupKey = (sample.AgentId, sample.SensorId, sample.TargetKey);
                if (!accumulators.TryGetValue(groupKey, out var group))
                {
                    group = new GroupAccumulator();
                    accumulators[groupKey] = group;
                }

                if (sample.Status is SensorStatus.Warning or SensorStatus.Failing)
                    group.Failures++;
                group.Worst = Worse(group.Worst, sample.Status);

                rollupAllowedCache.TryGetValue(sample.SensorId, out var allowedChannels);
                foreach (var (key, value) in SensorJson.ParseChannelsValues(sample.ChannelsJson))
                {
                    if (!double.IsFinite(value)) continue;
                    if (allowedChannels is not null && !allowedChannels.Contains(key))
                        continue;

                    if (!group.Channels.TryGetValue(key, out var stats))
                    {
                        stats = new ChannelAccumulator(sample.CapturedAt, value);
                        group.Channels[key] = stats;
                    }
                    else
                    {
                        stats.Add(sample.CapturedAt, value);
                    }
                }
            }

            if (batch.Count < SampleBatchSize) break;
        }

        if (totalSamples == 0 || accumulators.Count == 0) return 0;

        var rows = new List<Core.Entities.AgentSensorRollup>();
        foreach (var (groupKey, group) in accumulators)
        {
            foreach (var (channel, stats) in group.Channels)
            {
                rows.Add(new Core.Entities.AgentSensorRollup
                {
                    AgentId = groupKey.AgentId,
                    SensorId = groupKey.SensorId,
                    TargetKey = groupKey.TargetKey,
                    Channel = channel,
                    BucketStart = hour,
                    Avg = stats.Sum / stats.Count,
                    Min = stats.Min,
                    Max = stats.Max,
                    Last = stats.LastValue,
                    Samples = stats.Count,
                    Failures = group.Failures,
                    WorstStatus = (int)group.Worst
                });
            }
        }

        if (rows.Count == 0) return 0;

        db.AgentSensorRollups.AddRange(rows);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogDebug("Sensor rollup for {Hour:O}: {Rows} bucket row(s) from {Samples} sample(s).", hour, rows.Count, totalSamples);
        return rows.Count;
    }

    private sealed class GroupAccumulator
    {
        public int Failures { get; set; }
        public SensorStatus Worst { get; set; } = SensorStatus.Pending;
        public Dictionary<string, ChannelAccumulator> Channels { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ChannelAccumulator(DateTime capturedAt, double value)
    {
        public double Sum { get; private set; } = value;
        public double Min { get; private set; } = value;
        public double Max { get; private set; } = value;
        public int Count { get; private set; } = 1;
        public DateTime LastCapturedAt { get; private set; } = capturedAt;
        public double LastValue { get; private set; } = value;

        public void Add(DateTime capturedAt, double value)
        {
            Sum += value;
            if (value < Min) Min = value;
            if (value > Max) Max = value;
            Count++;
            if (capturedAt >= LastCapturedAt)
            {
                LastCapturedAt = capturedAt;
                LastValue = value;
            }
        }
    }

    private static SensorStatus Worse(SensorStatus current, SensorStatus candidate) => candidate switch
    {
        SensorStatus.Failing => current == SensorStatus.Failing ? current : SensorStatus.Failing,
        SensorStatus.Warning => current is SensorStatus.Failing ? current : SensorStatus.Warning,
        SensorStatus.Unknown => current is SensorStatus.Failing or SensorStatus.Warning ? current : SensorStatus.Unknown,
        SensorStatus.Passing => current is SensorStatus.Pending ? SensorStatus.Passing : current,
        _ => current
    };
}
