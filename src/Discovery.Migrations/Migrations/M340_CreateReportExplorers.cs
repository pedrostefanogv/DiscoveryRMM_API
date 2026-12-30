using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Cria a tabela report_explorers (modelos salvos de Consulta Interativa / BI)
/// e índices auxiliares de performance para logs e eventos de sensores.
/// SQL PostgreSQL direto (sem IfDatabase("Postgres")).
/// </summary>
[Migration(20270217_340)]
public class M340_CreateReportExplorers : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS report_explorers (
                id uuid PRIMARY KEY,
                owner_user_id uuid NOT NULL,
                visibility varchar(16) NOT NULL DEFAULT 'private',
                name varchar(200) NOT NULL,
                description varchar(2000) NULL,
                query_definition_json jsonb NOT NULL DEFAULT '{}'::jsonb,
                widgets_json jsonb NOT NULL DEFAULT '[]'::jsonb,
                linked_template_id uuid NULL,
                is_archived boolean NOT NULL DEFAULT false,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now(),
                updated_by_user_id uuid NULL,
                CONSTRAINT ck_report_explorers_visibility CHECK (visibility IN ('private', 'team')),
                CONSTRAINT fk_report_explorers_linked_template
                    FOREIGN KEY (linked_template_id) REFERENCES report_templates(id) ON DELETE SET NULL
            );

            CREATE INDEX IF NOT EXISTS ix_report_explorers_owner_updated
                ON report_explorers (owner_user_id, updated_at DESC)
                WHERE is_archived = false;

            CREATE INDEX IF NOT EXISTS ix_report_explorers_visibility_updated
                ON report_explorers (visibility, updated_at DESC)
                WHERE is_archived = false;

            CREATE INDEX IF NOT EXISTS ix_report_explorers_linked_template
                ON report_explorers (linked_template_id)
                WHERE linked_template_id IS NOT NULL;
            """);

        Execute.Sql("""
            CREATE INDEX IF NOT EXISTS ix_logs_client_created_desc
                ON logs (client_id, created_at DESC);
            """);

        Execute.Sql("""
            CREATE INDEX IF NOT EXISTS ix_agent_sensor_events_occurred_desc
                ON agent_sensor_events (occurred_at DESC);
            """);
    }

    public override void Down()
    {
        Execute.Sql("DROP INDEX IF EXISTS ix_agent_sensor_events_occurred_desc;");
        Execute.Sql("DROP INDEX IF EXISTS ix_logs_client_created_desc;");
        Execute.Sql("DROP TABLE IF EXISTS report_explorers;");
    }
}
