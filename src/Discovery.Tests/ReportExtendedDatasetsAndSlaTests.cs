using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Infrastructure.Services;

namespace Discovery.Tests;

public class ReportExtendedDatasetsAndSlaTests
{
    private readonly IReportDatasetCatalogProvider _catalogProvider = new ReportDatasetCatalogProvider();

    [Test]
    public void ExtendedDatasets_AreRegisteredWithExpectedEnumValuesAndUniqueAliases()
    {
        var catalog = _catalogProvider.GetAll();

        var expected = new (string Key, ReportDatasetType Type)[]
        {
            ("ticketWorklogs", ReportDatasetType.TicketWorklogs),
            ("aiCostUsage", ReportDatasetType.AiCostUsage),
            ("technicianMetrics", ReportDatasetType.TechnicianMetrics),
            ("remoteSessions", ReportDatasetType.RemoteSessions),
            ("ticketCsat", ReportDatasetType.TicketCsat),
            ("agentBatteries", ReportDatasetType.AgentBatteries),
            ("sensorRollups", ReportDatasetType.SensorRollups),
            ("sensorEvents", ReportDatasetType.SensorEvents),
            ("autoTicketExecutions", ReportDatasetType.AutoTicketExecutions),
            ("ticketApprovals", ReportDatasetType.TicketApprovals),
            ("patchPolicies", ReportDatasetType.PatchPolicies),
        };

        foreach (var (key, type) in expected)
        {
            var item = catalog.SingleOrDefault(x => x.Key == key);
            Assert.That(item, Is.Not.Null, $"Dataset '{key}' deve estar no catálogo.");
            Assert.That(item!.DatasetType, Is.EqualTo((int)type));
            Assert.That(item.Fields, Is.Not.Empty);
            Assert.That(item.FieldMetadata, Has.Count.EqualTo(item.Fields.Count));
        }

        var aliases = catalog
            .SelectMany(i => i.FieldMetadata)
            .Select(m => m.DefaultAlias)
            .ToList();

        Assert.That(aliases.Distinct().Count(), Is.EqualTo(aliases.Count), "Aliases padrão devem ser únicos globalmente.");
    }

    [Test]
    public void TicketsAndAgentHardware_ExposeEnrichedFieldsInCatalog()
    {
        var catalog = _catalogProvider.GetAll();

        var tickets = catalog.Single(x => x.Key == "tickets");
        var requiredTicketFields = new[]
        {
            "clientId", "departmentId", "category", "assignedToUserId",
            "firstRespondedAt", "slaFirstResponseExpiresAt", "slaPausedSeconds",
            "rating", "ratedAt", "agingBucket"
        };
        foreach (var field in requiredTicketFields)
            Assert.That(tickets.Fields, Does.Contain(field), $"tickets deve expor '{field}'.");

        var hardware = catalog.Single(x => x.Key == "agentHardware");
        var requiredHardwareFields = new[]
        {
            "isServer", "machineType", "isLaptop", "domain",
            "partOfDomain", "machineScore", "processorReleaseDate"
        };
        foreach (var field in requiredHardwareFields)
            Assert.That(hardware.Fields, Does.Contain(field), $"agentHardware deve expor '{field}'.");
    }

    [TestCase(0.0, "0-1d")]
    [TestCase(0.5, "0-1d")]
    [TestCase(1.0, "1-3d")]
    [TestCase(2.9, "1-3d")]
    [TestCase(3.0, "3-7d")]
    [TestCase(6.9, "3-7d")]
    [TestCase(7.0, "7-14d")]
    [TestCase(13.9, "7-14d")]
    [TestCase(14.0, "14-30d")]
    [TestCase(29.9, "14-30d")]
    [TestCase(30.0, "30d+")]
    [TestCase(120.0, "30d+")]
    [TestCase(-1.0, "0-1d")]
    public void ComputeAgingBucket_MapsDaysToExpectedBucket(double ageDays, string expectedBucket)
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var created = now.AddDays(-ageDays);

        var bucket = ReportDatasetQueryService.ComputeAgingBucket(created, closedAt: null, nowUtc: now);
        Assert.That(bucket, Is.EqualTo(expectedBucket));
    }

    [Test]
    public void ComputeAgingBucket_ClosedTicket_UsesClosedAtInsteadOfNow()
    {
        var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var closed = created.AddDays(2);
        var now = created.AddDays(60);

        var bucket = ReportDatasetQueryService.ComputeAgingBucket(created, closed, now);
        Assert.That(bucket, Is.EqualTo("1-3d"));
    }

    [Test]
    public void GetEffectiveFrtExpiry_HoldStartedAfterFirstResponse_DoesNotEraseBreach()
    {
        var created = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        var frtDue = created.AddMinutes(30);
        var firstResponded = created.AddMinutes(45); // Violou FRT em 15 minutos.
        var holdStartedAfter = created.AddHours(2);  // Hold aberto bem depois da primeira resposta.

        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            CreatedAt = created,
            SlaFirstResponseExpiresAt = frtDue,
            FirstRespondedAt = firstResponded,
            SlaPausedSeconds = 0,
            SlaHoldStartedAt = holdStartedAfter,
            ClosedAt = created.AddHours(5)
        };

        var effectiveFrt = SlaHold.GetEffectiveFrtExpiry(ticket);

        Assert.That(effectiveFrt, Is.EqualTo(frtDue));
        Assert.That(ticket.FirstRespondedAt!.Value > effectiveFrt!.Value, Is.True,
            "Hold iniciado após FirstRespondedAt não pode apagar a violação de FRT.");
    }

    [Test]
    public void GetEffectiveFrtExpiry_HoldStartedBeforeFirstResponse_CountsOnlyUntilFirstResponse()
    {
        var created = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        var frtDue = created.AddMinutes(30);
        var holdStarted = created.AddMinutes(10);
        var firstResponded = created.AddMinutes(50); // 40 min em hold até responder.

        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            CreatedAt = created,
            SlaFirstResponseExpiresAt = frtDue,
            FirstRespondedAt = firstResponded,
            SlaPausedSeconds = 0,
            SlaHoldStartedAt = holdStarted,
            ClosedAt = created.AddHours(5)
        };

        var effectiveFrt = SlaHold.GetEffectiveFrtExpiry(ticket);

        // Deve contar apenas 40 min (10:10 -> 10:50), NÃO 4h50m (10:10 -> 15:00).
        Assert.That(effectiveFrt, Is.EqualTo(frtDue.AddMinutes(40)));
    }

    [Test]
    public void GetFrtClockNow_PrefersFirstRespondedAtOverClosedAt()
    {
        var responded = new DateTime(2026, 5, 1, 11, 0, 0, DateTimeKind.Utc);
        var closed = new DateTime(2026, 5, 1, 18, 0, 0, DateTimeKind.Utc);

        Assert.That(SlaHold.GetFrtClockNow(responded, closed), Is.EqualTo(responded));
        Assert.That(SlaHold.GetFrtClockNow(null, closed), Is.EqualTo(closed));
    }

    [Test]
    public void WorklogsReport_AggregatesBeforeTake1000AndExposesTruncationMetadata()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src", "Discovery.Api")))
            directory = directory.Parent;

        Assert.That(directory, Is.Not.Null);
        var controllerPath = Path.Combine(directory!.FullName, "src", "Discovery.Api", "Controllers", "TicketsController.cs");
        var source = File.ReadAllText(controllerPath);

        var start = source.IndexOf("public async Task<IActionResult> GetWorklogsReport(", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThan(0));
        var end = source.IndexOf("ListSubtasks(", start, StringComparison.Ordinal);
        Assert.That(end, Is.GreaterThan(start));
        var rawMethodBody = source[start..end];
        var methodBody = string.Join(
            '\n',
            rawMethodBody
                .Split('\n')
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        var groupByIndex = methodBody.IndexOf(".GroupBy(", StringComparison.Ordinal);
        var takeIndex = methodBody.IndexOf(".Take(1000)", StringComparison.Ordinal);

        Assert.That(groupByIndex, Is.GreaterThan(0), "byClient deve ser agrupado em SQL.");
        Assert.That(takeIndex, Is.GreaterThan(groupByIndex), "byClient deve ser calculado ANTES de .Take(1000).");
        Assert.That(methodBody, Does.Contain("totalCount"));
        Assert.That(methodBody, Does.Contain("truncated"));
    }
}
