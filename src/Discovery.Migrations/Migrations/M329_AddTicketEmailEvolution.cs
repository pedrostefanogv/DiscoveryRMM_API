using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Evolução de chamados por e-mail:
/// - Threading RFC 5322 em tickets (email_thread_key)
/// - Rastreio de canal/idempotência/análise IA em ticket_comments
/// - Headers JSON e ticket_id em email_outbox_messages
/// - Tabela ticket_access_links (Magic Links com OTP opcional)
/// - Tabela ticket_email_pending_events (coalesced digest / debounce outbound)
/// - Tabela email_inbound_logs (auditoria e idempotência de ingestão IMAP)
/// - Colunas herdáveis de configuração (ticket_email_settings_json,
///   email_inbound_settings_json e credenciais IMAP cifradas) em
///   server_configurations, client_configurations e site_configurations.
/// </summary>
[Migration(20270212_329)]
public class M329_AddTicketEmailEvolution : Migration
{
    public override void Up()
    {
        // 1. tickets.email_thread_key
        if (Schema.Table("tickets").Exists() && !Schema.Table("tickets").Column("email_thread_key").Exists())
        {
            Alter.Table("tickets").AddColumn("email_thread_key").AsString(64).Nullable();
            Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ix_tickets_email_thread_key ON tickets (email_thread_key) WHERE email_thread_key IS NOT NULL;");
        }

        // 2. ticket_comments: origem, idempotência e análise IA
        if (Schema.Table("ticket_comments").Exists())
        {
            if (!Schema.Table("ticket_comments").Column("source_channel").Exists())
                Alter.Table("ticket_comments").AddColumn("source_channel").AsString(32).NotNullable().WithDefaultValue("console");

            if (!Schema.Table("ticket_comments").Column("external_message_id").Exists())
            {
                Alter.Table("ticket_comments").AddColumn("external_message_id").AsString(255).Nullable();
                Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ix_ticket_comments_external_message_id ON ticket_comments (external_message_id) WHERE external_message_id IS NOT NULL;");
            }

            if (!Schema.Table("ticket_comments").Column("raw_sanitized_content").Exists())
                Alter.Table("ticket_comments").AddColumn("raw_sanitized_content").AsString(int.MaxValue).Nullable();

            if (!Schema.Table("ticket_comments").Column("ai_analysis_json").Exists())
                Alter.Table("ticket_comments").AddColumn("ai_analysis_json").AsCustom("jsonb").Nullable();
        }

        // 3. email_outbox_messages: headers_json e ticket_id
        if (Schema.Table("email_outbox_messages").Exists())
        {
            if (!Schema.Table("email_outbox_messages").Column("headers_json").Exists())
                Alter.Table("email_outbox_messages").AddColumn("headers_json").AsCustom("jsonb").Nullable();

            if (!Schema.Table("email_outbox_messages").Column("ticket_id").Exists())
            {
                Alter.Table("email_outbox_messages").AddColumn("ticket_id").AsGuid().Nullable();
                Create.Index("ix_email_outbox_messages_ticket_id")
                    .OnTable("email_outbox_messages")
                    .OnColumn("ticket_id")
                    .Ascending();
            }
        }

        // 4. ticket_access_links (Magic Links de evolução)
        if (!Schema.Table("ticket_access_links").Exists())
        {
            Create.Table("ticket_access_links")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("ticket_id").AsGuid().NotNullable()
                    .ForeignKey("fk_ticket_access_links_ticket", "tickets", "id").OnDelete(System.Data.Rule.Cascade)
                .WithColumn("client_id").AsGuid().NotNullable()
                .WithColumn("recipient_email").AsString(320).NotNullable()
                .WithColumn("token_hash").AsString(128).NotNullable()
                .WithColumn("require_otp").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("allow_comment").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("allow_attachments").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("allow_reopen").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("otp_code_hash").AsString(128).Nullable()
                .WithColumn("otp_expires_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("otp_attempts").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("expires_at_utc").AsDateTimeOffset().NotNullable()
                .WithColumn("revoked_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("last_accessed_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("access_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("created_at_utc").AsDateTimeOffset().NotNullable();

            Create.Index("ix_ticket_access_links_token_hash")
                .OnTable("ticket_access_links")
                .OnColumn("token_hash")
                .Unique();

            Create.Index("ix_ticket_access_links_ticket_id")
                .OnTable("ticket_access_links")
                .OnColumn("ticket_id")
                .Ascending();
        }

        // 5. ticket_email_pending_events (coalesced digest / debounce)
        if (!Schema.Table("ticket_email_pending_events").Exists())
        {
            Create.Table("ticket_email_pending_events")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("ticket_id").AsGuid().NotNullable()
                    .ForeignKey("fk_ticket_email_pending_events_ticket", "tickets", "id").OnDelete(System.Data.Rule.Cascade)
                .WithColumn("client_id").AsGuid().NotNullable()
                .WithColumn("site_id").AsGuid().Nullable()
                .WithColumn("recipient_email").AsString(320).NotNullable()
                .WithColumn("recipient_name").AsString(200).Nullable()
                .WithColumn("event_type").AsString(32).NotNullable()
                .WithColumn("actor_name").AsString(200).Nullable()
                .WithColumn("summary_text").AsString(int.MaxValue).Nullable()
                .WithColumn("comment_id").AsGuid().Nullable()
                .WithColumn("status").AsString(32).NotNullable().WithDefaultValue("pending")
                .WithColumn("created_at_utc").AsDateTimeOffset().NotNullable()
                .WithColumn("send_after_utc").AsDateTimeOffset().NotNullable()
                .WithColumn("max_send_at_utc").AsDateTimeOffset().NotNullable()
                .WithColumn("processed_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("outbox_message_id").AsGuid().Nullable();

            Create.Index("ix_ticket_email_pending_events_due")
                .OnTable("ticket_email_pending_events")
                .OnColumn("status").Ascending()
                .OnColumn("send_after_utc").Ascending();

            Create.Index("ix_ticket_email_pending_events_ticket_recipient")
                .OnTable("ticket_email_pending_events")
                .OnColumn("ticket_id").Ascending()
                .OnColumn("recipient_email").Ascending()
                .OnColumn("status").Ascending();
        }

        // 6. email_inbound_logs (auditoria e idempotência)
        if (!Schema.Table("email_inbound_logs").Exists())
        {
            Create.Table("email_inbound_logs")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("client_id").AsGuid().Nullable()
                .WithColumn("site_id").AsGuid().Nullable()
                .WithColumn("ticket_id").AsGuid().Nullable()
                .WithColumn("message_id").AsString(255).NotNullable()
                .WithColumn("from_address").AsString(320).NotNullable()
                .WithColumn("subject").AsString(500).Nullable()
                .WithColumn("status").AsString(48).NotNullable()
                .WithColumn("attachments_received").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("attachments_imported").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("ai_analyzed").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("prompt_injection_flagged").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("reason").AsString(1000).Nullable()
                .WithColumn("received_at_utc").AsDateTimeOffset().NotNullable()
                .WithColumn("processed_at_utc").AsDateTimeOffset().NotNullable();

            Create.Index("ix_email_inbound_logs_message_id")
                .OnTable("email_inbound_logs")
                .OnColumn("message_id")
                .Unique();

            Create.Index("ix_email_inbound_logs_ticket_id")
                .OnTable("email_inbound_logs")
                .OnColumn("ticket_id")
                .Ascending();
        }

        // 7. Configurações herdáveis em server/client/site_configurations
        AddConfigColumns("server_configurations", isServer: true);
        AddConfigColumns("client_configurations", isServer: false);
        AddConfigColumns("site_configurations", isServer: false);
    }

    public override void Down()
    {
        RemoveConfigColumns("site_configurations");
        RemoveConfigColumns("client_configurations");
        RemoveConfigColumns("server_configurations");

        if (Schema.Table("email_inbound_logs").Exists())
            Delete.Table("email_inbound_logs");

        if (Schema.Table("ticket_email_pending_events").Exists())
            Delete.Table("ticket_email_pending_events");

        if (Schema.Table("ticket_access_links").Exists())
            Delete.Table("ticket_access_links");

        if (Schema.Table("email_outbox_messages").Exists())
        {
            if (Schema.Table("email_outbox_messages").Column("ticket_id").Exists())
                Delete.Column("ticket_id").FromTable("email_outbox_messages");
            if (Schema.Table("email_outbox_messages").Column("headers_json").Exists())
                Delete.Column("headers_json").FromTable("email_outbox_messages");
        }

        if (Schema.Table("ticket_comments").Exists())
        {
            if (Schema.Table("ticket_comments").Column("ai_analysis_json").Exists())
                Delete.Column("ai_analysis_json").FromTable("ticket_comments");
            if (Schema.Table("ticket_comments").Column("raw_sanitized_content").Exists())
                Delete.Column("raw_sanitized_content").FromTable("ticket_comments");
            if (Schema.Table("ticket_comments").Column("external_message_id").Exists())
                Delete.Column("external_message_id").FromTable("ticket_comments");
            if (Schema.Table("ticket_comments").Column("source_channel").Exists())
                Delete.Column("source_channel").FromTable("ticket_comments");
        }

        if (Schema.Table("tickets").Exists() && Schema.Table("tickets").Column("email_thread_key").Exists())
            Delete.Column("email_thread_key").FromTable("tickets");
    }

    private void AddConfigColumns(string table, bool isServer)
    {
        if (!Schema.Table(table).Exists())
            return;

        if (!Schema.Table(table).Column("ticket_email_settings_json").Exists())
        {
            var col = Alter.Table(table).AddColumn("ticket_email_settings_json").AsCustom("jsonb");
            if (isServer) col.NotNullable().WithDefaultValue("{}");
            else col.Nullable();
        }

        if (!Schema.Table(table).Column("email_inbound_settings_json").Exists())
        {
            var col = Alter.Table(table).AddColumn("email_inbound_settings_json").AsCustom("jsonb");
            if (isServer) col.NotNullable().WithDefaultValue("{}");
            else col.Nullable();
        }

        if (!Schema.Table(table).Column("email_inbound_username_encrypted").Exists())
            Alter.Table(table).AddColumn("email_inbound_username_encrypted").AsString(int.MaxValue).Nullable();

        if (!Schema.Table(table).Column("email_inbound_password_encrypted").Exists())
            Alter.Table(table).AddColumn("email_inbound_password_encrypted").AsString(int.MaxValue).Nullable();
    }

    private void RemoveConfigColumns(string table)
    {
        if (!Schema.Table(table).Exists())
            return;

        foreach (var col in new[]
        {
            "email_inbound_password_encrypted",
            "email_inbound_username_encrypted",
            "email_inbound_settings_json",
            "ticket_email_settings_json"
        })
        {
            if (Schema.Table(table).Column(col).Exists())
                Delete.Column(col).FromTable(table);
        }
    }
}
