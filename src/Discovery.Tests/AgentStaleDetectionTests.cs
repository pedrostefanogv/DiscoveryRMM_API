using Discovery.Core.Configuration;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.Agents.QueryHandlers;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Discovery.Tests;

[TestFixture]
public class AgentStaleDetectionTests
{
    private sealed class InMemoryRedisService : IRedisService
    {
        public Dictionary<string, (string Value, int TtlSeconds)> Store { get; } = new();
        public int GetManyCallCount { get; private set; }
        public bool IsConnected { get; set; } = true;

        public Task<string?> GetAsync(string key)
            => Task.FromResult(Store.TryGetValue(key, out var item) ? item.Value : null);

        public Task<IReadOnlyDictionary<string, string?>> GetManyAsync(IReadOnlyList<string> keys)
        {
            GetManyCallCount++;
            IReadOnlyDictionary<string, string?> res = keys
                .Distinct()
                .ToDictionary(k => k, k => Store.TryGetValue(k, out var item) ? (string?)item.Value : null);
            return Task.FromResult(res);
        }

        public Task<long> IncrementAsync(string key) => Task.FromResult(0L);
        public Task<long> IncrementByAsync(string key, long amount) => Task.FromResult(0L);

        public Task SetAsync(string key, string value, int expirySeconds = 3600)
        {
            Store[key] = (value, expirySeconds);
            return Task.CompletedTask;
        }

        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(false);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(0);
        public Task DeleteAsync(string key)
        {
            Store.Remove(key);
            return Task.CompletedTask;
        }
        public Task DeleteByPrefixAsync(string prefix) => Task.CompletedTask;
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds)
        {
            if (Store.ContainsKey(key)) return Task.FromResult(false);
            Store[key] = (value, expirySeconds);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeConfigResolver(int graceSeconds) : IConfigurationResolver
    {
        public Task<ServerConfiguration> GetServerAsync()
            => Task.FromResult(new ServerConfiguration { AgentOnlineGraceSeconds = graceSeconds });

        public Task<ClientConfiguration?> GetClientAsync(Guid clientId)
            => Task.FromResult<ClientConfiguration?>(null);

        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId)
            => Task.FromResult<SiteConfiguration?>(null);

        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null)
            => Task.FromResult(default(T));

        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class
            => Task.FromResult<T?>(null);

        public Task<BrandingSettings> GetBrandingSettingsAsync()
            => Task.FromResult(new BrandingSettings());

        public Task<AIIntegrationSettings> GetAISettingsAsync()
            => Task.FromResult(new AIIntegrationSettings());

        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId)
            => Task.FromResult(new ResolvedConfiguration { AgentOnlineGraceSeconds = graceSeconds });

        public Task<ResolvedConfiguration> ResolveForClientAsync(Guid clientId)
            => Task.FromResult(new ResolvedConfiguration { AgentOnlineGraceSeconds = graceSeconds });

        public Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default)
            => Task.FromResult(new BackgroundProcessingSettings());

        public Task ValidateInheritanceAsync() => Task.CompletedTask;
        public void ClearCache() { }
    }

    private static ServiceProvider BuildScopeProvider(int graceSeconds)
    {
        var dbName = $"stale-test-{Guid.NewGuid()}";
        var services = new ServiceCollection();
        services.AddDbContext<DiscoveryDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IAgentRepository, AgentRepository>();
        services.AddScoped<IConfigurationResolver>(_ => new FakeConfigResolver(graceSeconds));
        return services.BuildServiceProvider();
    }

    [Test]
    public async Task SetHeartbeatAsync_IgnoraRelogioAtrasadoDoAgente_UsaUtcNowDoServidor()
    {
        var redis = new InMemoryRedisService();
        using var sp = BuildScopeProvider(120);
        var cache = new HeartbeatCacheService(redis, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<HeartbeatCacheService>.Instance);

        var agentId = Guid.NewGuid();
        var skewedPast = DateTime.UtcNow.AddMinutes(-15);
        var hb = new AgentHeartbeat(
            AgentId: agentId,
            ClientId: Guid.NewGuid(),
            SiteId: Guid.NewGuid(),
            TimestampUtc: skewedPast);

        var before = DateTime.UtcNow;
        var transitioned = await cache.SetHeartbeatAsync(hb, AgentStatus.Online);
        var after = DateTime.UtcNow;

        Assert.That(transitioned, Is.True);
        var entry = await cache.GetHeartbeatAsync(agentId);
        Assert.That(entry, Is.Not.Null);
        Assert.That(entry!.LastHeartbeatAt, Is.GreaterThanOrEqualTo(before.AddSeconds(-1)));
        Assert.That(entry.LastHeartbeatAt, Is.LessThanOrEqualTo(after.AddSeconds(1)));
    }

    [Test]
    public async Task SetHeartbeatAsync_AlinhaTtlComGracePeriodDoSite()
    {
        var redis = new InMemoryRedisService();
        using var sp = BuildScopeProvider(300);
        var cache = new HeartbeatCacheService(redis, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<HeartbeatCacheService>.Instance);

        var agentId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        await cache.SetHeartbeatAsync(new AgentHeartbeat(AgentId: agentId, SiteId: siteId), AgentStatus.Online);

        var key = $"heartbeat:agent:{agentId:N}";
        Assert.That(redis.Store.ContainsKey(key), Is.True);
        Assert.That(redis.Store[key].TtlSeconds, Is.EqualTo(360));
    }

    [Test]
    public async Task DetectExpiredAsync_e_GetHeartbeatsAsync_UsamGetManyEmLote()
    {
        var redis = new InMemoryRedisService();
        using var sp = BuildScopeProvider(120);
        var cache = new HeartbeatCacheService(redis, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<HeartbeatCacheService>.Instance);

        var aliveId = Guid.NewGuid();
        var expiredId = Guid.NewGuid();
        await cache.SetHeartbeatAsync(new AgentHeartbeat(AgentId: aliveId), AgentStatus.Online);

        var snapshot = await cache.GetHeartbeatsAsync([aliveId, expiredId]);
        Assert.That(snapshot.Count, Is.EqualTo(1));
        Assert.That(snapshot.ContainsKey(aliveId), Is.True);

        var expired = await cache.DetectExpiredAsync([aliveId, expiredId]);
        Assert.That(expired, Is.EqualTo(new[] { expiredId }));
        Assert.That(redis.GetManyCallCount, Is.EqualTo(2));
    }

    private sealed class ReducedDashboardDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            var allowed = new HashSet<Type>
            {
                typeof(Client),
                typeof(Site),
                typeof(Agent),
                typeof(AgentCommand),
                typeof(Ticket),
                typeof(LogEntry),
                typeof(AutomationExecutionReport),
            };

            foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
            {
                if (!allowed.Contains(entity.ClrType))
                    modelBuilder.Ignore(entity.ClrType);
            }
        }
    }

    [Test]
    public async Task DashboardService_NaoDuplicaManutencao_EAplicaPisoDe60s()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"dash-stale-{Guid.NewGuid()}")
            .Options;
        await using var db = new ReducedDashboardDbContext(options);

        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        db.Clients.Add(new Client { Id = clientId, Name = "C1", IsActive = true });
        db.Sites.Add(new Site { Id = siteId, ClientId = clientId, Name = "S1" });

        var now = DateTime.UtcNow;
        // 1) Online fresco (45s atrás — dentro do piso de 60s mesmo com grace=10)
        db.Agents.Add(new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "A-ONLINE", Status = AgentStatus.Online, LastSeenAt = now.AddSeconds(-45) });
        // 2) Stale (5 min atrás, Online no banco)
        db.Agents.Add(new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "A-STALE", Status = AgentStatus.Online, LastSeenAt = now.AddMinutes(-5) });
        // 3) Em manutenção (também Status=Online no banco — não pode contar nos dois!)
        db.Agents.Add(new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "A-MAINT", Status = AgentStatus.Online, LastSeenAt = now, MaintenanceEnabled = true });
        // 4) Offline
        db.Agents.Add(new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "A-OFF", Status = AgentStatus.Offline, LastSeenAt = now.AddHours(-2) });
        await db.SaveChangesAsync();

        var redis = new InMemoryRedisService { IsConnected = false };
        using var sp = BuildScopeProvider(10);
        var cache = new HeartbeatCacheService(redis, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<HeartbeatCacheService>.Instance);
        var svc = new DashboardService(db, redis, new FakeConfigResolver(10), cache);

        var summary = await svc.GetGlobalSummaryAsync(TimeSpan.FromHours(24));

        Assert.That(summary.Agents.Total, Is.EqualTo(4));
        Assert.That(summary.Agents.Online, Is.EqualTo(1));
        Assert.That(summary.Agents.Stale, Is.EqualTo(1));
        Assert.That(summary.Agents.Maintenance, Is.EqualTo(1));
        Assert.That(summary.Agents.Offline, Is.EqualTo(1));
        Assert.That(
            summary.Agents.Online + summary.Agents.Offline + summary.Agents.Stale + summary.Agents.Maintenance + summary.Agents.Error,
            Is.EqualTo(summary.Agents.Total));
    }

    [Test]
    public void AgentQueryHelper_IsAgentStale_DetectaApenasOnlineComHeartbeatExpirado()
    {
        var stale = new Agent { Status = AgentStatus.Online, LastSeenAt = DateTime.UtcNow.AddMinutes(-5) };
        var fresh = new Agent { Status = AgentStatus.Online, LastSeenAt = DateTime.UtcNow.AddSeconds(-30) };
        var offline = new Agent { Status = AgentStatus.Offline, LastSeenAt = DateTime.UtcNow.AddMinutes(-5) };

        Assert.That(AgentQueryHelper.IsAgentStale(stale, 120), Is.True);
        Assert.That(AgentQueryHelper.IsAgentStale(fresh, 120), Is.False);
        Assert.That(AgentQueryHelper.IsAgentStale(offline, 120), Is.False);
    }

    private sealed class EmptyGetManyRedisService : IRedisService
    {
        public bool IsConnected => true;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);
        public Task<IReadOnlyDictionary<string, string?>> GetManyAsync(IReadOnlyList<string> keys)
            => Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>());
        public Task<long> IncrementAsync(string key) => Task.FromResult(0L);
        public Task<long> IncrementByAsync(string key, long amount) => Task.FromResult(0L);
        public Task SetAsync(string key, string value, int expirySeconds = 3600) => Task.CompletedTask;
        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(false);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(0);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task DeleteByPrefixAsync(string prefix) => Task.CompletedTask;
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds) => Task.FromResult(false);
    }

    [Test]
    public async Task DetectExpiredAsync_QuandoGetManyRetornaVazioPorErroTransitorio_NaoMarcaFrotaComoExpirada()
    {
        using var sp = BuildScopeProvider(120);
        var cache = new HeartbeatCacheService(
            new EmptyGetManyRedisService(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<HeartbeatCacheService>.Instance);

        var expired = await cache.DetectExpiredAsync([Guid.NewGuid(), Guid.NewGuid()]);
        Assert.That(expired, Is.Empty);
    }
}
