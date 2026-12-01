using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270131_311)]
public class M311_AddScriptParametersAndOutputLogging : Migration
{
    private const string TableName = "automation_script_definitions";

    public override void Up()
    {
        if (!Schema.Table(TableName).Column("parameters_json").Exists())
            Alter.Table(TableName).AddColumn("parameters_json").AsCustom("jsonb").Nullable();

        if (!Schema.Table(TableName).Column("log_output_to_agent").Exists())
            Alter.Table(TableName).AddColumn("log_output_to_agent").AsBoolean().NotNullable().WithDefaultValue(false);

        if (!Schema.Table(TableName).Column("write_output_to_note").Exists())
            Alter.Table(TableName).AddColumn("write_output_to_note").AsBoolean().NotNullable().WithDefaultValue(false);
    }

    public override void Down()
    {
        foreach (var col in new[] { "write_output_to_note", "log_output_to_agent", "parameters_json" })
        {
            if (Schema.Table(TableName).Column(col).Exists())
                Delete.Column(col).FromTable(TableName);
        }
    }
}
