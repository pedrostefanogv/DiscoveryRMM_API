using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

public sealed class WallboardExpirationTests
{
    private sealed class TestDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowedTypes = new HashSet<Type>
            {
                typeof(DisplayDevice),
                typeof(DisplayPairingCode),
                typeof(ReportExplorer),
                typeof(Client),
                typeof(Site)
            };

            foreach (var entityType in typeof(Client).Assembly.GetTypes()
                         .Where(t => t.IsClass && t.Namespace is not null && t.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(t => !allowedTypes.Contains(t)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<DisplayDevice>().HasKey(x => x.Id);
            modelBuilder.Entity<DisplayPairingCode>().HasKey(x => x.Id);
            modelBuilder.Entity<ReportExplorer>().HasKey(x => x.Id);
            modelBuilder.Entity<Client>().HasKey(x => x.Id);
            modelBuilder.Entity<Site>().HasKey(x => x.Id);
        }
    }

    private static (DiscoveryDbContext Db, IMemoryCache Cache, WallboardService Service) CreateFixture()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"wallboard_tests_{Guid.NewGuid():N}")
            .Options;
        var db = new TestDbContext(options);
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var svc = new WallboardService(db, new NoOpExplorerService(), cache, NullLogger<WallboardService>.Instance);
        return (db, cache, svc);
    }

    [Test]
    public void EvaluateExpiration_OfflineTimeout_RevokesWithReason()
    {
        var now = DateTime.UtcNow;
        var device = new DisplayDevice
        {
            Id = Guid.NewGuid(),
            Name = "TV NOC",
            Status = DisplayDevice.StatusActive,
            ExpirationMode = DisplayDevice.ExpirationModeOfflineTimeout,
            OfflineRevokeMinutes = 60,
            LastSeenAt = now.AddMinutes(-90),
            ExpiresAt = now.AddDays(20),
            CreatedAt = now.AddDays(-2)
        };

        var changed = WallboardService.EvaluateExpiration(device, now);

        Assert.That(changed, Is.True);
        Assert.That(device.Status, Is.EqualTo(DisplayDevice.StatusRevoked));
        Assert.That(device.RevokeReason, Is.EqualTo(DisplayDevice.RevokeReasonOfflineTimeout));
        Assert.That(device.RevokedAt, Is.Not.Null);
    }

    [Test]
    public void EvaluateExpiration_FixedDays_ExpiresWhenPastExpiresAt()
    {
        var now = DateTime.UtcNow;
        var device = new DisplayDevice
        {
            Id = Guid.NewGuid(),
            Name = "TV Fixed",
            Status = DisplayDevice.StatusActive,
            ExpirationMode = DisplayDevice.ExpirationModeFixedDays,
            ExpiresAt = now.AddMinutes(-1),
            CreatedAt = now.AddDays(-30)
        };

        var changed = WallboardService.EvaluateExpiration(device, now);

        Assert.That(changed, Is.True);
        Assert.That(device.Status, Is.EqualTo(DisplayDevice.StatusExpired));
    }

    [Test]
    public async Task RepairAsync_PreservesConfigAndRotatesToken()
    {
        var (db, _, svc) = CreateFixture();
        var userId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var explorerId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var device = new DisplayDevice
        {
            Id = Guid.NewGuid(),
            Name = "TV Recepção",
            LocationLabel = "Térreo",
            TokenHash = "old_hash",
            TokenPrefix = "dtv_old00000",
            Status = DisplayDevice.StatusRevoked,
            RevokeReason = DisplayDevice.RevokeReasonOfflineTimeout,
            RevokedAt = now.AddHours(-2),
            ExpirationMode = DisplayDevice.ExpirationModeOfflineTimeout,
            OfflineRevokeMinutes = 60,
            AuthorizedByUserId = userId,
            ClientId = clientId,
            PrimaryExplorerId = explorerId,
            PlaylistJson = $"[{{\"explorerId\":\"{explorerId}\",\"durationSeconds\":45}}]",
            Theme = DisplayDevice.ThemeLight,
            MaskSensitiveFields = false,
            ConfigVersion = 3,
            ExpiresAt = now.AddDays(5),
            CreatedAt = now.AddDays(-10),
            UpdatedAt = now.AddHours(-2)
        };

        var pairing = new DisplayPairingCode
        {
            Id = Guid.NewGuid(),
            UserCode = "ABCD-2345",
            DeviceSecretHash = "sec_hash",
            Status = DisplayPairingCode.StatusPending,
            ClientIp = "198.51.100.10",
            ExpiresAt = now.AddMinutes(10),
            CreatedAt = now
        };

        db.DisplayDevices.Add(device);
        db.DisplayPairingCodes.Add(pairing);
        await db.SaveChangesAsync();

        var scope = new ReportScopeResolution(true, true, null, null, [], null);
        var dto = await svc.RepairAsync(
            device.Id,
            new RepairDisplayRequest("abcd2345", DisplayDevice.ExpirationModeFixedDays, 15, null),
            scope,
            userId);

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Status, Is.EqualTo(DisplayDevice.StatusActive));
        Assert.That(dto.RevokeReason, Is.Null);
        Assert.That(dto.RevokedAt, Is.Null);
        Assert.That(dto.Name, Is.EqualTo("TV Recepção"));
        Assert.That(dto.PrimaryExplorerId, Is.EqualTo(explorerId));
        Assert.That(dto.Playlist, Has.Count.EqualTo(1));
        Assert.That(dto.LastIp, Is.EqualTo("198.51.100.10"));
        Assert.That(dto.ExpirationMode, Is.EqualTo(DisplayDevice.ExpirationModeFixedDays));
        Assert.That(dto.TokenPrefix, Is.Not.EqualTo("dtv_old00000"));
        Assert.That(dto.ConfigVersion, Is.EqualTo(4));
    }

    [Test]
    public async Task UpdateAsync_NonGlobalMultiClient_DoesNotWipeClientId()
    {
        var (db, _, svc) = CreateFixture();
        var clientA = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var device = new DisplayDevice
        {
            Id = Guid.NewGuid(),
            Name = "TV Cliente A",
            TokenHash = "h_a",
            TokenPrefix = "dtv_a",
            Status = DisplayDevice.StatusActive,
            ClientId = clientA,
            AuthorizedByUserId = userId,
            ExpiresAt = DateTime.UtcNow.AddDays(10)
        };
        db.DisplayDevices.Add(device);
        await db.SaveChangesAsync();

        var scope = new ReportScopeResolution(true, false, null, null, [clientA], null);
        var updated = await svc.UpdateAsync(
            device.Id,
            new UpdateDisplayDeviceRequest(Theme: DisplayDevice.ThemeLight),
            scope,
            userId);

        Assert.That(updated, Is.Not.Null);
        Assert.That(updated!.ClientId, Is.EqualTo(clientA));
        Assert.That(updated.Theme, Is.EqualTo(DisplayDevice.ThemeLight));
    }

    [Test]
    public async Task ArchiveAsync_RejectsActiveDevice_AndArchivesRevoked()
    {
        var (db, _, svc) = CreateFixture();
        var scope = new ReportScopeResolution(true, true, null, null, [], null);
        var active = new DisplayDevice
        {
            Id = Guid.NewGuid(),
            Name = "TV Ativa",
            TokenHash = "h1",
            TokenPrefix = "dtv_1",
            Status = DisplayDevice.StatusActive,
            ExpiresAt = DateTime.UtcNow.AddDays(10)
        };
        var revoked = new DisplayDevice
        {
            Id = Guid.NewGuid(),
            Name = "TV Revogada",
            TokenHash = "h2",
            TokenPrefix = "dtv_2",
            Status = DisplayDevice.StatusRevoked,
            RevokedAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(10)
        };
        db.DisplayDevices.AddRange(active, revoked);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ArchiveAsync(active.Id, scope));

        var ok = await svc.ArchiveAsync(revoked.Id, scope);
        Assert.That(ok, Is.True);
        Assert.That((await db.DisplayDevices.FindAsync(revoked.Id))!.ArchivedAt, Is.Not.Null);
    }

    private sealed class NoOpExplorerService : IReportExplorerService
    {
        public Task<ReportExploreResponse> ExploreAsync(ReportExploreRequest request, ReportScopeResolution scope, Guid? userId, CancellationToken cancellationToken = default)
            => Task.FromResult(new ReportExploreResponse());
        public Task<ReportExploreExportResult> ExportAsync(ReportExploreExportRequest request, ReportScopeResolution scope, Guid? userId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<ReportExplorerDto>> ListAsync(Guid userId, string? visibility, bool includeArchived, string? kind = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ReportExplorerDto?> GetByIdAsync(Guid id, Guid userId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ReportExplorerDto> CreateAsync(CreateReportExplorerRequest request, Guid userId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ReportExplorerDto?> UpdateAsync(Guid id, UpdateReportExplorerRequest request, Guid userId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<bool> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<SaveExplorerAsTemplateResponse?> SaveAsTemplateAsync(Guid id, SaveExplorerAsTemplateRequest request, ReportScopeResolution scope, Guid userId, string? userName, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}
