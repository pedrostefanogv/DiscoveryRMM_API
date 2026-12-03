using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270203_314)]
public class M314_AddTicketApprovals : Migration
{
    public override void Up()
    {
        if (!Schema.Table("ticket_approvals").Exists())
        {
            Create.Table("ticket_approvals")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("ticket_id").AsGuid().NotNullable()
                .WithColumn("title").AsString(200).NotNullable()
                .WithColumn("reason").AsString(1000).Nullable()
                .WithColumn("status").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("requested_by_user_id").AsGuid().Nullable()
                .WithColumn("approver_user_id").AsGuid().NotNullable()
                .WithColumn("decided_by_user_id").AsGuid().Nullable()
                .WithColumn("decision_comment").AsString(1000).Nullable()
                .WithColumn("pause_sla").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("block_close_until_approved").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("created_at").AsDateTimeOffset().NotNullable()
                .WithColumn("decided_at").AsDateTimeOffset().Nullable();

            Create.ForeignKey("fk_ticket_approvals_ticket_id")
                .FromTable("ticket_approvals").ForeignColumn("ticket_id")
                .ToTable("tickets").PrimaryColumn("id")
                .OnDelete(System.Data.Rule.Cascade);

            Create.Index("ix_ticket_approvals_ticket_id")
                .OnTable("ticket_approvals")
                .OnColumn("ticket_id");

            Create.Index("ix_ticket_approvals_approver_status")
                .OnTable("ticket_approvals")
                .OnColumn("approver_user_id").Ascending()
                .OnColumn("status").Ascending();
        }

        if (Schema.Table("ticket_templates").Exists())
        {
            if (!Schema.Table("ticket_templates").Column("requires_approval").Exists())
                Alter.Table("ticket_templates").AddColumn("requires_approval").AsBoolean().NotNullable().WithDefaultValue(false);

            if (!Schema.Table("ticket_templates").Column("default_approver_user_id").Exists())
                Alter.Table("ticket_templates").AddColumn("default_approver_user_id").AsGuid().Nullable();

            if (!Schema.Table("ticket_templates").Column("pause_sla_on_approval").Exists())
                Alter.Table("ticket_templates").AddColumn("pause_sla_on_approval").AsBoolean().NotNullable().WithDefaultValue(true);

            if (!Schema.Table("ticket_templates").Column("block_close_until_approved").Exists())
                Alter.Table("ticket_templates").AddColumn("block_close_until_approved").AsBoolean().WithDefaultValue(true).NotNullable();

            if (!Schema.Table("ticket_templates").Column("approval_prompt").Exists())
                Alter.Table("ticket_templates").AddColumn("approval_prompt").AsString(500).Nullable();
        }
    }

    public override void Down()
    {
        if (Schema.Table("ticket_approvals").Exists())
            Delete.Table("ticket_approvals");

        if (Schema.Table("ticket_templates").Exists())
        {
            if (Schema.Table("ticket_templates").Column("approval_prompt").Exists())
                Delete.Column("approval_prompt").FromTable("ticket_templates");
            if (Schema.Table("ticket_templates").Column("block_close_until_approved").Exists())
                Delete.Column("block_close_until_approved").FromTable("ticket_templates");
            if (Schema.Table("ticket_templates").Column("pause_sla_on_approval").Exists())
                Delete.Column("pause_sla_on_approval").FromTable("ticket_templates");
            if (Schema.Table("ticket_templates").Column("default_approver_user_id").Exists())
                Delete.Column("default_approver_user_id").FromTable("ticket_templates");
            if (Schema.Table("ticket_templates").Column("requires_approval").Exists())
                Delete.Column("requires_approval").FromTable("ticket_templates");
        }
    }
}
