using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Adiciona <c>is_disabled</c> / <c>disabled_at_utc</c> / <c>disabled_by</c> em
/// <c>file_share_links</c> e <c>file_upload_links</c>.
///
/// Motivacao: o usuario pediu "desativar" como acao SEPARADA de excluir. O campo
/// <c>is_revoked</c> existente e TERMINAL (nao ha reativacao), entao reutiliza-lo
/// mudaria o significado de um campo ja usado por relatorios e consultas. Um estado
/// proprio deixa claro que a desativacao e TEMPORARIA e reversivel, sem afetar o
/// comportamento de revogacao.
/// </summary>
[Migration(20270130_308)]
public class M308_AddDisabledStateToFileLinks : Migration
{
    public override void Up()
    {
        AddDisabledColumns("file_share_links");
        AddDisabledColumns("file_upload_links");
    }

    public override void Down()
    {
        RemoveDisabledColumns("file_share_links");
        RemoveDisabledColumns("file_upload_links");
    }

    private void AddDisabledColumns(string table)
    {
        if (!Schema.Table(table).Exists())
            return;

        if (!Schema.Table(table).Column("is_disabled").Exists())
            Alter.Table(table).AddColumn("is_disabled").AsBoolean().NotNullable().WithDefaultValue(false);

        if (!Schema.Table(table).Column("disabled_at_utc").Exists())
            Alter.Table(table).AddColumn("disabled_at_utc").AsDateTime().Nullable();

        if (!Schema.Table(table).Column("disabled_by").Exists())
            Alter.Table(table).AddColumn("disabled_by").AsString(255).Nullable();
    }

    private void RemoveDisabledColumns(string table)
    {
        if (!Schema.Table(table).Exists())
            return;

        if (Schema.Table(table).Column("disabled_by").Exists())
            Delete.Column("disabled_by").FromTable(table);
        if (Schema.Table(table).Column("disabled_at_utc").Exists())
            Delete.Column("disabled_at_utc").FromTable(table);
        if (Schema.Table(table).Column("is_disabled").Exists())
            Delete.Column("is_disabled").FromTable(table);
    }
}