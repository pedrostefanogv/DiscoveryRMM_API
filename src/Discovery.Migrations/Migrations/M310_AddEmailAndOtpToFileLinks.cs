using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270131_310)]
public class M310_AddEmailAndOtpToFileLinks : Migration
{
    public override void Up()
    {
        foreach (var table in new[] { "file_share_links", "file_upload_links" })
        {
            if (!Schema.Table(table).Column("recipient_email").Exists())
                Alter.Table(table).AddColumn("recipient_email").AsString(320).Nullable();

            if (!Schema.Table(table).Column("passcode_mode").Exists())
                Alter.Table(table).AddColumn("passcode_mode").AsInt16().NotNullable().WithDefaultValue(0);

            if (!Schema.Table(table).Column("otp_code_hash").Exists())
                Alter.Table(table).AddColumn("otp_code_hash").AsString(512).Nullable();

            if (!Schema.Table(table).Column("otp_expires_at_utc").Exists())
                Alter.Table(table).AddColumn("otp_expires_at_utc").AsDateTime().Nullable();

            if (!Schema.Table(table).Column("otp_last_sent_at_utc").Exists())
                Alter.Table(table).AddColumn("otp_last_sent_at_utc").AsDateTime().Nullable();

            if (!Schema.Table(table).Column("notify_recipient_on_create").Exists())
                Alter.Table(table).AddColumn("notify_recipient_on_create").AsBoolean().NotNullable().WithDefaultValue(false);
        }
    }

    public override void Down()
    {
        foreach (var table in new[] { "file_share_links", "file_upload_links" })
        {
            foreach (var col in new[]
            {
                "notify_recipient_on_create",
                "otp_last_sent_at_utc",
                "otp_expires_at_utc",
                "otp_code_hash",
                "passcode_mode",
                "recipient_email"
            })
            {
                if (Schema.Table(table).Column(col).Exists())
                    Delete.Column(col).FromTable(table);
            }
        }
    }
}
