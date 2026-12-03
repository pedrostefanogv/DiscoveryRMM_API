using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270201_312)]
public class M312_AddTicketIdToRemoteSessions : Migration
{
    private const string TableName = "remote_sessions";
    private const string IndexName = "ix_remote_sessions_ticket_id";

    public override void Up()
    {
        if (!Schema.Table(TableName).Exists())
            return;

        if (!Schema.Table(TableName).Column("ticket_id").Exists())
            Alter.Table(TableName).AddColumn("ticket_id").AsGuid().Nullable();

        if (!Schema.Table(TableName).Index(IndexName).Exists())
            Create.Index(IndexName).OnTable(TableName).OnColumn("ticket_id").Ascending();
    }

    public override void Down()
    {
        if (!Schema.Table(TableName).Exists())
            return;

        if (Schema.Table(TableName).Index(IndexName).Exists())
            Delete.Index(IndexName).OnTable(TableName);

        if (Schema.Table(TableName).Column("ticket_id").Exists())
            Delete.Column("ticket_id").FromTable(TableName);
    }
}
