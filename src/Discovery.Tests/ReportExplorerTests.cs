using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

public class ReportExplorerTests
{
    private sealed class TestDiscoveryDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowedTypes = new HashSet<Type>
            {
                typeof(Client),
                typeof(Site),
                typeof(User),
                typeof(Ticket),
                typeof(ReportExplorer),
                typeof(ReportTemplate),
                typeof(TechnicianMetricsSnapshot)
            };

            foreach (var entityType in typeof(Client).Assembly.GetTypes()
                         .Where(t => t.IsClass && t.Namespace is not null && t.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(t => !allowedTypes.Contains(t)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<Client>().HasKey(x => x.Id);
            modelBuilder.Entity<Site>().HasKey(x => x.Id);
            modelBuilder.Entity<User>().HasKey(x => x.Id);
            modelBuilder.Entity<Ticket>().HasKey(x => x.Id);
            modelBuilder.Entity<ReportExplorer>().HasKey(x => x.Id);
            modelBuilder.Entity<ReportTemplate>().HasKey(x => x.Id);
            modelBuilder.Entity<TechnicianMetricsSnapshot>().HasKey(x => x.Id);
        }
    }

    private static DiscoveryDbContext CreateInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"explorer_tests_{Guid.NewGuid()}")
            .Options;
        return new TestDiscoveryDbContext(options);
    }

    private sealed class CapturingQueryService : IReportDatasetQueryService
    {
        public ReportTemplate? LastTemplate { get; private set; }
        public string? LastFiltersJson { get; private set; }
        public ReportQueryResult NextResult { get; set; } = new() { Columns = ["id", "name"], Rows = [] };

        public Task<ReportQueryResult> QueryAsync(ReportTemplate template, string? filtersJson, CancellationToken cancellationToken = default)
        {
            LastTemplate = template;
            LastFiltersJson = filtersJson;
            return Task.FromResult(NextResult);
        }
    }

    private static ReportExplorerService CreateService(
        DiscoveryDbContext db,
        IReportDatasetQueryService? queryService = null)
    {
        var repo = new ReportExplorerRepository(db);
        var agg = new ReportExplorerAggregationService(db);
        var catalog = new ReportDatasetCatalogProvider();
        var html = new ReportExplorerHtmlComposer();
        var opts = Options.Create(new ReportingOptions());
        return new ReportExplorerService(
            queryService ?? new CapturingQueryService(),
            agg,
            repo,
            catalog,
            html,
            db,
            opts,
            NullLogger<ReportExplorerService>.Instance);
    }

    [Test]
    public async Task Explore_EnforcesStrictSampleLimitAndRejectsAllRows()
    {
        using var db = CreateInMemoryDb();
        var rows101 = Enumerable.Range(1, 101)
            .Select(i => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = Guid.NewGuid(),
                ["name"] = $"item-{i}"
            })
            .ToList();

        var query = new CapturingQueryService
        {
            NextResult = new ReportQueryResult { Columns = ["id", "name"], Rows = rows101 }
        };
        var service = CreateService(db, query);
        var scope = new ReportScopeResolution(true, true, null, null, [], null);

        var response = await service.ExploreAsync(new ReportExploreRequest
        {
            DatasetType = ReportDatasetType.Agents,
            Limit = 500,
            AllRows = true
        }, scope, Guid.NewGuid());

        Assert.That(response.Meta.Sampled, Is.True);
        Assert.That(response.Meta.SampleLimit, Is.EqualTo(100));
        Assert.That(response.Meta.ReturnedRows, Is.EqualTo(100));
        Assert.That(response.Rows, Has.Count.EqualTo(100));
        Assert.That(response.Meta.Truncated, Is.True);
        Assert.That(response.Meta.Warnings.Any(w => w.Contains("allRows", StringComparison.OrdinalIgnoreCase)), Is.True);
        Assert.That(response.Meta.Warnings.Any(w => w.Contains("500", StringComparison.OrdinalIgnoreCase)), Is.True);

        // Confirma que pediu limit+1 (101) para detectar truncamento
        using var doc = JsonDocument.Parse(query.LastFiltersJson!);
        Assert.That(doc.RootElement.GetProperty("limit").GetInt32(), Is.EqualTo(101));
    }

    [Test]
    public async Task Explore_OverwritesSpoofedClientIdAndSiteId_RootAndMultiSource()
    {
        using var db = CreateInMemoryDb();
        var query = new CapturingQueryService();
        var service = CreateService(db, query);

        var allowedClient = Guid.NewGuid();
        var allowedSite = Guid.NewGuid();
        var spoofedClient = Guid.NewGuid();
        var spoofedSite = Guid.NewGuid();

        var scope = new ReportScopeResolution(true, false, allowedClient, allowedSite, [allowedClient], null);

        await service.ExploreAsync(new ReportExploreRequest
        {
            DatasetType = ReportDatasetType.Agents,
            ClientId = spoofedClient,
            SiteId = spoofedSite,
            Filters = new Dictionary<string, object?>
            {
                ["clientId"] = spoofedClient,
                ["siteId"] = spoofedSite
            },
            DataSources =
            [
                new ReportExploreDataSourceDto
                {
                    Alias = "ag",
                    DatasetType = ReportDatasetType.Agents,
                    Filters = new Dictionary<string, object?> { ["clientId"] = spoofedClient, ["siteId"] = spoofedSite }
                },
                new ReportExploreDataSourceDto
                {
                    Alias = "hw",
                    DatasetType = ReportDatasetType.AgentHardware,
                    JoinType = "left",
                    JoinKey = "agentId",
                    Filters = new Dictionary<string, object?> { ["clientId"] = spoofedClient }
                }
            ]
        }, scope, Guid.NewGuid());

        Assert.That(query.LastTemplate!.ClientId, Is.EqualTo(allowedClient));
        using var rootFilters = JsonDocument.Parse(query.LastFiltersJson!);
        Assert.That(rootFilters.RootElement.GetProperty("clientId").GetGuid(), Is.EqualTo(allowedClient));
        Assert.That(rootFilters.RootElement.GetProperty("siteId").GetGuid(), Is.EqualTo(allowedSite));

        using var layoutDoc = JsonDocument.Parse(query.LastTemplate.LayoutJson!);
        foreach (var ds in layoutDoc.RootElement.GetProperty("dataSources").EnumerateArray())
        {
            var f = ds.GetProperty("filters");
            Assert.That(f.GetProperty("clientId").GetGuid(), Is.EqualTo(allowedClient));
            Assert.That(f.GetProperty("siteId").GetGuid(), Is.EqualTo(allowedSite));
        }
    }

    [TestCase(ReportDatasetType.TechnicianMetrics)]
    [TestCase(ReportDatasetType.AiCostUsage)]
    [TestCase(ReportDatasetType.Logs)]
    [TestCase(ReportDatasetType.P2pTelemetry)]
    public async Task Explore_BlocksGlobalOnlyDatasets_WhenScopeRestricted(ReportDatasetType datasetType)
    {
        using var db = CreateInMemoryDb();
        var service = CreateService(db);
        var restrictedScope = new ReportScopeResolution(true, false, Guid.NewGuid(), null, [Guid.NewGuid()], null);

        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ExploreAsync(new ReportExploreRequest { DatasetType = datasetType }, restrictedScope, Guid.NewGuid()));
        Assert.That(ex, Is.Not.Null);
    }

    [Test]
    public async Task Aggregation_CsatIgnoresNullRatings_NullNotEqualZero()
    {
        using var db = CreateInMemoryDb();
        var clientId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        db.Tickets.AddRange(
            new Ticket { Id = Guid.NewGuid(), ClientId = clientId, Title = "T1", Rating = 5, RatedAt = now, CreatedAt = now },
            new Ticket { Id = Guid.NewGuid(), ClientId = clientId, Title = "T2", Rating = 3, RatedAt = now, CreatedAt = now },
            new Ticket { Id = Guid.NewGuid(), ClientId = clientId, Title = "T3 (sem nota)", Rating = null, CreatedAt = now }
        );
        await db.SaveChangesAsync();

        var agg = new ReportExplorerAggregationService(db);
        var scope = new ReportScopeResolution(true, false, clientId, null, [clientId], null);

        var result = await agg.AggregateAsync(new ReportExploreRequest
        {
            DatasetType = ReportDatasetType.TicketCsat,
            Widgets =
            [
                new ReportExploreWidgetSpec
                {
                    Id = "csat_avg",
                    Type = "kpi",
                    Title = "CSAT Médio",
                    MetricField = "rating",
                    Aggregation = "avg"
                }
            ]
        }, scope, null, null, []);

        var kpi = result["csat_avg"];
        Assert.That(kpi.AggregationMode, Is.EqualTo("sql"));
        Assert.That(kpi.Count, Is.EqualTo(2));
        Assert.That(kpi.ScalarValue, Is.EqualTo(4.0)); // (5+3)/2 = 4.0, NAO (5+3+0)/3 = 2.67
    }

    [Test]
    public async Task Aggregation_TechnicianMetrics_PreventsSimpleAverageOfPercentage()
    {
        using var db = CreateInMemoryDb();
        var agg = new ReportExplorerAggregationService(db);
        var scope = new ReportScopeResolution(true, true, null, null, [], null);

        var result = await agg.AggregateAsync(new ReportExploreRequest
        {
            DatasetType = ReportDatasetType.TechnicianMetrics,
            Widgets =
            [
                new ReportExploreWidgetSpec
                {
                    Id = "sla_avg",
                    Type = "kpi",
                    Title = "Taxa de Violação SLA",
                    MetricField = "slaBreachRate",
                    Aggregation = "avg"
                }
            ]
        }, scope, null, null, []);

        var kpi = result["sla_avg"];
        Assert.That(kpi.ScalarValue, Is.Null);
        Assert.That(kpi.Warnings.Any(w => w.Contains("ponderada", StringComparison.OrdinalIgnoreCase)), Is.True);
    }

    [Test]
    public void Export_CsvAndXlsxAndHtmlComposer_ProduceValidOutput()
    {
        var data = new ReportExploreResponse
        {
            DatasetType = ReportDatasetType.Agents,
            Columns =
            [
                new ReportExploreColumnDto("hostname", "Hostname", "string"),
                new ReportExploreColumnDto("note", "Observação", "string")
            ],
            Rows =
            [
                new Dictionary<string, object?> { ["hostname"] = "PC-01", ["note"] = "=SUM(A1:A2)" },
                new Dictionary<string, object?> { ["hostname"] = "PC-02", ["note"] = "<script>alert(1)</script>" }
            ],
            Aggregations = new Dictionary<string, ReportExploreAggregationResult>(StringComparer.OrdinalIgnoreCase)
            {
                ["total"] = new ReportExploreAggregationResult
                {
                    WidgetId = "total",
                    Type = "kpi",
                    AggregationMode = "sql",
                    ScalarValue = 42,
                    Count = 42
                },
                ["by_status"] = new ReportExploreAggregationResult
                {
                    WidgetId = "by_status",
                    Type = "bar",
                    AggregationMode = "sql",
                    Buckets =
                    [
                        new ReportExploreAggregationBucket("Online", 30, 30),
                        new ReportExploreAggregationBucket("Offline", 12, 12)
                    ]
                }
            },
            Meta = new ReportExploreMeta
            {
                Sampled = true,
                SampleLimit = 100,
                ReturnedRows = 2,
                AggregationMode = "sql"
            }
        };

        // CSV neutraliza formula injection (=SUM -> '=SUM) e inclui BOM UTF-8
        var csvBytes = ReportExplorerService.BuildCsv(data);
        var csvText = Encoding.UTF8.GetString(csvBytes);
        Assert.That(csvBytes.Length > 3 && csvBytes[0] == 0xEF && csvBytes[1] == 0xBB && csvBytes[2] == 0xBF, Is.True);
        Assert.That(csvText, Does.Contain("\"'=SUM(A1:A2)\""));

        // XLSX e um arquivo OpenXML valido
        var xlsxBytes = ReportExplorerService.BuildXlsx("Teste", data);
        using var ms = new MemoryStream(xlsxBytes);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheet("Dados");
        Assert.That(ws.Cell(1, 1).GetString(), Is.EqualTo("Hostname"));
        Assert.That(ws.Cell(2, 1).GetString(), Is.EqualTo("PC-01"));

        // HTML composer inclui A4 paisagem, margens 12mm 8mm 13mm 8mm, SVG server-side e escapa XSS
        var html = new ReportExplorerHtmlComposer().Compose("Relatório BI", null, data,
        [
            new ReportExploreWidgetSpec { Id = "total", Type = "kpi", Title = "Total de Agentes" },
            new ReportExploreWidgetSpec { Id = "by_status", Type = "bar", Title = "Por Status" }
        ]);
        Assert.That(html, Does.Contain("size: A4 landscape"));
        Assert.That(html, Does.Contain("margin: 12mm 8mm 13mm 8mm"));
        Assert.That(html, Does.Contain("<svg"));
        Assert.That(html, Does.Not.Contain("<script>alert(1)</script>"));
        Assert.That(html, Does.Contain("&lt;script&gt;alert(1)&lt;/script&gt;"));
    }

    [Test]
    public async Task Crud_EnforcesPrivateAndTeamVisibilityAndOwnership()
    {
        using var db = CreateInMemoryDb();
        var service = CreateService(db);

        var owner = Guid.NewGuid();
        var otherUser = Guid.NewGuid();

        var privateModel = await service.CreateAsync(new CreateReportExplorerRequest
        {
            Name = "Meu Rascunho",
            Visibility = "private",
            QueryDefinitionJson = "{\"datasetType\":28}",
            WidgetsJson = "[]"
        }, owner);

        var teamModel = await service.CreateAsync(new CreateReportExplorerRequest
        {
            Name = "QBR Equipe",
            Visibility = "team",
            QueryDefinitionJson = "{\"datasetType\":28}",
            WidgetsJson = "[]"
        }, owner);

        var otherList = await service.ListAsync(otherUser, null, false);
        Assert.That(otherList, Has.Count.EqualTo(1));
        Assert.That(otherList[0].Id, Is.EqualTo(teamModel.Id));

        Assert.That(await service.GetByIdAsync(privateModel.Id, otherUser), Is.Null);
        Assert.That(await service.GetByIdAsync(teamModel.Id, otherUser), Is.Not.Null);

        var updateEx = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.UpdateAsync(teamModel.Id, new UpdateReportExplorerRequest { Name = "Hack" }, otherUser));
        Assert.That(updateEx, Is.Not.Null);
        var deleteEx = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.DeleteAsync(teamModel.Id, otherUser));
        Assert.That(deleteEx, Is.Not.Null);

        Assert.That(await service.DeleteAsync(privateModel.Id, owner), Is.True);
        Assert.That(await service.GetByIdAsync(privateModel.Id, owner), Is.Null);
    }
}
