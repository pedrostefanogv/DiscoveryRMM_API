using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Separa formalmente Relatórios de Consulta ('report') de Painéis para TV/Wallboard ('dashboard')
/// na tabela report_explorers, promovendo automaticamente os painéis já vinculados a TVs.
/// </summary>
[Migration(20270217_343)]
public class M343_AddReportExplorerKind : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            ALTER TABLE report_explorers
                ADD COLUMN IF NOT EXISTS kind varchar(16) NOT NULL DEFAULT 'report';

            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conname = 'ck_report_explorers_kind'
                ) THEN
                    ALTER TABLE report_explorers
                        ADD CONSTRAINT ck_report_explorers_kind
                        CHECK (kind IN ('report', 'dashboard'));
                END IF;
            END $$;

            -- Promove automaticamente para 'dashboard' qualquer Explorer já vinculado a alguma TV
            UPDATE report_explorers re
            SET kind = 'dashboard'
            WHERE EXISTS (
                SELECT 1 FROM display_devices dd
                WHERE dd.archived_at IS NULL
                  AND (
                      dd.primary_explorer_id = re.id
                      OR dd.playlist_json::text LIKE '%' || re.id::text || '%'
                  )
            );

            CREATE INDEX IF NOT EXISTS ix_report_explorers_kind_visibility_updated
                ON report_explorers (kind, visibility, updated_at DESC)
                WHERE is_archived = false;
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            DROP INDEX IF EXISTS ix_report_explorers_kind_visibility_updated;
            ALTER TABLE report_explorers
                DROP CONSTRAINT IF EXISTS ck_report_explorers_kind,
                DROP COLUMN IF EXISTS kind;
            """);
    }
}
