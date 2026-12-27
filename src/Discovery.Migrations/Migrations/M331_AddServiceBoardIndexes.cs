using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Índices compostos voltados ao SQL pushdown do Service Board:
/// • tickets ativos filtrados por cliente/departamento/responsável e ordenados por SLA;
/// • estados de sensores ativos (Failing/Warning) não silenciados;
/// • patches pendentes presentes agrupados por agente com FirstSeenAt.
/// </summary>
[Migration(20270214_331)]
public class M331_AddServiceBoardIndexes : Migration
{
    public override void Up()
    {
        Execute.Sql(
            "CREATE INDEX IF NOT EXISTS ix_tickets_service_board " +
            "ON tickets (client_id, department_id, assigned_to_user_id, sla_expires_at) " +
            "WHERE closed_at IS NULL AND deleted_at IS NULL;");

        Execute.Sql(
            "CREATE INDEX IF NOT EXISTS ix_agent_sensor_states_service_board " +
            "ON agent_sensor_states (status, severity, muted_until, last_status_changed_at) " +
            "WHERE status IN (2, 3);");

        Execute.Sql(
            "CREATE INDEX IF NOT EXISTS ix_agent_windows_updates_service_board " +
            "ON agent_windows_updates (agent_id, first_seen_at) " +
            "WHERE is_present = true AND is_pending = true;");
    }

    public override void Down()
    {
        Execute.Sql("DROP INDEX IF EXISTS ix_tickets_service_board;");
        Execute.Sql("DROP INDEX IF EXISTS ix_agent_sensor_states_service_board;");
        Execute.Sql("DROP INDEX IF EXISTS ix_agent_windows_updates_service_board;");
    }
}
