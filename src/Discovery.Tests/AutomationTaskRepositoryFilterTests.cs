using System;
using System.Linq;
using System.Threading.Tasks;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Cqrs.AutomationTasks;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Filtros da listagem de tarefas por trigger e status (isActive).
/// O filtro por trigger é server-side (OR entre as flags selecionadas) para
/// funcionar junto da paginação por cursor, sem depender do que já veio na página.
/// </summary>
[TestFixture]
public class AutomationTaskRepositoryFilterTests
{
    private static DiscoveryDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"automation-task-filters-{Guid.NewGuid():N}")
            .Options;
        return new AutomationTaskFilterTestDbContext(options);
    }

    /// <summary>Contexto restrito a AutomationTaskDefinition (o modelo completo não
    /// sobe no provider InMemory).</summary>
    private sealed class AutomationTaskFilterTestDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            foreach (var entityType in typeof(AutomationTaskDefinition).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null
                             && type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                             .Where(type => type != typeof(AutomationTaskDefinition) && type != typeof(Site)
                                 && type != typeof(Agent) && type != typeof(AutomationExecutionReport)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<AutomationTaskDefinition>(entity => entity.HasKey(t => t.Id));
            modelBuilder.Entity<Site>(entity => entity.HasKey(s => s.Id));
            modelBuilder.Entity<Agent>(entity => entity.HasKey(a => a.Id));
            modelBuilder.Entity<AutomationExecutionReport>(entity => entity.HasKey(r => r.Id));
        }
    }

    private static AutomationTaskDefinition NewTask(
        string name,
        bool immediate = false,
        bool recurring = false,
        bool onUserLogin = false,
        bool onAgentCheckIn = false,
        bool isActive = true,
        AutomationTaskActionType actionType = AutomationTaskActionType.RunScript) => new()
    {
        Name = name,
        ActionType = actionType,
        ScopeType = AppApprovalScopeType.Global,
        TriggerImmediate = immediate,
        TriggerRecurring = recurring,
        TriggerOnUserLogin = onUserLogin,
        TriggerOnAgentCheckIn = onAgentCheckIn,
        IsActive = isActive,
    };

    private static Task<System.Collections.Generic.IReadOnlyList<AutomationTaskDefinition>> ListAsync(
        AutomationTaskRepository repo,
        System.Collections.Generic.IReadOnlyList<string>? triggers = null,
        bool? isActive = null,
        System.Collections.Generic.IReadOnlyList<AutomationTaskActionType>? actionTypes = null)
        => repo.GetListPageAsync(
            scopeType: null, scopeId: null,
            activeOnly: false, deletedOnly: false, includeDeleted: false,
            search: null, clientId: null, siteId: null, agentId: null,
            scopeTypes: null, actionTypes: actionTypes,
            triggers: triggers, isActive: isActive,
            cursor: null, limit: 50);

    [Test]
    public async Task Triggers_FilterReturnsOnlyTasksWithTheSelectedTrigger()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("imediata", immediate: true));
        await repo.CreateAsync(NewTask("recorrente", recurring: true));
        await repo.CreateAsync(NewTask("login", onUserLogin: true));

        var result = await ListAsync(repo, triggers: new[] { "Immediate" });

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "imediata" }));
    }

    [Test]
    public async Task Triggers_MultipleValuesUseOrSemantics()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("imediata", immediate: true));
        await repo.CreateAsync(NewTask("recorrente", recurring: true));
        await repo.CreateAsync(NewTask("checkin", onAgentCheckIn: true));
        await repo.CreateAsync(NewTask("login", onUserLogin: true));

        var result = await ListAsync(repo, triggers: new[] { "Recurring", "OnUserLogin" });

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "recorrente", "login" }));
    }

    [Test]
    public async Task Triggers_AreCaseInsensitive()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("imediata", immediate: true));

        var result = await ListAsync(repo, triggers: new[] { "immediate" });

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "imediata" }));
    }

    [Test]
    public async Task Triggers_UnknownValueMatchesNothing()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("imediata", immediate: true));

        var result = await ListAsync(repo, triggers: new[] { "NaoExiste" });

        Assert.That(result, Is.Empty);
    }

    [Test]
    public async Task IsActive_FalseReturnsOnlyInactiveTasks()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("ativa"));
        await repo.CreateAsync(NewTask("inativa", isActive: false));

        var result = await ListAsync(repo, isActive: false);

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "inativa" }));
    }

    [Test]
    public async Task IsActive_TrueReturnsOnlyActiveTasks()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("ativa"));
        await repo.CreateAsync(NewTask("inativa", isActive: false));

        var result = await ListAsync(repo, isActive: true);

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "ativa" }));
    }

    [Test]
    public async Task TriggersAndStatusCombine()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("imediata-ativa", immediate: true));
        await repo.CreateAsync(NewTask("imediata-inativa", immediate: true, isActive: false));
        await repo.CreateAsync(NewTask("recorrente-ativa", recurring: true));

        var result = await ListAsync(repo, triggers: new[] { "Immediate" }, isActive: true);

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "imediata-ativa" }));
    }

    [Test]
    public async Task TriggersAndActionTypeCombine()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("script-imediato", immediate: true, actionType: AutomationTaskActionType.RunScript));
        await repo.CreateAsync(NewTask("pacote-imediato", immediate: true, actionType: AutomationTaskActionType.InstallPackage));

        var result = await ListAsync(
            repo,
            triggers: new[] { "Immediate" },
            actionTypes: new[] { AutomationTaskActionType.InstallPackage });

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "pacote-imediato" }));
    }

    [Test]
    public async Task CountAsync_AppliesTriggerAndStatusFilters()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(NewTask("imediata-ativa", immediate: true));
        await repo.CreateAsync(NewTask("imediata-inativa", immediate: true, isActive: false));
        await repo.CreateAsync(NewTask("recorrente-ativa", recurring: true));

        var count = await repo.CountAsync(
            scopeType: null, scopeId: null,
            activeOnly: false, deletedOnly: false, includeDeleted: false,
            search: null, clientId: null, siteId: null, agentId: null,
            scopeTypes: null, actionTypes: null,
            triggers: new[] { "Immediate" }, isActive: true);

        Assert.That(count, Is.EqualTo(1));
    }

    [Test]
    public async Task ScopeFilter_SiteWithClientId_ReturnsSiteTaskEvenWhenTaskClientIdIsNull()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);

        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        db.Sites.Add(new Site { Id = siteId, ClientId = clientId, Name = "PosFormat" });
        await db.SaveChangesAsync();

        await repo.CreateAsync(new AutomationTaskDefinition
        {
            Name = "InstalarChrome",
            ActionType = AutomationTaskActionType.UpdateOrInstallPackage,
            ScopeType = AppApprovalScopeType.Site,
            SiteId = siteId,
            ClientId = null,
            IsActive = true,
        });

        var result = await repo.GetListPageAsync(
            scopeType: AppApprovalScopeType.Site,
            scopeId: siteId,
            activeOnly: false, deletedOnly: false, includeDeleted: false,
            search: null, clientId: clientId, siteId: siteId, agentId: null,
            scopeTypes: null, actionTypes: null, triggers: null, isActive: null,
            cursor: null, limit: 50, includeInherited: false);

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "InstalarChrome" }));
    }

    [Test]
    public async Task ScopeFilter_SiteWithIncludeInherited_ReturnsSiteClientAndGlobal()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);

        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteA = Guid.NewGuid();
        var siteOther = Guid.NewGuid();
        db.Sites.AddRange(
            new Site { Id = siteA, ClientId = clientA, Name = "PosFormat" },
            new Site { Id = siteOther, ClientId = clientA, Name = "OutroSite" });
        await db.SaveChangesAsync();

        await repo.CreateAsync(new AutomationTaskDefinition { Name = "GlobalTask", ScopeType = AppApprovalScopeType.Global, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientATask", ScopeType = AppApprovalScopeType.Client, ClientId = clientA, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientBTask", ScopeType = AppApprovalScopeType.Client, ClientId = clientB, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteATask", ScopeType = AppApprovalScopeType.Site, SiteId = siteA, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteOtherTask", ScopeType = AppApprovalScopeType.Site, SiteId = siteOther, IsActive = true });

        var result = await repo.GetListPageAsync(
            scopeType: AppApprovalScopeType.Site,
            scopeId: siteA,
            activeOnly: false, deletedOnly: false, includeDeleted: false,
            search: null, clientId: clientA, siteId: siteA, agentId: null,
            scopeTypes: null, actionTypes: null, triggers: null, isActive: null,
            cursor: null, limit: 50, includeInherited: true);

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "GlobalTask", "ClientATask", "SiteATask" }));
    }

    [Test]
    public async Task ScopeFilter_AgentWithIncludeInherited_ReturnsFullHierarchy()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);

        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var otherAgentId = Guid.NewGuid();
        db.Sites.Add(new Site { Id = siteId, ClientId = clientId, Name = "Site1" });
        db.Agents.AddRange(
            new Agent { Id = agentId, SiteId = siteId, Hostname = "PC-01" },
            new Agent { Id = otherAgentId, SiteId = siteId, Hostname = "PC-02" });
        await db.SaveChangesAsync();

        await repo.CreateAsync(new AutomationTaskDefinition { Name = "GlobalTask", ScopeType = AppApprovalScopeType.Global, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientTask", ScopeType = AppApprovalScopeType.Client, ClientId = clientId, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteTask", ScopeType = AppApprovalScopeType.Site, SiteId = siteId, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "AgentTask", ScopeType = AppApprovalScopeType.Agent, AgentId = agentId, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "OtherAgentTask", ScopeType = AppApprovalScopeType.Agent, AgentId = otherAgentId, IsActive = true });

        var result = await repo.GetListPageAsync(
            scopeType: AppApprovalScopeType.Agent,
            scopeId: agentId,
            activeOnly: false, deletedOnly: false, includeDeleted: false,
            search: null, clientId: null, siteId: null, agentId: agentId,
            scopeTypes: null, actionTypes: null, triggers: null, isActive: null,
            cursor: null, limit: 50, includeInherited: true);

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "GlobalTask", "ClientTask", "SiteTask", "AgentTask" }));
    }

    [Test]
    public async Task ScopeFilter_SiteByClientOnly_ReturnsAllSitesOfClient()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);

        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteA1 = Guid.NewGuid();
        var siteB1 = Guid.NewGuid();
        db.Sites.AddRange(
            new Site { Id = siteA1, ClientId = clientA, Name = "SiteA1" },
            new Site { Id = siteB1, ClientId = clientB, Name = "SiteB1" });
        await db.SaveChangesAsync();

        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteA1Task", ScopeType = AppApprovalScopeType.Site, SiteId = siteA1, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteB1Task", ScopeType = AppApprovalScopeType.Site, SiteId = siteB1, IsActive = true });

        var result = await repo.GetListPageAsync(
            scopeType: AppApprovalScopeType.Site,
            scopeId: null,
            activeOnly: false, deletedOnly: false, includeDeleted: false,
            search: null, clientId: clientA, siteId: null, agentId: null,
            scopeTypes: null, actionTypes: null, triggers: null, isActive: null,
            cursor: null, limit: 50, includeInherited: false);

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "SiteA1Task" }));
    }

    [Test]
    public async Task ViewScope_ClientGrant_ReturnsGlobalOwnClientSitesAndAgentsOnly()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteA = Guid.NewGuid();
        var siteB = Guid.NewGuid();
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        db.Sites.AddRange(
            new Site { Id = siteA, ClientId = clientA, Name = "SiteA" },
            new Site { Id = siteB, ClientId = clientB, Name = "SiteB" });
        db.Agents.AddRange(
            new Agent { Id = agentA, SiteId = siteA, Hostname = "A1" },
            new Agent { Id = agentB, SiteId = siteB, Hostname = "B1" });
        await db.SaveChangesAsync();

        await repo.CreateAsync(new AutomationTaskDefinition { Name = "Global", ScopeType = AppApprovalScopeType.Global, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientA", ScopeType = AppApprovalScopeType.Client, ClientId = clientA, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientB", ScopeType = AppApprovalScopeType.Client, ClientId = clientB, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteA", ScopeType = AppApprovalScopeType.Site, SiteId = siteA, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteB", ScopeType = AppApprovalScopeType.Site, SiteId = siteB, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "AgentA", ScopeType = AppApprovalScopeType.Agent, AgentId = agentA, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "AgentB", ScopeType = AppApprovalScopeType.Agent, AgentId = agentB, IsActive = true });

        var result = await repo.GetListPageAsync(
            scopeType: null, scopeId: null, activeOnly: false, deletedOnly: false,
            includeDeleted: false, search: null, clientId: null, siteId: null, agentId: null,
            scopeTypes: null, actionTypes: null, triggers: null, isActive: null,
            cursor: null, limit: 50, includeInherited: false,
            scopeAccess: new UserScopeAccess { AllowedClientIds = [clientA] });

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[]
        {
            "Global", "ClientA", "SiteA", "AgentA"
        }));
    }

    [Test]
    public async Task ViewScope_SiteGrant_IncludesParentClientTasksButNotSiblingSites()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        var clientA = Guid.NewGuid();
        var siteA1 = Guid.NewGuid();
        var siteA2 = Guid.NewGuid();
        var agentA1 = Guid.NewGuid();
        var agentA2 = Guid.NewGuid();
        db.Sites.AddRange(
            new Site { Id = siteA1, ClientId = clientA, Name = "SiteA1" },
            new Site { Id = siteA2, ClientId = clientA, Name = "SiteA2" });
        db.Agents.AddRange(
            new Agent { Id = agentA1, SiteId = siteA1, Hostname = "A1" },
            new Agent { Id = agentA2, SiteId = siteA2, Hostname = "A2" });
        await db.SaveChangesAsync();

        await repo.CreateAsync(new AutomationTaskDefinition { Name = "Global", ScopeType = AppApprovalScopeType.Global, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientA", ScopeType = AppApprovalScopeType.Client, ClientId = clientA, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteA1", ScopeType = AppApprovalScopeType.Site, SiteId = siteA1, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteA2", ScopeType = AppApprovalScopeType.Site, SiteId = siteA2, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "AgentA1", ScopeType = AppApprovalScopeType.Agent, AgentId = agentA1, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "AgentA2", ScopeType = AppApprovalScopeType.Agent, AgentId = agentA2, IsActive = true });

        var result = await repo.GetListPageAsync(
            scopeType: null, scopeId: null, activeOnly: false, deletedOnly: false,
            includeDeleted: false, search: null, clientId: null, siteId: null, agentId: null,
            scopeTypes: null, actionTypes: null, triggers: null, isActive: null,
            cursor: null, limit: 50, includeInherited: false,
            scopeAccess: new UserScopeAccess { AllowedSiteIds = [siteA1] });

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[]
        {
            "Global", "ClientA", "SiteA1", "AgentA1"
        }));
    }

    [Test]
    public async Task ViewScope_GlobalAndEmptyAccess_AreRespectivelyUnrestrictedAndFailClosed()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "Global", ScopeType = AppApprovalScopeType.Global, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientOther", ScopeType = AppApprovalScopeType.Client, ClientId = Guid.NewGuid(), IsActive = true });

        var global = await repo.GetListPageAsync(
            null, null, false, false, false, null, null, null, null, null, null, null, null,
            null, 50, scopeAccess: new UserScopeAccess { HasGlobalAccess = true });
        var empty = await repo.GetListPageAsync(
            null, null, false, false, false, null, null, null, null, null, null, null, null,
            null, 50, scopeAccess: new UserScopeAccess());

        Assert.That(global.Select(t => t.Name), Is.EquivalentTo(new[] { "Global", "ClientOther" }));
        Assert.That(empty, Is.Empty);
    }

    [Test]
    public async Task ViewScope_FiltersBeforeTakeSoDeniedRowsDoNotConsumeThePage()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "Denied1", ScopeType = AppApprovalScopeType.Client, ClientId = clientB, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "Denied2", ScopeType = AppApprovalScopeType.Client, ClientId = clientB, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "Allowed", ScopeType = AppApprovalScopeType.Client, ClientId = clientA, IsActive = true });

        var result = await repo.GetListPageAsync(
            null, null, false, false, false, null, null, null, null, null, null, null, null,
            null, 1, scopeAccess: new UserScopeAccess { AllowedClientIds = [clientA] });

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "Allowed" }));
        Assert.That(result, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ScopeFilter_SiteInherited_ResolvesClientFromSiteAndIgnoresSpoofedClientId()
    {
        await using var db = NewDb();
        var repo = new AutomationTaskRepository(db);
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteA = Guid.NewGuid();
        var siteB = Guid.NewGuid();
        db.Sites.AddRange(
            new Site { Id = siteA, ClientId = clientA, Name = "SiteA" },
            new Site { Id = siteB, ClientId = clientB, Name = "SiteB" });
        await db.SaveChangesAsync();

        await repo.CreateAsync(new AutomationTaskDefinition { Name = "Global", ScopeType = AppApprovalScopeType.Global, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientA", ScopeType = AppApprovalScopeType.Client, ClientId = clientA, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "ClientB", ScopeType = AppApprovalScopeType.Client, ClientId = clientB, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteA", ScopeType = AppApprovalScopeType.Site, SiteId = siteA, IsActive = true });
        await repo.CreateAsync(new AutomationTaskDefinition { Name = "SiteB", ScopeType = AppApprovalScopeType.Site, SiteId = siteB, IsActive = true });

        var result = await repo.GetListPageAsync(
            scopeType: AppApprovalScopeType.Site, scopeId: siteA,
            activeOnly: false, deletedOnly: false, includeDeleted: false,
            search: null, clientId: clientB, siteId: siteA, agentId: null,
            scopeTypes: null, actionTypes: null, triggers: null, isActive: null,
            cursor: null, limit: 50, includeInherited: true);

        Assert.That(result.Select(t => t.Name), Is.EquivalentTo(new[] { "Global", "ClientA", "SiteA" }));
    }

    [Test]
    public async Task ReadAccess_SiteGrant_AllowsOwnSiteParentClientAndGlobalButNotSiblingSite()
    {
        await using var db = NewDb();
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteA1 = Guid.NewGuid();
        var siteA2 = Guid.NewGuid();
        var siteB = Guid.NewGuid();
        db.Sites.AddRange(
            new Site { Id = siteA1, ClientId = clientA, Name = "SiteA1" },
            new Site { Id = siteA2, ClientId = clientA, Name = "SiteA2" },
            new Site { Id = siteB, ClientId = clientB, Name = "SiteB" });
        await db.SaveChangesAsync();

        var access = new UserScopeAccess { AllowedSiteIds = [siteA1] };
        var siteRepo = new SiteRepository(db);
        AutomationTaskSummaryDto Dto(AppApprovalScopeType type, Guid? clientId = null, Guid? siteId = null) => new()
        {
            ScopeType = type,
            ScopeId = siteId ?? clientId,
            ScopeClientId = clientId,
            ScopeSiteId = siteId,
        };

        Assert.That(await AutomationTaskReadAccess.AllowsAsync(access, Dto(AppApprovalScopeType.Global), siteRepo), Is.True);
        Assert.That(await AutomationTaskReadAccess.AllowsAsync(access, Dto(AppApprovalScopeType.Client, clientId: clientA), siteRepo), Is.True);
        Assert.That(await AutomationTaskReadAccess.AllowsAsync(access, Dto(AppApprovalScopeType.Site, clientId: clientA, siteId: siteA1), siteRepo), Is.True);
        Assert.That(await AutomationTaskReadAccess.AllowsAsync(access, Dto(AppApprovalScopeType.Agent, clientId: clientA, siteId: siteA1), siteRepo), Is.True);
        Assert.That(await AutomationTaskReadAccess.AllowsAsync(access, Dto(AppApprovalScopeType.Site, clientId: clientA, siteId: siteA2), siteRepo), Is.False);
        Assert.That(await AutomationTaskReadAccess.AllowsAsync(access, Dto(AppApprovalScopeType.Client, clientId: clientB), siteRepo), Is.False);
    }

    [Test]
    public async Task AllowedAgentIds_ClientGrantCoversSitesOfClient_SiteGrantCoversOnlyItself()
    {
        await using var db = NewDb();
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteA1 = Guid.NewGuid();
        var siteA2 = Guid.NewGuid();
        var siteB1 = Guid.NewGuid();
        var agentA1 = Guid.NewGuid();
        var agentA2 = Guid.NewGuid();
        var agentB1 = Guid.NewGuid();
        db.Sites.AddRange(
            new Site { Id = siteA1, ClientId = clientA, Name = "SiteA1" },
            new Site { Id = siteA2, ClientId = clientA, Name = "SiteA2" },
            new Site { Id = siteB1, ClientId = clientB, Name = "SiteB1" });
        db.Agents.AddRange(
            new Agent { Id = agentA1, SiteId = siteA1, Hostname = "A1" },
            new Agent { Id = agentA2, SiteId = siteA2, Hostname = "A2" },
            new Agent { Id = agentB1, SiteId = siteB1, Hostname = "B1" });
        await db.SaveChangesAsync();

        var clientAccess = await AutomationTaskReadAccess.GetAllowedAgentIdsAsync(
            db, new UserScopeAccess { AllowedClientIds = [clientA] });
        var siteAccess = await AutomationTaskReadAccess.GetAllowedAgentIdsAsync(
            db, new UserScopeAccess { AllowedSiteIds = [siteA1] });
        var globalAccess = await AutomationTaskReadAccess.GetAllowedAgentIdsAsync(
            db, new UserScopeAccess { HasGlobalAccess = true });
        var emptyAccess = await AutomationTaskReadAccess.GetAllowedAgentIdsAsync(
            db, new UserScopeAccess());

        Assert.That(clientAccess, Is.EquivalentTo(new[] { agentA1, agentA2 }));
        Assert.That(siteAccess, Is.EquivalentTo(new[] { agentA1 }));
        Assert.That(globalAccess, Is.Null);
        Assert.That(emptyAccess, Is.Empty);
    }

    [Test]
    public async Task ExecutionReportPage_AllowedAgentsFilterRunsBeforeTake()
    {
        await using var db = NewDb();
        var taskId = Guid.NewGuid();
        var allowedAgent = Guid.NewGuid();
        var deniedAgent = Guid.NewGuid();
        db.AutomationExecutionReports.AddRange(
            new AutomationExecutionReport { Id = Guid.NewGuid(), TaskId = taskId, AgentId = deniedAgent },
            new AutomationExecutionReport { Id = Guid.NewGuid(), TaskId = taskId, AgentId = deniedAgent },
            new AutomationExecutionReport { Id = Guid.NewGuid(), TaskId = taskId, AgentId = allowedAgent });
        await db.SaveChangesAsync();
        var repo = new AutomationExecutionReportRepository(db, null!, null!, null!);

        var result = await repo.GetPageByTaskIdAsync(
            taskId, cursor: null, limit: 1, status: null,
            allowedAgentIds: [allowedAgent]);

        Assert.That(result.Select(r => r.AgentId), Is.EquivalentTo(new[] { allowedAgent }));
        Assert.That(result, Has.Count.EqualTo(1));
    }
}
