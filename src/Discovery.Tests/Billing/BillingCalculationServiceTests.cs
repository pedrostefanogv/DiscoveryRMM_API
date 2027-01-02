using Discovery.Core.Entities;
using Discovery.Infrastructure.Services;
using NUnit.Framework;

namespace Discovery.Tests.Billing;

[TestFixture]
public class BillingCalculationServiceTests
{
    private readonly BillingCalculationService _svc = new();

    [Test]
    public void Calculate_FollowsDeterministicFifoOrder_BankThenIncludedThenPackThenOverage()
    {
        var contract = new ClientContract
        {
            Id = Guid.NewGuid(),
            ClientId = Guid.NewGuid(),
            Currency = "BRL",
            IncludedMinutesPerMonth = 120,
            MonthlyRetainerAmount = 1000m,
            OverageHourlyRate = 200m,
            AfterHoursMultiplier = 1.5m,
            EmergencyMultiplier = 2.0m,
            RolloverEnabled = true,
            RolloverMaxMinutes = 60
        };

        var periodEnd = new DateOnly(2027, 1, 31);
        var bankCredits = new List<ClientHourBankLedger>
        {
            new() { Id = Guid.NewGuid(), ContractId = contract.Id, RemainingMinutes = 60, ExpiresAt = new DateOnly(2027, 2, 15) },
            new() { Id = Guid.NewGuid(), ContractId = contract.Id, RemainingMinutes = 30, ExpiresAt = new DateOnly(2026, 12, 31) }
        };
        var packs = new List<ClientHourPack>
        {
            new() { Id = Guid.NewGuid(), ClientId = contract.ClientId, RemainingMinutes = 90, ExpiresAt = new DateOnly(2027, 3, 1) }
        };
        var worklogs = new List<TicketWorklog>
        {
            new() { Id = Guid.NewGuid(), TicketId = Guid.NewGuid(), Minutes = 180, IsBillable = true, RateType = WorklogRateTypes.Normal, WorkDate = new DateTime(2027, 1, 5, 10, 0, 0, DateTimeKind.Utc) },
            new() { Id = Guid.NewGuid(), TicketId = Guid.NewGuid(), Minutes = 60, IsBillable = true, RateType = WorklogRateTypes.AfterHours, WorkDate = new DateTime(2027, 1, 10, 20, 0, 0, DateTimeKind.Utc) },
            new() { Id = Guid.NewGuid(), TicketId = Guid.NewGuid(), Minutes = 60, IsBillable = false, RateType = WorklogRateTypes.Normal, WorkDate = new DateTime(2027, 1, 12, 10, 0, 0, DateTimeKind.Utc) },
            new() { Id = Guid.NewGuid(), TicketId = Guid.NewGuid(), Minutes = 60, IsBillable = true, RateType = WorklogRateTypes.Normal, WorkDate = new DateTime(2027, 1, 15, 10, 0, 0, DateTimeKind.Utc) }
        };

        var result = _svc.Calculate(contract, periodEnd, worklogs, bankCredits, packs);

        Assert.That(result.TotalWorkedMinutes, Is.EqualTo(360));
        Assert.That(result.BillableMinutes, Is.EqualTo(300));
        Assert.That(result.NonBillableMinutes, Is.EqualTo(60));
        Assert.That(result.WeightedBillableMinutes, Is.EqualTo(330));
        Assert.That(result.BankConsumedMinutes, Is.EqualTo(60));
        Assert.That(result.IncludedConsumedMinutes, Is.EqualTo(120));
        Assert.That(result.PackConsumedMinutes, Is.EqualTo(90));
        Assert.That(result.OverageMinutes, Is.EqualTo(60));
        Assert.That(result.OverageAmount, Is.EqualTo(200m));
        Assert.That(result.TotalInvoiceAmount, Is.EqualTo(1200m));
        Assert.That(result.RolloverCreditedMinutes, Is.EqualTo(0));
        Assert.That(result.SnapshotSha256, Has.Length.EqualTo(64));
    }

    [Test]
    public void Calculate_UnusedIncludedHours_CreditsRolloverUpToCap()
    {
        var contract = new ClientContract
        {
            Id = Guid.NewGuid(),
            ClientId = Guid.NewGuid(),
            IncludedMinutesPerMonth = 300,
            RolloverEnabled = true,
            RolloverMaxMinutes = 120
        };
        var worklogs = new List<TicketWorklog>
        {
            new() { Id = Guid.NewGuid(), TicketId = Guid.NewGuid(), Minutes = 60, IsBillable = true, WorkDate = DateTime.UtcNow }
        };

        var result = _svc.Calculate(contract, new DateOnly(2027, 1, 31), worklogs, [], []);

        Assert.That(result.IncludedConsumedMinutes, Is.EqualTo(60));
        Assert.That(result.RolloverCreditedMinutes, Is.EqualTo(120));
    }
}
