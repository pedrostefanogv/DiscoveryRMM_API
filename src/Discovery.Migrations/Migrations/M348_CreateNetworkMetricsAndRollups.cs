using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Onda 3: Séries temporais SNMP (Raw 7d -> 1h 90d -> 1d 365d) e eventos de estado.
/// </summary>
[Migration(20270217_348)]
public class M348_CreateNetworkMetricsAndRollups : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE IF NOT EXISTS network_metric_samples (
                id bigserial PRIMARY KEY,
                network_device_id uuid NOT NULL REFERENCES network_devices(id) ON DELETE CASCADE,
                interface_index integer NULL,
                metric_key varchar(80) NOT NULL,
                value_double double precision NOT NULL,
                collected_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_network_metric_samples_device_key_time
                ON network_metric_samples (network_device_id, metric_key, collected_at DESC);

            CREATE INDEX IF NOT EXISTS ix_network_metric_samples_collected_at
                ON network_metric_samples (collected_at);

            CREATE TABLE IF NOT EXISTS network_metric_rollups (
                id bigserial PRIMARY KEY,
                network_device_id uuid NOT NULL REFERENCES network_devices(id) ON DELETE CASCADE,
                interface_index integer NULL,
                metric_key varchar(80) NOT NULL,
                granularity varchar(8) NOT NULL,
                bucket_start_utc timestamptz NOT NULL,
                min_val double precision NOT NULL,
                avg_val double precision NOT NULL,
                max_val double precision NOT NULL,
                sample_count integer NOT NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_network_metric_rollups_bucket
                ON network_metric_rollups (
                    network_device_id,
                    COALESCE(interface_index, -1),
                    metric_key,
                    granularity,
                    bucket_start_utc
                );

            CREATE TABLE IF NOT EXISTS network_device_events (
                id uuid PRIMARY KEY,
                network_device_id uuid NOT NULL REFERENCES network_devices(id) ON DELETE CASCADE,
                site_id uuid NOT NULL REFERENCES sites(id) ON DELETE CASCADE,
                severity varchar(24) NOT NULL DEFAULT 'Info',
                event_type varchar(48) NOT NULL,
                message varchar(1000) NOT NULL,
                suppressed_by_parent_id uuid NULL,
                ticket_id uuid NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS ix_network_device_events_device_time
                ON network_device_events (network_device_id, created_at DESC);

            CREATE INDEX IF NOT EXISTS ix_network_device_events_site_time
                ON network_device_events (site_id, created_at DESC);
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            DROP TABLE IF EXISTS network_device_events;
            DROP TABLE IF EXISTS network_metric_rollups;
            DROP TABLE IF EXISTS network_metric_samples;
            """);
    }
}
