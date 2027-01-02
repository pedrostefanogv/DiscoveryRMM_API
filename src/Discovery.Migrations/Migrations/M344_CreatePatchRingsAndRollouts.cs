using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Onda 1: Patch Management em Anéis (Windows + Winget).
/// Cria patch_rings, patch_ring_rollouts, patch_ring_rollout_audits, patch_package_pins,
/// adiciona patch_ring_id e patch_ring_manual_override em agents,
/// e insere os 4 anéis globais padrão (desabilitados até ativação).
/// </summary>
[Migration(20270217_344)]
public class M344_CreatePatchRingsAndRollouts : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS patch_rings (
                id uuid PRIMARY KEY,
                scope_type integer NOT NULL DEFAULT 0,
                client_id uuid NULL REFERENCES clients(id) ON DELETE CASCADE,
                site_id uuid NULL REFERENCES sites(id) ON DELETE CASCADE,
                name varchar(120) NOT NULL,
                ring_order integer NOT NULL DEFAULT 0,
                is_default boolean NOT NULL DEFAULT false,
                deferral_days integer NOT NULL DEFAULT 0,
                soak_hours integer NOT NULL DEFAULT 48,
                max_failure_rate_percent numeric(5,2) NOT NULL DEFAULT 5.00,
                post_reboot_offline_minutes integer NOT NULL DEFAULT 30,
                auto_pause_on_breach boolean NOT NULL DEFAULT true,
                require_manual_promotion boolean NOT NULL DEFAULT false,
                maintenance_window_override_json jsonb NULL,
                reboot_policy_override integer NULL,
                auto_assign_label_id uuid NULL REFERENCES agent_labels(id) ON DELETE SET NULL,
                is_active boolean NOT NULL DEFAULT false,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_patch_rings_scope
                ON patch_rings (scope_type, client_id, site_id, ring_order);

            CREATE INDEX IF NOT EXISTS ix_patch_rings_auto_label
                ON patch_rings (auto_assign_label_id)
                WHERE auto_assign_label_id IS NOT NULL;

            ALTER TABLE agents
                ADD COLUMN IF NOT EXISTS patch_ring_id uuid NULL REFERENCES patch_rings(id) ON DELETE SET NULL,
                ADD COLUMN IF NOT EXISTS patch_ring_manual_override boolean NOT NULL DEFAULT false;

            CREATE INDEX IF NOT EXISTS ix_agents_patch_ring_id
                ON agents (patch_ring_id)
                WHERE patch_ring_id IS NOT NULL;

            CREATE TABLE IF NOT EXISTS patch_ring_rollouts (
                id uuid PRIMARY KEY,
                scope_type integer NOT NULL DEFAULT 0,
                client_id uuid NULL REFERENCES clients(id) ON DELETE CASCADE,
                site_id uuid NULL REFERENCES sites(id) ON DELETE CASCADE,
                group_key varchar(120) NOT NULL,
                source varchar(20) NOT NULL DEFAULT 'os',
                current_ring_id uuid NULL REFERENCES patch_rings(id) ON DELETE SET NULL,
                status varchar(32) NOT NULL DEFAULT 'Pending',
                soak_started_at timestamptz NULL,
                soak_ends_at timestamptz NULL,
                eligible_agents integer NOT NULL DEFAULT 0,
                succeeded_agents integer NOT NULL DEFAULT 0,
                failed_agents integer NOT NULL DEFAULT 0,
                offline_post_reboot_agents integer NOT NULL DEFAULT 0,
                pause_reason varchar(1000) NULL,
                updated_by varchar(200) NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_patch_ring_rollouts_scope_group
                ON patch_ring_rollouts (
                    scope_type,
                    COALESCE(client_id, '00000000-0000-0000-0000-000000000000'::uuid),
                    COALESCE(site_id, '00000000-0000-0000-0000-000000000000'::uuid),
                    group_key
                );

            CREATE INDEX IF NOT EXISTS ix_patch_ring_rollouts_status
                ON patch_ring_rollouts (status, soak_ends_at);

            CREATE TABLE IF NOT EXISTS patch_ring_rollout_audits (
                id uuid PRIMARY KEY,
                rollout_id uuid NOT NULL REFERENCES patch_ring_rollouts(id) ON DELETE CASCADE,
                action varchar(48) NOT NULL,
                from_status varchar(32) NULL,
                to_status varchar(32) NULL,
                from_ring_id uuid NULL,
                to_ring_id uuid NULL,
                reason varchar(1000) NULL,
                actor_user_id uuid NULL,
                actor_name varchar(200) NULL,
                remote_ip varchar(64) NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_patch_ring_rollout_audits_rollout
                ON patch_ring_rollout_audits (rollout_id, created_at DESC);

            CREATE TABLE IF NOT EXISTS patch_package_pins (
                id uuid PRIMARY KEY,
                scope_type integer NOT NULL DEFAULT 0,
                client_id uuid NULL REFERENCES clients(id) ON DELETE CASCADE,
                site_id uuid NULL REFERENCES sites(id) ON DELETE CASCADE,
                agent_id uuid NULL REFERENCES agents(id) ON DELETE CASCADE,
                package_id varchar(200) NOT NULL,
                pinned_version varchar(80) NULL,
                reason varchar(500) NOT NULL DEFAULT '',
                created_by varchar(200) NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_patch_package_pins_package
                ON patch_package_pins (package_id, scope_type);

            -- Seed template padrão de 4 anéis globais (is_active = false até o operador ativar)
            INSERT INTO patch_rings (
                id, scope_type, client_id, site_id, name, ring_order, is_default,
                deferral_days, soak_hours, max_failure_rate_percent, post_reboot_offline_minutes,
                auto_pause_on_breach, require_manual_promotion, reboot_policy_override, is_active
            ) VALUES
                ('00000000-0000-0000-0001-000000000000', 0, NULL, NULL, 'R0 Piloto TI', 0, false, 0, 48, 5.00, 30, true, false, NULL, false),
                ('00000000-0000-0000-0001-000000000001', 0, NULL, NULL, 'R1 Canário',   1, false, 3, 72, 5.00, 30, true, false, NULL, false),
                ('00000000-0000-0000-0001-000000000002', 0, NULL, NULL, 'R2 Produção',  2, true,  7, 48, 5.00, 30, true, false, NULL, false),
                ('00000000-0000-0000-0001-000000000003', 0, NULL, NULL, 'R3 Servidores',3, false, 10, 48, 2.00, 15, true, true, 1, false)
            ON CONFLICT (id) DO NOTHING;
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            DROP TABLE IF EXISTS patch_package_pins;
            DROP TABLE IF EXISTS patch_ring_rollout_audits;
            DROP TABLE IF EXISTS patch_ring_rollouts;
            DROP INDEX IF EXISTS ix_agents_patch_ring_id;
            ALTER TABLE agents
                DROP COLUMN IF EXISTS patch_ring_manual_override,
                DROP COLUMN IF EXISTS patch_ring_id;
            DROP TABLE IF EXISTS patch_rings;
            """);
    }
}
