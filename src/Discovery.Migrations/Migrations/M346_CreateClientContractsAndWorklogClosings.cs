using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Onda 2: Mini-PSA Completo (contratos, pacotes de horas, banco de horas rollover,
/// fechamento mensal imutável com SHA-256 e travamento de ticket_worklogs).
/// </summary>
[Migration(20270217_346)]
public class M346_CreateClientContractsAndWorklogClosings : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS client_contracts (
                id uuid PRIMARY KEY,
                client_id uuid NOT NULL REFERENCES clients(id) ON DELETE CASCADE,
                name varchar(160) NOT NULL,
                currency varchar(8) NOT NULL DEFAULT 'BRL',
                billing_cycle_day integer NOT NULL DEFAULT 1,
                included_minutes_per_month integer NOT NULL DEFAULT 0,
                monthly_retainer_amount numeric(12,2) NOT NULL DEFAULT 0,
                overage_hourly_rate numeric(12,2) NOT NULL DEFAULT 0,
                after_hours_multiplier numeric(4,2) NOT NULL DEFAULT 1.50,
                emergency_multiplier numeric(4,2) NOT NULL DEFAULT 2.00,
                separate_emergency_billing boolean NOT NULL DEFAULT false,
                emergency_hourly_rate numeric(12,2) NULL,
                rollover_enabled boolean NOT NULL DEFAULT false,
                rollover_max_minutes integer NOT NULL DEFAULT 0,
                rollover_expiry_months integer NOT NULL DEFAULT 3,
                is_active boolean NOT NULL DEFAULT true,
                starts_at date NOT NULL DEFAULT CURRENT_DATE,
                ends_at date NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_client_contracts_client
                ON client_contracts (client_id, is_active);

            CREATE TABLE IF NOT EXISTS client_hour_packs (
                id uuid PRIMARY KEY,
                client_id uuid NOT NULL REFERENCES clients(id) ON DELETE CASCADE,
                contract_id uuid NULL REFERENCES client_contracts(id) ON DELETE SET NULL,
                name varchar(160) NOT NULL,
                purchased_minutes integer NOT NULL,
                remaining_minutes integer NOT NULL,
                unit_price_amount numeric(12,2) NOT NULL DEFAULT 0,
                purchased_at date NOT NULL DEFAULT CURRENT_DATE,
                expires_at date NULL,
                notes text NULL,
                created_by varchar(200) NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_client_hour_packs_client_expiry
                ON client_hour_packs (client_id, expires_at);

            CREATE TABLE IF NOT EXISTS worklog_closings (
                id uuid PRIMARY KEY,
                client_id uuid NOT NULL REFERENCES clients(id) ON DELETE CASCADE,
                contract_id uuid NOT NULL REFERENCES client_contracts(id) ON DELETE CASCADE,
                period_year integer NOT NULL,
                period_month integer NOT NULL,
                period_start_utc timestamptz NOT NULL,
                period_end_utc timestamptz NOT NULL,
                status varchar(24) NOT NULL DEFAULT 'Draft',
                total_worked_minutes integer NOT NULL DEFAULT 0,
                billable_minutes integer NOT NULL DEFAULT 0,
                non_billable_minutes integer NOT NULL DEFAULT 0,
                weighted_billable_minutes integer NOT NULL DEFAULT 0,
                bank_consumed_minutes integer NOT NULL DEFAULT 0,
                included_consumed_minutes integer NOT NULL DEFAULT 0,
                pack_consumed_minutes integer NOT NULL DEFAULT 0,
                overage_minutes integer NOT NULL DEFAULT 0,
                rollover_credited_minutes integer NOT NULL DEFAULT 0,
                retainer_amount numeric(12,2) NOT NULL DEFAULT 0,
                overage_amount numeric(12,2) NOT NULL DEFAULT 0,
                total_invoice_amount numeric(12,2) NOT NULL DEFAULT 0,
                currency varchar(8) NOT NULL DEFAULT 'BRL',
                snapshot_json jsonb NULL,
                snapshot_sha256 varchar(64) NULL,
                reopen_reason varchar(1000) NULL,
                locked_at timestamptz NULL,
                locked_by_user_id uuid NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_worklog_closings_contract_period
                ON worklog_closings (contract_id, period_year, period_month);

            CREATE TABLE IF NOT EXISTS client_hour_bank_ledger (
                id uuid PRIMARY KEY,
                contract_id uuid NOT NULL REFERENCES client_contracts(id) ON DELETE CASCADE,
                closing_id uuid NULL REFERENCES worklog_closings(id) ON DELETE SET NULL,
                entry_type varchar(32) NOT NULL,
                minutes_delta integer NOT NULL,
                remaining_minutes integer NOT NULL DEFAULT 0,
                expires_at date NULL,
                reason varchar(500) NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_client_hour_bank_ledger_contract
                ON client_hour_bank_ledger (contract_id, expires_at);

            CREATE TABLE IF NOT EXISTS worklog_closing_items (
                id uuid PRIMARY KEY,
                closing_id uuid NOT NULL REFERENCES worklog_closings(id) ON DELETE CASCADE,
                worklog_id uuid NOT NULL,
                ticket_id uuid NOT NULL,
                ticket_number varchar(64) NULL,
                ticket_title varchar(300) NOT NULL DEFAULT '',
                technician_name varchar(160) NOT NULL DEFAULT '',
                work_date timestamptz NOT NULL,
                minutes integer NOT NULL,
                rate_type varchar(24) NOT NULL DEFAULT 'Normal',
                multiplier numeric(4,2) NOT NULL DEFAULT 1.00,
                weighted_minutes integer NOT NULL,
                is_billable boolean NOT NULL DEFAULT true,
                description text NULL
            );

            CREATE INDEX IF NOT EXISTS ix_worklog_closing_items_closing
                ON worklog_closing_items (closing_id);

            ALTER TABLE ticket_worklogs
                ADD COLUMN IF NOT EXISTS rate_type varchar(24) NOT NULL DEFAULT 'Normal',
                ADD COLUMN IF NOT EXISTS worklog_closing_id uuid NULL REFERENCES worklog_closings(id) ON DELETE SET NULL,
                ADD COLUMN IF NOT EXISTS review_status varchar(24) NOT NULL DEFAULT 'Pending',
                ADD COLUMN IF NOT EXISTS reviewed_by_user_id uuid NULL,
                ADD COLUMN IF NOT EXISTS reviewed_at timestamptz NULL;

            CREATE INDEX IF NOT EXISTS ix_ticket_worklogs_closing_id
                ON ticket_worklogs (worklog_closing_id)
                WHERE worklog_closing_id IS NOT NULL;
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            DROP INDEX IF EXISTS ix_ticket_worklogs_closing_id;
            ALTER TABLE ticket_worklogs
                DROP COLUMN IF EXISTS reviewed_at,
                DROP COLUMN IF EXISTS reviewed_by_user_id,
                DROP COLUMN IF EXISTS review_status,
                DROP COLUMN IF EXISTS worklog_closing_id,
                DROP COLUMN IF EXISTS rate_type;
            DROP TABLE IF EXISTS worklog_closing_items;
            DROP TABLE IF EXISTS client_hour_bank_ledger;
            DROP TABLE IF EXISTS worklog_closings;
            DROP TABLE IF EXISTS client_hour_packs;
            DROP TABLE IF EXISTS client_contracts;
            """);
    }
}
