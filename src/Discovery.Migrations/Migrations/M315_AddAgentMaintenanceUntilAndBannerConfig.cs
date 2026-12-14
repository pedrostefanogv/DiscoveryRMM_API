using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270204_315)]
public class M315_AddAgentMaintenanceUntilAndBannerConfig : Migration
{
    public override void Up()
    {
        if (Schema.Table("agents").Exists())
        {
            if (!Schema.Table("agents").Column("maintenance_until_utc").Exists())
            {
                Alter.Table("agents")
                    .AddColumn("maintenance_until_utc")
                    .AsDateTimeOffset()
                    .Nullable();
            }

            Execute.Sql("""
                CREATE INDEX IF NOT EXISTS ix_agents_maintenance_until_utc
                ON agents (maintenance_until_utc)
                WHERE maintenance_enabled = TRUE AND maintenance_until_utc IS NOT NULL;
                """);
        }

        if (Schema.Table("server_configurations").Exists())
        {
            if (!Schema.Table("server_configurations").Column("maintenance_banner_enabled").Exists())
            {
                Alter.Table("server_configurations")
                    .AddColumn("maintenance_banner_enabled")
                    .AsBoolean()
                    .NotNullable()
                    .WithDefaultValue(true);
            }

            if (!Schema.Table("server_configurations").Column("maintenance_banner_message").Exists())
            {
                Alter.Table("server_configurations")
                    .AddColumn("maintenance_banner_message")
                    .AsString(500)
                    .Nullable();
            }
        }

        if (Schema.Table("client_configurations").Exists())
        {
            if (!Schema.Table("client_configurations").Column("maintenance_banner_enabled").Exists())
            {
                Alter.Table("client_configurations")
                    .AddColumn("maintenance_banner_enabled")
                    .AsBoolean()
                    .Nullable();
            }

            if (!Schema.Table("client_configurations").Column("maintenance_banner_message").Exists())
            {
                Alter.Table("client_configurations")
                    .AddColumn("maintenance_banner_message")
                    .AsString(500)
                    .Nullable();
            }
        }

        if (Schema.Table("site_configurations").Exists())
        {
            if (!Schema.Table("site_configurations").Column("maintenance_banner_enabled").Exists())
            {
                Alter.Table("site_configurations")
                    .AddColumn("maintenance_banner_enabled")
                    .AsBoolean()
                    .Nullable();
            }

            if (!Schema.Table("site_configurations").Column("maintenance_banner_message").Exists())
            {
                Alter.Table("site_configurations")
                    .AddColumn("maintenance_banner_message")
                    .AsString(500)
                    .Nullable();
            }
        }
    }

    public override void Down()
    {
        if (Schema.Table("agents").Exists())
        {
            Execute.Sql("DROP INDEX IF EXISTS ix_agents_maintenance_until_utc;");
            if (Schema.Table("agents").Column("maintenance_until_utc").Exists())
                Delete.Column("maintenance_until_utc").FromTable("agents");
        }

        if (Schema.Table("server_configurations").Exists())
        {
            if (Schema.Table("server_configurations").Column("maintenance_banner_message").Exists())
                Delete.Column("maintenance_banner_message").FromTable("server_configurations");
            if (Schema.Table("server_configurations").Column("maintenance_banner_enabled").Exists())
                Delete.Column("maintenance_banner_enabled").FromTable("server_configurations");
        }

        if (Schema.Table("client_configurations").Exists())
        {
            if (Schema.Table("client_configurations").Column("maintenance_banner_message").Exists())
                Delete.Column("maintenance_banner_message").FromTable("client_configurations");
            if (Schema.Table("client_configurations").Column("maintenance_banner_enabled").Exists())
                Delete.Column("maintenance_banner_enabled").FromTable("client_configurations");
        }

        if (Schema.Table("site_configurations").Exists())
        {
            if (Schema.Table("site_configurations").Column("maintenance_banner_message").Exists())
                Delete.Column("maintenance_banner_message").FromTable("site_configurations");
            if (Schema.Table("site_configurations").Column("maintenance_banner_enabled").Exists())
                Delete.Column("maintenance_banner_enabled").FromTable("site_configurations");
        }
    }
}
