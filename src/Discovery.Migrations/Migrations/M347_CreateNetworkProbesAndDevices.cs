using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Onda 3: Probe SNMP / Rede (config de probe por site com failover, credenciais SNMP
/// fail-closed, fila de descoberta, dispositivos agentless e interfaces selecionáveis).
/// </summary>
[Migration(20270217_347)]
public class M347_CreateNetworkProbesAndDevices : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS site_network_probe_configs (
                site_id uuid PRIMARY KEY REFERENCES sites(id) ON DELETE CASCADE,
                primary_agent_id uuid NULL REFERENCES agents(id) ON DELETE SET NULL,
                backup_agent_id uuid NULL REFERENCES agents(id) ON DELETE SET NULL,
                active_agent_id uuid NULL REFERENCES agents(id) ON DELETE SET NULL,
                active_lease_expires_at timestamptz NULL,
                failover_grace_until_utc timestamptz NULL,
                allowed_subnets_json jsonb NOT NULL DEFAULT '[]'::jsonb,
                allow_cgnat_override boolean NOT NULL DEFAULT false,
                discovery_schedule_cron varchar(64) NULL,
                default_poll_interval_seconds integer NOT NULL DEFAULT 300,
                gateway_device_id uuid NULL,
                updated_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE TABLE IF NOT EXISTS network_credential_profiles (
                id uuid PRIMARY KEY,
                client_id uuid NOT NULL REFERENCES clients(id) ON DELETE CASCADE,
                site_id uuid NULL REFERENCES sites(id) ON DELETE CASCADE,
                name varchar(120) NOT NULL,
                protocol varchar(16) NOT NULL DEFAULT 'SnmpV3',
                snmp_port integer NOT NULL DEFAULT 161,
                v2c_community_enc text NULL,
                v3_username varchar(120) NULL,
                v3_security_level varchar(24) NULL,
                v3_auth_protocol varchar(16) NULL,
                v3_auth_passphrase_enc text NULL,
                v3_priv_protocol varchar(16) NULL,
                v3_priv_passphrase_enc text NULL,
                created_by varchar(200) NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_network_credential_profiles_client_site
                ON network_credential_profiles (client_id, site_id);

            CREATE TABLE IF NOT EXISTS network_discovery_candidates (
                id uuid PRIMARY KEY,
                site_id uuid NOT NULL REFERENCES sites(id) ON DELETE CASCADE,
                ip_address varchar(64) NOT NULL,
                mac_address varchar(32) NULL,
                hostname varchar(200) NULL,
                vendor varchar(120) NULL,
                sys_object_id varchar(200) NULL,
                sys_descr text NULL,
                detected_category varchar(40) NOT NULL DEFAULT 'Other',
                open_ports_json jsonb NOT NULL DEFAULT '[]'::jsonb,
                snmp_reachable boolean NOT NULL DEFAULT false,
                matched_credential_id uuid NULL REFERENCES network_credential_profiles(id) ON DELETE SET NULL,
                status varchar(24) NOT NULL DEFAULT 'Pending',
                first_seen_at timestamptz NOT NULL DEFAULT now(),
                last_seen_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_network_discovery_candidates_site_ip
                ON network_discovery_candidates (site_id, ip_address);

            CREATE TABLE IF NOT EXISTS network_devices (
                id uuid PRIMARY KEY,
                client_id uuid NOT NULL REFERENCES clients(id) ON DELETE CASCADE,
                site_id uuid NOT NULL REFERENCES sites(id) ON DELETE CASCADE,
                name varchar(200) NOT NULL,
                ip_address varchar(64) NOT NULL,
                mac_address varchar(32) NULL,
                category varchar(40) NOT NULL DEFAULT 'Other',
                vendor varchar(120) NULL,
                model varchar(120) NULL,
                serial_number varchar(120) NULL,
                firmware_version varchar(120) NULL,
                profile_key varchar(40) NOT NULL DEFAULT 'icmp_tcp',
                credential_profile_id uuid NULL REFERENCES network_credential_profiles(id) ON DELETE SET NULL,
                parent_device_id uuid NULL REFERENCES network_devices(id) ON DELETE SET NULL,
                poll_interval_seconds integer NOT NULL DEFAULT 300,
                icmp_enabled boolean NOT NULL DEFAULT true,
                tcp_ports_json jsonb NOT NULL DEFAULT '[]'::jsonb,
                is_enabled boolean NOT NULL DEFAULT true,
                status varchar(24) NOT NULL DEFAULT 'Unknown',
                last_seen_at timestamptz NULL,
                last_latency_ms double precision NULL,
                packet_loss_pct double precision NULL,
                uptime_seconds bigint NULL,
                consecutive_failures integer NOT NULL DEFAULT 0,
                fails_before_alert integer NOT NULL DEFAULT 2,
                sustain_samples integer NOT NULL DEFAULT 1,
                auto_ticket_enabled boolean NOT NULL DEFAULT true,
                summary_json jsonb NULL,
                deleted_at timestamptz NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_network_devices_site_status
                ON network_devices (site_id, status)
                WHERE deleted_at IS NULL;

            CREATE INDEX IF NOT EXISTS ix_network_devices_client
                ON network_devices (client_id)
                WHERE deleted_at IS NULL;

            CREATE TABLE IF NOT EXISTS network_device_interfaces (
                id uuid PRIMARY KEY,
                network_device_id uuid NOT NULL REFERENCES network_devices(id) ON DELETE CASCADE,
                if_index integer NOT NULL,
                name varchar(160) NOT NULL,
                alias varchar(200) NULL,
                mac_address varchar(32) NULL,
                speed_mbps bigint NULL,
                admin_status varchar(24) NULL,
                oper_status varchar(24) NULL,
                is_monitored boolean NOT NULL DEFAULT false,
                is_uplink boolean NOT NULL DEFAULT false,
                last_in_bps bigint NULL,
                last_out_bps bigint NULL,
                last_errors_in bigint NULL,
                last_errors_out bigint NULL,
                updated_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_network_device_interfaces_pair
                ON network_device_interfaces (network_device_id, if_index);
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            DROP TABLE IF EXISTS network_device_interfaces;
            DROP TABLE IF EXISTS network_devices;
            DROP TABLE IF EXISTS network_discovery_candidates;
            DROP TABLE IF EXISTS network_credential_profiles;
            DROP TABLE IF EXISTS site_network_probe_configs;
            """);
    }
}
