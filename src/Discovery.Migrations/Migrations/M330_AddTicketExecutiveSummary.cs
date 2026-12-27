using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Cria a tabela ticket_ai_summaries (1:1 por ticket_id) para armazenar resumos
/// executivos automáticos de chamados (ongoing e closure RAG-ready), com controle de
/// debounce, cooldown, hash de conteúdo e indexação pendente para RAG.
/// </summary>
[Migration(20270213_330)]
public class M330_AddTicketExecutiveSummary : Migration
{
    public override void Up()
    {
        if (!Schema.Table("ticket_ai_summaries").Exists())
        {
            Create.Table("ticket_ai_summaries")
                .WithColumn("ticket_id").AsGuid().PrimaryKey()
                    .ForeignKey("fk_ticket_ai_summaries_ticket", "tickets", "id").OnDelete(System.Data.Rule.Cascade)
                .WithColumn("client_id").AsGuid().NotNullable()
                .WithColumn("site_id").AsGuid().Nullable()
                .WithColumn("department_id").AsGuid().Nullable()
                .WithColumn("category").AsString(120).Nullable()
                .WithColumn("summary_kind").AsString(24).NotNullable().WithDefaultValue("ongoing")
                .WithColumn("summary_markdown").AsString(int.MaxValue).Nullable()
                .WithColumn("source_content_hash").AsString(64).Nullable()
                .WithColumn("source_last_activity_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("source_comment_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("includes_internal_notes").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("status").AsString(32).NotNullable().WithDefaultValue("pending")
                .WithColumn("last_error").AsString(500).Nullable()
                .WithColumn("model_version").AsString(120).Nullable()
                .WithColumn("tokens_used").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("prompt_version_hash").AsString(64).Nullable()
                .WithColumn("version").AsInt32().NotNullable().WithDefaultValue(1)
                .WithColumn("rag_ready").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("rag_indexed_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("generated_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("next_run_after_utc").AsDateTimeOffset().Nullable()
                .WithColumn("max_run_at_utc").AsDateTimeOffset().Nullable()
                .WithColumn("cooldown_until_utc").AsDateTimeOffset().Nullable()
                .WithColumn("updated_at_utc").AsDateTimeOffset().NotNullable();

            Create.Index("ix_ticket_ai_summaries_client_id")
                .OnTable("ticket_ai_summaries")
                .OnColumn("client_id")
                .Ascending();

            Create.Index("ix_ticket_ai_summaries_department_id")
                .OnTable("ticket_ai_summaries")
                .OnColumn("department_id")
                .Ascending();

            Create.Index("ix_ticket_ai_summaries_due")
                .OnTable("ticket_ai_summaries")
                .OnColumn("status").Ascending()
                .OnColumn("next_run_after_utc").Ascending();

            Execute.Sql("CREATE INDEX IF NOT EXISTS ix_ticket_ai_summaries_rag_pending ON ticket_ai_summaries (rag_ready, department_id) WHERE rag_ready = true AND rag_indexed_at_utc IS NULL;");
        }
    }

    public override void Down()
    {
        if (Schema.Table("ticket_ai_summaries").Exists())
            Delete.Table("ticket_ai_summaries");
    }
}
