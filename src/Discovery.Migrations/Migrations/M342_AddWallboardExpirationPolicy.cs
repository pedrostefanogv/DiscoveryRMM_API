using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Adiciona política de expiração por tempo offline (offline_timeout),
/// motivo de revogação, histórico de re-pareamento/troca de IP e arquivamento
/// lógico em display_devices.
/// </summary>
[Migration(20270217_342)]
public class M342_AddWallboardExpirationPolicy : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            ALTER TABLE display_devices
                ADD COLUMN IF NOT EXISTS expiration_mode varchar(24) NOT NULL DEFAULT 'fixed_days',
                ADD COLUMN IF NOT EXISTS offline_revoke_minutes int NULL,
                ADD COLUMN IF NOT EXISTS revoke_reason varchar(32) NULL,
                ADD COLUMN IF NOT EXISTS last_paired_at timestamptz NULL,
                ADD COLUMN IF NOT EXISTS last_ip_changed_at timestamptz NULL,
                ADD COLUMN IF NOT EXISTS archived_at timestamptz NULL;

            UPDATE display_devices
            SET last_paired_at = created_at
            WHERE last_paired_at IS NULL;

            UPDATE display_devices
            SET revoke_reason = 'manual'
            WHERE status = 'revoked' AND revoke_reason IS NULL;

            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conname = 'ck_display_devices_expiration_mode'
                ) THEN
                    ALTER TABLE display_devices
                        ADD CONSTRAINT ck_display_devices_expiration_mode
                        CHECK (expiration_mode IN ('fixed_days', 'offline_timeout'));
                END IF;

                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conname = 'ck_display_devices_offline_revoke_minutes'
                ) THEN
                    ALTER TABLE display_devices
                        ADD CONSTRAINT ck_display_devices_offline_revoke_minutes
                        CHECK (offline_revoke_minutes IS NULL OR offline_revoke_minutes BETWEEN 5 AND 43200);
                END IF;
            END $$;

            CREATE INDEX IF NOT EXISTS ix_display_devices_active_not_archived
                ON display_devices (status, expires_at)
                WHERE archived_at IS NULL;
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            DROP INDEX IF EXISTS ix_display_devices_active_not_archived;
            ALTER TABLE display_devices
                DROP CONSTRAINT IF EXISTS ck_display_devices_offline_revoke_minutes,
                DROP CONSTRAINT IF EXISTS ck_display_devices_expiration_mode,
                DROP COLUMN IF EXISTS archived_at,
                DROP COLUMN IF EXISTS last_ip_changed_at,
                DROP COLUMN IF EXISTS last_paired_at,
                DROP COLUMN IF EXISTS revoke_reason,
                DROP COLUMN IF EXISTS offline_revoke_minutes,
                DROP COLUMN IF EXISTS expiration_mode;
            """);
    }
}
