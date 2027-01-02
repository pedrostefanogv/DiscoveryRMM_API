using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

public partial class DiscoveryDbContext
{
    static partial void ConfigureAssetsAndBilling(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Asset>(entity =>
        {
            entity.ToTable("assets");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(a => a.ClientId).HasColumnName("client_id");
            entity.Property(a => a.SiteId).HasColumnName("site_id");
            entity.Property(a => a.AssetTag).HasColumnName("asset_tag").HasMaxLength(64).IsRequired();
            entity.Property(a => a.QrToken).HasColumnName("qr_token").HasMaxLength(64).IsRequired();
            entity.Property(a => a.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(a => a.Category).HasColumnName("category").HasMaxLength(40).IsRequired();
            entity.Property(a => a.Status).HasColumnName("status").HasMaxLength(24).IsRequired();
            entity.Property(a => a.Manufacturer).HasColumnName("manufacturer").HasMaxLength(120);
            entity.Property(a => a.Model).HasColumnName("model").HasMaxLength(120);
            entity.Property(a => a.SerialNumber).HasColumnName("serial_number").HasMaxLength(120);
            entity.Property(a => a.AssignedToName).HasColumnName("assigned_to_name").HasMaxLength(160);
            entity.Property(a => a.AssignedClientUserId).HasColumnName("assigned_client_user_id");
            entity.Property(a => a.PurchaseDate).HasColumnName("purchase_date");
            entity.Property(a => a.PurchaseCost).HasColumnName("purchase_cost").HasColumnType("numeric(12,2)");
            entity.Property(a => a.WarrantyExpiresAt).HasColumnName("warranty_expires_at");
            entity.Property(a => a.ExpiresAt).HasColumnName("expires_at");
            entity.Property(a => a.AlertDaysJson).HasColumnName("alert_days_json").HasColumnType("jsonb").IsRequired();
            entity.Property(a => a.AutoTicketOnExpiry).HasColumnName("auto_ticket_on_expiry");
            entity.Property(a => a.AgentId).HasColumnName("agent_id");
            entity.Property(a => a.NetworkDeviceId).HasColumnName("network_device_id");
            entity.Property(a => a.Notes).HasColumnName("notes");
            entity.Property(a => a.MetadataJson).HasColumnName("metadata_json").HasColumnType("jsonb");
            entity.Property(a => a.DeletedAt).HasColumnName("deleted_at").HasColumnType("timestamptz");
            entity.Property(a => a.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(a => a.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.HasIndex(a => a.QrToken).IsUnique().HasDatabaseName("ux_assets_qr_token");
        });

        modelBuilder.Entity<AssetExpirationAlert>(entity =>
        {
            entity.ToTable("asset_expiration_alerts");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.AssetId).HasColumnName("asset_id");
            entity.Property(e => e.AlertKind).HasColumnName("alert_kind").HasMaxLength(24).IsRequired();
            entity.Property(e => e.MilestoneDays).HasColumnName("milestone_days");
            entity.Property(e => e.TargetDate).HasColumnName("target_date");
            entity.Property(e => e.TicketId).HasColumnName("ticket_id");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.HasOne<Asset>().WithMany().HasForeignKey(e => e.AssetId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AssetTicketLink>(entity =>
        {
            entity.ToTable("asset_ticket_links");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.AssetId).HasColumnName("asset_id");
            entity.Property(e => e.TicketId).HasColumnName("ticket_id");
            entity.Property(e => e.LinkedByUserId).HasColumnName("linked_by_user_id");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.HasOne<Asset>().WithMany().HasForeignKey(e => e.AssetId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ClientContract>(entity =>
        {
            entity.ToTable("client_contracts");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(c => c.ClientId).HasColumnName("client_id");
            entity.Property(c => c.Name).HasColumnName("name").HasMaxLength(160).IsRequired();
            entity.Property(c => c.Currency).HasColumnName("currency").HasMaxLength(8).IsRequired();
            entity.Property(c => c.BillingCycleDay).HasColumnName("billing_cycle_day");
            entity.Property(c => c.IncludedMinutesPerMonth).HasColumnName("included_minutes_per_month");
            entity.Property(c => c.MonthlyRetainerAmount).HasColumnName("monthly_retainer_amount").HasColumnType("numeric(12,2)");
            entity.Property(c => c.OverageHourlyRate).HasColumnName("overage_hourly_rate").HasColumnType("numeric(12,2)");
            entity.Property(c => c.AfterHoursMultiplier).HasColumnName("after_hours_multiplier").HasColumnType("numeric(4,2)");
            entity.Property(c => c.EmergencyMultiplier).HasColumnName("emergency_multiplier").HasColumnType("numeric(4,2)");
            entity.Property(c => c.SeparateEmergencyBilling).HasColumnName("separate_emergency_billing");
            entity.Property(c => c.EmergencyHourlyRate).HasColumnName("emergency_hourly_rate").HasColumnType("numeric(12,2)");
            entity.Property(c => c.RolloverEnabled).HasColumnName("rollover_enabled");
            entity.Property(c => c.RolloverMaxMinutes).HasColumnName("rollover_max_minutes");
            entity.Property(c => c.RolloverExpiryMonths).HasColumnName("rollover_expiry_months");
            entity.Property(c => c.IsActive).HasColumnName("is_active");
            entity.Property(c => c.StartsAt).HasColumnName("starts_at");
            entity.Property(c => c.EndsAt).HasColumnName("ends_at");
            entity.Property(c => c.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(c => c.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<ClientHourPack>(entity =>
        {
            entity.ToTable("client_hour_packs");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(p => p.ClientId).HasColumnName("client_id");
            entity.Property(p => p.ContractId).HasColumnName("contract_id");
            entity.Property(p => p.Name).HasColumnName("name").HasMaxLength(160).IsRequired();
            entity.Property(p => p.PurchasedMinutes).HasColumnName("purchased_minutes");
            entity.Property(p => p.RemainingMinutes).HasColumnName("remaining_minutes");
            entity.Property(p => p.UnitPriceAmount).HasColumnName("unit_price_amount").HasColumnType("numeric(12,2)");
            entity.Property(p => p.PurchasedAt).HasColumnName("purchased_at");
            entity.Property(p => p.ExpiresAt).HasColumnName("expires_at");
            entity.Property(p => p.Notes).HasColumnName("notes");
            entity.Property(p => p.CreatedBy).HasColumnName("created_by").HasMaxLength(200);
            entity.Property(p => p.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<ClientHourBankLedger>(entity =>
        {
            entity.ToTable("client_hour_bank_ledger");
            entity.HasKey(l => l.Id);
            entity.Property(l => l.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(l => l.ContractId).HasColumnName("contract_id");
            entity.Property(l => l.ClosingId).HasColumnName("closing_id");
            entity.Property(l => l.EntryType).HasColumnName("entry_type").HasMaxLength(32).IsRequired();
            entity.Property(l => l.MinutesDelta).HasColumnName("minutes_delta");
            entity.Property(l => l.RemainingMinutes).HasColumnName("remaining_minutes");
            entity.Property(l => l.ExpiresAt).HasColumnName("expires_at");
            entity.Property(l => l.Reason).HasColumnName("reason").HasMaxLength(500);
            entity.Property(l => l.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<WorklogClosing>(entity =>
        {
            entity.ToTable("worklog_closings");
            entity.HasKey(w => w.Id);
            entity.Property(w => w.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(w => w.ClientId).HasColumnName("client_id");
            entity.Property(w => w.ContractId).HasColumnName("contract_id");
            entity.Property(w => w.PeriodYear).HasColumnName("period_year");
            entity.Property(w => w.PeriodMonth).HasColumnName("period_month");
            entity.Property(w => w.PeriodStartUtc).HasColumnName("period_start_utc").HasColumnType("timestamptz");
            entity.Property(w => w.PeriodEndUtc).HasColumnName("period_end_utc").HasColumnType("timestamptz");
            entity.Property(w => w.Status).HasColumnName("status").HasMaxLength(24).IsRequired();
            entity.Property(w => w.TotalWorkedMinutes).HasColumnName("total_worked_minutes");
            entity.Property(w => w.BillableMinutes).HasColumnName("billable_minutes");
            entity.Property(w => w.NonBillableMinutes).HasColumnName("non_billable_minutes");
            entity.Property(w => w.WeightedBillableMinutes).HasColumnName("weighted_billable_minutes");
            entity.Property(w => w.BankConsumedMinutes).HasColumnName("bank_consumed_minutes");
            entity.Property(w => w.IncludedConsumedMinutes).HasColumnName("included_consumed_minutes");
            entity.Property(w => w.PackConsumedMinutes).HasColumnName("pack_consumed_minutes");
            entity.Property(w => w.OverageMinutes).HasColumnName("overage_minutes");
            entity.Property(w => w.RolloverCreditedMinutes).HasColumnName("rollover_credited_minutes");
            entity.Property(w => w.RetainerAmount).HasColumnName("retainer_amount").HasColumnType("numeric(12,2)");
            entity.Property(w => w.OverageAmount).HasColumnName("overage_amount").HasColumnType("numeric(12,2)");
            entity.Property(w => w.TotalInvoiceAmount).HasColumnName("total_invoice_amount").HasColumnType("numeric(12,2)");
            entity.Property(w => w.Currency).HasColumnName("currency").HasMaxLength(8).IsRequired();
            entity.Property(w => w.SnapshotJson).HasColumnName("snapshot_json").HasColumnType("jsonb");
            entity.Property(w => w.SnapshotSha256).HasColumnName("snapshot_sha256").HasMaxLength(64);
            entity.Property(w => w.ReopenReason).HasColumnName("reopen_reason").HasMaxLength(1000);
            entity.Property(w => w.LockedAt).HasColumnName("locked_at").HasColumnType("timestamptz");
            entity.Property(w => w.LockedByUserId).HasColumnName("locked_by_user_id");
            entity.Property(w => w.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(w => w.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<WorklogClosingItem>(entity =>
        {
            entity.ToTable("worklog_closing_items");
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(i => i.ClosingId).HasColumnName("closing_id");
            entity.Property(i => i.WorklogId).HasColumnName("worklog_id");
            entity.Property(i => i.TicketId).HasColumnName("ticket_id");
            entity.Property(i => i.TicketNumber).HasColumnName("ticket_number").HasMaxLength(64);
            entity.Property(i => i.TicketTitle).HasColumnName("ticket_title").HasMaxLength(300).IsRequired();
            entity.Property(i => i.TechnicianName).HasColumnName("technician_name").HasMaxLength(160).IsRequired();
            entity.Property(i => i.WorkDate).HasColumnName("work_date").HasColumnType("timestamptz");
            entity.Property(i => i.Minutes).HasColumnName("minutes");
            entity.Property(i => i.RateType).HasColumnName("rate_type").HasMaxLength(24).IsRequired();
            entity.Property(i => i.Multiplier).HasColumnName("multiplier").HasColumnType("numeric(4,2)");
            entity.Property(i => i.WeightedMinutes).HasColumnName("weighted_minutes");
            entity.Property(i => i.IsBillable).HasColumnName("is_billable");
            entity.Property(i => i.Description).HasColumnName("description");
            entity.HasOne<WorklogClosing>().WithMany().HasForeignKey(i => i.ClosingId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
