using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Adiciona suporte a campos não-numéricos no estado atual do sensor
/// (agent_sensor_states.meta_json) e auditoria básica de atualização na definição
/// (sensor_definitions.updated_by).
/// </summary>
[Migration(20270216_335)]
public class M335_AddSensorMetaJsonAndAudit : Migration
{
    public override void Up()
    {
        if (Schema.Table("agent_sensor_states").Exists()
            && !Schema.Table("agent_sensor_states").Column("meta_json").Exists())
        {
            Alter.Table("agent_sensor_states")
                .AddColumn("meta_json").AsCustom("jsonb").Nullable();
        }

        if (Schema.Table("sensor_definitions").Exists()
            && !Schema.Table("sensor_definitions").Column("updated_by").Exists())
        {
            Alter.Table("sensor_definitions")
                .AddColumn("updated_by").AsString(256).Nullable();
        }
    }

    public override void Down()
    {
        if (Schema.Table("agent_sensor_states").Exists()
            && Schema.Table("agent_sensor_states").Column("meta_json").Exists())
        {
            Delete.Column("meta_json").FromTable("agent_sensor_states");
        }

        if (Schema.Table("sensor_definitions").Exists()
            && Schema.Table("sensor_definitions").Column("updated_by").Exists())
        {
            Delete.Column("updated_by").FromTable("sensor_definitions");
        }
    }
}
