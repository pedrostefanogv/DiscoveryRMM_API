using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>Índice composto para consulta de leases expirados em chamadas de suporte.</summary>
[Migration(20270210_324)]
public class M324_AddSupportCallParticipantLeaseIndex : Migration
{
    public override void Up()
    {
        Create.Index("ix_support_call_participants_status_lease_expires")
            .OnTable("support_call_participants")
            .OnColumn("status").Ascending()
            .OnColumn("lease_expires_at").Ascending();
    }

    public override void Down()
    {
        Delete.Index("ix_support_call_participants_status_lease_expires")
            .OnTable("support_call_participants");
    }
}
