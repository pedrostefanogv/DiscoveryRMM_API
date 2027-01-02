namespace Discovery.Core.Entities;

public static class WorklogRateTypes
{
    public const string Normal = "Normal";
    public const string AfterHours = "AfterHours";
    public const string Emergency = "Emergency";
}

public static class WorklogClosingStatus
{
    public const string Draft = "Draft";
    public const string Closed = "Closed";
    public const string Reopened = "Reopened";
}

public static class HourBankEntryTypes
{
    public const string CreditRollover = "CreditRollover";
    public const string DebitConsumption = "DebitConsumption";
    public const string Expiration = "Expiration";
    public const string ManualAdjustment = "ManualAdjustment";
}

public class ClientContract
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Currency { get; set; } = "BRL";
    public int BillingCycleDay { get; set; } = 1;
    public int IncludedMinutesPerMonth { get; set; }
    public decimal MonthlyRetainerAmount { get; set; }
    public decimal OverageHourlyRate { get; set; }
    public decimal AfterHoursMultiplier { get; set; } = 1.50m;
    public decimal EmergencyMultiplier { get; set; } = 2.00m;
    public bool SeparateEmergencyBilling { get; set; }
    public decimal? EmergencyHourlyRate { get; set; }
    public bool RolloverEnabled { get; set; }
    public int RolloverMaxMinutes { get; set; }
    public int RolloverExpiryMonths { get; set; } = 3;
    public bool IsActive { get; set; } = true;
    public DateOnly StartsAt { get; set; } = DateOnly.FromDateTime(DateTime.UtcNow);
    public DateOnly? EndsAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class ClientHourPack
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid? ContractId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int PurchasedMinutes { get; set; }
    public int RemainingMinutes { get; set; }
    public decimal UnitPriceAmount { get; set; }
    public DateOnly PurchasedAt { get; set; } = DateOnly.FromDateTime(DateTime.UtcNow);
    public DateOnly? ExpiresAt { get; set; }
    public string? Notes { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class ClientHourBankLedger
{
    public Guid Id { get; set; }
    public Guid ContractId { get; set; }
    public Guid? ClosingId { get; set; }
    public string EntryType { get; set; } = HourBankEntryTypes.CreditRollover;
    public int MinutesDelta { get; set; }
    public int RemainingMinutes { get; set; }
    public DateOnly? ExpiresAt { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class WorklogClosing
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid ContractId { get; set; }
    public int PeriodYear { get; set; }
    public int PeriodMonth { get; set; }
    public DateTime PeriodStartUtc { get; set; }
    public DateTime PeriodEndUtc { get; set; }
    public string Status { get; set; } = WorklogClosingStatus.Draft;
    public int TotalWorkedMinutes { get; set; }
    public int BillableMinutes { get; set; }
    public int NonBillableMinutes { get; set; }
    public int WeightedBillableMinutes { get; set; }
    public int BankConsumedMinutes { get; set; }
    public int IncludedConsumedMinutes { get; set; }
    public int PackConsumedMinutes { get; set; }
    public int OverageMinutes { get; set; }
    public int RolloverCreditedMinutes { get; set; }
    public decimal RetainerAmount { get; set; }
    public decimal OverageAmount { get; set; }
    public decimal TotalInvoiceAmount { get; set; }
    public string Currency { get; set; } = "BRL";
    public string? SnapshotJson { get; set; }
    public string? SnapshotSha256 { get; set; }
    public string? ReopenReason { get; set; }
    public DateTime? LockedAt { get; set; }
    public Guid? LockedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class WorklogClosingItem
{
    public Guid Id { get; set; }
    public Guid ClosingId { get; set; }
    public Guid WorklogId { get; set; }
    public Guid TicketId { get; set; }
    public string? TicketNumber { get; set; }
    public string TicketTitle { get; set; } = string.Empty;
    public string TechnicianName { get; set; } = string.Empty;
    public DateTime WorkDate { get; set; }
    public int Minutes { get; set; }
    public string RateType { get; set; } = WorklogRateTypes.Normal;
    public decimal Multiplier { get; set; } = 1.00m;
    public int WeightedMinutes { get; set; }
    public bool IsBillable { get; set; } = true;
    public string? Description { get; set; }
}
