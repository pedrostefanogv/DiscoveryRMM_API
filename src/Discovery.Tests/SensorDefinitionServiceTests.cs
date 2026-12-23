using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Exceptions;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Tests;

/// <summary>
/// Listagem de definições de sensor: nomes de cliente/site/agente resolvidos em
/// lote, filtros novos e paginação explícita (antes a lista cortava em 500 itens
/// sem avisar o cliente).
/// </summary>
public class SensorDefinitionServiceTests
{
    [Test]
    public async Task ListAsync_ShouldResolveClientSiteAndAgentNames()
    {
        await using var fixture = await CreateFixtureAsync();

        var page = await fixture.Service.ListAsync(
            scopeType: null,
            clientId: null,
            siteId: null,
            agentId: null,
            includeInactive: false,
            cancellationToken: CancellationToken.None);

        Assert.That(page.Total, Is.EqualTo(4));
        Assert.That(page.Count, Is.EqualTo(4));

        var clientSensor = page.Items.Single(item => item.Id == fixture.ClientSensor.Id);
        Assert.That(clientSensor.ClientName, Is.EqualTo("Cliente Alfa"));
        Assert.That(clientSensor.SiteName, Is.Null);
        Assert.That(clientSensor.AgentName, Is.Null);

        var siteSensor = page.Items.Single(item => item.Id == fixture.SiteSensor.Id);
        Assert.That(siteSensor.SiteName, Is.EqualTo("Site Beta"));
        Assert.That(siteSensor.ClientName, Is.Null);

        // Agente sem DisplayName cai no hostname.
        var agentSensor = page.Items.Single(item => item.Id == fixture.AgentSensor.Id);
        Assert.That(agentSensor.AgentName, Is.EqualTo("host-01"));

        // Agente com DisplayName usa o DisplayName.
        var namedAgentSensor = page.Items.Single(item => item.Id == fixture.NamedAgentSensor.Id);
        Assert.That(namedAgentSensor.AgentName, Is.EqualTo("Servidor de Arquivos"));
    }

    [Test]
    public async Task ListAsync_ShouldFilterBySearchSensorTypeAndIsActive()
    {
        await using var fixture = await CreateFixtureAsync();

        var byName = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            search: "disco", cancellationToken: CancellationToken.None);
        Assert.That(byName.Items.Select(item => item.Id), Is.EquivalentTo(new[] { fixture.ClientSensor.Id }));

        var byKey = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            search: "cpu_", cancellationToken: CancellationToken.None);
        Assert.That(byKey.Items.Select(item => item.Id), Is.EquivalentTo(new[] { fixture.SiteSensor.Id }));

        var byType = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            sensorType: SensorType.Cpu, cancellationToken: CancellationToken.None);
        Assert.That(byType.Items.Select(item => item.Id), Is.EquivalentTo(new[] { fixture.SiteSensor.Id }));

        var onlyInactive = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            isActive: false, cancellationToken: CancellationToken.None);
        Assert.That(onlyInactive.Items.Select(item => item.Id), Is.EquivalentTo(new[] { fixture.InactiveSensor.Id }));

        // Sem includeInactive o filtro base já restringe a ativos.
        var defaultList = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: false,
            cancellationToken: CancellationToken.None);
        Assert.That(defaultList.Items.Any(item => item.Id == fixture.InactiveSensor.Id), Is.False);
    }

    [Test]
    public async Task ListAsync_ShouldPageAndReportTotal()
    {
        await using var fixture = await CreateFixtureAsync();

        var firstPage = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            page: 1, pageSize: 2, cancellationToken: CancellationToken.None);

        Assert.That(firstPage.Total, Is.EqualTo(5));
        Assert.That(firstPage.Count, Is.EqualTo(2));
        Assert.That(firstPage.Page, Is.EqualTo(1));
        Assert.That(firstPage.PageSize, Is.EqualTo(2));

        var secondPage = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            page: 2, pageSize: 2, cancellationToken: CancellationToken.None);

        Assert.That(secondPage.Total, Is.EqualTo(5));
        Assert.That(secondPage.Count, Is.EqualTo(2));

        var firstIds = firstPage.Items.Select(item => item.Id).ToList();
        var secondIds = secondPage.Items.Select(item => item.Id).ToList();
        Assert.That(firstIds.Intersect(secondIds), Is.Empty);
        Assert.That(firstIds.Concat(secondIds).Distinct().Count(), Is.EqualTo(4));

        // A página 3 fecha as 5 definições.
        var thirdPage = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            page: 3, pageSize: 2, cancellationToken: CancellationToken.None);
        Assert.That(thirdPage.Total, Is.EqualTo(5));
        Assert.That(thirdPage.Count, Is.EqualTo(1));
        Assert.That(thirdPage.Items.Select(item => item.Id).Except(firstIds.Concat(secondIds)).ToList(), Has.Count.EqualTo(1));

        // Página além do fim devolve vazio, mas mantém o total.
        var beyond = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            page: 9, pageSize: 2, cancellationToken: CancellationToken.None);
        Assert.That(beyond.Items, Is.Empty);
        Assert.That(beyond.Total, Is.EqualTo(5));
    }

    [Test]
    public async Task ListAsync_ShouldClampPageSizeToMaximum()
    {
        await using var fixture = await CreateFixtureAsync();

        var page = await fixture.Service.ListAsync(
            null, null, null, null, includeInactive: true,
            pageSize: 10_000, cancellationToken: CancellationToken.None);

        Assert.That(page.PageSize, Is.EqualTo(SensorDefinitionService.MaxPageSize));
        Assert.That(page.Page, Is.EqualTo(1));
    }

    [Test]
    public async Task GetAsync_ShouldResolveScopeNames()
    {
        await using var fixture = await CreateFixtureAsync();

        var dto = await fixture.Service.GetAsync(fixture.AgentSensor.Id, CancellationToken.None);

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.AgentName, Is.EqualTo("host-01"));
    }

    // ── Canal monitorado: round-trip, herança legada, validação e projeção ──

    [Test]
    public async Task CreateUpdateAndClear_MonitoredChannel_RoundTrip()
    {
        await using var fixture = await CreateFixtureAsync();

        var created = await fixture.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Disco C:",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 85,
            CriticalThreshold = 95,
            ThresholdUnit = SensorChannelUnit.Bytes, // coerção: a unidade vem do canal
            MonitoredChannel = "used_percent"
        }, "tester");

        Assert.Multiple(() =>
        {
            Assert.That(created.MonitoredChannel, Is.EqualTo("used_percent"));
            Assert.That(created.ThresholdUnit, Is.EqualTo(SensorChannelUnit.Percent), "unidade derivada do canal");
            Assert.That(created.Comparison, Is.EqualTo(SensorComparison.HigherIsWorse), "direção sugerida do canal no create");
            Assert.That(created.Channels.Single(c => c.IsPrimary).Key, Is.EqualTo("used_percent"));
            Assert.That(created.Channels.Any(c => c.Key == "used_bytes" && c.Thresholdable), Is.True);
        });

        var updated = await fixture.Service.UpdateAsync(created.Id, new SensorUpsertRequest
        {
            Name = "Disco C:",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 300,
            CriticalThreshold = 100,
            Comparison = SensorComparison.LowerIsWorse,
            MonitoredChannel = "free_bytes"
        }, "tester");

        Assert.That(updated, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(updated!.MonitoredChannel, Is.EqualTo("free_bytes"));
            Assert.That(updated.ThresholdUnit, Is.EqualTo(SensorChannelUnit.Bytes));
            Assert.That(updated.Channels.Single(c => c.IsPrimary).Key, Is.EqualTo("free_bytes"));
        });

        var cleared = await fixture.Service.UpdateAsync(created.Id, new SensorUpsertRequest
        {
            Name = "Disco C:",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 30,
            CriticalThreshold = 10,
            Comparison = SensorComparison.LowerIsWorse,
            Channels = [],
            MonitoredChannel = null
        }, "tester");

        Assert.That(cleared, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(cleared!.MonitoredChannel, Is.Null, "null no PUT limpa o override");
            Assert.That(cleared.Channels.Single(c => c.IsPrimary).Key, Is.EqualTo("free_percent"), "volta ao primário nativo");
            Assert.That(cleared.ThresholdUnit, Is.EqualTo(SensorChannelUnit.Percent),
                "ao limpar, a unidade volta a ser a do canal efetivo (free_percent)");
        });

        fixture.Db.ChangeTracker.Clear();
        var stored = await fixture.Db.SensorDefinitions.AsNoTracking().SingleAsync(s => s.Id == created.Id);
        Assert.That(stored.MonitoredChannel, Is.Null);
    }

    [Test]
    public async Task ClearMonitoredChannel_ReDerivesUnitBeforeValidatingPercentBounds()
    {
        await using var fixture = await CreateFixtureAsync();

        var created = await fixture.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Disco usado em bytes",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 700,
            CriticalThreshold = 900,
            Comparison = SensorComparison.HigherIsWorse,
            MonitoredChannel = "used_bytes"
        }, "tester");
        Assert.That(created.ThresholdUnit, Is.EqualTo(SensorChannelUnit.Bytes));

        // Sem thresholdUnit no request: o canal efetivo volta a free_percent e a
        // unidade precisa virar Percent antes da validação de faixa 0..100.
        var invalidAfterClear = await Assert.ThrowsAsync<SensorValidationException>(async () =>
            await fixture.Service.UpdateAsync(created.Id, new SensorUpsertRequest
            {
                Name = "Disco usado em bytes",
                SensorType = SensorType.DiskSpace,
                ScopeType = AppApprovalScopeType.Global,
                Target = "C:",
                WarningThreshold = 150,
                CriticalThreshold = 120,
                Comparison = SensorComparison.LowerIsWorse,
                MonitoredChannel = null
            }, "tester"));
        Assert.That(invalidAfterClear!.Message, Does.Contain("percentual"));

        fixture.Db.ChangeTracker.Clear();
        var stored = await fixture.Db.SensorDefinitions.AsNoTracking().SingleAsync(s => s.Id == created.Id);
        Assert.That(stored.MonitoredChannel, Is.EqualTo("used_bytes"), "update rejeitado não persiste");
        Assert.That(stored.ThresholdUnit, Is.EqualTo(SensorChannelUnit.Bytes));
    }

    [Test]
    public async Task ClearMonitoredChannel_FallsBackToLegacyIsPrimary_ThenToNative()
    {
        await using var fixture = await CreateFixtureAsync();

        var created = await fixture.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Disco legado",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 85,
            CriticalThreshold = 95,
            Comparison = SensorComparison.HigherIsWorse,
            Channels =
            [
                new SensorChannelDto { Key = "free_percent", Label = "Livre", Unit = SensorChannelUnit.Percent, IsPrimary = false },
                new SensorChannelDto { Key = "used_percent", Label = "Usado", Unit = SensorChannelUnit.Percent, IsPrimary = true }
            ]
        }, "tester");

        Assert.That(created.MonitoredChannel, Is.Null);
        Assert.That(created.Channels, Has.Count.EqualTo(5), "lista oficial do catálogo, não a declarada");
        Assert.That(created.Channels.Single(c => c.IsPrimary).Key, Is.EqualTo("used_percent"), "hidrata o isPrimary legado");

        var withMonitored = await fixture.Service.UpdateAsync(created.Id, new SensorUpsertRequest
        {
            Name = "Disco legado",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 85,
            CriticalThreshold = 95,
            Comparison = SensorComparison.HigherIsWorse,
            MonitoredChannel = "free_bytes"
        }, "tester");
        Assert.That(withMonitored!.Channels.Single(c => c.IsPrimary).Key, Is.EqualTo("free_bytes"));

        var clearedToLegacy = await fixture.Service.UpdateAsync(created.Id, new SensorUpsertRequest
        {
            Name = "Disco legado",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 85,
            CriticalThreshold = 95,
            Comparison = SensorComparison.HigherIsWorse,
            MonitoredChannel = null
        }, "tester");
        Assert.That(clearedToLegacy!.MonitoredChannel, Is.Null);
        Assert.That(clearedToLegacy.Channels.Single(c => c.IsPrimary).Key, Is.EqualTo("used_percent"),
            "sem monitoredChannel, o isPrimary legado volta a governar");

        var clearedChannels = await fixture.Service.UpdateAsync(created.Id, new SensorUpsertRequest
        {
            Name = "Disco legado",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 85,
            CriticalThreshold = 95,
            Comparison = SensorComparison.HigherIsWorse,
            Channels = [],
            MonitoredChannel = null
        }, "tester");
        Assert.That(clearedChannels!.Channels.Single(c => c.IsPrimary).Key, Is.EqualTo("free_percent"),
            "sem legado, cai no primário nativo");
    }

    [Test]
    public async Task MonitoredChannel_Validation_RejectsInvalidBooleanAndScript()
    {
        await using var fixture = await CreateFixtureAsync();

        var invalid = await Assert.ThrowsAsync<SensorValidationException>(async () =>
            await fixture.Service.CreateAsync(new SensorUpsertRequest
            {
                Name = "Canal inexistente",
                SensorType = SensorType.DiskSpace,
                ScopeType = AppApprovalScopeType.Global,
                WarningThreshold = 15,
                CriticalThreshold = 10,
                Comparison = SensorComparison.LowerIsWorse,
                ThresholdUnit = SensorChannelUnit.Percent,
                MonitoredChannel = "latency_avg_ms"
            }, "tester"));
        Assert.That(invalid!.Message, Does.Contain("não existe"));

        var boolean = await Assert.ThrowsAsync<SensorValidationException>(async () =>
            await fixture.Service.CreateAsync(new SensorUpsertRequest
            {
                Name = "Porta booleana",
                SensorType = SensorType.TcpPort,
                ScopeType = AppApprovalScopeType.Global,
                Target = "127.0.0.1:80",
                MonitoredChannel = "open"
            }, "tester"));
        Assert.That(boolean!.Message, Does.Contain("não é alertável"));

        var script = await Assert.ThrowsAsync<SensorValidationException>(async () =>
            await fixture.Service.CreateAsync(new SensorUpsertRequest
            {
                Name = "Script com canal monitorado",
                SensorType = SensorType.Script,
                ScopeType = AppApprovalScopeType.Global,
                OptionsJson = "{\"inlineContent\":\"echo ok\"}",
                Channels = [new SensorChannelDto { Key = "x", Label = "X", Unit = SensorChannelUnit.Count, IsPrimary = true }],
                MonitoredChannel = "x"
            }, "tester"));
        Assert.That(script!.Message, Does.Contain("script"));

        // Plano aprovado exclui Processo/BitLocker/ADConsistency do seletor de métrica:
        var process = await Assert.ThrowsAsync<SensorValidationException>(async () =>
            await fixture.Service.CreateAsync(new SensorUpsertRequest
            {
                Name = "Processo com métrica excluída",
                SensorType = SensorType.Process,
                ScopeType = AppApprovalScopeType.Global,
                Target = "notepad",
                MonitoredChannel = "count"
            }, "tester"));
        Assert.That(process!.Message, Does.Contain("não é alertável"));

        var bitLocker = await Assert.ThrowsAsync<SensorValidationException>(async () =>
            await fixture.Service.CreateAsync(new SensorUpsertRequest
            {
                Name = "BitLocker com métrica excluída",
                SensorType = SensorType.BitLocker,
                ScopeType = AppApprovalScopeType.Global,
                Target = "C:",
                MonitoredChannel = "encryption_percent"
            }, "tester"));
        Assert.That(bitLocker!.Message, Does.Contain("não é alertável"));

        // Regra legada restaurada: Processo continua sem limiares numéricos.
        var processThresholds = await Assert.ThrowsAsync<SensorValidationException>(async () =>
            await fixture.Service.CreateAsync(new SensorUpsertRequest
            {
                Name = "Processo com limiar",
                SensorType = SensorType.Process,
                ScopeType = AppApprovalScopeType.Global,
                Target = "notepad",
                WarningThreshold = 1,
                CriticalThreshold = 2,
                Comparison = SensorComparison.HigherIsWorse
            }, "tester"));
        Assert.That(processThresholds!.Message, Does.Contain("não usam limiares numéricos"));
    }

    [Test]
    public async Task Update_RefreshesStateProjection_WithoutRewritingHistory()
    {
        await using var fixture = await CreateFixtureAsync();

        var created = await fixture.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Disco projeção",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 15,
            CriticalThreshold = 10,
            Comparison = SensorComparison.LowerIsWorse,
            ThresholdUnit = SensorChannelUnit.Percent,
            MonitoredChannel = "free_percent"
        }, "tester");

        var agentId = fixture.AgentSensor.AgentId!.Value;
        var oldRunAt = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        const string channelsC = "{\"free_percent\":12,\"used_percent\":88,\"free_bytes\":120,\"used_bytes\":880,\"total_bytes\":1000}";
        const string channelsD = "{\"free_percent\":5,\"used_percent\":95,\"free_bytes\":50,\"used_bytes\":950,\"total_bytes\":1000}";

        fixture.Db.AgentSensorStates.AddRange(
            new AgentSensorState
            {
                Id = Guid.NewGuid(), AgentId = agentId, SensorId = created.Id, TargetKey = "C:",
                Status = SensorStatus.Warning, Severity = SensorSeverity.Warning, Message = "C:: 12% livre.",
                ChannelsJson = channelsC, PrimaryChannel = "free_percent", PrimaryValue = 12,
                TotalRuns = 7, TotalFailures = 2, ConsecutiveFailures = 1,
                LastRunAt = oldRunAt, UpdatedAt = oldRunAt, CreatedAt = oldRunAt
            },
            new AgentSensorState
            {
                Id = Guid.NewGuid(), AgentId = agentId, SensorId = created.Id, TargetKey = "D:",
                Status = SensorStatus.Failing, Severity = SensorSeverity.Critical, Message = "D:: 5% livre.",
                ChannelsJson = channelsD, PrimaryChannel = "free_percent", PrimaryValue = 5,
                TotalRuns = 3, TotalFailures = 1, ConsecutiveFailures = 1,
                LastRunAt = oldRunAt, UpdatedAt = oldRunAt, CreatedAt = oldRunAt
            });
        fixture.Db.AgentSensorSamples.Add(new AgentSensorSample
        {
            Id = 1, AgentId = agentId, SensorId = created.Id, TargetKey = "C:",
            CollectedAt = oldRunAt, CapturedAt = oldRunAt, Status = SensorStatus.Warning, Severity = SensorSeverity.Warning,
            ChannelsJson = channelsC, Message = "C:: 12% livre.", RunId = Guid.NewGuid()
        });
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();

        var updated = await fixture.Service.UpdateAsync(created.Id, new SensorUpsertRequest
        {
            Name = "Disco projeção",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Global,
            Target = "C:",
            WarningThreshold = 700,
            CriticalThreshold = 900,
            Comparison = SensorComparison.HigherIsWorse,
            MonitoredChannel = "used_bytes"
        }, "tester");
        Assert.That(updated!.MonitoredChannel, Is.EqualTo("used_bytes"));
        Assert.That(updated.ThresholdUnit, Is.EqualTo(SensorChannelUnit.Bytes));

        fixture.Db.ChangeTracker.Clear();
        var states = await fixture.Db.AgentSensorStates.AsNoTracking().Where(s => s.SensorId == created.Id).ToListAsync();
        var c = states.Single(s => s.TargetKey == "C:");
        var d = states.Single(s => s.TargetKey == "D:");

        Assert.Multiple(() =>
        {
            Assert.That(c.PrimaryChannel, Is.EqualTo("used_bytes"));
            Assert.That(c.PrimaryValue, Is.EqualTo(880));
            Assert.That(d.PrimaryChannel, Is.EqualTo("used_bytes"));
            Assert.That(d.PrimaryValue, Is.EqualTo(950));
            Assert.That(c.Message, Is.EqualTo("C:: 12% livre."), "mensagem histórica intacta");
            Assert.That(c.ChannelsJson, Does.Contain("free_percent"), "canais projetados intactos");
            Assert.That(c.TotalRuns, Is.EqualTo(7));
            Assert.That(c.LastRunAt, Is.EqualTo(oldRunAt));
            Assert.That(c.UpdatedAt, Is.EqualTo(oldRunAt));
        });

        var samples = await fixture.Db.AgentSensorSamples.AsNoTracking().Where(s => s.SensorId == created.Id).ToListAsync();
        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.That(samples[0].ChannelsJson, Does.Contain("free_percent"));
        Assert.That(samples[0].Message, Is.EqualTo("C:: 12% livre."));
        Assert.That(samples[0].Status, Is.EqualTo(SensorStatus.Warning));
    }

    private static async Task<SensorFixture> CreateFixtureAsync()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"sensor-definition-tests-{Guid.NewGuid():N}")
            .Options;

        var db = new TestDiscoveryDbContext(options);

        var now = DateTime.UtcNow;
        var client = new Client { Id = Guid.NewGuid(), Name = "Cliente Alfa", CreatedAt = now, UpdatedAt = now };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Site Beta", CreatedAt = now, UpdatedAt = now };
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = site.Id,
            Hostname = "host-01",
            Status = AgentStatus.Online,
            CreatedAt = now,
            UpdatedAt = now
        };
        var namedAgent = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = site.Id,
            Hostname = "host-02",
            DisplayName = "Servidor de Arquivos",
            Status = AgentStatus.Online,
            CreatedAt = now,
            UpdatedAt = now
        };

        var clientSensor = NewDefinition("Uso de disco", "disco_c", SensorType.DiskSpace, AppApprovalScopeType.Client, clientId: client.Id);
        var siteSensor = NewDefinition("Uso de CPU", "cpu_site", SensorType.Cpu, AppApprovalScopeType.Site, siteId: site.Id);
        var agentSensor = NewDefinition("Ping do host", "ping_agent", SensorType.Ping, AppApprovalScopeType.Agent, agentId: agent.Id);
        var namedAgentSensor = NewDefinition("Memória do host", "mem_agent", SensorType.Memory, AppApprovalScopeType.Agent, agentId: namedAgent.Id);
        var inactiveSensor = NewDefinition("Sensor desligado", "off_sensor", SensorType.Uptime, AppApprovalScopeType.Client, clientId: client.Id);
        inactiveSensor.IsActive = false;

        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.AddRange(agent, namedAgent);
        db.SensorDefinitions.AddRange(clientSensor, siteSensor, agentSensor, namedAgentSensor, inactiveSensor);
        await db.SaveChangesAsync();

        var service = new SensorDefinitionService(
            db,
            new TestAgentLabelRepository(),
            new TestAgentRepository(db),
            new TestSiteRepository(db));

        return new SensorFixture(db, service, clientSensor, siteSensor, agentSensor, namedAgentSensor, inactiveSensor);
    }

    private static SensorDefinition NewDefinition(
        string name,
        string key,
        SensorType sensorType,
        AppApprovalScopeType scopeType,
        Guid? clientId = null,
        Guid? siteId = null,
        Guid? agentId = null)
    {
        var now = DateTime.UtcNow;
        return new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Key = key,
            Name = name,
            SensorType = sensorType,
            ScopeType = scopeType,
            ClientId = clientId,
            SiteId = siteId,
            AgentId = agentId,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
            LastUpdatedAt = now
        };
    }

    private sealed class SensorFixture : IAsyncDisposable
    {
        public SensorFixture(
            DiscoveryDbContext db,
            SensorDefinitionService service,
            SensorDefinition clientSensor,
            SensorDefinition siteSensor,
            SensorDefinition agentSensor,
            SensorDefinition namedAgentSensor,
            SensorDefinition inactiveSensor)
        {
            Db = db;
            Service = service;
            ClientSensor = clientSensor;
            SiteSensor = siteSensor;
            AgentSensor = agentSensor;
            NamedAgentSensor = namedAgentSensor;
            InactiveSensor = inactiveSensor;
        }

        public DiscoveryDbContext Db { get; }
        public SensorDefinitionService Service { get; }
        public SensorDefinition ClientSensor { get; }
        public SensorDefinition SiteSensor { get; }
        public SensorDefinition AgentSensor { get; }
        public SensorDefinition NamedAgentSensor { get; }
        public SensorDefinition InactiveSensor { get; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
        }
    }

    private sealed class TestDiscoveryDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowedTypes = new HashSet<Type>
            {
                typeof(Client),
                typeof(Site),
                typeof(Agent),
                typeof(SensorDefinition),
                typeof(AgentSensorState),
                typeof(AgentSensorSample)
            };

            foreach (var entityType in typeof(Client).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null && type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(type => !allowedTypes.Contains(type)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<Client>(entity =>
            {
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Name).IsRequired();
            });

            modelBuilder.Entity<Site>(entity =>
            {
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Name).IsRequired();
            });

            modelBuilder.Entity<Agent>(entity =>
            {
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Hostname).IsRequired();
            });

            modelBuilder.Entity<SensorDefinition>(entity =>
            {
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Name).IsRequired();
            });
        }
    }

    private sealed class TestAgentRepository(DiscoveryDbContext db) : IAgentRepository
    {
        public Task<Agent?> GetByIdAsync(Guid id)
            => db.Agents.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id);

        public async Task<IReadOnlyList<Agent>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
        {
            var idList = ids.ToList();
            return await db.Agents.AsNoTracking()
                .Where(item => idList.Contains(item.Id))
                .ToListAsync(ct);
        }

        public Task<IEnumerable<Agent>> GetAllAsync() => throw new NotSupportedException();
        public Task<IEnumerable<Agent>> GetBySiteIdAsync(Guid siteId) => throw new NotSupportedException();
        public Task<IEnumerable<Agent>> GetByClientIdAsync(Guid clientId) => throw new NotSupportedException();
        public Task<Agent> CreateAsync(Agent agent) => throw new NotSupportedException();
        public Task UpdateAsync(Agent agent) => throw new NotSupportedException();
        public Task UpdateStatusAsync(Guid id, AgentStatus status, string? ipAddress) => throw new NotSupportedException();
        public Task ApproveZeroTouchAsync(Guid agentId) => throw new NotSupportedException();
        public Task SetPolicySyncAsync(Guid id, string fingerprint, DateTime syncedAt, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetMaintenanceAsync(Guid id, bool enabled, string? reason, Guid changedByUserId) => throw new NotSupportedException();
        public Task TransferSiteAsync(Guid agentId, Guid newSiteId) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id) => throw new NotSupportedException();
        public Task<IReadOnlyList<Agent>> GetOnlineAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Agent>> GetOnlineIncludingTrashedAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Agent?> GetByIdForDecommissionAsync(Guid id) => throw new NotSupportedException();
        public Task<IReadOnlyList<Agent>> FindByFingerprintAsync(string fingerprintHash, Guid clientId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class TestSiteRepository(DiscoveryDbContext db) : ISiteRepository
    {
        public Task<Site?> GetByIdAsync(Guid id)
            => db.Sites.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id);

        public Task<IEnumerable<Site>> GetByClientIdAsync(Guid clientId, bool includeInactive = false) => throw new NotSupportedException();
        public Task<IEnumerable<Site>> GetByClientIdsAsync(IEnumerable<Guid> clientIds, bool includeInactive = false) => throw new NotSupportedException();
        public Task<IEnumerable<Site>> GetAllAsync(bool includeInactive = false) => throw new NotSupportedException();

        public async Task<IEnumerable<Site>> GetByIdsAsync(IEnumerable<Guid> siteIds, bool includeInactive = false)
        {
            var ids = siteIds.ToArray();
            var query = db.Sites.AsNoTracking().Where(item => ids.Contains(item.Id));
            if (!includeInactive)
                query = query.Where(item => item.IsActive);

            return await query.ToListAsync();
        }

        public Task<Site> CreateAsync(Site site) => throw new NotSupportedException();
        public Task UpdateAsync(Site site) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id) => throw new NotSupportedException();
    }

    private sealed class TestAgentLabelRepository : IAgentLabelRepository
    {
        public Task<IReadOnlyList<AgentLabel>> GetByAgentIdAsync(Guid agentId) => Task.FromResult<IReadOnlyList<AgentLabel>>([]);
        public Task<IReadOnlyList<AgentLabel>> GetByAgentIdsAsync(IReadOnlyCollection<Guid> agentIds) => Task.FromResult<IReadOnlyList<AgentLabel>>([]);
        public Task<(int Total, IReadOnlyList<AgentLabelRuleAgentResponse> Agents)> GetAgentsByRuleIdPagedAsync(Guid ruleId, int page, int pageSize, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Guid>> GetAgentIdsByLabelPagedAsync(string label, Guid? afterAgentId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> CountAgentsByLabelAsync(string label, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentLabelUsageDto>> GetLabelUsageAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetDistinctLabelsAsync(int limit, AgentLabelSourceType? sourceType, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AgentLabel?> GetByIdAsync(Guid id) => throw new NotSupportedException();
        public Task SuppressAutomaticLabelAsync(Guid agentId, string label, string? suppressedBy, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearSuppressionAsync(Guid agentId, string label, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentLabelSuppressionDto>> GetSuppressionsByAgentIdAsync(Guid agentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Guid?> ReleaseSuppressionAsync(Guid suppressionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentLabelChangeLogDto>> GetChangeLogAsync(Guid agentId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentLabelProtectedLabel>> GetProtectedLabelsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AgentLabelProtectedLabel> AddProtectedLabelAsync(AgentLabelProtectedLabel protectedLabel, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RemoveProtectedLabelAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AgentLabel> AddAsync(AgentLabel label) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id) => throw new NotSupportedException();
    }
}
