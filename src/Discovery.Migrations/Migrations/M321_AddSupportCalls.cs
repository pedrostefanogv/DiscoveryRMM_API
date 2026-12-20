using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>Chamadas de suporte: uma chamada aberta por sessão de chat e participantes com lease/geração.</summary>
[Migration(20270207_321)]
public class M321_AddSupportCalls : Migration
{
    public override void Up()
    {
        Create.Table("support_calls")
            .WithColumn("id").AsGuid().PrimaryKey()
            .WithColumn("chat_session_id").AsGuid().NotNullable().ForeignKey("ticket_chat_sessions", "id").OnDelete(System.Data.Rule.Cascade)
            .WithColumn("ticket_id").AsGuid().Nullable()
            .WithColumn("agent_id").AsGuid().NotNullable()
            .WithColumn("client_id").AsGuid().NotNullable()
            .WithColumn("site_id").AsGuid().Nullable()
            .WithColumn("status").AsString(16).NotNullable()
            .WithColumn("initiated_by_user_id").AsGuid().NotNullable()
            .WithColumn("created_at").AsCustom("timestamptz").NotNullable()
            .WithColumn("updated_at").AsCustom("timestamptz").NotNullable()
            .WithColumn("ring_expires_at").AsCustom("timestamptz").NotNullable()
            .WithColumn("accepted_at").AsCustom("timestamptz").Nullable()
            .WithColumn("started_at").AsCustom("timestamptz").Nullable()
            .WithColumn("ended_at").AsCustom("timestamptz").Nullable()
            .WithColumn("ended_by_user_id").AsGuid().Nullable()
            .WithColumn("end_reason").AsString(64).Nullable()
            .WithColumn("version").AsInt32().NotNullable().WithDefaultValue(1);

        Create.Table("support_call_participants")
            .WithColumn("id").AsGuid().PrimaryKey()
            .WithColumn("call_id").AsGuid().NotNullable().ForeignKey("support_calls", "id").OnDelete(System.Data.Rule.Cascade)
            .WithColumn("user_id").AsGuid().Nullable()
            .WithColumn("agent_id").AsGuid().Nullable()
            .WithColumn("role").AsString(16).NotNullable()
            .WithColumn("status").AsString(16).NotNullable()
            .WithColumn("invited_by_user_id").AsGuid().Nullable()
            .WithColumn("created_at").AsCustom("timestamptz").NotNullable()
            .WithColumn("updated_at").AsCustom("timestamptz").NotNullable()
            .WithColumn("accepted_at").AsCustom("timestamptz").Nullable()
            .WithColumn("joined_at").AsCustom("timestamptz").Nullable()
            .WithColumn("left_at").AsCustom("timestamptz").Nullable()
            .WithColumn("expires_at").AsCustom("timestamptz").Nullable()
            .WithColumn("lease_expires_at").AsCustom("timestamptz").Nullable()
            .WithColumn("generation").AsInt32().NotNullable().WithDefaultValue(0);

        Create.Index("ix_support_calls_session_status").OnTable("support_calls")
            .OnColumn("chat_session_id").Ascending().OnColumn("status").Ascending();
        Create.Index("ix_support_calls_agent_status").OnTable("support_calls")
            .OnColumn("agent_id").Ascending().OnColumn("status").Ascending();
        Create.Index("ix_support_calls_status_ring_expires").OnTable("support_calls")
            .OnColumn("status").Ascending().OnColumn("ring_expires_at").Ascending();
        Create.Index("ix_support_call_participants_call_status").OnTable("support_call_participants")
            .OnColumn("call_id").Ascending().OnColumn("status").Ascending();
        Create.Index("ix_support_call_participants_user_status").OnTable("support_call_participants")
            .OnColumn("user_id").Ascending().OnColumn("status").Ascending();

        Execute.Sql(@"CREATE UNIQUE INDEX ux_support_calls_open_session ON support_calls(chat_session_id) WHERE status IN ('Ringing','Active');");
        Execute.Sql(@"CREATE UNIQUE INDEX ux_support_call_participants_call_user ON support_call_participants(call_id, user_id) WHERE user_id IS NOT NULL;");
        Execute.Sql(@"CREATE UNIQUE INDEX ux_support_call_participants_call_agent ON support_call_participants(call_id, agent_id) WHERE agent_id IS NOT NULL;");
    }

    public override void Down()
    {
        Execute.Sql(@"DROP INDEX IF EXISTS ux_support_call_participants_call_agent;");
        Execute.Sql(@"DROP INDEX IF EXISTS ux_support_call_participants_call_user;");
        Execute.Sql(@"DROP INDEX IF EXISTS ux_support_calls_open_session;");
        Delete.Index("ix_support_call_participants_user_status").OnTable("support_call_participants");
        Delete.Index("ix_support_call_participants_call_status").OnTable("support_call_participants");
        Delete.Index("ix_support_calls_status_ring_expires").OnTable("support_calls");
        Delete.Index("ix_support_calls_agent_status").OnTable("support_calls");
        Delete.Index("ix_support_calls_session_status").OnTable("support_calls");
        Delete.Table("support_call_participants");
        Delete.Table("support_calls");
    }
}
