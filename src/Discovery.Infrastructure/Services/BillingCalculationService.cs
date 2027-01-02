using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.Entities;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Motor determinístico de cálculo financeiro Mini-PSA:
/// 1) Banco de horas (rollover FIFO por vencimento)
/// 2) Franquia mensal inclusa no contrato
/// 3) Pacotes avulsos pré-pagos (FIFO por vencimento)
/// 4) Horas excedentes (com suporte a tarifa separada de plantão/emergência).
/// </summary>
public sealed class BillingCalculationService
{
    public sealed record BankConsumption(Guid LedgerId, int MinutesConsumed);
    public sealed record PackConsumption(Guid PackId, int MinutesConsumed);

    public sealed record ClosingCalculationResult(
        int TotalWorkedMinutes,
        int BillableMinutes,
        int NonBillableMinutes,
        int WeightedBillableMinutes,
        int BankConsumedMinutes,
        int IncludedConsumedMinutes,
        int PackConsumedMinutes,
        int OverageMinutes,
        int RolloverCreditedMinutes,
        decimal RetainerAmount,
        decimal OverageAmount,
        decimal TotalInvoiceAmount,
        IReadOnlyList<BankConsumption> BankConsumptions,
        IReadOnlyList<PackConsumption> PackConsumptions,
        IReadOnlyList<WorklogClosingItem> Items,
        string SnapshotJson,
        string SnapshotSha256);

    public static decimal GetMultiplier(ClientContract contract, string? rateType) =>
        rateType switch
        {
            WorklogRateTypes.AfterHours => contract.AfterHoursMultiplier > 0 ? contract.AfterHoursMultiplier : 1.0m,
            WorklogRateTypes.Emergency => contract.SeparateEmergencyBilling
                ? 1.0m
                : (contract.EmergencyMultiplier > 0 ? contract.EmergencyMultiplier : 1.0m),
            _ => 1.0m
        };

    public ClosingCalculationResult Calculate(
        ClientContract contract,
        DateOnly periodEnd,
        IReadOnlyList<TicketWorklog> worklogs,
        IReadOnlyList<ClientHourBankLedger> validBankCredits,
        IReadOnlyList<ClientHourPack> activePacks,
        IReadOnlyDictionary<Guid, (string? Number, string Title)>? ticketMeta = null,
        IReadOnlyDictionary<Guid, string>? technicianNames = null)
    {
        var totalWorked = 0;
        var billable = 0;
        var nonBillable = 0;
        var weightedBillable = 0;
        var separateEmergencyMinutes = 0;

        var items = new List<WorklogClosingItem>(worklogs.Count);

        foreach (var w in worklogs.OrderBy(x => x.WorkDate).ThenBy(x => x.Id))
        {
            var minutes = Math.Max(0, w.Minutes);
            totalWorked += minutes;

            var rateType = string.IsNullOrWhiteSpace(w.RateType) ? WorklogRateTypes.Normal : w.RateType;
            var multiplier = GetMultiplier(contract, rateType);
            var weighted = (int)Math.Round(minutes * multiplier, MidpointRounding.AwayFromZero);

            if (w.IsBillable)
            {
                billable += minutes;
                if (contract.SeparateEmergencyBilling &&
                    string.Equals(rateType, WorklogRateTypes.Emergency, StringComparison.OrdinalIgnoreCase))
                {
                    separateEmergencyMinutes += minutes;
                }
                else
                {
                    weightedBillable += weighted;
                }
            }
            else
            {
                nonBillable += minutes;
            }

            var meta = ticketMeta is not null && ticketMeta.TryGetValue(w.TicketId, out var tm) ? tm : (null, string.Empty);
            var techName = technicianNames is not null && technicianNames.TryGetValue(w.UserId, out var tn) ? tn : string.Empty;

            items.Add(new WorklogClosingItem
            {
                Id = Guid.NewGuid(),
                WorklogId = w.Id,
                TicketId = w.TicketId,
                TicketNumber = meta.Item1,
                TicketTitle = meta.Item2,
                TechnicianName = techName,
                WorkDate = w.WorkDate,
                Minutes = minutes,
                RateType = rateType,
                Multiplier = multiplier,
                WeightedMinutes = w.IsBillable ? weighted : 0,
                IsBillable = w.IsBillable,
                Description = w.Description
            });
        }

        var remainingToCover = weightedBillable;

        // 1º: Banco de horas (rollover FIFO por expires_at ASC).
        var bankConsumptions = new List<BankConsumption>();
        var bankConsumed = 0;
        var eligibleCredits = validBankCredits
            .Where(c => c.RemainingMinutes > 0 && (!c.ExpiresAt.HasValue || c.ExpiresAt.Value >= periodEnd))
            .OrderBy(c => c.ExpiresAt ?? DateOnly.MaxValue)
            .ThenBy(c => c.CreatedAt)
            .ToList();

        foreach (var credit in eligibleCredits)
        {
            if (remainingToCover <= 0)
                break;
            var take = Math.Min(remainingToCover, credit.RemainingMinutes);
            if (take <= 0)
                continue;
            bankConsumed += take;
            remainingToCover -= take;
            bankConsumptions.Add(new BankConsumption(credit.Id, take));
        }

        // 2º: Franquia mensal inclusa.
        var includedCapacity = Math.Max(0, contract.IncludedMinutesPerMonth);
        var includedConsumed = Math.Min(remainingToCover, includedCapacity);
        remainingToCover -= includedConsumed;

        var unusedIncluded = includedCapacity - includedConsumed;
        var rolloverCredited = 0;
        if (contract.RolloverEnabled && unusedIncluded > 0)
        {
            var remainingBankBalance = eligibleCredits.Sum(c => c.RemainingMinutes) - bankConsumed;
            var maxTotalBank = contract.RolloverMaxMinutes > 0 ? contract.RolloverMaxMinutes : int.MaxValue;
            var availableHeadroom = Math.Max(0, maxTotalBank - remainingBankBalance);
            rolloverCredited = Math.Min(unusedIncluded, availableHeadroom);
        }

        // 3º: Pacotes avulsos pré-pagos (FIFO por expires_at ASC NULLS LAST).
        var packConsumptions = new List<PackConsumption>();
        var packConsumed = 0;
        var eligiblePacks = activePacks
            .Where(p => p.RemainingMinutes > 0 && (!p.ExpiresAt.HasValue || p.ExpiresAt.Value >= periodEnd))
            .OrderBy(p => p.ExpiresAt ?? DateOnly.MaxValue)
            .ThenBy(p => p.PurchasedAt)
            .ToList();

        foreach (var pack in eligiblePacks)
        {
            if (remainingToCover <= 0)
                break;
            var take = Math.Min(remainingToCover, pack.RemainingMinutes);
            if (take <= 0)
                continue;
            packConsumed += take;
            remainingToCover -= take;
            packConsumptions.Add(new PackConsumption(pack.Id, take));
        }

        // 4º: Horas excedentes (+ plantão separado se habilitado).
        var overageMinutes = Math.Max(0, remainingToCover);
        var normalOverageAmount = Math.Round((overageMinutes / 60m) * contract.OverageHourlyRate, 2, MidpointRounding.AwayFromZero);
        var emergencyRate = contract.EmergencyHourlyRate ?? (contract.OverageHourlyRate * contract.EmergencyMultiplier);
        var emergencyAmount = contract.SeparateEmergencyBilling
            ? Math.Round((separateEmergencyMinutes / 60m) * emergencyRate, 2, MidpointRounding.AwayFromZero)
            : 0m;

        var overageAmount = normalOverageAmount + emergencyAmount;
        var retainerAmount = Math.Round(contract.MonthlyRetainerAmount, 2, MidpointRounding.AwayFromZero);
        var totalInvoiceAmount = retainerAmount + overageAmount;

        var snapshotObj = new
        {
            contractId = contract.Id,
            currency = contract.Currency,
            periodEnd = periodEnd.ToString("yyyy-MM-dd"),
            totalWorkedMinutes = totalWorked,
            billableMinutes = billable,
            nonBillableMinutes = nonBillable,
            weightedBillableMinutes = weightedBillable,
            bankConsumedMinutes = bankConsumed,
            includedConsumedMinutes = includedConsumed,
            packConsumedMinutes = packConsumed,
            overageMinutes,
            separateEmergencyMinutes,
            rolloverCreditedMinutes = rolloverCredited,
            retainerAmount,
            overageAmount,
            totalInvoiceAmount,
            bankConsumptions = bankConsumptions.Select(b => new { b.LedgerId, b.MinutesConsumed }),
            packConsumptions = packConsumptions.Select(p => new { p.PackId, p.MinutesConsumed }),
            items = items.Select(i => new
            {
                i.WorklogId,
                i.TicketId,
                i.TicketNumber,
                i.WorkDate,
                i.Minutes,
                i.RateType,
                i.Multiplier,
                i.WeightedMinutes,
                i.IsBillable,
                i.Description
            })
        };

        var snapshotJson = JsonSerializer.Serialize(snapshotObj);
        var snapshotSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson))).ToLowerInvariant();

        return new ClosingCalculationResult(
            totalWorked,
            billable,
            nonBillable,
            weightedBillable,
            bankConsumed,
            includedConsumed,
            packConsumed,
            overageMinutes,
            rolloverCredited,
            retainerAmount,
            overageAmount,
            totalInvoiceAmount,
            bankConsumptions,
            packConsumptions,
            items,
            snapshotJson,
            snapshotSha256);
    }
}
