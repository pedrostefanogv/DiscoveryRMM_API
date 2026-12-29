using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Adiciona o campo runbook (instrução curta de triagem/ação N1) em
/// sensor_definitions para exibição em alertas, detalhes do sensor e tickets.
/// </summary>
[Migration(20270217_336)]
public class M336_AddSensorRunbook : Migration
{
    public override void Up()
    {
        if (Schema.Table("sensor_definitions").Exists()
            && !Schema.Table("sensor_definitions").Column("runbook").Exists())
        {
            Alter.Table("sensor_definitions")
                .AddColumn("runbook").AsString(4000).Nullable();
        }
    }

    public override void Down()
    {
        if (Schema.Table("sensor_definitions").Exists()
            && Schema.Table("sensor_definitions").Column("runbook").Exists())
        {
            Delete.Column("runbook").FromTable("sensor_definitions");
        }
    }
}
