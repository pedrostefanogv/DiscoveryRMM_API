using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Canal monitorado configurável: chave do catálogo oficial escolhida para
/// governar limiares/mensagem. Null = sem override (usa isPrimary legado ou
/// o primário nativo). Migração aditiva e sem backfill: o legado é lido em
/// runtime pelo resolver (não reescrevemos ChannelsJson).
/// </summary>
[Migration(20270212_328)]
public class M328_AddMonitoredChannelToSensorDefinitions : Migration
{
    private const string Table = "sensor_definitions";
    private const string Column = "monitored_channel";

    public override void Up()
    {
        if (Schema.Table(Table).Exists() && !Schema.Table(Table).Column(Column).Exists())
        {
            Alter.Table(Table).AddColumn(Column).AsString(100).Nullable();
        }
    }

    public override void Down()
    {
        if (Schema.Table(Table).Exists() && Schema.Table(Table).Column(Column).Exists())
        {
            Delete.Column(Column).FromTable(Table);
        }
    }
}
