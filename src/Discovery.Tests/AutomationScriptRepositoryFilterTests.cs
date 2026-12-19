using System;
using System.Linq;
using System.Threading.Tasks;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Cqrs.AutomationScripts;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Visibilidade de scripts por Automation.View. Scripts são globais (ClientId
/// null) ou de um cliente; o acesso a um site herda os scripts do cliente pai.
/// </summary>
[TestFixture]
public class AutomationScriptRepositoryFilterTests
{
    private static DiscoveryDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"automation-script-filters-{Guid.NewGuid():N}")
            .Options;
        return new AutomationScriptFilterTestDbContext(options);
    }

    private sealed class AutomationScriptFilterTestDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            foreach (var entityType in typeof(AutomationScriptDefinition).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null
                             && type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                             .Where(type => type != typeof(AutomationScriptDefinition) && type != typeof(Site)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<AutomationScriptDefinition>(entity => entity.HasKey(s => s.Id));
            modelBuilder.Entity<Site>(entity => entity.HasKey(s => s.Id));
        }
    }

    private static async Task SeedAsync(
        DiscoveryDbContext db, Guid clientA, Guid clientB, Guid siteA)
    {
        db.Sites.Add(new Site { Id = siteA, ClientId = clientA, Name = "Site A" });
        await db.SaveChangesAsync();
        var repo = new AutomationScriptRepository(db);
        await repo.CreateAsync(new AutomationScriptDefinition { Name = "Global", ClientId = null });
        await repo.CreateAsync(new AutomationScriptDefinition { Name = "ClientA", ClientId = clientA });
        await repo.CreateAsync(new AutomationScriptDefinition { Name = "ClientB", ClientId = clientB });
    }

    private static Task<System.Collections.Generic.IReadOnlyList<AutomationScriptDefinition>> ListAsync(
        AutomationScriptRepository repo, UserScopeAccess access, Guid? clientId = null, int limit = 50)
        => repo.GetListPageAsync(clientId, activeOnly: true, cursor: null, limit, search: null, scriptType: null, access);

    [Test]
    public async Task List_ClientGrant_ReturnsGlobalAndOwnClientOnly()
    {
        await using var db = NewDb();
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid(); var siteA = Guid.NewGuid();
        await SeedAsync(db, clientA, clientB, siteA);
        var repo = new AutomationScriptRepository(db);

        var result = await ListAsync(repo, new UserScopeAccess { AllowedClientIds = [clientA] });

        Assert.That(result.Select(s => s.Name), Is.EquivalentTo(new[] { "Global", "ClientA" }));
    }

    [Test]
    public async Task List_SiteGrant_InheritsParentClientScriptsOnly()
    {
        await using var db = NewDb();
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid(); var siteA = Guid.NewGuid();
        await SeedAsync(db, clientA, clientB, siteA);
        var repo = new AutomationScriptRepository(db);

        var result = await ListAsync(repo, new UserScopeAccess { AllowedSiteIds = [siteA] });

        Assert.That(result.Select(s => s.Name), Is.EquivalentTo(new[] { "Global", "ClientA" }));
    }

    [Test]
    public async Task List_GlobalAndEmptyAccess_AreRespectivelyUnrestrictedAndFailClosed()
    {
        await using var db = NewDb();
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid(); var siteA = Guid.NewGuid();
        await SeedAsync(db, clientA, clientB, siteA);
        var repo = new AutomationScriptRepository(db);

        var global = await ListAsync(repo, new UserScopeAccess { HasGlobalAccess = true });
        var empty = await ListAsync(repo, new UserScopeAccess());

        Assert.That(global, Has.Count.EqualTo(3));
        Assert.That(empty, Is.Empty);
    }

    [Test]
    public async Task List_FiltersBeforeTakeAndOtherClientQueryDoesNotBroaden()
    {
        await using var db = NewDb();
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid(); var siteA = Guid.NewGuid();
        db.Sites.Add(new Site { Id = siteA, ClientId = clientA, Name = "Site A" });
        await db.SaveChangesAsync();
        var repo = new AutomationScriptRepository(db);
        await repo.CreateAsync(new AutomationScriptDefinition { Name = "Denied1", ClientId = clientB });
        await repo.CreateAsync(new AutomationScriptDefinition { Name = "Denied2", ClientId = clientB });
        await repo.CreateAsync(new AutomationScriptDefinition { Name = "Allowed", ClientId = clientA });
        var access = new UserScopeAccess { AllowedClientIds = [clientA] };

        var page = await ListAsync(repo, access, limit: 1);
        var withOtherClientFilter = await ListAsync(repo, access, clientId: clientB);

        Assert.That(page.Select(s => s.Name), Is.EquivalentTo(new[] { "Allowed" }));
        Assert.That(page, Has.Count.EqualTo(1));
        Assert.That(withOtherClientFilter, Is.Empty);
    }

    [Test]
    public async Task Count_AppliesTheSameViewScope()
    {
        await using var db = NewDb();
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid(); var siteA = Guid.NewGuid();
        await SeedAsync(db, clientA, clientB, siteA);
        var repo = new AutomationScriptRepository(db);

        var own = await repo.CountAsync(null, true, scopeAccess: new UserScopeAccess { AllowedClientIds = [clientA] });
        var none = await repo.CountAsync(null, true, scopeAccess: new UserScopeAccess());
        var all = await repo.CountAsync(null, true, scopeAccess: new UserScopeAccess { HasGlobalAccess = true });

        Assert.That(own, Is.EqualTo(2));
        Assert.That(none, Is.EqualTo(0));
        Assert.That(all, Is.EqualTo(3));
    }

    [Test]
    public async Task ReadAccess_SiteGrant_AllowsOwnSiteParentClientAndGlobalScripts()
    {
        await using var db = NewDb();
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid(); var siteA = Guid.NewGuid();
        db.Sites.Add(new Site { Id = siteA, ClientId = clientA, Name = "Site A" });
        await db.SaveChangesAsync();
        var siteRepo = new SiteRepository(db);
        var access = new UserScopeAccess { AllowedSiteIds = [siteA] };

        Assert.That(await AutomationScriptReadAccess.AllowsAsync(access, null, siteRepo), Is.True);
        Assert.That(await AutomationScriptReadAccess.AllowsAsync(access, clientA, siteRepo), Is.True);
        Assert.That(await AutomationScriptReadAccess.AllowsAsync(access, clientB, siteRepo), Is.False);
        Assert.That(await AutomationScriptReadAccess.AllowsAsync(new UserScopeAccess(), null, siteRepo), Is.False);
    }
}
