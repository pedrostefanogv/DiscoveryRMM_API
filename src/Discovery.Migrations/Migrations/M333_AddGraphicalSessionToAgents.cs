using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Captura de tela em Linux Desktop: adiciona has_graphical_session e
/// display_server ("x11" | "wayland" | NULL) em agents para diferenciar
/// hosts com interface gráfica de servidores Linux headless.
/// </summary>
[Migration(20270216_333)]
public class M333_AddGraphicalSessionToAgents : Migration
{
    private const string Table = "agents";

    public override void Up()
    {
        if (!Schema.Table(Table).Exists())
            return;

        Execute.Sql(@"
            ALTER TABLE agents
                ADD COLUMN IF NOT EXISTS has_graphical_session boolean NOT NULL DEFAULT false,
                ADD COLUMN IF NOT EXISTS display_server varchar(16) NULL;
        ");
    }

    public override void Down()
    {
        if (!Schema.Table(Table).Exists())
            return;

        Execute.Sql(@"
            ALTER TABLE agents
                DROP COLUMN IF EXISTS display_server,
                DROP COLUMN IF EXISTS has_graphical_session;
        ");
    }
}
