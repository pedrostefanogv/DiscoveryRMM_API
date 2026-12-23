using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Discovery.Api.Controllers;
using Discovery.Api.Filters;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Canal monitorado configurável: o canal escolhido (monitoredChannel) precisa
/// realmente governar o limiar/mensagem/unidade, sem quebrar as condições
/// estruturais nem o comportamento legado quando não há override.
/// </summary>
[TestFixture]
public class SensorMonitoredChannelTests
{
    private static SensorDefinition DiskDef(
        string? monitored,
        SensorComparison comparison,
        SensorChannelUnit unit,
        double? warning,
        double? critical)
        => new()
        {
            Name = "Disco C:",
            SensorType = SensorType.DiskSpace,
            Target = "C:",
            MonitoredChannel = monitored,
            Comparison = comparison,
            ThresholdUnit = unit,
            WarningThreshold = warning,
            CriticalThreshold = critical,
            SeverityWhenFailing = SensorSeverity.Critical
        };

    private static AgentSensorMeasureDto DiskMeasure(double freePercent = 10, double usedPercent = 90)
        => new() { FreePercent = freePercent, UsedPercent = usedPercent, TotalBytes = 1000, FreeBytes = freePercent * 10 };

    private static SensorEvaluation Eval(SensorDefinition definition, AgentSensorMeasureDto measure, string? error = null)
        => SensorEvaluator.Evaluate(definition, measure, error, null, null, null);

    // ── DiskSpace: override de used_percent / free_bytes / used_bytes ─────────

    [Test]
    public void DiskSpace_UsedPercent_Override_GovernsThresholdAndMessage()
    {
        var definition = DiskDef("used_percent", SensorComparison.HigherIsWorse, SensorChannelUnit.Percent, 85, 95);

        var result = Eval(definition, DiskMeasure(freePercent: 10, usedPercent: 90));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Warning));
            Assert.That(result.PrimaryChannel, Is.EqualTo("used_percent"));
            Assert.That(result.PrimaryValue, Is.EqualTo(90));
            Assert.That(result.Message, Does.Contain("usado"));
            Assert.That(result.Message, Does.Contain("%"));
            Assert.That(result.Message, Does.Not.Contain("livre"));
        });

        var failing = Eval(definition, DiskMeasure(freePercent: 3, usedPercent: 97));
        Assert.That(failing.Status, Is.EqualTo(SensorStatus.Failing));
        Assert.That(failing.PrimaryValue, Is.EqualTo(97));
    }

    [Test]
    public void DiskSpace_FreeBytes_Override_GovernsThresholdAndMessage()
    {
        var definition = DiskDef("free_bytes", SensorComparison.LowerIsWorse, SensorChannelUnit.Bytes, 300, 100);
        var measure = DiskMeasure(freePercent: 20, usedPercent: 80); // free_bytes = 200

        var result = Eval(definition, measure);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Warning));
            Assert.That(result.PrimaryChannel, Is.EqualTo("free_bytes"));
            Assert.That(result.PrimaryValue, Is.EqualTo(200));
            Assert.That(result.Message, Does.Contain("livre"));
            Assert.That(result.Message, Does.Contain("B"));
            Assert.That(result.Message, Does.Not.Contain("%"));
        });

        var failing = Eval(definition, DiskMeasure(freePercent: 5, usedPercent: 95)); // free_bytes = 50
        Assert.That(failing.Status, Is.EqualTo(SensorStatus.Failing));
    }

    [Test]
    public void DiskSpace_UsedBytes_Override_IsDerivedFromTotalMinusFree_AndGovernsThreshold()
    {
        var definition = DiskDef("used_bytes", SensorComparison.HigherIsWorse, SensorChannelUnit.Bytes, 700, 900);
        var measure = DiskMeasure(freePercent: 20, usedPercent: 80); // total 1000 - livre 200 = 800

        var result = Eval(definition, measure);

        Assert.Multiple(() =>
        {
            Assert.That(result.Channels["used_bytes"], Is.EqualTo(800));
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Warning));
            Assert.That(result.PrimaryChannel, Is.EqualTo("used_bytes"));
            Assert.That(result.PrimaryValue, Is.EqualTo(800));
            Assert.That(result.Message, Does.Contain("usado"));
            Assert.That(result.Message, Does.Contain("B"));
            Assert.That(result.Message, Does.Not.Contain("%"));
        });

        var failing = Eval(definition, DiskMeasure(freePercent: 5, usedPercent: 95)); // usado = 950
        Assert.That(failing.Status, Is.EqualTo(SensorStatus.Failing));
    }

    [Test]
    public void DiskSpace_UsedBytes_CanFallBackToUsedPercentTimesTotal()
    {
        var definition = DiskDef("used_bytes", SensorComparison.HigherIsWorse, SensorChannelUnit.Bytes, 700, 900);
        var measure = new AgentSensorMeasureDto { TotalBytes = 1000, UsedPercent = 80 };

        var result = Eval(definition, measure);

        Assert.That(result.Channels["used_bytes"], Is.EqualTo(800));
        Assert.That(result.Status, Is.EqualTo(SensorStatus.Warning));
    }

    [Test]
    public void DiskSpace_MissingMonitoredChannelValue_IsUnknown()
    {
        var definition = DiskDef("used_bytes", SensorComparison.HigherIsWorse, SensorChannelUnit.Bytes, 700, 900);
        var measure = new AgentSensorMeasureDto { FreePercent = 20, UsedPercent = 80 }; // sem total/free => sem used_bytes

        var result = Eval(definition, measure);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Unknown));
            Assert.That(result.Severity, Is.Null);
            Assert.That(result.PrimaryChannel, Is.EqualTo("used_bytes"));
            Assert.That(result.PrimaryValue, Is.Null);
            Assert.That(result.Message, Does.Contain("sem medição"));
        });
    }

    [Test]
    public void DiskSpace_MissingFreeBytes_Override_IsUnknown()
    {
        var definition = DiskDef("free_bytes", SensorComparison.LowerIsWorse, SensorChannelUnit.Bytes, 300, 100);
        var measure = new AgentSensorMeasureDto { FreePercent = 20, UsedPercent = 80 }; // não derivou free_bytes

        var result = Eval(definition, measure);

        Assert.That(result.Status, Is.EqualTo(SensorStatus.Unknown));
        Assert.That(result.PrimaryChannel, Is.EqualTo("free_bytes"));
        Assert.That(result.PrimaryValue, Is.Null);
    }

    [Test]
    public void DiskSpace_WithoutOverride_KeepsLegacyPrimaryThresholdAndMessage()
    {
        var definition = DiskDef(null, SensorComparison.LowerIsWorse, SensorChannelUnit.Percent, 15, 10);
        var measure = new AgentSensorMeasureDto
        {
            FreePercent = 12, UsedPercent = 88, TotalBytes = 1000, FreeBytes = 120
        };

        var result = Eval(definition, measure);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Warning));
            Assert.That(result.PrimaryChannel, Is.EqualTo("free_percent"));
            Assert.That(result.PrimaryValue, Is.EqualTo(12));
            Assert.That(result.Message, Is.EqualTo("C:: 12% livre."));
        });
    }

    [Test]
    public void DiskSpace_Timeout_Error_AndMissingVolume_StillWin_WithOverride()
    {
        var definition = DiskDef("used_percent", SensorComparison.HigherIsWorse, SensorChannelUnit.Percent, 85, 95);

        var timedOut = Eval(definition, new AgentSensorMeasureDto { TimedOut = true, UsedPercent = 99 });
        Assert.That(timedOut.Status, Is.EqualTo(SensorStatus.Failing));
        Assert.That(timedOut.Severity, Is.EqualTo(SensorSeverity.Critical));
        Assert.That(timedOut.Message, Does.Contain("Tempo limite"));

        var errored = Eval(definition, DiskMeasure(), error: "acesso negado ao volume");
        Assert.That(errored.Status, Is.EqualTo(SensorStatus.Unknown));
        Assert.That(errored.Message, Is.EqualTo("acesso negado ao volume"));

        var missingVolume = Eval(definition, new AgentSensorMeasureDto { FreePercent = null, TotalBytes = 0 });
        Assert.That(missingVolume.Status, Is.EqualTo(SensorStatus.Failing));
        Assert.That(missingVolume.Message, Does.Contain("não encontrado"));
    }

    // ── Precedência monitoredChannel > isPrimary legado > primário nativo ─────

    [Test]
    public void LegacyIsPrimary_GovernsThresholds_ForNativeType()
    {
        var definition = new SensorDefinition
        {
            Name = "Ping",
            SensorType = SensorType.Ping,
            Target = "8.8.8.8",
            ChannelsJson = "[{\"key\":\"latency_avg_ms\",\"isPrimary\":false},{\"key\":\"jitter_ms\",\"isPrimary\":true}]",
            Comparison = SensorComparison.HigherIsWorse,
            WarningThreshold = 5,
            CriticalThreshold = 10
        };

        var result = Eval(definition, new AgentSensorMeasureDto
        {
            Sent = 4, Replies = 4, AvgRttMs = 2, JitterMs = 12, LatencyMinMs = 1, LatencyMaxMs = 3, LossPercent = 0
        });

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Failing));
            Assert.That(result.PrimaryChannel, Is.EqualTo("jitter_ms"));
            Assert.That(result.PrimaryValue, Is.EqualTo(12));
            Assert.That(result.Message, Does.Contain("Jitter"));
            Assert.That(result.Message, Does.Contain("ms"));
        });
    }

    [Test]
    public void MonitoredChannel_PrecedesLegacyIsPrimary()
    {
        var definition = new SensorDefinition
        {
            Name = "Ping",
            SensorType = SensorType.Ping,
            Target = "8.8.8.8",
            MonitoredChannel = "latency_max_ms",
            ChannelsJson = "[{\"key\":\"jitter_ms\",\"isPrimary\":true}]",
            Comparison = SensorComparison.HigherIsWorse,
            WarningThreshold = 5,
            CriticalThreshold = 10
        };

        var result = Eval(definition, new AgentSensorMeasureDto
        {
            Sent = 4, Replies = 4, AvgRttMs = 2, JitterMs = 1, LatencyMinMs = 1, LatencyMaxMs = 12, LossPercent = 0
        });

        Assert.That(result.PrimaryChannel, Is.EqualTo("latency_max_ms"));
        Assert.That(result.PrimaryValue, Is.EqualTo(12));
        Assert.That(result.Status, Is.EqualTo(SensorStatus.Failing));
        Assert.That(SensorChannelCatalog.Resolve(definition).Single(c => c.IsPrimary).Key, Is.EqualTo("latency_max_ms"));
    }

    // ── Outros tipos thresholdable (não só DiskSpace) ─────────────────────────

    [Test]
    public void DiskIo_ReadBps_Override_GovernsThresholdAndMessageUnit()
    {
        var definition = new SensorDefinition
        {
            Name = "I/O",
            SensorType = SensorType.DiskIo,
            MonitoredChannel = "read_bps",
            Comparison = SensorComparison.HigherIsWorse,
            ThresholdUnit = SensorChannelUnit.BytesPerSecond,
            WarningThreshold = 1000,
            CriticalThreshold = 2000
        };

        var result = Eval(definition, new AgentSensorMeasureDto { BusyPercent = 1, ReadBps = 1500 });

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Warning));
            Assert.That(result.PrimaryChannel, Is.EqualTo("read_bps"));
            Assert.That(result.PrimaryValue, Is.EqualTo(1500));
            Assert.That(result.Message, Does.Contain("Leitura"));
            Assert.That(result.Message, Does.Contain("B/s"));
        });
    }

    [Test]
    public void Memory_AvailableBytes_Override_GovernsThreshold()
    {
        var definition = new SensorDefinition
        {
            Name = "Memória",
            SensorType = SensorType.Memory,
            MonitoredChannel = "available_bytes",
            Comparison = SensorComparison.LowerIsWorse,
            ThresholdUnit = SensorChannelUnit.Bytes,
            WarningThreshold = 500,
            CriticalThreshold = 200
        };

        var result = Eval(definition, new AgentSensorMeasureDto { UsedPercent = 70, FreeBytes = 300, TotalBytes = 1000 });

        Assert.That(result.Status, Is.EqualTo(SensorStatus.Warning));
        Assert.That(result.PrimaryChannel, Is.EqualTo("available_bytes"));
        Assert.That(result.PrimaryValue, Is.EqualTo(300));
        Assert.That(result.Message, Does.Contain("B"));
    }

    [Test]
    public void SmartStatus_ReallocatedSectors_Override_GovernsThreshold()
    {
        var definition = new SensorDefinition
        {
            Name = "SMART",
            SensorType = SensorType.SmartStatus,
            MonitoredChannel = "reallocated_sectors",
            Comparison = SensorComparison.HigherIsWorse,
            ThresholdUnit = SensorChannelUnit.Count,
            WarningThreshold = 1,
            CriticalThreshold = 10
        };

        var result = Eval(definition, new AgentSensorMeasureDto
        {
            SmartStatus = "Healthy", TemperatureC = 35, ReallocatedSectors = 5
        });

        Assert.That(result.Status, Is.EqualTo(SensorStatus.Warning));
        Assert.That(result.PrimaryChannel, Is.EqualTo("reallocated_sectors"));
        Assert.That(result.PrimaryValue, Is.EqualTo(5));
        Assert.That(result.Message, Does.Contain("Setores realocados"));
    }

    [Test]
    public void Ping_MissingSelectedChannel_IsUnknown_NotPassingWithFallbackValue()
    {
        // Regressão: PrimaryValue não pode herdar a latência média (outro canal)
        // quando o canal monitorado escolhido (latency_min_ms) não veio.
        var definition = new SensorDefinition
        {
            Name = "Ping mínimo",
            SensorType = SensorType.Ping,
            Target = "8.8.8.8",
            MonitoredChannel = "latency_min_ms",
            Comparison = SensorComparison.HigherIsWorse,
            ThresholdUnit = SensorChannelUnit.Milliseconds,
            WarningThreshold = 100,
            CriticalThreshold = 200
        };
        var measure = new AgentSensorMeasureDto
        {
            Sent = 4, Replies = 4, AvgRttMs = 2, LatencyMaxMs = 3, JitterMs = 1, LossPercent = 0
        };

        var result = Eval(definition, measure);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Unknown));
            Assert.That(result.Severity, Is.Null);
            Assert.That(result.PrimaryChannel, Is.EqualTo("latency_min_ms"));
            Assert.That(result.PrimaryValue, Is.Null, "não pode herdar AvgRttMs de outro canal");
            Assert.That(result.Message, Does.Contain("sem medição"));
        });
    }

    [Test]
    public void HttpProbe_MissingSelectedChannel_IsUnknown_NotPassingWithTotalMs()
    {
        // URL http:// não tem TLS: tls_ms fica ausente, embora total_ms exista.
        var definition = new SensorDefinition
        {
            Name = "HTTP TLS",
            SensorType = SensorType.HttpProbe,
            Target = "http://host.local",
            MonitoredChannel = "tls_ms",
            Comparison = SensorComparison.HigherIsWorse,
            ThresholdUnit = SensorChannelUnit.Milliseconds,
            WarningThreshold = 50,
            CriticalThreshold = 100
        };
        var measure = new AgentSensorMeasureDto
        {
            StatusCode = 200, TotalMs = 100, DnsMs = 1, ConnectMs = 1, TtfbMs = 1, Bytes = 10
        };

        var result = Eval(definition, measure);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(SensorStatus.Unknown));
            Assert.That(result.Severity, Is.Null);
            Assert.That(result.PrimaryChannel, Is.EqualTo("tls_ms"));
            Assert.That(result.PrimaryValue, Is.Null, "não pode herdar TotalMs de outro canal");
            Assert.That(result.Message, Does.Contain("sem medição"));
        });
    }

    [Test]
    public void TcpPort_MissingConnectMs_IsUnknown_NotPassingWithOpenFlag()
    {
        var definition = new SensorDefinition
        {
            Name = "Porta",
            SensorType = SensorType.TcpPort,
            Target = "host:443",
            MonitoredChannel = "connect_ms",
            Comparison = SensorComparison.HigherIsWorse,
            ThresholdUnit = SensorChannelUnit.Milliseconds,
            WarningThreshold = 50,
            CriticalThreshold = 100
        };

        var result = Eval(definition, new AgentSensorMeasureDto { Running = true });

        Assert.That(result.Status, Is.EqualTo(SensorStatus.Unknown));
        Assert.That(result.PrimaryChannel, Is.EqualTo("connect_ms"));
        Assert.That(result.PrimaryValue, Is.Null);
    }

    [Test]
    public void HttpThroughput_Upload_IsNotOfferedForThresholdWhenAgentDoesNotCollectIt()
    {
        var upload = SensorChannelCatalog.Catalog(SensorType.HttpThroughput)
            .Single(c => c.Key == "upload_mbps");

        Assert.That(upload.Thresholdable, Is.False,
            "upload_mbps não é emitido pelo agente atual; não pode ser métrica monitorada");
        Assert.That(SensorChannelCatalog.Catalog(SensorType.HttpThroughput)
            .Single(c => c.Key == "download_mbps").Thresholdable, Is.True);
    }

    // ── Catálogo: metadados, lista oficial e endpoint ────────────────────────

    [Test]
    public void Catalog_ExposesAllBuiltInTypes_WithMetadataAndNoScript()
    {
        var entries = SensorChannelCatalog.CatalogEntries();

        Assert.That(entries.Any(e => e.SensorType == SensorType.Script), Is.False, "Script declara os seus canais");
        Assert.That(entries.Select(e => e.SensorType).Distinct().Count(),
            Is.EqualTo(Enum.GetValues<SensorType>().Count(t => t != SensorType.Script)));

        foreach (var entry in entries)
        {
            Assert.That(entry.Channels, Is.Not.Empty, $"{entry.SensorType} sem canais no catálogo");
            Assert.That(entry.Channels.Count(c => c.IsPrimary), Is.EqualTo(1), $"{entry.SensorType}: um único primário nativo");
            foreach (var channel in entry.Channels)
            {
                Assert.That(channel.Key, Is.Not.Empty);
                Assert.That(channel.Label, Is.Not.Empty);
                Assert.That(Enum.IsDefined(channel.Unit), Is.True);
                Assert.That(Enum.IsDefined(channel.DefaultComparison), Is.True, $"{entry.SensorType}.{channel.Key} sem defaultComparison");
                if (channel.Thresholdable)
                    Assert.That(channel.Unit, Is.Not.EqualTo(SensorChannelUnit.Boolean), $"{entry.SensorType}.{channel.Key}: booleano não é alertável");
            }
        }

        var disk = entries.Single(e => e.SensorType == SensorType.DiskSpace);
        var usedBytes = disk.Channels.Single(c => c.Key == "used_bytes");
        Assert.That(usedBytes.Unit, Is.EqualTo(SensorChannelUnit.Bytes));
        Assert.That(usedBytes.Thresholdable, Is.True);
        Assert.That(usedBytes.DefaultComparison, Is.EqualTo(SensorComparison.HigherIsWorse));
        var freePercent = disk.Channels.Single(c => c.Key == "free_percent");
        Assert.That(freePercent.Label, Does.Contain("%"), "rótulo com unidade explícita");
        Assert.That(disk.Channels.Single(c => c.Key == "free_bytes").Label, Does.Contain("bytes"));
        Assert.That(disk.Channels.Single(c => c.Key == "used_percent").DefaultComparison, Is.EqualTo(SensorComparison.HigherIsWorse));
        Assert.That(disk.Channels.Single(c => c.Key == "free_percent").DefaultComparison, Is.EqualTo(SensorComparison.LowerIsWorse));
        Assert.That(disk.Channels.Single(c => c.Key == "total_bytes").Thresholdable, Is.False);
    }

    [Test]
    public void ChannelCatalogEndpoint_RequiresSensorsView_AndSerializesMetadata()
    {
        var method = typeof(SensorsController).GetMethod(nameof(SensorsController.GetChannelCatalog));
        Assert.That(method, Is.Not.Null);
        var attribute = method!.GetCustomAttributes<RequirePermissionAttribute>().SingleOrDefault();
        Assert.That(attribute, Is.Not.Null, "endpoint precisa de RequirePermission(Sensors, View)");
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Assert.That(typeof(RequirePermissionAttribute).GetField("_resource", flags)!.GetValue(attribute), Is.EqualTo(ResourceType.Sensors));
        Assert.That(typeof(RequirePermissionAttribute).GetField("_action", flags)!.GetValue(attribute), Is.EqualTo(ActionType.View));

        var controller = new SensorsController(null!, null!);
        var result = controller.GetChannelCatalog() as OkObjectResult;
        Assert.That(result, Is.Not.Null);
        var payload = result!.Value as IReadOnlyList<SensorChannelCatalogTypeDto>;
        Assert.That(payload, Is.Not.Null);

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        });
        Assert.That(json, Does.Contain("\"sensorType\":\"DiskSpace\""));
        Assert.That(json, Does.Contain("\"used_bytes\""));
        Assert.That(json, Does.Contain("\"thresholdable\":true"));
        Assert.That(json, Does.Contain("\"defaultComparison\":\"LowerIsWorse\""));
        Assert.That(json, Does.Not.Contain("\"sensorType\":\"Script\""));
    }

    [Test]
    public void Resolve_Native_ReturnsOfficialCatalogWithLegacyPrimaryMarked()
    {
        var definition = new SensorDefinition
        {
            SensorType = SensorType.Ping,
            ChannelsJson = "[{\"key\":\"latency_avg_ms\",\"isPrimary\":false}," +
                            "{\"key\":\"jitter_ms\",\"isPrimary\":true}]",
            MonitoredChannel = "latency_max_ms"
        };

        var resolved = SensorChannelCatalog.Resolve(definition);

        Assert.That(resolved.Select(c => c.Key), Is.EquivalentTo(
            SensorChannelCatalog.Resolve(new SensorDefinition { SensorType = SensorType.Ping }).Select(c => c.Key)));
        Assert.That(resolved.Single(c => c.IsPrimary).Key, Is.EqualTo("latency_max_ms"));
        Assert.That(SensorChannelCatalog.EffectiveChannel(definition), Is.EqualTo("latency_max_ms"));

        definition.MonitoredChannel = null;
        Assert.That(SensorChannelCatalog.EffectiveChannel(definition), Is.EqualTo("jitter_ms"),
            "sem monitoredChannel, o isPrimary legado de ChannelsJson volta a valer");

        definition.ChannelsJson = null;
        Assert.That(SensorChannelCatalog.EffectiveChannel(definition), Is.EqualTo("latency_avg_ms"),
            "sem override algum, cai no primário nativo do catálogo");
    }

    [Test]
    public void Resolve_Script_KeepsDeclaredChannelsUnchanged()
    {
        var definition = new SensorDefinition
        {
            SensorType = SensorType.Script,
            ChannelsJson = "[{\"key\":\"a\",\"isPrimary\":false},{\"key\":\"b\",\"isPrimary\":true}]",
            MonitoredChannel = "qualquer_coisa"
        };

        var resolved = SensorChannelCatalog.Resolve(definition);

        Assert.That(resolved.Select(c => c.Key), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(SensorChannelCatalog.EffectiveChannel(definition), Is.EqualTo("b"));
    }
}
