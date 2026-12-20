using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>Timestamp semântico da recusa de convite de chamada (não confundir com LeftAt de /leave).</summary>
[Migration(20270208_322)]
public class M322_AddSupportCallParticipantDeclinedAt : Migration
{
    public override void Up()
    {
        if (!Schema.Table("support_call_participants").Column("declined_at").Exists())
            Alter.Table("support_call_participants").AddColumn("declined_at").AsCustom("timestamptz").Nullable();
    }

    public override void Down()
    {
        if (Schema.Table("support_call_participants").Column("declined_at").Exists())
            Delete.Column("declined_at").FromTable("support_call_participants");
    }
}
