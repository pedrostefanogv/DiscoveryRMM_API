using System.Security.Claims;
using Discovery.Api.Filters;
using Discovery.Core.Entities;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

/// <summary>
/// Mini-PSA Completo (Onda 2): contratos, pacotes avulsos pré-pagos, banco de horas (rollover),
/// preview/revisão de competência, fechamento imutável (SHA-256) e exportação CSV/PDF.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/billing")]
[RequirePermission(ResourceType.Billing, ActionType.View, ScopeSource.AccessList)]
public sealed class BillingController(
    DiscoveryDbContext db,
    IScopeContext scopeContext,
    BillingCalculationService calcService,
    BillingExportService exportService) : ControllerBase
{
    public sealed record UpsertContractRequest(
        Guid ClientId,
        string Name,
        string Currency = "BRL",
        int BillingCycleDay = 1,
        int IncludedMinutesPerMonth = 0,
        decimal MonthlyRetainerAmount = 0,
        decimal OverageHourlyRate = 0,
        decimal AfterHoursMultiplier = 1.50m,
        decimal EmergencyMultiplier = 2.00m,
        bool SeparateEmergencyBilling = false,
        decimal? EmergencyHourlyRate = null,
        bool RolloverEnabled = false,
        int RolloverMaxMinutes = 0,
        int RolloverExpiryMonths = 3,
        bool IsActive = true,
        DateOnly? StartsAt = null,
        DateOnly? EndsAt = null);

    public sealed record CreateHourPackRequest(
        Guid ClientId,
        Guid? ContractId,
        string Name,
        int PurchasedMinutes,
        decimal UnitPriceAmount = 0,
        DateOnly? PurchasedAt = null,
        DateOnly? ExpiresAt = null,
        string? Notes = null);

    public sealed record PreviewClosingRequest(
        Guid ContractId,
        int Year,
        int Month);

    public sealed record ReviewWorklogRequest(
        bool? IsBillable = null,
        string? RateType = null,
        int? Minutes = null,
        string? ReviewStatus = null);

    public sealed record ReopenClosingRequest(string Reason);

    // ── Contratos ──────────────────────────────────────────────────────────

    [HttpGet("contracts")]
    public async Task<IActionResult> ListContracts([FromQuery] Guid? clientId = null, CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.View);
        var query = db.ClientContracts.AsNoTracking();
        if (!access.HasGlobalAccess)
            query = query.Where(c => access.AllowedClientIds.Contains(c.ClientId));
        if (clientId.HasValue)
            query = query.Where(c => c.ClientId == clientId.Value);
        return Ok(await query.OrderByDescending(c => c.IsActive).ThenBy(c => c.Name).ToListAsync(ct));
    }

    [HttpPost("contracts")]
    [RequirePermission(ResourceType.Billing, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateContract([FromBody] UpsertContractRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { error = "Nome do contrato é obrigatório." });

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(request.ClientId))
            return Forbid();

        var now = DateTime.UtcNow;
        var contract = new ClientContract
        {
            Id = Guid.NewGuid(),
            ClientId = request.ClientId,
            Name = request.Name.Trim(),
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? "BRL" : request.Currency.Trim().ToUpperInvariant(),
            BillingCycleDay = Math.Clamp(request.BillingCycleDay, 1, 28),
            IncludedMinutesPerMonth = Math.Max(0, request.IncludedMinutesPerMonth),
            MonthlyRetainerAmount = Math.Max(0, request.MonthlyRetainerAmount),
            OverageHourlyRate = Math.Max(0, request.OverageHourlyRate),
            AfterHoursMultiplier = Math.Max(1.0m, request.AfterHoursMultiplier),
            EmergencyMultiplier = Math.Max(1.0m, request.EmergencyMultiplier),
            SeparateEmergencyBilling = request.SeparateEmergencyBilling,
            EmergencyHourlyRate = request.EmergencyHourlyRate,
            RolloverEnabled = request.RolloverEnabled,
            RolloverMaxMinutes = Math.Max(0, request.RolloverMaxMinutes),
            RolloverExpiryMonths = Math.Clamp(request.RolloverExpiryMonths, 1, 36),
            IsActive = request.IsActive,
            StartsAt = request.StartsAt ?? DateOnly.FromDateTime(now),
            EndsAt = request.EndsAt,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ClientContracts.Add(contract);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(ListContracts), new { id = contract.Id }, contract);
    }

    [HttpPut("contracts/{id:guid}")]
    [RequirePermission(ResourceType.Billing, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateContract(Guid id, [FromBody] UpsertContractRequest request, CancellationToken ct = default)
    {
        var contract = await db.ClientContracts.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (contract is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(contract.ClientId))
            return Forbid();

        contract.Name = string.IsNullOrWhiteSpace(request.Name) ? contract.Name : request.Name.Trim();
        contract.Currency = string.IsNullOrWhiteSpace(request.Currency) ? contract.Currency : request.Currency.Trim().ToUpperInvariant();
        contract.BillingCycleDay = Math.Clamp(request.BillingCycleDay, 1, 28);
        contract.IncludedMinutesPerMonth = Math.Max(0, request.IncludedMinutesPerMonth);
        contract.MonthlyRetainerAmount = Math.Max(0, request.MonthlyRetainerAmount);
        contract.OverageHourlyRate = Math.Max(0, request.OverageHourlyRate);
        contract.AfterHoursMultiplier = Math.Max(1.0m, request.AfterHoursMultiplier);
        contract.EmergencyMultiplier = Math.Max(1.0m, request.EmergencyMultiplier);
        contract.SeparateEmergencyBilling = request.SeparateEmergencyBilling;
        contract.EmergencyHourlyRate = request.EmergencyHourlyRate;
        contract.RolloverEnabled = request.RolloverEnabled;
        contract.RolloverMaxMinutes = Math.Max(0, request.RolloverMaxMinutes);
        contract.RolloverExpiryMonths = Math.Clamp(request.RolloverExpiryMonths, 1, 36);
        contract.IsActive = request.IsActive;
        contract.EndsAt = request.EndsAt;
        contract.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ok(contract);
    }

    // ── Pacotes de Horas & Banco de Horas ──────────────────────────────────

    [HttpGet("packs")]
    public async Task<IActionResult> ListPacks(
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? contractId = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.View);
        var query = db.ClientHourPacks.AsNoTracking();
        if (!access.HasGlobalAccess)
            query = query.Where(p => access.AllowedClientIds.Contains(p.ClientId));
        if (clientId.HasValue)
            query = query.Where(p => p.ClientId == clientId.Value);
        if (contractId.HasValue)
            query = query.Where(p => p.ContractId == null || p.ContractId == contractId.Value);
        return Ok(await query.OrderBy(p => p.ExpiresAt ?? DateOnly.MaxValue).ToListAsync(ct));
    }

    [HttpPost("packs")]
    [RequirePermission(ResourceType.Billing, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreatePack([FromBody] CreateHourPackRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { error = "Nome do pacote é obrigatório." });

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(request.ClientId))
            return Forbid();

        if (request.PurchasedMinutes <= 0)
            return BadRequest(new { error = "PurchasedMinutes deve ser maior que zero." });

        var pack = new ClientHourPack
        {
            Id = Guid.NewGuid(),
            ClientId = request.ClientId,
            ContractId = request.ContractId,
            Name = request.Name.Trim(),
            PurchasedMinutes = request.PurchasedMinutes,
            RemainingMinutes = request.PurchasedMinutes,
            UnitPriceAmount = Math.Max(0, request.UnitPriceAmount),
            PurchasedAt = request.PurchasedAt ?? DateOnly.FromDateTime(DateTime.UtcNow),
            ExpiresAt = request.ExpiresAt,
            Notes = request.Notes,
            CreatedBy = User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.Email),
            CreatedAt = DateTime.UtcNow
        };
        db.ClientHourPacks.Add(pack);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(ListPacks), new { id = pack.Id }, pack);
    }

    [HttpGet("contracts/{contractId:guid}/ledger")]
    public async Task<IActionResult> GetBankLedger(Guid contractId, CancellationToken ct = default)
    {
        var contract = await db.ClientContracts.AsNoTracking().FirstOrDefaultAsync(c => c.Id == contractId, ct);
        if (contract is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(contract.ClientId))
            return Forbid();

        var entries = await db.ClientHourBankLedgers.AsNoTracking()
            .Where(l => l.ContractId == contractId)
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync(ct);

        return Ok(new
        {
            contractId,
            availableMinutes = entries.Where(e => !e.ExpiresAt.HasValue || e.ExpiresAt >= DateOnly.FromDateTime(DateTime.UtcNow)).Sum(e => e.RemainingMinutes),
            entries
        });
    }

    // ── Revisão Inline de Worklogs ─────────────────────────────────────────

    [HttpPatch("worklogs/{worklogId:guid}/review")]
    [RequirePermission(ResourceType.Billing, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> ReviewWorklog(
        Guid worklogId,
        [FromBody] ReviewWorklogRequest request,
        CancellationToken ct = default)
    {
        var worklog = await db.TicketWorklogs
            .Include(w => w.Ticket)
            .FirstOrDefaultAsync(w => w.Id == worklogId, ct);
        if (worklog is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(worklog.Ticket.ClientId))
            return Forbid();

        if (worklog.WorklogClosingId.HasValue)
            return Conflict(new { error = "Worklog pertence a uma competência fechada e não pode ser alterado.", closingId = worklog.WorklogClosingId });

        if (request.IsBillable.HasValue)
            worklog.IsBillable = request.IsBillable.Value;

        if (!string.IsNullOrWhiteSpace(request.RateType))
        {
            var rt = request.RateType.Trim();
            if (rt is not (WorklogRateTypes.Normal or WorklogRateTypes.AfterHours or WorklogRateTypes.Emergency))
                return BadRequest(new { error = "RateType inválido. Use Normal, AfterHours ou Emergency." });
            worklog.RateType = rt;
        }

        if (request.Minutes.HasValue)
        {
            if (request.Minutes.Value is < 1 or > 14400)
                return BadRequest(new { error = "Minutos deve estar entre 1 e 14400." });
            worklog.Minutes = request.Minutes.Value;
        }

        if (!string.IsNullOrWhiteSpace(request.ReviewStatus))
            worklog.ReviewStatus = request.ReviewStatus.Trim();

        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid);
        worklog.ReviewedByUserId = uid == Guid.Empty ? null : uid;
        worklog.ReviewedAt = DateTime.UtcNow;
        worklog.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ok(new
        {
            worklog.Id,
            worklog.TicketId,
            worklog.Minutes,
            worklog.IsBillable,
            worklog.RateType,
            worklog.ReviewStatus,
            worklog.ReviewedAt
        });
    }

    // ── Fechamentos Mensais ────────────────────────────────────────────────

    [HttpGet("closings")]
    public async Task<IActionResult> ListClosings(
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? contractId = null,
        [FromQuery] int? year = null,
        [FromQuery] int? month = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.View);
        var query = db.WorklogClosings.AsNoTracking();
        if (!access.HasGlobalAccess)
            query = query.Where(w => access.AllowedClientIds.Contains(w.ClientId));
        if (clientId.HasValue)
            query = query.Where(w => w.ClientId == clientId.Value);
        if (contractId.HasValue)
            query = query.Where(w => w.ContractId == contractId.Value);
        if (year.HasValue)
            query = query.Where(w => w.PeriodYear == year.Value);
        if (month.HasValue)
            query = query.Where(w => w.PeriodMonth == month.Value);

        var closings = await query.OrderByDescending(w => w.PeriodYear).ThenByDescending(w => w.PeriodMonth).ToListAsync(ct);
        var ids = closings.Select(c => c.Id).ToList();
        var itemsByClosing = ids.Count == 0
            ? new Dictionary<Guid, List<WorklogClosingItem>>()
            : (await db.WorklogClosingItems.AsNoTracking()
                .Where(i => ids.Contains(i.ClosingId))
                .OrderBy(i => i.WorkDate)
                .ToListAsync(ct))
                .GroupBy(i => i.ClosingId)
                .ToDictionary(g => g.Key, g => g.ToList());

        return Ok(closings.Select(c => new
        {
            c.Id,
            c.ClientId,
            c.ContractId,
            c.PeriodYear,
            c.PeriodMonth,
            c.PeriodStartUtc,
            c.PeriodEndUtc,
            c.Status,
            c.TotalWorkedMinutes,
            c.BillableMinutes,
            c.NonBillableMinutes,
            c.WeightedBillableMinutes,
            c.BankConsumedMinutes,
            c.IncludedConsumedMinutes,
            c.PackConsumedMinutes,
            c.OverageMinutes,
            c.RolloverCreditedMinutes,
            c.RetainerAmount,
            c.OverageAmount,
            c.TotalInvoiceAmount,
            c.Currency,
            c.SnapshotSha256,
            c.ReopenReason,
            c.LockedAt,
            c.LockedByUserId,
            c.CreatedAt,
            c.UpdatedAt,
            items = itemsByClosing.GetValueOrDefault(c.Id, [])
        }));
    }

    [HttpPost("closings/preview")]
    public async Task<IActionResult> PreviewClosing([FromBody] PreviewClosingRequest request, CancellationToken ct = default)
    {
        if (request.Year is < 2000 or > 2100 || request.Month is < 1 or > 12)
            return BadRequest(new { error = "Ano/Mês inválido." });

        var contract = await db.ClientContracts.AsNoTracking().FirstOrDefaultAsync(c => c.Id == request.ContractId, ct);
        if (contract is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(contract.ClientId))
            return Forbid();

        var periodStart = new DateTime(request.Year, request.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var periodEnd = periodStart.AddMonths(1);
        var periodEndDate = DateOnly.FromDateTime(periodEnd.AddDays(-1));

        var worklogs = await db.TicketWorklogs
            .AsNoTracking()
            .Include(w => w.Ticket)
            .Where(w => w.Ticket.ClientId == contract.ClientId &&
                        w.WorklogClosingId == null &&
                        w.WorkDate >= periodStart &&
                        w.WorkDate < periodEnd)
            .ToListAsync(ct);

        var bankCredits = await db.ClientHourBankLedgers.AsNoTracking()
            .Where(l => l.ContractId == contract.Id && l.RemainingMinutes > 0)
            .ToListAsync(ct);

        var packs = await db.ClientHourPacks.AsNoTracking()
            .Where(p => p.ClientId == contract.ClientId &&
                        (p.ContractId == null || p.ContractId == contract.Id) &&
                        p.RemainingMinutes > 0)
            .ToListAsync(ct);

        var ticketMeta = BuildTicketMeta(worklogs);
        var techNames = await LoadTechnicianNamesAsync(worklogs, ct);
        var calc = calcService.Calculate(contract, periodEndDate, worklogs, bankCredits, packs, ticketMeta, techNames);

        return Ok(new
        {
            id = (Guid?)null,
            contractId = contract.Id,
            contract.ClientId,
            periodYear = request.Year,
            periodMonth = request.Month,
            periodStartUtc = periodStart,
            periodEndUtc = periodEnd,
            status = WorklogClosingStatus.Draft,
            currency = contract.Currency,
            calc.TotalWorkedMinutes,
            calc.BillableMinutes,
            calc.NonBillableMinutes,
            calc.WeightedBillableMinutes,
            calc.BankConsumedMinutes,
            calc.IncludedConsumedMinutes,
            calc.PackConsumedMinutes,
            calc.OverageMinutes,
            calc.RolloverCreditedMinutes,
            calc.RetainerAmount,
            calc.OverageAmount,
            calc.TotalInvoiceAmount,
            calc.SnapshotSha256,
            items = calc.Items
        });
    }

    [HttpPost("closings/lock")]
    [RequirePermission(ResourceType.Billing, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> LockClosing([FromBody] PreviewClosingRequest request, CancellationToken ct = default)
    {
        if (request.Year is < 2000 or > 2100 || request.Month is < 1 or > 12)
            return BadRequest(new { error = "Ano/Mês inválido." });

        var contract = await db.ClientContracts.FirstOrDefaultAsync(c => c.Id == request.ContractId, ct);
        if (contract is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(contract.ClientId))
            return Forbid();

        var existing = await db.WorklogClosings.FirstOrDefaultAsync(w =>
            w.ContractId == contract.Id &&
            w.PeriodYear == request.Year &&
            w.PeriodMonth == request.Month, ct);

        if (existing is not null && existing.Status == WorklogClosingStatus.Closed)
            return Conflict(new { error = "Competência já está fechada e travada.", closingId = existing.Id });

        var periodStart = new DateTime(request.Year, request.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var periodEnd = periodStart.AddMonths(1);
        var periodEndDate = DateOnly.FromDateTime(periodEnd.AddDays(-1));

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var worklogs = await db.TicketWorklogs
            .Include(w => w.Ticket)
            .Where(w => w.Ticket.ClientId == contract.ClientId &&
                        w.WorklogClosingId == null &&
                        w.WorkDate >= periodStart &&
                        w.WorkDate < periodEnd)
            .ToListAsync(ct);

        var bankCredits = await db.ClientHourBankLedgers
            .Where(l => l.ContractId == contract.Id && l.RemainingMinutes > 0)
            .ToListAsync(ct);

        var packs = await db.ClientHourPacks
            .Where(p => p.ClientId == contract.ClientId &&
                        (p.ContractId == null || p.ContractId == contract.Id) &&
                        p.RemainingMinutes > 0)
            .ToListAsync(ct);

        var ticketMeta = BuildTicketMeta(worklogs);
        var techNames = await LoadTechnicianNamesAsync(worklogs, ct);
        var calc = calcService.Calculate(contract, periodEndDate, worklogs, bankCredits, packs, ticketMeta, techNames);

        var now = DateTime.UtcNow;
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid);

        WorklogClosing closing;
        if (existing is null)
        {
            closing = new WorklogClosing
            {
                Id = Guid.NewGuid(),
                ClientId = contract.ClientId,
                ContractId = contract.Id,
                PeriodYear = request.Year,
                PeriodMonth = request.Month,
                PeriodStartUtc = periodStart,
                PeriodEndUtc = periodEnd,
                CreatedAt = now
            };
            db.WorklogClosings.Add(closing);
        }
        else
        {
            closing = existing;
            var oldItems = await db.WorklogClosingItems.Where(i => i.ClosingId == closing.Id).ToListAsync(ct);
            db.WorklogClosingItems.RemoveRange(oldItems);
        }

        closing.Status = WorklogClosingStatus.Closed;
        closing.TotalWorkedMinutes = calc.TotalWorkedMinutes;
        closing.BillableMinutes = calc.BillableMinutes;
        closing.NonBillableMinutes = calc.NonBillableMinutes;
        closing.WeightedBillableMinutes = calc.WeightedBillableMinutes;
        closing.BankConsumedMinutes = calc.BankConsumedMinutes;
        closing.IncludedConsumedMinutes = calc.IncludedConsumedMinutes;
        closing.PackConsumedMinutes = calc.PackConsumedMinutes;
        closing.OverageMinutes = calc.OverageMinutes;
        closing.RolloverCreditedMinutes = calc.RolloverCreditedMinutes;
        closing.RetainerAmount = calc.RetainerAmount;
        closing.OverageAmount = calc.OverageAmount;
        closing.TotalInvoiceAmount = calc.TotalInvoiceAmount;
        closing.Currency = contract.Currency;
        closing.SnapshotJson = calc.SnapshotJson;
        closing.SnapshotSha256 = calc.SnapshotSha256;
        closing.LockedAt = now;
        closing.LockedByUserId = uid == Guid.Empty ? null : uid;
        closing.UpdatedAt = now;

        foreach (var item in calc.Items)
        {
            item.ClosingId = closing.Id;
            db.WorklogClosingItems.Add(item);
        }

        foreach (var w in worklogs)
        {
            w.WorklogClosingId = closing.Id;
            w.ReviewStatus = "Approved";
            w.ReviewedByUserId = uid == Guid.Empty ? null : uid;
            w.ReviewedAt = now;
        }

        foreach (var bc in calc.BankConsumptions)
        {
            var entry = bankCredits.First(c => c.Id == bc.LedgerId);
            entry.RemainingMinutes = Math.Max(0, entry.RemainingMinutes - bc.MinutesConsumed);
            db.ClientHourBankLedgers.Add(new ClientHourBankLedger
            {
                Id = Guid.NewGuid(),
                ContractId = contract.Id,
                ClosingId = closing.Id,
                EntryType = HourBankEntryTypes.DebitConsumption,
                MinutesDelta = -bc.MinutesConsumed,
                RemainingMinutes = 0,
                Reason = $"Consumo competência {request.Year:D4}-{request.Month:D2}",
                CreatedAt = now
            });
        }

        if (calc.RolloverCreditedMinutes > 0)
        {
            db.ClientHourBankLedgers.Add(new ClientHourBankLedger
            {
                Id = Guid.NewGuid(),
                ContractId = contract.Id,
                ClosingId = closing.Id,
                EntryType = HourBankEntryTypes.CreditRollover,
                MinutesDelta = calc.RolloverCreditedMinutes,
                RemainingMinutes = calc.RolloverCreditedMinutes,
                ExpiresAt = periodEndDate.AddMonths(Math.Max(1, contract.RolloverExpiryMonths)),
                Reason = $"Rollover competência {request.Year:D4}-{request.Month:D2}",
                CreatedAt = now
            });
        }

        foreach (var pc in calc.PackConsumptions)
        {
            var pack = packs.First(p => p.Id == pc.PackId);
            pack.RemainingMinutes = Math.Max(0, pack.RemainingMinutes - pc.MinutesConsumed);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(closing);
    }

    [HttpPost("closings/{id:guid}/reopen")]
    [RequirePermission(ResourceType.Billing, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> ReopenClosing(Guid id, [FromBody] ReopenClosingRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            return BadRequest(new { error = "Justificativa obrigatória para reabrir competência." });

        var closing = await db.WorklogClosings.FirstOrDefaultAsync(w => w.Id == id, ct);
        if (closing is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.Delete);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(closing.ClientId))
            return Forbid();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        closing.Status = WorklogClosingStatus.Reopened;
        closing.ReopenReason = request.Reason.Trim();
        closing.UpdatedAt = DateTime.UtcNow;

        var lockedWorklogs = await db.TicketWorklogs.Where(w => w.WorklogClosingId == id).ToListAsync(ct);
        foreach (var w in lockedWorklogs)
            w.WorklogClosingId = null;

        // Reverte créditos de rollover e débitos gerados por este fechamento.
        var closingLedger = await db.ClientHourBankLedgers
            .Where(l => l.ClosingId == id)
            .ToListAsync(ct);
        if (closingLedger.Count > 0)
            db.ClientHourBankLedgers.RemoveRange(closingLedger);

        // Restaura RemainingMinutes em créditos do banco e pacotes consumidos registrados no snapshot.
        if (!string.IsNullOrWhiteSpace(closing.SnapshotJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(closing.SnapshotJson);
                if (doc.RootElement.TryGetProperty("bankConsumptions", out var bArr) && bArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var el in bArr.EnumerateArray())
                    {
                        if (el.TryGetProperty("LedgerId", out var lidEl) && el.TryGetProperty("MinutesConsumed", out var minEl) &&
                            lidEl.TryGetGuid(out var lid) && minEl.TryGetInt32(out var mins) && mins > 0)
                        {
                            var credit = await db.ClientHourBankLedgers.FirstOrDefaultAsync(l => l.Id == lid, ct);
                            if (credit is not null)
                                credit.RemainingMinutes += mins;
                        }
                    }
                }
                if (doc.RootElement.TryGetProperty("packConsumptions", out var pArr) && pArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var el in pArr.EnumerateArray())
                    {
                        if (el.TryGetProperty("PackId", out var pidEl) && el.TryGetProperty("MinutesConsumed", out var minEl) &&
                            pidEl.TryGetGuid(out var pid) && minEl.TryGetInt32(out var mins) && mins > 0)
                        {
                            var pack = await db.ClientHourPacks.FirstOrDefaultAsync(p => p.Id == pid, ct);
                            if (pack is not null)
                                pack.RemainingMinutes = Math.Min(pack.PurchasedMinutes, pack.RemainingMinutes + mins);
                        }
                    }
                }
            }
            catch
            {
                // Snapshot legado sem consumptions detalhados — segue apenas liberando worklogs.
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(closing);
    }

    [HttpGet("closings/{id:guid}/export")]
    public async Task<IActionResult> ExportClosing(
        Guid id,
        [FromQuery] string format = "csv",
        CancellationToken ct = default)
    {
        var closing = await db.WorklogClosings.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct);
        if (closing is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Billing, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(closing.ClientId))
            return Forbid();

        var items = await db.WorklogClosingItems.AsNoTracking()
            .Where(i => i.ClosingId == id)
            .OrderBy(i => i.WorkDate)
            .ToListAsync(ct);

        var clientName = await db.Clients.AsNoTracking()
            .Where(c => c.Id == closing.ClientId)
            .Select(c => c.Name)
            .FirstOrDefaultAsync(ct) ?? "Cliente";

        var filePrefix = $"fechamento-{closing.PeriodYear:D4}-{closing.PeriodMonth:D2}";
        if (string.Equals(format, "pdf", StringComparison.OrdinalIgnoreCase))
        {
            var pdf = exportService.ExportPdf(closing, items, clientName);
            return File(pdf, "application/pdf", $"{filePrefix}.pdf");
        }

        var csv = exportService.ExportCsv(closing, items, clientName);
        return File(csv, "text/csv; charset=utf-8", $"{filePrefix}.csv");
    }

    private static Dictionary<Guid, (string? Number, string Title)> BuildTicketMeta(IReadOnlyList<TicketWorklog> worklogs)
        => worklogs
            .GroupBy(w => w.TicketId)
            .ToDictionary(
                g => g.Key,
                g => ((string?)g.Key.ToString()[..8], g.First().Ticket?.Title ?? string.Empty));

    private async Task<Dictionary<Guid, string>> LoadTechnicianNamesAsync(IReadOnlyList<TicketWorklog> worklogs, CancellationToken ct)
    {
        var userIds = worklogs.Select(w => w.UserId).Distinct().ToList();
        if (userIds.Count == 0)
            return [];

        return await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(
                u => u.Id,
                u => !string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login,
                ct);
    }
}
