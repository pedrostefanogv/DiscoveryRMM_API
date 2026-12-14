using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Agents.Maintenance.Commands;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Security;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.AgentAuth.Handlers;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;
using Discovery.Infrastructure.Cqrs.Agents.QueryHandlers;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

public class AgentMaintenanceTests
{
    private static DiscoveryDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"AgentMaintenanceTests_{Guid.NewGuid()}")
            .Options;
        return new ReducedDbContext(options);
    }

    private sealed class ReducedDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            var allowed = new HashSet<Type>
            {
                typeof(ServerConfiguration),
                typeof(ClientConfiguration),
                typeof(SiteConfiguration),
                typeof(Client),
                typeof(Site),
                typeof(Agent),
                typeof(PatchPolicy),
                typeof(AuthAuditLog),
            };

            foreach (var entityType in typeof(Client).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null &&
                                        type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(type => !allowed.Contains(type)))
            {
                modelBuilder.Ignore(entityType);
            }
        }
    }

    [Test]
    public async Task SetAgentMaintenance_PersistsActorUntilDtoSyncPingAndAudit()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Matriz", IsActive = true };
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = site.Id,
            Hostname = "PC-01",
            Status = AgentStatus.Online,
            LastSeenAt = DateTime.UtcNow
        };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        await db.SaveChangesAsync();

        var agentRepo = new TestAgentRepo(db);
        var siteRepo = new SiteRepository(db);
        var hbCache = new FakeHeartbeatCache(agent.Id);
        var messaging = new RecordingMessaging();
        var syncQueue = new RecordingSyncQueue();
        var auditRepo = new AuthAuditLogRepository(db);
        var actorId = Guid.NewGuid();
        var untilUtc = DateTime.UtcNow.AddHours(2);

        var handler = new SetAgentMaintenanceCommandHandler(
            agentRepo, siteRepo, hbCache, messaging, syncQueue, auditRepo,
            new AllowAllScopeContext(actorId), NullLogger<SetAgentMaintenanceCommandHandler>.Instance);

        var result = await handler.Handle(
            new SetAgentMaintenanceCommand(agent.Id, true, "Troca de SSD", untilUtc, actorId),
            CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        var dto = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(dto.MaintenanceEnabled, Is.True);
            Assert.That(dto.MaintenanceReason, Is.EqualTo("Troca de SSD"));
            Assert.That(dto.MaintenanceChangedByUserId, Is.EqualTo(actorId));
            Assert.That(dto.MaintenanceUntilUtc, Is.Not.Null);
            Assert.That(dto.Status, Is.EqualTo("Online"));
            Assert.That(dto.IsOnline, Is.True);
            Assert.That(messaging.Events, Has.Count.EqualTo(1));
            Assert.That(syncQueue.Pings.Select(p => p.Resource), Is.EquivalentTo(new[]
            {
                SyncResourceType.Configuration,
                SyncResourceType.Sensors,
                SyncResourceType.AutomationPolicy
            }));
        });

        var audit = await db.AuthAuditLogs.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(audit.EventType, Is.EqualTo("AgentMaintenanceEnabled"));
            Assert.That(audit.ActorUserId, Is.EqualTo(actorId));
            Assert.That(audit.TargetId, Is.EqualTo(agent.Id));
        });

        syncQueue.Pings.Clear();
        var disableResult = await handler.Handle(
            new SetAgentMaintenanceCommand(agent.Id, false, null, null, actorId),
            CancellationToken.None);

        Assert.That(disableResult.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(disableResult.Value!.MaintenanceEnabled, Is.False);
            Assert.That(disableResult.Value!.MaintenanceUntilUtc, Is.Null);
            Assert.That(syncQueue.Pings, Has.Count.EqualTo(3));
        });
    }

    [Test]
    public async Task SetScopeMaintenance_SiteAndClient_AffectsOnlyActiveAgents()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Globex", IsActive = true };
        var siteA = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Site A", IsActive = true };
        var siteB = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Site B", IsActive = true };
        var a1 = new Agent { Id = Guid.NewGuid(), SiteId = siteA.Id, Hostname = "A1", Status = AgentStatus.Online };
        var a2Deleted = new Agent { Id = Guid.NewGuid(), SiteId = siteA.Id, Hostname = "A2-DEL", Status = AgentStatus.Offline, DeletedAt = DateTime.UtcNow };
        var b1 = new Agent { Id = Guid.NewGuid(), SiteId = siteB.Id, Hostname = "B1", Status = AgentStatus.Offline };
        db.Clients.Add(client);
        db.Sites.AddRange(siteA, siteB);
        db.Agents.AddRange(a1, a2Deleted, b1);
        await db.SaveChangesAsync();

        var handler = new SetScopeMaintenanceCommandHandler(
            new TestAgentRepo(db),
            new SiteRepository(db),
            new ClientRepository(db),
            new RecordingMessaging(),
            new RecordingSyncQueue(),
            new AuthAuditLogRepository(db),
            new AllowAllScopeContext(Guid.NewGuid()),
            NullLogger<SetScopeMaintenanceCommandHandler>.Instance);

        var siteRes = await handler.Handle(
            new SetScopeMaintenanceCommand("Site", siteA.Id, null, true, "Manutenção site A", DateTime.UtcNow.AddHours(1)),
            CancellationToken.None);

        Assert.That(siteRes.IsSuccess, Is.True);
        Assert.That(siteRes.Value!.AffectedCount, Is.EqualTo(1));
        Assert.That(siteRes.Value!.AgentIds, Is.EqualTo(new[] { a1.Id }));

        var clientRes = await handler.Handle(
            new SetScopeMaintenanceCommand("Client", client.Id, null, true, "Manutenção cliente", null),
            CancellationToken.None);

        Assert.That(clientRes.IsSuccess, Is.True);
        Assert.That(clientRes.Value!.AffectedCount, Is.EqualTo(2));
        Assert.That(clientRes.Value!.AgentIds, Is.EquivalentTo(new[] { a1.Id, b1.Id }));
    }

    [Test]
    public async Task GetAgentConfiguration_IncludesMaintenanceStateAndInheritedBanner()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Initech", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "HQ", IsActive = true };
        var until = DateTime.UtcNow.AddHours(3);
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = site.Id,
            Hostname = "WS-01",
            MaintenanceEnabled = true,
            MaintenanceReason = "Janela",
            MaintenanceUntilUtc = until
        };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        db.ServerConfigurations.Add(new ServerConfiguration
        {
            Id = Guid.NewGuid(),
            MaintenanceBannerEnabled = true,
            MaintenanceBannerMessage = "Mensagem Global"
        });
        db.ClientConfigurations.Add(new ClientConfiguration
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            MaintenanceBannerEnabled = true,
            MaintenanceBannerMessage = "Mensagem Cliente"
        });
        await db.SaveChangesAsync();

        var redis = new NoopRedisService();
        var configService = new ConfigurationService(
            new ServerConfigurationRepository(db, redis, new ConfigurationBuilder().Build()),
            new ClientConfigurationRepository(db),
            new SiteConfigurationRepository(db),
            new SiteRepository(db),
            new NoopAuditService(),
            new NoopResolver(),
            new NoopSecretProtector(),
            redis,
            new NoopNatsValidator());

        var handler = new GetAgentConfigurationHandler(
            new AgentRepository(db),
            new SiteRepository(db),
            configService,
            new NoopTlsProbe(),
            new NoopMcpPolicyRepository(),
            new PatchRepository(db),
            NullLogger<GetAgentConfigurationHandler>.Instance);

        var res = await handler.Handle(
            new Discovery.Core.Cqrs.AgentAuth.Configuration.GetAgentConfigurationQuery(agent.Id),
            CancellationToken.None);

        Assert.That(res.IsSuccess, Is.True);
        var dict = (Dictionary<string, object?>)res.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(dict["maintenanceEnabled"], Is.True);
            Assert.That(dict["maintenanceReason"], Is.EqualTo("Janela"));
            Assert.That(dict["maintenanceUntilUtc"], Is.EqualTo(until));
            Assert.That(dict["maintenanceBannerEnabled"], Is.True);
            Assert.That(dict["maintenanceBannerMessage"], Is.EqualTo("Mensagem Cliente"));
        });
    }

    [Test]
    public void AgentQueryHelper_KeepsOnlineStatusWhenInMaintenance()
    {
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            Hostname = "PC-MAINT",
            Status = AgentStatus.Offline,
            MaintenanceEnabled = true,
            MaintenanceReason = "Teste"
        };
        var hb = new HeartbeatCacheEntry
        {
            AgentId = agent.Id,
            LastHeartbeatAt = DateTime.UtcNow,
            CpuPercent = 12
        };

        AgentQueryHelper.ApplyRealtimeHeartbeat(agent, hb);
        AgentQueryHelper.ApplyEffectiveStatus(agent, 120);
        var dto = AgentQueryHelper.MapToDto(agent, hb);

        Assert.Multiple(() =>
        {
            Assert.That(dto.Status, Is.EqualTo("Online"));
            Assert.That(dto.IsOnline, Is.True);
            Assert.That(dto.MaintenanceEnabled, Is.True);
            Assert.That(dto.MaintenanceReason, Is.EqualTo("Teste"));
        });
    }

    [Test]
    public async Task ExpiredMaintenance_IsReturnedByGetExpiredMaintenanceAgentIdsAsync()
    {
        await using var db = CreateDb();
        var expired = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            Hostname = "EXP-1",
            MaintenanceEnabled = true,
            MaintenanceUntilUtc = DateTime.UtcNow.AddMinutes(-5)
        };
        var active = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            Hostname = "ACT-1",
            MaintenanceEnabled = true,
            MaintenanceUntilUtc = DateTime.UtcNow.AddHours(1)
        };
        db.Agents.AddRange(expired, active);
        await db.SaveChangesAsync();

        var repo = new AgentRepository(db);
        var ids = await repo.GetExpiredMaintenanceAgentIdsAsync(DateTime.UtcNow);
        Assert.That(ids, Is.EqualTo(new[] { expired.Id }));
    }

    [Test]
    public async Task SetScopeMaintenance_RespectsSkipAuthorizationForSystemJobs()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "SysClient", IsActive = true };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "SysSite", IsActive = true };
        var agent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "SYS-1", MaintenanceEnabled = true };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.Add(agent);
        await db.SaveChangesAsync();

        var handler = new SetScopeMaintenanceCommandHandler(
            new TestAgentRepo(db),
            new SiteRepository(db),
            new ClientRepository(db),
            new RecordingMessaging(),
            new RecordingSyncQueue(),
            new AuthAuditLogRepository(db),
            new DenyAllScopeContext(),
            NullLogger<SetScopeMaintenanceCommandHandler>.Instance);

        var denied = await handler.Handle(
            new SetScopeMaintenanceCommand("Bulk", null, [agent.Id], false, "Expiração", SkipAuthorization: false),
            CancellationToken.None);
        Assert.That(denied.IsFailure, Is.True);
        Assert.That(denied.Errors[0].Code, Is.EqualTo("Forbidden"));

        var allowed = await handler.Handle(
            new SetScopeMaintenanceCommand("Bulk", null, [agent.Id], false, "Expiração", SkipAuthorization: true),
            CancellationToken.None);
        Assert.That(allowed.IsSuccess, Is.True);
        Assert.That(allowed.Value!.AffectedCount, Is.EqualTo(1));
    }

    private sealed class TestAgentRepo(DiscoveryDbContext db) : AgentRepository(db), IAgentRepository
    {
        Task IAgentRepository.SetMaintenanceAsync(Guid id, bool enabled, string? reason, DateTime? untilUtc, Guid changedByUserId)
            => SetMaintenanceCoreAsync(id, enabled, reason, untilUtc, changedByUserId);

        Task IAgentRepository.SetMaintenanceAsync(Guid id, bool enabled, string? reason, Guid changedByUserId)
            => SetMaintenanceCoreAsync(id, enabled, reason, null, changedByUserId);

        private async Task SetMaintenanceCoreAsync(Guid id, bool enabled, string? reason, DateTime? untilUtc, Guid changedByUserId)
        {
            var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id);
            if (agent is null) return;
            agent.MaintenanceEnabled = enabled;
            agent.MaintenanceReason = reason;
            agent.MaintenanceUntilUtc = enabled ? untilUtc : null;
            agent.MaintenanceChangedAt = DateTime.UtcNow;
            agent.MaintenanceChangedByUserId = changedByUserId;
            await db.SaveChangesAsync();
        }

        Task<int> IAgentRepository.SetMaintenanceBulkAsync(
            IReadOnlyCollection<Guid> agentIds,
            bool enabled,
            string? reason,
            DateTime? untilUtc,
            Guid changedByUserId,
            CancellationToken ct)
            => SetMaintenanceBulkCoreAsync(agentIds, enabled, reason, untilUtc, changedByUserId, ct);

        private async Task<int> SetMaintenanceBulkCoreAsync(
            IReadOnlyCollection<Guid> agentIds,
            bool enabled,
            string? reason,
            DateTime? untilUtc,
            Guid changedByUserId,
            CancellationToken ct)
        {
            var agents = await db.Agents.Where(a => agentIds.Contains(a.Id)).ToListAsync(ct);
            foreach (var agent in agents)
            {
                agent.MaintenanceEnabled = enabled;
                agent.MaintenanceReason = reason;
                agent.MaintenanceUntilUtc = enabled ? untilUtc : null;
                agent.MaintenanceChangedAt = DateTime.UtcNow;
                agent.MaintenanceChangedByUserId = changedByUserId;
            }
            await db.SaveChangesAsync(ct);
            return agents.Count;
        }
    }

    private sealed class FakeHeartbeatCache(Guid onlineAgentId) : IHeartbeatCacheService
    {
        public Task<bool> SetHeartbeatAsync(AgentHeartbeat heartbeat, AgentStatus status, CancellationToken ct = default) => Task.FromResult(false);
        public Task<HeartbeatCacheEntry?> GetHeartbeatAsync(Guid agentId, CancellationToken ct = default)
            => Task.FromResult<HeartbeatCacheEntry?>(agentId == onlineAgentId
                ? new HeartbeatCacheEntry { AgentId = agentId, LastHeartbeatAt = DateTime.UtcNow }
                : null);
        public Task<IReadOnlyList<HeartbeatCacheEntry>> GetActiveHeartbeatsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<HeartbeatCacheEntry>>([]);
        public Task RemoveHeartbeatAsync(Guid agentId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> IsOnlineAsync(Guid agentId, CancellationToken ct = default) => Task.FromResult(agentId == onlineAgentId);
        public Task<IReadOnlyList<Guid>> DetectExpiredAsync(IReadOnlyList<Guid> knownOnlineAgentIds, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Guid>>([]);
        public Task SetTransportAsync(Guid agentId, string transport, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string?> GetTransportAsync(Guid agentId, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    private sealed class RecordingMessaging : IAgentMessaging
    {
        public List<DashboardEventMessage> Events { get; } = [];
        public bool IsConnected => true;
        public Task SendCommandAsync(Guid agentId, Guid commandId, string commandType, string payload) => Task.CompletedTask;
        public Task PublishSiteFanoutCommandAsync(Guid clientId, Guid siteId, CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishClientFanoutCommandAsync(Guid clientId, CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishGlobalFanoutCommandAsync(CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishDashboardEventAsync(DashboardEventMessage message, CancellationToken cancellationToken = default)
        {
            Events.Add(message);
            return Task.CompletedTask;
        }
        public Task PublishSyncPingAsync(Guid agentId, SyncInvalidationPingMessage ping, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSyncPingAsync(Guid agentId, SyncInvalidationPingMessage ping, Guid overrideClientId, Guid overrideSiteId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendCommandToSubjectAsync(Guid clientId, Guid siteId, Guid agentId, Guid commandId, string commandType, string payload) => Task.CompletedTask;
        public Task PublishRemoteDebugControlAsync(Guid clientId, Guid siteId, Guid agentId, string payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSupportChatServerAsync(Guid clientId, Guid siteId, Guid agentId, TicketChatEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SubscribeToAgentMessagesAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingSyncQueue : ISyncPingDispatchQueue
    {
        public List<SyncInvalidationPingDto> Pings { get; } = [];
        public ValueTask EnqueueAsync(SyncInvalidationPingDto ping, CancellationToken cancellationToken = default)
        {
            Pings.Add(ping);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AllowAllScopeContext(Guid userId) : IScopeContext
    {
        public Guid? UserId => userId;
        public Guid? ResolvedClientId { get; set; }
        public Guid? ResolvedSiteId { get; set; }
        public void SetUserId(Guid uid) { }
        public Task<UserScopeAccess> GetAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(new UserScopeAccess { HasGlobalAccess = true });
        public Task<bool> HasGlobalAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(true);
    }

    private sealed class DenyAllScopeContext : IScopeContext
    {
        public Guid? UserId => null;
        public Guid? ResolvedClientId { get; set; }
        public Guid? ResolvedSiteId { get; set; }
        public void SetUserId(Guid uid) { }
        public Task<UserScopeAccess> GetAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(new UserScopeAccess { HasGlobalAccess = false });
        public Task<bool> HasGlobalAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(false);
    }

    private sealed class NoopTlsProbe : IAgentTlsCertificateProbe
    {
        public Task<string?> GetExpectedTlsCertHashAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetExpectedNatsTlsCertHashAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetExpectedTlsCertHashAsync(string probeUrl, string cacheKey, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public void InvalidateCache(string cacheKey) { }
    }

    private sealed class NoopMcpPolicyRepository : IMcpToolPolicyRepository
    {
        public Task<IReadOnlyList<McpToolPolicy>> GetEffectivePoliciesAsync(Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<McpToolPolicy>>([]);
        public Task<McpToolPolicy?> GetPolicyAsync(string toolName, Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) => Task.FromResult<McpToolPolicy?>(null);
        public Task<IReadOnlyList<McpToolPolicy>> GetScopePoliciesAsync(Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<McpToolPolicy>>([]);
        public Task<McpToolPolicy> UpsertAsync(McpToolPolicy policy, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteScopePolicyAsync(string toolName, Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task EnsureGlobalPoliciesAsync(string source, IEnumerable<(string Name, string? Description)> tools, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> CountLowerScopeOverridesAsync(string toolName, Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) => Task.FromResult(0);
        public Task<IReadOnlyDictionary<string, int>> GetLowerScopeOverrideCountsAsync(IReadOnlyCollection<string> toolNames, Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());
        public Task<McpToolPolicy?> GetAncestorLockedPolicyAsync(string toolName, Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) => Task.FromResult<McpToolPolicy?>(null);
    }

    private sealed class NoopRedisService : IRedisService
    {
        public bool IsConnected => false;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);
        public Task<long> IncrementAsync(string key) => Task.FromResult(0L);
        public Task<long> IncrementByAsync(string key, long amount) => Task.FromResult(0L);
        public Task SetAsync(string key, string value, int expirySeconds = 3600) => Task.CompletedTask;
        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(false);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(-1);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task DeleteByPrefixAsync(string prefix) => Task.CompletedTask;
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds) => Task.FromResult(true);
    }

    private sealed class NoopAuditService : IConfigurationAuditService
    {
        public Task LogChangeAsync(string entityType, Guid entityId, string fieldName, string? oldValue, string? newValue, string? reason = null, string? changedBy = null, string? ipAddress = null) => Task.CompletedTask;
        public Task<IEnumerable<ConfigurationAudit>> GetEntityHistoryAsync(string entityType, Guid entityId, int limit = 100) => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);
        public Task<IEnumerable<ConfigurationAudit>> GetRecentChangesAsync(int days = 90, int limit = 1000) => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);
        public Task<IEnumerable<ConfigurationAudit>> GetChangesByUserAsync(string username, int limit = 100) => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);
        public Task<IEnumerable<ConfigurationAudit>> GetFieldHistoryAsync(string entityType, Guid entityId, string fieldName) => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);
        public Task<IEnumerable<ConfigurationAudit>> GetAuditReportAsync(DateTime startDate, DateTime endDate) => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);
    }

    private sealed class NoopResolver : IConfigurationResolver
    {
        public Task<ServerConfiguration> GetServerAsync() => throw new NotSupportedException();
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => throw new NotSupportedException();
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => throw new NotSupportedException();
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null) => throw new NotSupportedException();
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => throw new NotSupportedException();
        public Task<BrandingSettings> GetBrandingSettingsAsync() => throw new NotSupportedException();
        public Task<AIIntegrationSettings> GetAISettingsAsync() => throw new NotSupportedException();
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => throw new NotSupportedException();
        public Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ValidateInheritanceAsync() => throw new NotSupportedException();
        public void ClearCache() { }
    }

    private sealed class NoopSecretProtector : ISecretProtector
    {
        public bool IsEnabled => false;
        public bool IsProtected(string? value) => false;
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string protectedValue) => protectedValue;
        public string UnprotectOrSelf(string? value) => value ?? string.Empty;
    }

    private sealed class NoopNatsValidator : INatsConnectionValidator
    {
        public Task<(bool IsValid, string[] Errors)> ValidateConnectionAsync(string url, string? user, string? password, CancellationToken cancellationToken)
            => Task.FromResult<(bool, string[])>((true, []));
    }
}
