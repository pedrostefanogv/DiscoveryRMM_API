using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Discovery.Tests;

[TestFixture]
public class SensorBackfillIngestionTests
{
    private sealed class TestDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var keep = new HashSet<Type>
            {
                typeof(Client),
                typeof(Site),
                typeof(Agent),
                typeof(ServerConfiguration),
                typeof(SensorDefinition),
                typeof(AgentSensorState),
                typeof(AgentSensorSample),
                typeof(AgentSensorEvent),
                typeof(AgentMonitoringEvent)
            };
            foreach (var entityType in modelBuilder.Model.GetEntityTypes()
                .Where(t => !keep.Contains(t.ClrType))
                .Select(t => t.ClrType)
                .ToList())
            {
                modelBuilder.Ignore(entityType);
            }
        }
    }

    private static (DiscoveryDbContext Db, Agent Agent, SensorDefinition Def, SensorIngestionService Service, StubAutoTicket AutoTicket, StubNotifier Notifier) CreateHarness()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var db = new TestDbContext(options);

        var client = new Client { Id = Guid.NewGuid(), Name = "Client" };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Site" };
        var agent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "HOST-1" };
        var def = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Disk C",
            SensorType = SensorType.DiskSpace,
            ScopeType = AppApprovalScopeType.Agent,
            AgentId = agent.Id,
            Target = "C:",
            WarningThreshold = 20,
            CriticalThreshold = 10,
            Comparison = SensorComparison.LowerIsWorse,
            StoreSamples = true,
            IsActive = true,
            FailsBeforeAlert = 1,
            SustainSamples = 1,
            MinSeverityToAlert = SensorSeverity.Warning,
            SeverityWhenFailing = SensorSeverity.Critical
        };

        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.SensorDefinitions.Add(def);
        db.SaveChanges();

        var defService = new StubDefinitionService(def);
        var autoTicket = new StubAutoTicket();
        var resolution = new StubAutoTicketResolution();
        var notifier = new StubNotifier();
        var channels = new StubChannelDispatcher();
        var messaging = new StubMessaging();

        var service = new SensorIngestionService(
            db, defService, autoTicket, resolution, channels, notifier, messaging,
            NullLogger<SensorIngestionService>.Instance);

        return (db, agent, def, service, autoTicket, notifier);
    }

    [Test]
    public async Task ExpiredSample_IsRejectedInsteadOfRewrittenToNow()
    {
        var (db, agent, def, service, _, _) = CreateHarness();
        await using var _ = db;

        var batch = new AgentSensorResultBatch
        {
            AgentId = agent.Id,
            Samples =
            [
                new AgentSensorResultDto
                {
                    SensorId = def.Id,
                    TargetKey = "C:",
                    RunId = Guid.NewGuid(),
                    FinishedAt = DateTime.UtcNow.AddDays(-8),
                    Measure = new AgentSensorMeasureDto { FreePercent = 50, TotalBytes = 1000 }
                }
            ]
        };

        var result = await service.IngestAsync(batch);
        Assert.That(result.Accepted, Is.EqualTo(0));
        Assert.That(result.Rejected, Has.Count.EqualTo(1));
        Assert.That(result.Rejected[0].Reason, Is.EqualTo("sample expired"));
        Assert.That(await db.AgentSensorSamples.CountAsync(), Is.EqualTo(0));
    }

    [Test]
    public async Task OutOfOrderBackfill_StoresHistoryWithoutRegressingStateOrAlerting()
    {
        var (db, agent, def, service, autoTicket, notifier) = CreateHarness();
        await using var _ = db;

        var latestAt = DateTime.UtcNow.AddMinutes(-1);
        var olderAt = DateTime.UtcNow.AddMinutes(-60);

        await service.IngestAsync(new AgentSensorResultBatch
        {
            AgentId = agent.Id,
            Samples =
            [
                new AgentSensorResultDto
                {
                    SensorId = def.Id,
                    TargetKey = "C:",
                    RunId = Guid.NewGuid(),
                    FinishedAt = latestAt,
                    Measure = new AgentSensorMeasureDto { FreePercent = 55, TotalBytes = 1000 }
                }
            ]
        });

        await service.IngestAsync(new AgentSensorResultBatch
        {
            AgentId = agent.Id,
            Samples =
            [
                new AgentSensorResultDto
                {
                    SensorId = def.Id,
                    TargetKey = "C:",
                    RunId = Guid.NewGuid(),
                    FinishedAt = olderAt,
                    Measure = new AgentSensorMeasureDto { FreePercent = 5, TotalBytes = 1000 }
                }
            ]
        });

        var state = await db.AgentSensorStates.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(state.Status, Is.EqualTo(SensorStatus.Passing));
            Assert.That(state.PrimaryValue, Is.EqualTo(55));
            Assert.That(state.LastRunAt, Is.EqualTo(latestAt));
        });

        Assert.That(await db.AgentSensorSamples.CountAsync(), Is.EqualTo(2));
        Assert.That(autoTicket.EvaluatedCount, Is.EqualTo(0));
        Assert.That(notifier.PublishedCount, Is.EqualTo(0));
    }

    [Test]
    public async Task OfflineFailureFollowedByRecovery_InSameBatch_DoesNotEmitLiveAlertStorm()
    {
        var (db, agent, def, service, autoTicket, notifier) = CreateHarness();
        await using var _ = db;

        var batch = new AgentSensorResultBatch
        {
            AgentId = agent.Id,
            Samples =
            [
                new AgentSensorResultDto
                {
                    SensorId = def.Id,
                    TargetKey = "C:",
                    RunId = Guid.NewGuid(),
                    FinishedAt = DateTime.UtcNow.AddMinutes(-2),
                    Measure = new AgentSensorMeasureDto { FreePercent = 60, TotalBytes = 1000 }
                },
                new AgentSensorResultDto
                {
                    SensorId = def.Id,
                    TargetKey = "C:",
                    RunId = Guid.NewGuid(),
                    FinishedAt = DateTime.UtcNow.AddMinutes(-45),
                    Measure = new AgentSensorMeasureDto { FreePercent = 5, TotalBytes = 1000 }
                }
            ]
        };

        var result = await service.IngestAsync(batch);
        var state = await db.AgentSensorStates.SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Accepted, Is.EqualTo(2));
            Assert.That(state.Status, Is.EqualTo(SensorStatus.Passing));
            Assert.That(state.PrimaryValue, Is.EqualTo(60));
            Assert.That(autoTicket.EvaluatedCount, Is.EqualTo(0));
            Assert.That(notifier.PublishedCount, Is.EqualTo(0));
        });
        Assert.That(await db.AgentSensorSamples.CountAsync(), Is.EqualTo(2));
    }

    [Test]
    public void Phase3Evaluators_ComputeExpectedStatuses()
    {
        var wuDef = new SensorDefinition { SensorType = SensorType.WindowsUpdateStatus, Name = "WU" };
        var wuEval = SensorEvaluator.Evaluate(wuDef, new AgentSensorMeasureDto
        {
            PendingUpdatesCount = 3, CriticalUpdatesCount = 1, SecurityUpdatesCount = 2, RebootRequired = true
        }, null, null, null, null);
        Assert.That(wuEval.Status, Is.EqualTo(SensorStatus.Failing));

        var taskDef = new SensorDefinition { SensorType = SensorType.ScheduledTaskStatus, Name = "Backup", Target = "Nightly" };
        var taskEval = SensorEvaluator.Evaluate(taskDef, new AgentSensorMeasureDto
        {
            ScheduledTaskState = "Ready", ScheduledTaskLastResult = 0, ScheduledTaskMissedRuns = 0
        }, null, null, null, null);
        Assert.That(taskEval.Status, Is.EqualTo(SensorStatus.Passing));

        var fileDef = new SensorDefinition { SensorType = SensorType.FileAge, Name = "Bak", Target = @"C:\b.bak", WarningThreshold = 60, CriticalThreshold = 120 };
        var missingEval = SensorEvaluator.Evaluate(fileDef, new AgentSensorMeasureDto { FileExists = false }, null, null, null, null);
        Assert.That(missingEval.Status, Is.EqualTo(SensorStatus.Failing));

        var httpDef = new SensorDefinition { SensorType = SensorType.HttpProbe, Name = "API", Target = "https://example" };
        var bodyFail = SensorEvaluator.Evaluate(httpDef, new AgentSensorMeasureDto { StatusCode = 200, TotalMs = 50, BodyMatched = false }, null, null, null, null);
        Assert.That(bodyFail.Status, Is.EqualTo(SensorStatus.Failing));
    }

    private sealed class StubDefinitionService(SensorDefinition def) : ISensorDefinitionService
    {
        public Task<IReadOnlyList<SensorDefinition>> ResolveApplicableAsync(Guid agentId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SensorDefinition>>([def]);

        public Task<SensorDefinitionPageDto> ListAsync(
            AppApprovalScopeType? scopeType, Guid? clientId, Guid? siteId, Guid? agentId, bool includeInactive,
            string? search = null, SensorType? sensorType = null, bool? isActive = null,
            int? page = null, int? pageSize = null, CancellationToken cancellationToken = default,
            SensorTargetOs? targetOs = null)
            => throw new NotImplementedException();

        public Task<SensorDefinitionDto?> GetAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SensorDefinitionDto> CreateAsync(SensorUpsertRequest request, string? actor, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SensorDefinitionDto?> UpdateAsync(Guid id, SensorUpsertRequest request, string? actor, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> DeleteAsync(Guid id, string? actor, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> SetPinnedAsync(Guid id, bool isPinned, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class StubAutoTicket : IAutoTicketOrchestratorService
    {
        public int EvaluatedCount { get; private set; }
        public Task<AutoTicketRuleExecution> EvaluateAsync(AgentMonitoringEvent monitoringEvent, CancellationToken cancellationToken = default)
        {
            EvaluatedCount++;
            return Task.FromResult(new AutoTicketRuleExecution());
        }
    }

    private sealed class StubAutoTicketResolution : IAutoTicketResolutionService
    {
        public Task<Ticket?> CloseCorrelatedTicketAsync(AgentMonitoringEvent resolvedEvent, CancellationToken cancellationToken = default)
            => Task.FromResult<Ticket?>(null);
    }

    private sealed class StubNotifier : INotificationService
    {
        public int PublishedCount { get; private set; }
        public Task<AppNotification> PublishAsync(NotificationPublishRequest request, CancellationToken cancellationToken = default)
        {
            PublishedCount++;
            return Task.FromResult(new AppNotification());
        }
        public Task<IReadOnlyList<AppNotification>> GetRecentAsync(Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null, string? topic = null, NotificationSeverity? severity = null, bool? isRead = null, int limit = 50)
            => throw new NotImplementedException();
        public Task<bool> MarkAsReadAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null)
            => throw new NotImplementedException();
        public Task<bool> DeleteAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null)
            => throw new NotImplementedException();
    }

    private sealed class StubChannelDispatcher : INotificationChannelDispatcher
    {
        public Task DispatchAsync(NotificationPublishRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubMessaging : IAgentMessaging
    {
        public bool IsConnected => true;
        public Task SendCommandAsync(Guid agentId, Guid commandId, string commandType, string payload) => Task.CompletedTask;
        public Task PublishSiteFanoutCommandAsync(Guid clientId, Guid siteId, CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishClientFanoutCommandAsync(Guid clientId, CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishGlobalFanoutCommandAsync(CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishDashboardEventAsync(DashboardEventMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSyncPingAsync(Guid agentId, SyncInvalidationPingMessage ping, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSyncPingAsync(Guid agentId, SyncInvalidationPingMessage ping, Guid overrideClientId, Guid overrideSiteId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendCommandToSubjectAsync(Guid clientId, Guid siteId, Guid agentId, Guid commandId, string commandType, string payload) => Task.CompletedTask;
        public Task PublishRemoteDebugControlAsync(Guid clientId, Guid siteId, Guid agentId, string payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSupportChatServerAsync(Guid clientId, Guid siteId, Guid agentId, TicketChatEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SubscribeToAgentMessagesAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
