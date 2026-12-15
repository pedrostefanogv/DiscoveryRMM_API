using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270204_317)]
public class M317_AddP2pPreloadCampaigns : Migration
{
    public override void Up()
    {
        if (!Schema.Table("p2p_preload_campaigns").Exists())
        {
            Create.Table("p2p_preload_campaigns")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("name").AsString(200).NotNullable()
                .WithColumn("package_id").AsString(255).NotNullable()
                .WithColumn("installation_type").AsString(32).NotNullable().WithDefaultValue("winget")
                .WithColumn("version").AsString(100).Nullable()
                .WithColumn("action_type").AsString(64).Nullable()
                .WithColumn("force_cache").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("pin_artifact").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("respect_maintenance_window").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("readiness_threshold_percent").AsInt32().NotNullable().WithDefaultValue(80)
                .WithColumn("scope_type").AsString(32).NotNullable().WithDefaultValue("global")
                .WithColumn("client_id").AsGuid().Nullable()
                .WithColumn("site_id").AsGuid().Nullable()
                .WithColumn("agent_ids_json").AsCustom("text").Nullable()
                .WithColumn("include_tags_json").AsCustom("text").Nullable()
                .WithColumn("exclude_tags_json").AsCustom("text").Nullable()
                .WithColumn("total_targeted").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("dispatched_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("queued_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("status").AsString(32).NotNullable().WithDefaultValue("active")
                .WithColumn("linked_task_id").AsGuid().Nullable()
                .WithColumn("created_by").AsString(200).Nullable()
                .WithColumn("created_at_utc").AsDateTimeOffset().NotNullable()
                .WithColumn("last_dispatched_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("updated_at_utc").AsDateTimeOffset().NotNullable();
        }

        Execute.Sql("""
            CREATE INDEX IF NOT EXISTS ix_p2p_preload_campaigns_status_created
            ON p2p_preload_campaigns (status, created_at_utc DESC);

            CREATE INDEX IF NOT EXISTS ix_p2p_preload_campaigns_scope
            ON p2p_preload_campaigns (client_id, site_id);
            """);
    }

    public override void Down()
    {
        if (Schema.Table("p2p_preload_campaigns").Exists())
            Delete.Table("p2p_preload_campaigns");
    }
}
