using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Enums;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Tests;

public class WallboardV2Tests
{
    private sealed class TestDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowedTypes = new HashSet<Type>
            {
                typeof(Client),
                typeof(Site),
                typeof(Agent),
                typeof(Department),
                typeof(WorkflowState),
                typeof(User),
                typeof(Ticket),
                typeof(ReportExplorer),
            };

            foreach (var entityType in typeof(Client).Assembly.GetTypes()
                         .Where(t => t.IsClass && t.Namespace is not null && t.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(t => !allowedTypes.Contains(t)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<Client>().HasKey(x => x.Id);
            modelBuilder.Entity<Site>().HasKey(x => x.Id);
            modelBuilder.Entity<Agent>().HasKey(x => x.Id);
            modelBuilder.Entity<Department>().HasKey(x => x.Id);
            modelBuilder.Entity<WorkflowState>().HasKey(x => x.Id);
            modelBuilder.Entity<User>().HasKey(x => x.Id);
            modelBuilder.Entity<Ticket>().HasKey(x => x.Id);
            modelBuilder.Entity<ReportExplorer>().HasKey(x => x.Id);
        }
    }

    private static TestDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"wallboard_v2_{Guid.NewGuid()}")
            .Options);

    [Test]
    public void ParseSavedWidgets_ReadsBothFrontendAndBackendFormats()
    {
        const string json = """
        [
          {
            "id": "w-front",
            "type": "bar",
            "title": "Por Status",
            "datasetType": "tickets",
            "groupByField": "priority",
            "timeBucket": "day",
            "limitGroups": 12,
            "unit": "un",
            "tone": "warning",
            "colorMode": "background",
            "thresholds": { "direction": "asc", "warn": 5, "critical": 10 },
            "filters": { "status": "open" }
          },
          {
            "id": "w-back",
            "type": "timeSeries",
            "title": "Série",
            "datasetType": 2,
            "groupBy": "createdAt",
            "dateBucket": "week",
            "limit": 8,
            "options": { "unit": "%", "colorMode": "value" }
          }
        ]
        """;

        var widgets = WallboardService.ParseSavedWidgets(json);
        Assert.That(widgets, Has.Count.EqualTo(2));

        var front = widgets[0];
        Assert.That(front.Id, Is.EqualTo("w-front"));
        Assert.That(front.DatasetType, Is.EqualTo(ReportDatasetType.Tickets));
        Assert.That(front.GroupBy, Is.EqualTo("priority"));
        Assert.That(front.DateBucket, Is.EqualTo("day"));
        Assert.That(front.Limit, Is.EqualTo(12));
        Assert.That(front.Filters?["status"]?.ToString(), Is.EqualTo("open"));
        Assert.That(front.Options?["colorMode"]?.ToString(), Is.EqualTo("background"));
        Assert.That(front.Options?["unit"]?.ToString(), Is.EqualTo("un"));
        Assert.That(front.Options?.ContainsKey("thresholds"), Is.True);

        var back = widgets[1];
        Assert.That(back.GroupBy, Is.EqualTo("createdAt"));
        Assert.That(back.DateBucket, Is.EqualTo("week"));
        Assert.That(back.Limit, Is.EqualTo(8));
        Assert.That(back.Options?["unit"]?.ToString(), Is.EqualTo("%"));
    }

    [Test]
    public async Task Aggregation_MultiDomainAndSqlFilters_WorkWithoutSampleFallback()
    {
        using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "HQ", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var wsOpen = new WorkflowState { Id = Guid.NewGuid(), Name = "Aberto" };
        db.Clients.Add(client);
        db.Sites.Add(site);
        db.WorkflowStates.Add(wsOpen);

        var now = DateTime.UtcNow;
        for (var i = 0; i < 6; i++)
        {
            db.Agents.Add(new Agent
            {
                Id = Guid.NewGuid(),
                SiteId = site.Id,
                Hostname = $"srv-{i}",
                Status = i < 4 ? AgentStatus.Online : AgentStatus.Offline,
                LastSeenAt = now.AddMinutes(-5),
                CreatedAt = now.AddDays(-2),
                UpdatedAt = now
            });
        }

        for (var i = 0; i < 3; i++)
        {
            db.Tickets.Add(new Ticket
            {
                Id = Guid.NewGuid(),
                ClientId = client.Id,
                SiteId = site.Id,
                WorkflowStateId = wsOpen.Id,
                Title = $"Ticket {i}",
                Priority = i == 0 ? TicketPriority.Critical : TicketPriority.Medium,
                CreatedAt = now.AddDays(-i),
                UpdatedAt = now
            });
        }
        await db.SaveChangesAsync();

        var service = new ReportExplorerAggregationService(db);
        var scope = new ReportScopeResolution(true, true, null, null, [], null);

        var req = new ReportExploreRequest
        {
            DatasetType = ReportDatasetType.Agents,
            DataSources =
            [
                new ReportExploreDataSourceDto { Alias = "a", DatasetType = ReportDatasetType.Agents },
                new ReportExploreDataSourceDto { Alias = "t", DatasetType = ReportDatasetType.Tickets }
            ],
            Widgets =
            [
                new ReportExploreWidgetSpec
                {
                    Id = "agents-offline",
                    Type = "kpi",
                    DatasetType = ReportDatasetType.Agents,
                    Aggregation = "count",
                    Filters = new Dictionary<string, object?> { ["status"] = "Offline" }
                },
                new ReportExploreWidgetSpec
                {
                    Id = "tickets-total",
                    Type = "kpi",
                    DatasetType = ReportDatasetType.Tickets,
                    Aggregation = "count"
                },
                new ReportExploreWidgetSpec
                {
                    Id = "tickets-series",
                    Type = "timeSeries",
                    DatasetType = ReportDatasetType.Tickets,
                    GroupBy = "createdAt",
                    DateBucket = "day",
                    Limit = 10
                }
            ]
        };

        Assert.That(ReportExplorerAggregationService.CanRunPureSql(req), Is.True);

        var result = await service.AggregateAsync(req, scope, now.AddDays(-4), now, []);

        Assert.That(result["agents-offline"].AggregationMode, Is.EqualTo("sql"));
        Assert.That(result["agents-offline"].ScalarValue, Is.EqualTo(2));

        Assert.That(result["tickets-total"].AggregationMode, Is.EqualTo("sql"));
        Assert.That(result["tickets-total"].ScalarValue, Is.EqualTo(3));

        // Gap-filling: 5 dias inclusivos (now-4 .. now)
        Assert.That(result["tickets-series"].Buckets.Count, Is.EqualTo(5));
        Assert.That(result["tickets-series"].Buckets.Any(b => b.Value == 0), Is.True);
    }

    [Test]
    public async Task ExplorerRepository_FiltersByKind()
    {
        using var db = CreateDb();
        var userId = Guid.NewGuid();
        var repo = new ReportExplorerRepository(db);

        await repo.CreateAsync(new ReportExplorer
        {
            Id = Guid.NewGuid(),
            OwnerUserId = userId,
            Visibility = ReportExplorer.VisibilityTeam,
            Kind = ReportExplorer.KindReport,
            Name = "Relatório Mensal"
        });
        await repo.CreateAsync(new ReportExplorer
        {
            Id = Guid.NewGuid(),
            OwnerUserId = userId,
            Visibility = ReportExplorer.VisibilityTeam,
            Kind = ReportExplorer.KindDashboard,
            Name = "Painel NOC"
        });

        var all = await repo.ListVisibleToUserAsync(userId, includeArchived: false, visibility: null, kind: null);
        var dashboards = await repo.ListVisibleToUserAsync(userId, includeArchived: false, visibility: null, kind: "dashboard");
        var reports = await repo.ListVisibleToUserAsync(userId, includeArchived: false, visibility: null, kind: "report");

        Assert.That(all, Has.Count.EqualTo(2));
        Assert.That(dashboards.Select(d => d.Name), Is.EquivalentTo(new[] { "Painel NOC" }));
        Assert.That(reports.Select(r => r.Name), Is.EquivalentTo(new[] { "Relatório Mensal" }));
    }
}
