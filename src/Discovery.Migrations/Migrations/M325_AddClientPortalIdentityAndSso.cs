using System.Data;
using FluentMigrator;

namespace Discovery.Migrations.Migrations;

[Migration(20270211_325)]
public class M325_AddClientPortalIdentityAndSso : Migration
{
    public override void Up()
    {
        // 1. clients: portal_slug, portal_custom_domain, portal_custom_domain_verified
        if (Schema.Table("clients").Exists())
        {
            if (!Schema.Table("clients").Column("portal_slug").Exists())
                Alter.Table("clients").AddColumn("portal_slug").AsString(64).Nullable();

            if (!Schema.Table("clients").Column("portal_custom_domain").Exists())
                Alter.Table("clients").AddColumn("portal_custom_domain").AsString(253).Nullable();

            if (!Schema.Table("clients").Column("portal_custom_domain_verified").Exists())
                Alter.Table("clients").AddColumn("portal_custom_domain_verified").AsBoolean().NotNullable().WithDefaultValue(false);

            Execute.Sql(@"
                CREATE UNIQUE INDEX IF NOT EXISTS ux_clients_portal_slug
                ON clients (portal_slug)
                WHERE portal_slug IS NOT NULL;");

            Execute.Sql(@"
                CREATE UNIQUE INDEX IF NOT EXISTS ux_clients_portal_custom_domain
                ON clients (portal_custom_domain)
                WHERE portal_custom_domain IS NOT NULL;");
        }

        // 2. client_configurations & site_configurations: 6 nullable portal/agent auth columns
        foreach (var table in new[] { "client_configurations", "site_configurations" })
        {
            if (!Schema.Table(table).Exists())
                continue;

            if (!Schema.Table(table).Column("client_portal_enabled").Exists())
                Alter.Table(table).AddColumn("client_portal_enabled").AsBoolean().Nullable();

            if (!Schema.Table(table).Column("agent_user_auth_mode").Exists())
                Alter.Table(table).AddColumn("agent_user_auth_mode").AsString(24).Nullable();

            if (!Schema.Table(table).Column("ad_agent_assertion_enabled").Exists())
                Alter.Table(table).AddColumn("ad_agent_assertion_enabled").AsBoolean().Nullable();

            if (!Schema.Table(table).Column("ad_allowed_domains").Exists())
                Alter.Table(table).AddColumn("ad_allowed_domains").AsCustom("text").Nullable();

            if (!Schema.Table(table).Column("require_strong_sso_for_approvals").Exists())
                Alter.Table(table).AddColumn("require_strong_sso_for_approvals").AsBoolean().Nullable();

            if (!Schema.Table(table).Column("agent_silent_sso_enabled").Exists())
                Alter.Table(table).AddColumn("agent_silent_sso_enabled").AsBoolean().Nullable();
        }

        // 3. client_identity_providers
        if (!Schema.Table("client_identity_providers").Exists())
        {
            Create.Table("client_identity_providers")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("client_id").AsGuid().NotNullable().ForeignKey("clients", "id").OnDelete(Rule.Cascade)
                .WithColumn("provider_type").AsString(24).NotNullable()
                .WithColumn("display_name").AsString(200).NotNullable()
                .WithColumn("is_enabled").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("is_default").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("allow_idp_initiated_saml").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("jit_provisioning_enabled").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("allowed_email_domains").AsCustom("jsonb").NotNullable().WithDefaultValue("[]")
                .WithColumn("auto_link_by_verified_email").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("issuer").AsString(500).Nullable()
                .WithColumn("metadata_url").AsString(1000).Nullable()
                .WithColumn("encrypted_configuration").AsCustom("text").NotNullable()
                .WithColumn("certificate_thumbprints").AsCustom("jsonb").NotNullable().WithDefaultValue("[]")
                .WithColumn("created_at").AsCustom("timestamptz").NotNullable()
                .WithColumn("updated_at").AsCustom("timestamptz").NotNullable();

            Execute.Sql(@"
                ALTER TABLE client_identity_providers
                ADD CONSTRAINT ck_client_identity_providers_type
                CHECK (provider_type IN ('oidc', 'saml2'));");

            Execute.Sql(@"
                CREATE INDEX IF NOT EXISTS ix_client_identity_providers_client_enabled
                ON client_identity_providers (client_id, is_enabled);");
        }

        // 4. client_users
        if (!Schema.Table("client_users").Exists())
        {
            Create.Table("client_users")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("client_id").AsGuid().NotNullable().ForeignKey("clients", "id").OnDelete(Rule.Cascade)
                .WithColumn("default_site_id").AsGuid().Nullable().ForeignKey("sites", "id").OnDelete(Rule.SetNull)
                .WithColumn("portal_role").AsString(24).NotNullable().WithDefaultValue("member")
                .WithColumn("email").AsString(320).NotNullable()
                .WithColumn("normalized_email").AsString(320).NotNullable()
                .WithColumn("full_name").AsString(256).NotNullable()
                .WithColumn("department_name").AsString(200).Nullable()
                .WithColumn("phone").AsString(64).Nullable()
                .WithColumn("job_title").AsString(150).Nullable()
                .WithColumn("ad_sid").AsString(128).Nullable()
                .WithColumn("ad_upn").AsString(256).Nullable()
                .WithColumn("is_active").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("created_at").AsCustom("timestamptz").NotNullable()
                .WithColumn("updated_at").AsCustom("timestamptz").NotNullable()
                .WithColumn("last_login_at").AsCustom("timestamptz").Nullable();

            Execute.Sql(@"
                ALTER TABLE client_users
                ADD CONSTRAINT ck_client_users_portal_role
                CHECK (portal_role IN ('member', 'site_manager', 'client_manager'));");

            Execute.Sql(@"
                CREATE UNIQUE INDEX IF NOT EXISTS ux_client_users_client_email
                ON client_users (client_id, normalized_email);");

            Execute.Sql(@"
                CREATE UNIQUE INDEX IF NOT EXISTS ux_client_users_client_ad_sid
                ON client_users (client_id, ad_sid)
                WHERE ad_sid IS NOT NULL;");
        }

        // 5. client_user_external_identities
        if (!Schema.Table("client_user_external_identities").Exists())
        {
            Create.Table("client_user_external_identities")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("client_id").AsGuid().NotNullable().ForeignKey("clients", "id").OnDelete(Rule.Cascade)
                .WithColumn("client_user_id").AsGuid().NotNullable().ForeignKey("client_users", "id").OnDelete(Rule.Cascade)
                .WithColumn("provider_id").AsGuid().NotNullable().ForeignKey("client_identity_providers", "id").OnDelete(Rule.None)
                .WithColumn("issuer").AsString(500).NotNullable()
                .WithColumn("external_subject").AsString(256).NotNullable()
                .WithColumn("external_email").AsString(320).Nullable()
                .WithColumn("raw_claims_snapshot").AsCustom("jsonb").Nullable()
                .WithColumn("created_at").AsCustom("timestamptz").NotNullable()
                .WithColumn("last_authenticated_at").AsCustom("timestamptz").NotNullable();

            Execute.Sql(@"
                CREATE UNIQUE INDEX IF NOT EXISTS ux_client_user_ext_id
                ON client_user_external_identities (client_id, provider_id, external_subject);");
        }

        // 6. client_user_sessions
        if (!Schema.Table("client_user_sessions").Exists())
        {
            Create.Table("client_user_sessions")
                .WithColumn("id").AsGuid().PrimaryKey()
                .WithColumn("client_user_id").AsGuid().NotNullable().ForeignKey("client_users", "id").OnDelete(Rule.Cascade)
                .WithColumn("client_id").AsGuid().NotNullable().ForeignKey("clients", "id").OnDelete(Rule.Cascade)
                .WithColumn("agent_id").AsGuid().Nullable().ForeignKey("agents", "id").OnDelete(Rule.SetNull)
                .WithColumn("windows_session_sid").AsString(128).Nullable()
                .WithColumn("auth_method").AsString(32).NotNullable()
                .WithColumn("access_token_hash").AsString(128).NotNullable()
                .WithColumn("refresh_token_hash").AsString(128).NotNullable()
                .WithColumn("ip_address").AsString(64).Nullable()
                .WithColumn("user_agent").AsString(512).Nullable()
                .WithColumn("created_at").AsCustom("timestamptz").NotNullable()
                .WithColumn("expires_at").AsCustom("timestamptz").NotNullable()
                .WithColumn("revoked_at").AsCustom("timestamptz").Nullable()
                .WithColumn("refresh_token_grace_period_until").AsCustom("timestamptz").Nullable();

            Execute.Sql(@"
                CREATE INDEX IF NOT EXISTS ix_client_user_sessions_refresh_hash
                ON client_user_sessions (refresh_token_hash);");

            Execute.Sql(@"
                CREATE INDEX IF NOT EXISTS ix_client_user_sessions_user_active
                ON client_user_sessions (client_user_id, revoked_at);");
        }

        // 7. auth_audit_logs additions
        if (Schema.Table("auth_audit_logs").Exists())
        {
            if (!Schema.Table("auth_audit_logs").Column("client_user_id").Exists())
            {
                Alter.Table("auth_audit_logs")
                    .AddColumn("client_user_id").AsGuid().Nullable()
                    .ForeignKey("fk_auth_audit_logs_client_user_id", "client_users", "id").OnDelete(Rule.SetNull);
            }

            if (!Schema.Table("auth_audit_logs").Column("client_id").Exists())
            {
                Alter.Table("auth_audit_logs")
                    .AddColumn("client_id").AsGuid().Nullable()
                    .ForeignKey("fk_auth_audit_logs_client_id", "clients", "id").OnDelete(Rule.SetNull);
            }

            Execute.Sql(@"
                CREATE INDEX IF NOT EXISTS ix_auth_audit_logs_client_occurred
                ON auth_audit_logs (client_id, occurred_at DESC);");
        }
    }

    public override void Down()
    {
        if (Schema.Table("auth_audit_logs").Exists())
        {
            Execute.Sql("DROP INDEX IF EXISTS ix_auth_audit_logs_client_occurred;");
            Execute.Sql("ALTER TABLE auth_audit_logs DROP CONSTRAINT IF EXISTS fk_auth_audit_logs_client_id;");
            Execute.Sql("ALTER TABLE auth_audit_logs DROP CONSTRAINT IF EXISTS fk_auth_audit_logs_client_user_id;");

            if (Schema.Table("auth_audit_logs").Column("client_id").Exists())
                Delete.Column("client_id").FromTable("auth_audit_logs");
            if (Schema.Table("auth_audit_logs").Column("client_user_id").Exists())
                Delete.Column("client_user_id").FromTable("auth_audit_logs");
        }

        if (Schema.Table("client_user_sessions").Exists())
            Delete.Table("client_user_sessions");

        if (Schema.Table("client_user_external_identities").Exists())
            Delete.Table("client_user_external_identities");

        if (Schema.Table("client_users").Exists())
            Delete.Table("client_users");

        if (Schema.Table("client_identity_providers").Exists())
            Delete.Table("client_identity_providers");

        foreach (var table in new[] { "site_configurations", "client_configurations" })
        {
            if (!Schema.Table(table).Exists())
                continue;

            foreach (var col in new[]
            {
                "agent_silent_sso_enabled",
                "require_strong_sso_for_approvals",
                "ad_allowed_domains",
                "ad_agent_assertion_enabled",
                "agent_user_auth_mode",
                "client_portal_enabled"
            })
            {
                if (Schema.Table(table).Column(col).Exists())
                    Delete.Column(col).FromTable(table);
            }
        }

        if (Schema.Table("clients").Exists())
        {
            Execute.Sql("DROP INDEX IF EXISTS ux_clients_portal_custom_domain;");
            Execute.Sql("DROP INDEX IF EXISTS ux_clients_portal_slug;");

            foreach (var col in new[]
            {
                "portal_custom_domain_verified",
                "portal_custom_domain",
                "portal_slug"
            })
            {
                if (Schema.Table("clients").Column(col).Exists())
                    Delete.Column(col).FromTable("clients");
            }
        }
    }
}
