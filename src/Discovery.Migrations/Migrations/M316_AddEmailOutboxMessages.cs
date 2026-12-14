using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270204_316)]
public class M316_AddEmailOutboxMessages : Migration
{
    public override void Up()
    {
        if (!Schema.Table("email_outbox_messages").Exists())
        {
            Create.Table("email_outbox_messages")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("client_id").AsGuid().Nullable()
                .WithColumn("site_id").AsGuid().Nullable()
                .WithColumn("to_address").AsString(320).NotNullable()
                .WithColumn("to_display_name").AsString(200).Nullable()
                .WithColumn("from_address").AsString(320).Nullable()
                .WithColumn("from_name").AsString(200).Nullable()
                .WithColumn("reply_to").AsString(320).Nullable()
                .WithColumn("subject").AsString(500).NotNullable()
                .WithColumn("html_body").AsCustom("text").Nullable()
                .WithColumn("text_body").AsCustom("text").Nullable()
                .WithColumn("status").AsString(32).NotNullable().WithDefaultValue("pending")
                .WithColumn("transport").AsString(32).Nullable()
                .WithColumn("message_id").AsString(500).Nullable()
                .WithColumn("attempt_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("max_attempts").AsInt32().NotNullable().WithDefaultValue(5)
                .WithColumn("next_attempt_at_utc").AsDateTimeOffset().NotNullable()
                .WithColumn("last_attempt_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("sent_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("last_error").AsCustom("text").Nullable()
                .WithColumn("fallback_reason").AsCustom("text").Nullable()
                .WithColumn("source").AsString(64).Nullable()
                .WithColumn("created_at_utc").AsDateTimeOffset().NotNullable()
                .WithColumn("updated_at_utc").AsDateTimeOffset().NotNullable();
        }

        Execute.Sql("""
            CREATE INDEX IF NOT EXISTS ix_email_outbox_messages_due
            ON email_outbox_messages (status, next_attempt_at_utc)
            WHERE status IN ('pending', 'failed');

            CREATE INDEX IF NOT EXISTS ix_email_outbox_messages_created
            ON email_outbox_messages (created_at_utc DESC);
            """);
    }

    public override void Down()
    {
        if (Schema.Table("email_outbox_messages").Exists())
            Delete.Table("email_outbox_messages");
    }
}
