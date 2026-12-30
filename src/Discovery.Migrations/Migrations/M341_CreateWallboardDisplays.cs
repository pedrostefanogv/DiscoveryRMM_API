using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Cria tabelas display_devices e display_pairing_codes (Painéis / Wallboards em TVs
/// com pareamento via QR Code e validade máxima de 30 dias) e registra a permissão
/// RBAC separada 'Displays' (View, Create, Edit, Delete).
/// SQL PostgreSQL direto (sem IfDatabase("Postgres")).
/// </summary>
[Migration(20270217_341)]
public class M341_CreateWallboardDisplays : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS display_devices (
                id uuid PRIMARY KEY,
                name varchar(150) NOT NULL,
                location_label varchar(150) NULL,
                token_hash varchar(64) NOT NULL,
                token_prefix varchar(16) NOT NULL,
                status varchar(16) NOT NULL DEFAULT 'active',
                authorized_by_user_id uuid NOT NULL,
                authorized_scope_json jsonb NOT NULL DEFAULT '{}'::jsonb,
                client_id uuid NULL,
                site_id uuid NULL,
                primary_explorer_id uuid NULL,
                playlist_json jsonb NOT NULL DEFAULT '[]'::jsonb,
                refresh_interval_seconds int NOT NULL DEFAULT 60,
                theme varchar(24) NOT NULL DEFAULT 'dark_noc',
                mask_sensitive_fields boolean NOT NULL DEFAULT true,
                config_version int NOT NULL DEFAULT 1,
                expires_at timestamptz NOT NULL,
                last_seen_at timestamptz NULL,
                last_ip varchar(64) NULL,
                user_agent varchar(300) NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now(),
                revoked_at timestamptz NULL,
                revoked_by_user_id uuid NULL,
                CONSTRAINT ck_display_devices_status CHECK (status IN ('active', 'revoked', 'expired')),
                CONSTRAINT ck_display_devices_refresh CHECK (refresh_interval_seconds BETWEEN 30 AND 3600),
                CONSTRAINT ck_display_devices_theme CHECK (theme IN ('dark_noc', 'light')),
                CONSTRAINT fk_display_devices_primary_explorer
                    FOREIGN KEY (primary_explorer_id) REFERENCES report_explorers(id) ON DELETE SET NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_display_devices_token_hash
                ON display_devices (token_hash);

            CREATE INDEX IF NOT EXISTS ix_display_devices_status_expires
                ON display_devices (status, expires_at);

            CREATE INDEX IF NOT EXISTS ix_display_devices_authorized_by
                ON display_devices (authorized_by_user_id);

            CREATE INDEX IF NOT EXISTS ix_display_devices_client_id
                ON display_devices (client_id)
                WHERE client_id IS NOT NULL;
            """);

        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS display_pairing_codes (
                id uuid PRIMARY KEY,
                user_code varchar(16) NOT NULL,
                device_secret_hash varchar(64) NOT NULL,
                status varchar(16) NOT NULL DEFAULT 'pending',
                failed_attempts int NOT NULL DEFAULT 0,
                display_device_id uuid NULL,
                approved_by_user_id uuid NULL,
                approved_at timestamptz NULL,
                client_ip varchar(64) NULL,
                user_agent varchar(300) NULL,
                expires_at timestamptz NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                CONSTRAINT ck_display_pairing_codes_status
                    CHECK (status IN ('pending', 'approved', 'consumed', 'expired', 'cancelled')),
                CONSTRAINT fk_display_pairing_codes_display
                    FOREIGN KEY (display_device_id) REFERENCES display_devices(id) ON DELETE SET NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_display_pairing_codes_pending_code
                ON display_pairing_codes (user_code)
                WHERE status = 'pending';

            CREATE INDEX IF NOT EXISTS ix_display_pairing_codes_expires
                ON display_pairing_codes (expires_at);
            """);

        // Seed da permissão RBAC separada 'Displays' (View, Create, Edit, Delete)
        Execute.Sql("""
            INSERT INTO permissions (id, resource_type, action_type, description)
            VALUES
                (gen_random_uuid(), 'Displays', 'View', 'Displays:View'),
                (gen_random_uuid(), 'Displays', 'Create', 'Displays:Create'),
                (gen_random_uuid(), 'Displays', 'Edit', 'Displays:Edit'),
                (gen_random_uuid(), 'Displays', 'Delete', 'Displays:Delete')
            ON CONFLICT (resource_type, action_type) DO NOTHING;
            """);

        // Concede automaticamente ao papel Admin (ou papéis com Reports.Edit para transição suave)
        foreach (var action in new[] { "View", "Create", "Edit", "Delete" })
        {
            Execute.Sql($"""
                INSERT INTO role_permissions (role_id, permission_id)
                SELECT r.id, dstp.id
                FROM roles r
                CROSS JOIN permissions dstp
                WHERE lower(r.name) = 'admin'
                  AND dstp.resource_type = 'Displays'
                  AND dstp.action_type = '{action}'
                  AND NOT EXISTS (
                      SELECT 1 FROM role_permissions erp
                      WHERE erp.role_id = r.id
                        AND erp.permission_id = dstp.id);
                """);
        }
    }

    public override void Down()
    {
        Execute.Sql("""
            DELETE FROM role_permissions rp
            USING permissions p
            WHERE rp.permission_id = p.id
              AND p.resource_type = 'Displays';
            DELETE FROM permissions p
            WHERE p.resource_type = 'Displays'
              AND NOT EXISTS (SELECT 1 FROM role_permissions rp WHERE rp.permission_id = p.id);
            """);
        Execute.Sql("DROP TABLE IF EXISTS display_pairing_codes;");
        Execute.Sql("DROP TABLE IF EXISTS display_devices;");
    }
}
