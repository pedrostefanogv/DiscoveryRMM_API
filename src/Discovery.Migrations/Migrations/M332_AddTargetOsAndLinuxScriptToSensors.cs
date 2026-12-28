using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Sensores Multi-SO: adiciona target_os (0=All, 1=Windows, 2=Linux) e
/// linux_script_id (script dedicado para agentes Linux no mesmo sensor).
/// Faz backfill seguro marcando tipos exclusivos de Windows e scripts
/// PowerShell/Batch como Windows (1), e scripts Shell como Linux (2).
/// </summary>
[Migration(20270215_332)]
public class M332_AddTargetOsAndLinuxScriptToSensors : Migration
{
    private const string Table = "sensor_definitions";

    public override void Up()
    {
        if (!Schema.Table(Table).Exists())
            return;

        if (!Schema.Table(Table).Column("target_os").Exists())
        {
            Alter.Table(Table).AddColumn("target_os").AsInt32().NotNullable().WithDefaultValue(0);
        }

        if (!Schema.Table(Table).Column("linux_script_id").Exists())
        {
            Alter.Table(Table).AddColumn("linux_script_id").AsGuid().Nullable();
        }

        Execute.Sql(@"
            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conname = 'fk_sensor_definitions_linux_script_id'
                ) THEN
                    ALTER TABLE sensor_definitions
                    ADD CONSTRAINT fk_sensor_definitions_linux_script_id
                    FOREIGN KEY (linux_script_id)
                    REFERENCES automation_script_definitions(id)
                    ON DELETE SET NULL;
                END IF;
            END $$;
        ");

        Execute.Sql(@"
            CREATE INDEX IF NOT EXISTS ix_sensor_definitions_linux_script_id
            ON sensor_definitions (linux_script_id)
            WHERE linux_script_id IS NOT NULL;
        ");

        // Backfill: tipos nativos exclusivos de Windows -> Windows (1)
        // EventLogRate=14, DefenderStatus=17, BitLocker=18, ADConsistency=19,
        // WindowsUpdateStatus=20, ScheduledTaskStatus=21
        Execute.Sql(@"
            UPDATE sensor_definitions
            SET target_os = 1
            WHERE sensor_type IN (14, 17, 18, 19, 20, 21)
              AND target_os = 0;
        ");

        // Backfill: sensores de script vinculados a PowerShell (0) ou Batch (3) -> Windows (1)
        Execute.Sql(@"
            UPDATE sensor_definitions sd
            SET target_os = 1
            FROM automation_script_definitions sc
            WHERE sd.sensor_type = 13
              AND sd.script_id = sc.id
              AND sc.script_type IN (0, 3)
              AND sd.target_os = 0;
        ");

        // Backfill: sensores de script vinculados a Shell (1) -> Linux (2)
        Execute.Sql(@"
            UPDATE sensor_definitions sd
            SET target_os = 2
            FROM automation_script_definitions sc
            WHERE sd.sensor_type = 13
              AND sd.script_id = sc.id
              AND sc.script_type = 1
              AND sd.target_os = 0;
        ");

        // Backfill: sensores de script inline legados (script_id IS NULL)
        // PowerShell/Batch ou shell vazio (default legado PowerShell) -> Windows (1)
        Execute.Sql(@"
            UPDATE sensor_definitions
            SET target_os = 1
            WHERE sensor_type = 13
              AND script_id IS NULL
              AND linux_script_id IS NULL
              AND target_os = 0
              AND coalesce(options_json->>'linuxInlineContent', '') = ''
              AND lower(coalesce(options_json->>'inlineShell', '')) IN ('powershell', 'ps', 'ps1', 'pwsh', 'cmd', 'bat', 'batch', '');
        ");

        // Backfill: sensores de script inline legados Shell/Bash -> Linux (2)
        Execute.Sql(@"
            UPDATE sensor_definitions
            SET target_os = 2
            WHERE sensor_type = 13
              AND script_id IS NULL
              AND linux_script_id IS NULL
              AND target_os = 0
              AND lower(coalesce(options_json->>'inlineShell', '')) IN ('sh', 'bash', 'shell', 'zsh');
        ");
    }

    public override void Down()
    {
        if (!Schema.Table(Table).Exists())
            return;

        Execute.Sql("DROP INDEX IF EXISTS ix_sensor_definitions_linux_script_id;");
        Execute.Sql("ALTER TABLE sensor_definitions DROP CONSTRAINT IF EXISTS fk_sensor_definitions_linux_script_id;");

        if (Schema.Table(Table).Column("linux_script_id").Exists())
        {
            Delete.Column("linux_script_id").FromTable(Table);
        }

        if (Schema.Table(Table).Column("target_os").Exists())
        {
            Delete.Column("target_os").FromTable(Table);
        }
    }
}
