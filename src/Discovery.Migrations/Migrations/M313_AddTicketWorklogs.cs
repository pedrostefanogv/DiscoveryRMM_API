using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270202_313)]
public class M313_AddTicketWorklogs : Migration
{
    public override void Up()
    {
        if (!Schema.Table("ticket_worklogs").Exists())
        {
            Create.Table("ticket_worklogs")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("ticket_id").AsGuid().NotNullable()
                .WithColumn("user_id").AsGuid().NotNullable()
                .WithColumn("minutes").AsInt32().NotNullable()
                .WithColumn("description").AsString(1000).Nullable()
                .WithColumn("is_billable").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("work_date").AsDateTimeOffset().NotNullable()
                .WithColumn("created_at").AsDateTimeOffset().NotNullable()
                .WithColumn("updated_at").AsDateTimeOffset().Nullable();

            Create.ForeignKey("fk_ticket_worklogs_ticket_id")
                .FromTable("ticket_worklogs").ForeignColumn("ticket_id")
                .ToTable("tickets").PrimaryColumn("id")
                .OnDelete(System.Data.Rule.Cascade);

            Create.Index("ix_ticket_worklogs_ticket_id")
                .OnTable("ticket_worklogs")
                .OnColumn("ticket_id");
        }
    }

    public override void Down()
    {
        if (Schema.Table("ticket_worklogs").Exists())
        {
            Delete.Table("ticket_worklogs");
        }
    }
}
