using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Reaplica as FKs de report_schedules e report_executions com as regras OnDelete corretas.
/// A M298 usou IfDatabase("Postgres") e, em bancos PostgreSQL ja migrados, as constraints
/// permaneceram com confdeltype = 'a' (NO ACTION), causando erro 500 (23503) ao excluir
/// agendamentos que ja possuem execucoes no historico.
/// </summary>
[Migration(20270217_339)]
public class M339_FixReportScheduleForeignKeysOnDelete : Migration
{
    public override void Up()
    {
        if (Schema.Table("report_executions").Exists() && Schema.Table("report_schedules").Exists())
        {
            Execute.Sql("""
                ALTER TABLE report_executions
                    DROP CONSTRAINT IF EXISTS fk_report_exec_schedule,
                    ADD CONSTRAINT fk_report_exec_schedule
                        FOREIGN KEY (schedule_id) REFERENCES report_schedules(id) ON DELETE SET NULL;
                """);
        }

        if (Schema.Table("report_schedules").Exists() && Schema.Table("report_templates").Exists())
        {
            Execute.Sql("""
                ALTER TABLE report_schedules
                    DROP CONSTRAINT IF EXISTS fk_report_schedule_template,
                    ADD CONSTRAINT fk_report_schedule_template
                        FOREIGN KEY (template_id) REFERENCES report_templates(id) ON DELETE CASCADE;
                """);
        }

        if (Schema.Table("report_schedules").Exists() && Schema.Table("clients").Exists())
        {
            Execute.Sql("""
                ALTER TABLE report_schedules
                    DROP CONSTRAINT IF EXISTS fk_report_schedule_client,
                    ADD CONSTRAINT fk_report_schedule_client
                        FOREIGN KEY (client_id) REFERENCES clients(id) ON DELETE SET NULL;
                """);
        }
    }

    public override void Down()
    {
        // Nao reverte para NO ACTION para evitar regressao de exclusao de agendamentos.
    }
}
