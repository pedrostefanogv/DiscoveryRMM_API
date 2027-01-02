using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Semeia permissões RBAC para os novos recursos das Ondas 2 e 3:
/// Assets (CMDB), Billing (Mini-PSA) e NetworkDevices (SNMP/Probe).
/// - Admin/Gestor recebem todas as ações.
/// - Técnico/Suporte recebe Assets (View/Create/Edit) e NetworkDevices.View (sem Billing).
/// </summary>
[Migration(20270217_349)]
public class M349_SeedAssetsBillingNetworkPermissions : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            INSERT INTO permissions (id, resource_type, action_type, description)
            VALUES
                (gen_random_uuid(), 'Assets', 'View', 'Assets:View'),
                (gen_random_uuid(), 'Assets', 'Create', 'Assets:Create'),
                (gen_random_uuid(), 'Assets', 'Edit', 'Assets:Edit'),
                (gen_random_uuid(), 'Assets', 'Delete', 'Assets:Delete'),
                (gen_random_uuid(), 'Billing', 'View', 'Billing:View'),
                (gen_random_uuid(), 'Billing', 'Create', 'Billing:Create'),
                (gen_random_uuid(), 'Billing', 'Edit', 'Billing:Edit'),
                (gen_random_uuid(), 'Billing', 'Delete', 'Billing:Delete'),
                (gen_random_uuid(), 'NetworkDevices', 'View', 'NetworkDevices:View'),
                (gen_random_uuid(), 'NetworkDevices', 'Create', 'NetworkDevices:Create'),
                (gen_random_uuid(), 'NetworkDevices', 'Edit', 'NetworkDevices:Edit'),
                (gen_random_uuid(), 'NetworkDevices', 'Delete', 'NetworkDevices:Delete'),
                (gen_random_uuid(), 'NetworkDevices', 'Execute', 'NetworkDevices:Execute')
            ON CONFLICT (resource_type, action_type) DO NOTHING;

            -- Admin e Gestor recebem todas as novas permissões
            INSERT INTO role_permissions (role_id, permission_id)
            SELECT r.id, p.id
            FROM roles r
            CROSS JOIN permissions p
            WHERE lower(r.name) IN ('admin', 'administrador', 'gestor', 'manager')
              AND p.resource_type IN ('Assets', 'Billing', 'NetworkDevices')
              AND NOT EXISTS (
                  SELECT 1 FROM role_permissions erp
                  WHERE erp.role_id = r.id
                    AND erp.permission_id = p.id
              );

            -- Técnico / Suporte recebe Assets (View/Create/Edit) e NetworkDevices.View (sem Billing)
            INSERT INTO role_permissions (role_id, permission_id)
            SELECT r.id, p.id
            FROM roles r
            CROSS JOIN permissions p
            WHERE lower(r.name) IN ('técnico', 'tecnico', 'technician', 'suporte', 'support')
              AND (
                  (p.resource_type = 'Assets' AND p.action_type IN ('View', 'Create', 'Edit'))
                  OR (p.resource_type = 'NetworkDevices' AND p.action_type = 'View')
              )
              AND NOT EXISTS (
                  SELECT 1 FROM role_permissions erp
                  WHERE erp.role_id = r.id
                    AND erp.permission_id = p.id
              );
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            DELETE FROM role_permissions rp
            USING permissions p
            WHERE rp.permission_id = p.id
              AND p.resource_type IN ('Assets', 'Billing', 'NetworkDevices');

            DELETE FROM permissions
            WHERE resource_type IN ('Assets', 'Billing', 'NetworkDevices');
            """);
    }
}
