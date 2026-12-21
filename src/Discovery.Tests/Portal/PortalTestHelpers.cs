using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Entities.Security;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Portal;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Portal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests.Portal;

internal static class PortalTestHelpers
{
    public static readonly string TestEncryptionKeyBase64 =
        Convert.ToBase64String(SHA256.HashData("discovery-portal-test-master-key-32b"u8));

    public static DiscoveryDbContext CreateDb(string? name = null)
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase(name ?? $"portal-tests-{Guid.NewGuid():N}")
            .Options;
        return new PortalInMemoryDbContext(options);
    }

    private sealed class PortalInMemoryDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<KnowledgeArticleChunk>().Ignore(x => x.Embedding);
            modelBuilder.Entity<TicketAnswer>().Ignore(x => x.Embedding);
        }
    }

    public static IHostEnvironment CreateHostEnvironment(string environmentName = "Development")
        => new TestHostEnvironment(environmentName);

    public static (IConfiguration Config, string PrivatePemPath, string PublicPemPath) CreateSharedRsaConfig(
        string? tempDir = null,
        Dictionary<string, string?>? extra = null)
    {
        var dir = tempDir ?? Path.Combine(Path.GetTempPath(), $"discovery-portal-jwt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var privPath = Path.Combine(dir, "jwt_private.pem");
        var pubPath = Path.Combine(dir, "jwt_public.pem");

        using var rsa = RSA.Create(2048);
        File.WriteAllText(privPath, rsa.ExportRSAPrivateKeyPem());
        File.WriteAllText(pubPath, rsa.ExportSubjectPublicKeyInfoPem());

        var data = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Issuer"] = "Discovery",
            ["Authentication:Jwt:Audience"] = "Discovery",
            ["Authentication:Jwt:PrivateKeyPath"] = privPath,
            ["Authentication:Jwt:PublicKeyPath"] = pubPath,
            ["Authentication:PortalJwt:Issuer"] = "Discovery",
            ["Authentication:PortalJwt:Audience"] = "Discovery.Portal",
            ["Authentication:PortalJwt:PrivateKeyPath"] = privPath,
            ["Authentication:PortalJwt:PublicKeyPath"] = pubPath,
            ["Authentication:PortalJwt:AccessTokenExpirationMinutes"] = "15",
            ["Authentication:PortalJwt:WebRefreshTokenExpirationDays"] = "7",
            ["Authentication:PortalJwt:AgentRefreshTokenExpirationDays"] = "30",
            ["Authentication:PortalJwt:MaxSessionLifetimeDays"] = "90",
            ["Authentication:PortalJwt:AdAssertedRefreshHours"] = "12",
            ["Authentication:PortalJwt:RefreshGracePeriodSeconds"] = "30",
        };

        if (extra is not null)
        {
            foreach (var (k, v) in extra)
                data[k] = v;
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(data).Build();
        return (config, privPath, pubPath);
    }

    public static SecretProtector CreateSecretProtector(bool enabled = true)
    {
        var opts = Options.Create(new SecretEncryptionOptions
        {
            Enabled = enabled,
            KeyId = "v1",
            MasterKeyBase64 = enabled ? TestEncryptionKeyBase64 : null
        });
        return new SecretProtector(opts, NullLogger<SecretProtector>.Instance);
    }

    public static ConfigurationResolver CreateConfigurationResolver(
        DiscoveryDbContext db,
        IRedisService? redis = null,
        ISecretProtector? protector = null)
    {
        var effectiveRedis = redis ?? new InMemoryRedisService();
        var effectiveProtector = protector ?? CreateSecretProtector(false);
        return new ConfigurationResolver(
            new ServerConfigurationRepository(db, effectiveRedis, new ConfigurationBuilder().Build()),
            new ClientConfigurationRepository(db),
            new SiteConfigurationRepository(db),
            new SiteRepository(db),
            effectiveRedis,
            effectiveProtector);
    }

    public static PortalJwtOptions DefaultPortalJwtOptions() => new()
    {
        Issuer = "Discovery",
        Audience = "Discovery.Portal",
        AccessTokenExpirationMinutes = 15,
        WebRefreshTokenExpirationDays = 7,
        AgentRefreshTokenExpirationDays = 30,
        MaxSessionLifetimeDays = 90,
        AdAssertedRefreshHours = 12,
        RefreshGracePeriodSeconds = 30
    };

    public static PortalOptions DefaultPortalOptions() => new()
    {
        CanonicalApiBaseUrl = "https://api.example.com",
        BaseUrl = "https://portal.example.com",
        AllowedModes = ["PathSlug"],
        WildcardSuffix = string.Empty
    };

    public sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Discovery.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    public sealed class InMemoryRedisService : IRedisService
    {
        private readonly ConcurrentDictionary<string, (string Value, DateTime ExpiresAtUtc)> _store = new(StringComparer.Ordinal);
        public bool IsConnected => true;

        public Task<string?> GetAsync(string key)
        {
            PruneIfExpired(key);
            return Task.FromResult(_store.TryGetValue(key, out var entry) ? entry.Value : null);
        }

        public Task<long> IncrementAsync(string key)
        {
            var next = _store.AddOrUpdate(
                key,
                _ => ("1", DateTime.UtcNow.AddHours(1)),
                (_, cur) => (long.TryParse(cur.Value, out var n) ? (n + 1).ToString() : "1", cur.ExpiresAtUtc));
            return Task.FromResult(long.Parse(next.Value));
        }

        public Task<long> IncrementByAsync(string key, long amount)
        {
            var next = _store.AddOrUpdate(
                key,
                _ => (amount.ToString(), DateTime.UtcNow.AddHours(1)),
                (_, cur) => (long.TryParse(cur.Value, out var n) ? (n + amount).ToString() : amount.ToString(), cur.ExpiresAtUtc));
            return Task.FromResult(long.Parse(next.Value));
        }

        public Task SetAsync(string key, string value, int expirySeconds = 3600)
        {
            var exp = DateTime.UtcNow.AddSeconds(Math.Max(1, expirySeconds));
            _store[key] = (value, exp);
            return Task.CompletedTask;
        }

        public Task<bool> SetExpiryAsync(string key, int expirySeconds)
        {
            if (_store.TryGetValue(key, out var entry))
            {
                _store[key] = (entry.Value, DateTime.UtcNow.AddSeconds(Math.Max(1, expirySeconds)));
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        public Task<int> GetTtlSecondsAsync(string key)
        {
            PruneIfExpired(key);
            if (_store.TryGetValue(key, out var entry))
                return Task.FromResult(Math.Max(0, (int)Math.Ceiling((entry.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds)));
            return Task.FromResult(-2);
        }

        public Task DeleteAsync(string key)
        {
            _store.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public Task DeleteByPrefixAsync(string prefix)
        {
            foreach (var k in _store.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _store.TryRemove(k, out _);
            return Task.CompletedTask;
        }

        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
        {
            IReadOnlyList<string> keys = _store.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .Take(maxResults)
                .ToList();
            return Task.FromResult(keys);
        }

        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds)
        {
            PruneIfExpired(key);
            var exp = DateTime.UtcNow.AddSeconds(Math.Max(1, expirySeconds));
            var added = _store.TryAdd(key, (value, exp));
            return Task.FromResult(added);
        }

        private void PruneIfExpired(string key)
        {
            if (_store.TryGetValue(key, out var entry) && entry.ExpiresAtUtc <= DateTime.UtcNow)
                _store.TryRemove(key, out _);
        }
    }

    public sealed class RecordingAuthAuditLogRepository(DiscoveryDbContext? db = null) : IAuthAuditLogRepository
    {
        public List<AuthAuditLog> Entries { get; } = [];

        public async Task AddAsync(AuthAuditLog log)
        {
            Entries.Add(log);
            if (db is not null)
            {
                db.AuthAuditLogs.Add(log);
                await db.SaveChangesAsync();
            }
        }

        public Task<IEnumerable<AuthAuditLog>> GetByUserAsync(Guid userId, int limit = 100)
            => Task.FromResult<IEnumerable<AuthAuditLog>>(Entries.Where(e => e.UserId == userId).Take(limit).ToList());

        public Task<IEnumerable<AuthAuditLog>> GetRecentAsync(int limit = 200)
            => Task.FromResult<IEnumerable<AuthAuditLog>>(Entries.TakeLast(limit).ToList());

        public Task<IEnumerable<AuthAuditLog>> GetFailedAsync(DateTime since, int limit = 100)
            => Task.FromResult<IEnumerable<AuthAuditLog>>(Entries.Where(e => !e.Success && e.OccurredAt >= since).Take(limit).ToList());
    }

    public sealed class AllowAllPermissionService : IPermissionService
    {
        public Task<bool> HasPermissionAsync(Guid userId, ResourceType resource, ActionType action, ScopeLevel scopeLevel = ScopeLevel.Global, Guid? scopeId = null, Guid? parentScopeId = null)
            => Task.FromResult(true);

        public Task<UserScopeAccess> GetScopeAccessAsync(Guid userId, ResourceType resource, ActionType action)
            => Task.FromResult(new UserScopeAccess { HasGlobalAccess = true });

        public Task InvalidateUserCacheAsync(Guid userId) => Task.CompletedTask;
        public Task InvalidateAllCacheAsync() => Task.CompletedTask;
    }

    public sealed class AllowAllScopeContext : IScopeContext
    {
        public Guid? UserId { get; private set; }
        public Guid? ResolvedClientId { get; set; }
        public Guid? ResolvedSiteId { get; set; }

        public Task<UserScopeAccess> GetAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(new UserScopeAccess { HasGlobalAccess = true });

        public Task<bool> HasGlobalAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(true);

        public void SetUserId(Guid userId) => UserId = userId;
    }

    public class NoopProxy<T> : DispatchProxy where T : class
    {
        public static T Create() => DispatchProxy.Create<T, NoopProxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var returnType = targetMethod?.ReturnType;
            if (returnType is null || returnType == typeof(void)) return null;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = returnType.GetGenericArguments()[0];
                var defaultVal = inner.IsValueType ? Activator.CreateInstance(inner) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [defaultVal]);
            }
            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }
}
