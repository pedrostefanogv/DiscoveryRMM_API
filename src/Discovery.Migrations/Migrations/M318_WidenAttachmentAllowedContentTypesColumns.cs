using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Amplia as colunas legadas de MIME types permitidos em server_configurations
/// para text, evitando erro 22001 (value too long for character varying(1000))
/// ao salvar muitos formatos (vídeos, áudios, Office, etc.) no card de anexos.
/// </summary>
[Migration(20270204_318)]
public class M318_WidenAttachmentAllowedContentTypesColumns : Migration
{
    public override void Up()
    {
        if (Schema.Table("server_configurations").Column("attachment_comment_allowed_content_types").Exists())
            Alter.Table("server_configurations")
                .AlterColumn("attachment_comment_allowed_content_types")
                .AsCustom("text")
                .NotNullable()
                .WithDefaultValue("image/jpeg,image/png,image/webp,application/pdf");

        if (Schema.Table("server_configurations").Column("attachment_ticket_allowed_content_types").Exists())
            Alter.Table("server_configurations")
                .AlterColumn("attachment_ticket_allowed_content_types")
                .AsCustom("text")
                .NotNullable()
                .WithDefaultValue("");
    }

    public override void Down()
    {
        // Sem-operação: evitar truncamento de listas maiores que 1000/2000 caracteres.
    }
}
