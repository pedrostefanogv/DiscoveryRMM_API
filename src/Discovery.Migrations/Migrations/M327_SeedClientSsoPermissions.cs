using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270211_327)]
public class M327_SeedClientSsoPermissions : Migration
{
    public override void Up()
    {
        Execute.Sql(@"
            INSERT INTO permissions (id, resource_type, action_type, description)
            VALUES
                (gen_random_uuid(), 'ClientPortalSso', 'View', 'ClientPortalSso:View'),
                (gen_random_uuid(), 'ClientPortalSso', 'Edit', 'ClientPortalSso:Edit')
            ON CONFLICT (resource_type, action_type) DO NOTHING;");

        foreach (var action in new[] { "View", "Edit" })
        {
            Execute.Sql($@"
                INSERT INTO role_permissions (role_id, permission_id)
                SELECT rp.role_id, dstp.id
                FROM role_permissions rp
                JOIN permissions srcp
                  ON srcp.id = rp.permission_id
                 AND srcp.resource_type = 'Clients'
                 AND srcp.action_type = '{action}'
                CROSS JOIN permissions dstp
                WHERE dstp.resource_type = 'ClientPortalSso'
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
              AND p.resource_type = 'ClientPortalSso';");
        Execute.Sql(@"
            DELETE FROM permissions p
            WHERE p.resource_type = 'ClientPortalSso'
              AND NOT EXISTS (SELECT 1 FROM role_permissions rp WHERE rp.permission_id = p.id);");
    }
}
