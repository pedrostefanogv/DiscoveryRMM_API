using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Política herdável de chamadas de voz/vídeo do suporte:
/// support_calls_enabled (servidor NOT NULL default false; cliente/site
/// nullable = herda) e support_calls_emergency_disabled (somente servidor,
/// NOT NULL default false; contenção global que vence overrides).
/// </summary>
[Migration(20270205_319)]
public class M319_AddSupportCallsPolicy : Migration
{
    public override void Up()
    {
        if (!Schema.Table("server_configurations").Column("support_calls_enabled").Exists())
            Alter.Table("server_configurations")
                .AddColumn("support_calls_enabled").AsBoolean().NotNullable().WithDefaultValue(false);

        if (!Schema.Table("server_configurations").Column("support_calls_emergency_disabled").Exists())
            Alter.Table("server_configurations")
                .AddColumn("support_calls_emergency_disabled").AsBoolean().NotNullable().WithDefaultValue(false);

        if (!Schema.Table("client_configurations").Column("support_calls_enabled").Exists())
            Alter.Table("client_configurations")
                .AddColumn("support_calls_enabled").AsBoolean().Nullable();

        if (!Schema.Table("site_configurations").Column("support_calls_enabled").Exists())
            Alter.Table("site_configurations")
                .AddColumn("support_calls_enabled").AsBoolean().Nullable();
    }

    public override void Down()
    {
        if (Schema.Table("site_configurations").Column("support_calls_enabled").Exists())
            Delete.Column("support_calls_enabled").FromTable("site_configurations");

        if (Schema.Table("client_configurations").Column("support_calls_enabled").Exists())
            Delete.Column("support_calls_enabled").FromTable("client_configurations");

        if (Schema.Table("server_configurations").Column("support_calls_emergency_disabled").Exists())
            Delete.Column("support_calls_emergency_disabled").FromTable("server_configurations");

        if (Schema.Table("server_configurations").Column("support_calls_enabled").Exists())
            Delete.Column("support_calls_enabled").FromTable("server_configurations");
    }
}
