using System.Data;
using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270211_326)]
public class M326_LinkTicketsAndSupportChatToClientUsers : Migration
{
    public override void Up()
    {
        // 1. tickets
        if (Schema.Table("tickets").Exists())
        {
            if (!Schema.Table("tickets").Column("requester_client_user_id").Exists())
            {
                Alter.Table("tickets")
                    .AddColumn("requester_client_user_id").AsGuid().Nullable()
                    .ForeignKey("fk_tickets_requester_client_user_id", "client_users", "id").OnDelete(Rule.SetNull);
            }

            if (!Schema.Table("tickets").Column("requester_auth_method").Exists())
            {
                Alter.Table("tickets")
                    .AddColumn("requester_auth_method").AsString(32).Nullable();
            }

            Execute.Sql(@"
                CREATE INDEX IF NOT EXISTS ix_tickets_client_req_cu_created
                ON tickets (client_id, requester_client_user_id, created_at DESC);");
        }

        // 2. ticket_comments
        if (Schema.Table("ticket_comments").Exists())
        {
            if (!Schema.Table("ticket_comments").Column("author_client_user_id").Exists())
            {
                Alter.Table("ticket_comments")
                    .AddColumn("author_client_user_id").AsGuid().Nullable()
                    .ForeignKey("fk_ticket_comments_author_client_user_id", "client_users", "id").OnDelete(Rule.SetNull);
            }
        }

        // 3. ticket_chat_sessions
        if (Schema.Table("ticket_chat_sessions").Exists())
        {
            if (!Schema.Table("ticket_chat_sessions").Column("client_user_id").Exists())
            {
                Alter.Table("ticket_chat_sessions")
                    .AddColumn("client_user_id").AsGuid().Nullable()
                    .ForeignKey("fk_ticket_chat_sessions_client_user_id", "client_users", "id").OnDelete(Rule.SetNull);
            }

            if (!Schema.Table("ticket_chat_sessions").Column("initiated_by_kind").Exists())
            {
                Alter.Table("ticket_chat_sessions")
                    .AddColumn("initiated_by_kind").AsString(16).NotNullable().WithDefaultValue("support");
            }

            Execute.Sql(@"
                CREATE INDEX IF NOT EXISTS ix_ticket_chat_sessions_client_cu_status
                ON ticket_chat_sessions (client_id, client_user_id, status);");
        }

        // 4. ticket_chat_messages
        if (Schema.Table("ticket_chat_messages").Exists())
        {
            if (!Schema.Table("ticket_chat_messages").Column("author_client_user_id").Exists())
            {
                Alter.Table("ticket_chat_messages")
                    .AddColumn("author_client_user_id").AsGuid().Nullable()
                    .ForeignKey("fk_ticket_chat_messages_author_client_user_id", "client_users", "id").OnDelete(Rule.SetNull);
            }
        }

        // 5. ticket_approvals
        if (Schema.Table("ticket_approvals").Exists())
        {
            Alter.Column("approver_user_id").OnTable("ticket_approvals").AsGuid().Nullable();

            if (!Schema.Table("ticket_approvals").Column("approver_client_user_id").Exists())
            {
                Alter.Table("ticket_approvals")
                    .AddColumn("approver_client_user_id").AsGuid().Nullable()
                    .ForeignKey("fk_ticket_approvals_approver_client_user_id", "client_users", "id").OnDelete(Rule.SetNull);
            }

            if (!Schema.Table("ticket_approvals").Column("decided_by_client_user_id").Exists())
            {
                Alter.Table("ticket_approvals")
                    .AddColumn("decided_by_client_user_id").AsGuid().Nullable()
                    .ForeignKey("fk_ticket_approvals_decided_by_client_user_id", "client_users", "id").OnDelete(Rule.SetNull);
            }

            // Impede aprovador duplo sem conflitar com ON DELETE SET NULL quando um ClientUser/Client é removido.
            Execute.Sql(@"
                DO $$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM pg_constraint WHERE conname = 'ck_ticket_approvals_single_approver'
                    ) THEN
                        ALTER TABLE ticket_approvals
                        ADD CONSTRAINT ck_ticket_approvals_single_approver
                        CHECK (NOT (approver_user_id IS NOT NULL AND approver_client_user_id IS NOT NULL));
                    END IF;
                END $$;");

            Execute.Sql(@"
                CREATE INDEX IF NOT EXISTS ix_ticket_approvals_approver_cu_status
                ON ticket_approvals (approver_client_user_id, status);");
        }
    }

    public override void Down()
    {
        if (Schema.Table("ticket_approvals").Exists())
        {
            Execute.Sql("DROP INDEX IF EXISTS ix_ticket_approvals_approver_cu_status;");
            Execute.Sql("ALTER TABLE ticket_approvals DROP CONSTRAINT IF EXISTS ck_ticket_approvals_single_approver;");
            Execute.Sql("ALTER TABLE ticket_approvals DROP CONSTRAINT IF EXISTS fk_ticket_approvals_decided_by_client_user_id;");
            Execute.Sql("ALTER TABLE ticket_approvals DROP CONSTRAINT IF EXISTS fk_ticket_approvals_approver_client_user_id;");

            if (Schema.Table("ticket_approvals").Column("decided_by_client_user_id").Exists())
                Delete.Column("decided_by_client_user_id").FromTable("ticket_approvals");
            if (Schema.Table("ticket_approvals").Column("approver_client_user_id").Exists())
                Delete.Column("approver_client_user_id").FromTable("ticket_approvals");

            Execute.Sql(@"
                DELETE FROM ticket_approvals WHERE approver_user_id IS NULL;");
            Alter.Column("approver_user_id").OnTable("ticket_approvals").AsGuid().NotNullable();
        }

        if (Schema.Table("ticket_chat_messages").Exists())
        {
            Execute.Sql("ALTER TABLE ticket_chat_messages DROP CONSTRAINT IF EXISTS fk_ticket_chat_messages_author_client_user_id;");
            if (Schema.Table("ticket_chat_messages").Column("author_client_user_id").Exists())
                Delete.Column("author_client_user_id").FromTable("ticket_chat_messages");
        }

        if (Schema.Table("ticket_chat_sessions").Exists())
        {
            Execute.Sql("DROP INDEX IF EXISTS ix_ticket_chat_sessions_client_cu_status;");
            Execute.Sql("ALTER TABLE ticket_chat_sessions DROP CONSTRAINT IF EXISTS fk_ticket_chat_sessions_client_user_id;");

            if (Schema.Table("ticket_chat_sessions").Column("initiated_by_kind").Exists())
                Delete.Column("initiated_by_kind").FromTable("ticket_chat_sessions");
            if (Schema.Table("ticket_chat_sessions").Column("client_user_id").Exists())
                Delete.Column("client_user_id").FromTable("ticket_chat_sessions");
        }

        if (Schema.Table("ticket_comments").Exists())
        {
            Execute.Sql("ALTER TABLE ticket_comments DROP CONSTRAINT IF EXISTS fk_ticket_comments_author_client_user_id;");
            if (Schema.Table("ticket_comments").Column("author_client_user_id").Exists())
                Delete.Column("author_client_user_id").FromTable("ticket_comments");
        }

        if (Schema.Table("tickets").Exists())
        {
            Execute.Sql("DROP INDEX IF EXISTS ix_tickets_client_req_cu_created;");
            Execute.Sql("ALTER TABLE tickets DROP CONSTRAINT IF EXISTS fk_tickets_requester_client_user_id;");

            if (Schema.Table("tickets").Column("requester_auth_method").Exists())
                Delete.Column("requester_auth_method").FromTable("tickets");
            if (Schema.Table("tickets").Column("requester_client_user_id").Exists())
                Delete.Column("requester_client_user_id").FromTable("tickets");
        }
    }
}
