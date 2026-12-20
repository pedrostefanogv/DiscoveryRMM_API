using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Membros internos do chat de suporte. O Owner nasce junto com a sessão e os
/// colaboradores entram por convite aceito. O backfill transforma o iniciador de
/// toda sessão existente em Owner ativo, sem alterar o histórico de mensagens.
/// </summary>
[Migration(20270206_320)]
public class M320_AddTicketChatParticipants : Migration
{
    public override void Up()
    {
        Create.Table("ticket_chat_participants")
            .WithColumn("id").AsGuid().PrimaryKey()
            .WithColumn("session_id").AsGuid().NotNullable().ForeignKey("ticket_chat_sessions", "id").OnDelete(System.Data.Rule.Cascade)
            .WithColumn("user_id").AsGuid().NotNullable()
            .WithColumn("role").AsString(16).NotNullable()
            .WithColumn("status").AsString(16).NotNullable()
            .WithColumn("invited_by_user_id").AsGuid().Nullable()
            .WithColumn("invited_by_name").AsString(255).Nullable()
            .WithColumn("created_at").AsCustom("timestamptz").NotNullable().WithDefaultValue(SystemMethods.CurrentUTCDateTime)
            .WithColumn("updated_at").AsCustom("timestamptz").NotNullable().WithDefaultValue(SystemMethods.CurrentUTCDateTime)
            .WithColumn("accepted_at").AsCustom("timestamptz").Nullable()
            .WithColumn("declined_at").AsCustom("timestamptz").Nullable()
            .WithColumn("removed_at").AsCustom("timestamptz").Nullable()
            .WithColumn("expires_at").AsCustom("timestamptz").Nullable();

        Create.Index("ux_ticket_chat_participants_session_user").OnTable("ticket_chat_participants")
            .OnColumn("session_id").Ascending().OnColumn("user_id").Ascending().WithOptions().Unique();
        Create.Index("ix_ticket_chat_participants_session_status").OnTable("ticket_chat_participants")
            .OnColumn("session_id").Ascending().OnColumn("status").Ascending();
        Create.Index("ix_ticket_chat_participants_user_status").OnTable("ticket_chat_participants")
            .OnColumn("user_id").Ascending().OnColumn("status").Ascending();
        Create.Index("ix_ticket_chat_participants_status_expires").OnTable("ticket_chat_participants")
            .OnColumn("status").Ascending().OnColumn("expires_at").Ascending();

        // Backfill idempotente: sessões antigas passam a ter seu iniciador como
        // Owner ativo. Sessões legadas sem iniciador ficam fail-closed (sem membro).
        Execute.Sql(@"
            INSERT INTO ticket_chat_participants
                (id, session_id, user_id, role, status, invited_by_user_id, invited_by_name,
                 created_at, updated_at, accepted_at, expires_at)
            SELECT gen_random_uuid(), s.id, s.started_by_user_id, 'Owner', 'Active', s.started_by_user_id,
                   s.started_by_name, COALESCE(s.started_at, NOW()), NOW(), COALESCE(s.started_at, NOW()), NULL
            FROM ticket_chat_sessions s
            WHERE s.started_by_user_id IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1 FROM ticket_chat_participants p
                  WHERE p.session_id = s.id AND p.user_id = s.started_by_user_id);");
    }

    public override void Down()
    {
        Delete.Index("ix_ticket_chat_participants_status_expires").OnTable("ticket_chat_participants");
        Delete.Index("ix_ticket_chat_participants_user_status").OnTable("ticket_chat_participants");
        Delete.Index("ix_ticket_chat_participants_session_status").OnTable("ticket_chat_participants");
        Delete.Index("ux_ticket_chat_participants_session_user").OnTable("ticket_chat_participants");
        Delete.Table("ticket_chat_participants");
    }
}
