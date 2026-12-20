using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// RBAC dedicada do chat de suporte: SupportChat.View/Edit. Preserva o acesso
/// existente concedendo a cada role que já tem Tickets.View/Edit a permissão
/// correspondente no MESMO role (os escopos ficam nas atribuições de grupo, que
/// não mudam). Down remove apenas as concessões do novo recurso.
/// </summary>
[Migration(20270209_323)]
public class M323_SeedSupportChatPermissions : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
            INSERT INTO permissions (id, resource_type, action_type, description)
            VALUES
                (gen_random_uuid(), 'SupportChat', 'View', 'SupportChat:View'),
                (gen_random_uuid(), 'SupportChat', 'Edit', 'SupportChat:Edit')
            ON CONFLICT (resource_type, action_type) DO NOTHING;");

        foreach (var action in new[] { "View", "Edit" })
        {
            // Copia a concessão role→permission. As atribuições role→grupo e
            // grupo→escopo (Global/Cliente/Site) continuam exatamente as mesmas,
            // portanto quem já podia Tickets.View/Edit mantém o mesmo alcance.
            Execute.Sql($@"
                INSERT INTO role_permissions (role_id, permission_id)
                SELECT rp.role_id, dstp.id
                FROM role_permissions rp
                JOIN permissions srcp
                  ON srcp.id = rp.permission_id
                 AND srcp.resource_type = 'Tickets'
                 AND srcp.action_type = '{action}'
                CROSS JOIN permissions dstp
                WHERE dstp.resource_type = 'SupportChat'
                  AND dstp.action_type = '{action}'
                  AND NOT EXISTS (
                      SELECT 1 FROM role_permissions erp
                      WHERE erp.role_id = rp.role_id
                        AND erp.permission_id = dstp.id);");
        }
    }

    public override void Down()
    {
        Execute.Sql(@"
            DELETE FROM role_permissions rp
            USING permissions p
            WHERE rp.permission_id = p.id
              AND p.resource_type = 'SupportChat';");
        Execute.Sql(@"
            DELETE FROM permissions p
            WHERE p.resource_type = 'SupportChat'
              AND NOT EXISTS (SELECT 1 FROM role_permissions rp WHERE rp.permission_id = p.id);");
    }
}
