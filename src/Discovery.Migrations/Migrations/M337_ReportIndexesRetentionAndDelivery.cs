using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Adiciona indices de performance para fila/retencao/recuperacao de relatorios,
/// colunas de Legal Hold em report_executions, configuracao de entrega/retencao
/// em report_schedules e tabela de auditoria report_deliveries.
/// </summary>
[Migration(20270217_337)]
public class M337_ReportIndexesRetentionAndDelivery : Migration
{
    public override void Up()
    {
        if (Schema.Table("report_executions").Exists())
        {
            if (!Schema.Table("report_executions").Column("legal_hold").Exists())
            {
                Alter.Table("report_executions")
                    .AddColumn("legal_hold").AsBoolean().NotNullable().WithDefaultValue(false)
                    .AddColumn("legal_hold_reason").AsString(500).Nullable()
                    .AddColumn("legal_hold_by").AsString(256).Nullable()
                    .AddColumn("legal_hold_at").AsCustom("timestamptz").Nullable();
            }

            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_report_executions_status_created ON report_executions (status, created_at);");
            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_report_executions_created_at ON report_executions (created_at);");
            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_report_executions_status_started ON report_executions (status, started_at) WHERE status = 1;");
            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_report_executions_schedule_id ON report_executions (schedule_id) WHERE schedule_id IS NOT NULL;");
        }

        if (Schema.Table("report_schedules").Exists())
        {
            if (!Schema.Table("report_schedules").Column("email_delivery_mode").Exists())
            {
                Alter.Table("report_schedules")
                    .AddColumn("email_delivery_mode").AsString(32).NotNullable().WithDefaultValue("default");
            }

            if (!Schema.Table("report_schedules").Column("retention_days_override").Exists())
            {
                Alter.Table("report_schedules")
                    .AddColumn("retention_days_override").AsInt32().Nullable();
            }

            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_report_schedules_due_active ON report_schedules (next_trigger_at) WHERE is_active = true;");
        }

        if (Schema.Table("report_templates").Exists())
        {
            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_report_templates_is_built_in ON report_templates (is_built_in) WHERE is_built_in = true;");
        }

        if (!Schema.Table("report_deliveries").Exists())
        {
            Create.Table("report_deliveries")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("execution_id").AsGuid().NotNullable()
                .WithColumn("schedule_id").AsGuid().Nullable()
                .WithColumn("channel").AsString(32).NotNullable()
                .WithColumn("recipient").AsString(512).NotNullable()
                .WithColumn("delivery_mode").AsString(32).NotNullable()
                .WithColumn("status").AsString(32).NotNullable()
                .WithColumn("file_share_link_id").AsGuid().Nullable()
                .WithColumn("error_message").AsString(2000).Nullable()
                .WithColumn("attempts").AsInt32().NotNullable().WithDefaultValue(1)
                .WithColumn("created_at").AsCustom("timestamptz").NotNullable()
                .WithColumn("sent_at").AsCustom("timestamptz").Nullable();

            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_report_deliveries_execution_id ON report_deliveries (execution_id);");
            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_report_deliveries_schedule_id ON report_deliveries (schedule_id) WHERE schedule_id IS NOT NULL;");
        }
    }

    public override void Down()
    {
        if (Schema.Table("report_deliveries").Exists())
            Delete.Table("report_deliveries");

        Execute.Sql("DROP INDEX IF EXISTS ix_report_templates_is_built_in;");
        Execute.Sql("DROP INDEX IF EXISTS ix_report_schedules_due_active;");
        Execute.Sql("DROP INDEX IF EXISTS ix_report_executions_schedule_id;");
        Execute.Sql("DROP INDEX IF EXISTS ix_report_executions_status_started;");
        Execute.Sql("DROP INDEX IF EXISTS ix_report_executions_created_at;");
        Execute.Sql("DROP INDEX IF EXISTS ix_report_executions_status_created;");

        if (Schema.Table("report_schedules").Exists())
        {
            if (Schema.Table("report_schedules").Column("retention_days_override").Exists())
                Delete.Column("retention_days_override").FromTable("report_schedules");
            if (Schema.Table("report_schedules").Column("email_delivery_mode").Exists())
                Delete.Column("email_delivery_mode").FromTable("report_schedules");
        }

        if (Schema.Table("report_executions").Exists() && Schema.Table("report_executions").Column("legal_hold").Exists())
        {
            Delete.Column("legal_hold_at").FromTable("report_executions");
            Delete.Column("legal_hold_by").FromTable("report_executions");
            Delete.Column("legal_hold_reason").FromTable("report_executions");
            Delete.Column("legal_hold").FromTable("report_executions");
        }
    }
}
