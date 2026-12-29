using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Permite override manual do tipo de máquina (server | desktop | notebook | tablet)
/// sem sobrescrever os valores detectados automaticamente em agent_hardware_info.
/// </summary>
[Migration(20270216_334)]
public class M334_AddMachineTypeOverrideToAgents : Migration
{
    private const string Table = "agents";

    public override void Up()
    {
        if (!Schema.Table(Table).Exists())
            return;

        Execute.Sql(@"
            ALTER TABLE agents
                ADD COLUMN IF NOT EXISTS machine_type_override varchar(20) NULL,
                ADD COLUMN IF NOT EXISTS machine_type_override_at timestamptz NULL,
                ADD COLUMN IF NOT EXISTS machine_type_override_by_user_id uuid NULL;
        ");
    }

    public override void Down()
    {
        if (!Schema.Table(Table).Exists())
            return;

        Execute.Sql(@"
            ALTER TABLE agents
                DROP COLUMN IF EXISTS machine_type_override_by_user_id,
                DROP COLUMN IF EXISTS machine_type_override_at,
                DROP COLUMN IF EXISTS machine_type_override;
        ");
    }
}
