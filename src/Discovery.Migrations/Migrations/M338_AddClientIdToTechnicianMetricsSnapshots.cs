using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Adiciona client_id opcional em technician_metrics_snapshots para permitir
/// segregacao multi-tenant real das metricas de atendimento, mantendo
/// compatibilidade total com os snapshots globais (client_id IS NULL) usados
/// pela triagem por IA.
/// </summary>
[Migration(20270217_338)]
public class M338_AddClientIdToTechnicianMetricsSnapshots : Migration
{
    public override void Up()
    {
        if (!Schema.Table("technician_metrics_snapshots").Exists())
            return;

        if (!Schema.Table("technician_metrics_snapshots").Column("client_id").Exists())
        {
            Alter.Table("technician_metrics_snapshots")
                .AddColumn("client_id").AsGuid().Nullable();
        }

        // Substitui o indice unico apenas por user_id por dois indices unicos parciais:
        // - global (client_id IS NULL): 1 snapshot por user_id
        // - por cliente (client_id IS NOT NULL): 1 snapshot por (user_id, client_id)
        Execute.Sql("DROP INDEX IF EXISTS ux_technician_metrics_snapshots_user;");
        Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_technician_metrics_snapshots_user_global ON technician_metrics_snapshots (user_id) WHERE client_id IS NULL;");
        Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_technician_metrics_snapshots_user_client ON technician_metrics_snapshots (user_id, client_id) WHERE client_id IS NOT NULL;");
        Execute.Sql("CREATE INDEX IF NOT EXISTS ix_technician_metrics_snapshots_client_id ON technician_metrics_snapshots (client_id) WHERE client_id IS NOT NULL;");
    }

    public override void Down()
    {
        if (!Schema.Table("technician_metrics_snapshots").Exists())
            return;

        Execute.Sql("DROP INDEX IF EXISTS ix_technician_metrics_snapshots_client_id;");
        Execute.Sql("DROP INDEX IF EXISTS ux_technician_metrics_snapshots_user_client;");
        Execute.Sql("DROP INDEX IF EXISTS ux_technician_metrics_snapshots_user_global;");

        if (Schema.Table("technician_metrics_snapshots").Column("client_id").Exists())
        {
            Execute.Sql("DELETE FROM technician_metrics_snapshots WHERE client_id IS NOT NULL;");
            Delete.Column("client_id").FromTable("technician_metrics_snapshots");
        }

        Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_technician_metrics_snapshots_user ON technician_metrics_snapshots (user_id);");
    }
}
