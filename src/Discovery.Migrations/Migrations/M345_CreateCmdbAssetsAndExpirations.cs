using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Onda 2: CMDB (Ativos não-gerenciados, QR Code configurável, vencimentos e vínculo com chamados).
/// </summary>
[Migration(20270217_345)]
public class M345_CreateCmdbAssetsAndExpirations : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS assets (
                id uuid PRIMARY KEY,
                client_id uuid NOT NULL REFERENCES clients(id) ON DELETE CASCADE,
                site_id uuid NULL REFERENCES sites(id) ON DELETE SET NULL,
                asset_tag varchar(64) NOT NULL,
                qr_token varchar(64) NOT NULL,
                name varchar(200) NOT NULL,
                category varchar(40) NOT NULL DEFAULT 'Other',
                status varchar(24) NOT NULL DEFAULT 'Active',
                manufacturer varchar(120) NULL,
                model varchar(120) NULL,
                serial_number varchar(120) NULL,
                assigned_to_name varchar(160) NULL,
                assigned_client_user_id uuid NULL,
                purchase_date date NULL,
                purchase_cost numeric(12,2) NULL,
                warranty_expires_at date NULL,
                expires_at date NULL,
                alert_days_json jsonb NOT NULL DEFAULT '[60,30,15,7]'::jsonb,
                auto_ticket_on_expiry boolean NOT NULL DEFAULT true,
                agent_id uuid NULL REFERENCES agents(id) ON DELETE SET NULL,
                network_device_id uuid NULL,
                notes text NULL,
                metadata_json jsonb NULL,
                deleted_at timestamptz NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_assets_client_tag
                ON assets (client_id, asset_tag)
                WHERE deleted_at IS NULL;

            CREATE UNIQUE INDEX IF NOT EXISTS ux_assets_qr_token
                ON assets (qr_token);

            CREATE UNIQUE INDEX IF NOT EXISTS ux_assets_agent_id
                ON assets (agent_id)
                WHERE agent_id IS NOT NULL AND deleted_at IS NULL;

            CREATE UNIQUE INDEX IF NOT EXISTS ux_assets_network_device_id
                ON assets (network_device_id)
                WHERE network_device_id IS NOT NULL AND deleted_at IS NULL;

            CREATE INDEX IF NOT EXISTS ix_assets_client_site_status
                ON assets (client_id, site_id, status)
                WHERE deleted_at IS NULL;

            CREATE INDEX IF NOT EXISTS ix_assets_expires_at
                ON assets (expires_at)
                WHERE expires_at IS NOT NULL AND deleted_at IS NULL;

            CREATE TABLE IF NOT EXISTS asset_expiration_alerts (
                id uuid PRIMARY KEY,
                asset_id uuid NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                alert_kind varchar(24) NOT NULL DEFAULT 'expiry',
                milestone_days integer NOT NULL,
                target_date date NOT NULL,
                ticket_id uuid NULL REFERENCES tickets(id) ON DELETE SET NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_asset_expiration_alerts_dedup
                ON asset_expiration_alerts (asset_id, alert_kind, milestone_days, target_date);

            CREATE TABLE IF NOT EXISTS asset_ticket_links (
                id uuid PRIMARY KEY,
                asset_id uuid NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                ticket_id uuid NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
                linked_by_user_id uuid NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_asset_ticket_links_pair
                ON asset_ticket_links (asset_id, ticket_id);

            ALTER TABLE server_configurations
                ADD COLUMN IF NOT EXISTS asset_qr_public_mode varchar(32) NOT NULL DEFAULT 'AuthenticatedOnly';

            ALTER TABLE client_configurations
                ADD COLUMN IF NOT EXISTS asset_qr_public_mode varchar(32) NULL;
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            ALTER TABLE client_configurations
                DROP COLUMN IF EXISTS asset_qr_public_mode;
            ALTER TABLE server_configurations
                DROP COLUMN IF EXISTS asset_qr_public_mode;
            DROP TABLE IF EXISTS asset_ticket_links;
            DROP TABLE IF EXISTS asset_expiration_alerts;
            DROP TABLE IF EXISTS assets;
            """);
    }
}
