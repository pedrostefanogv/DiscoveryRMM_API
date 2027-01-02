using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

public partial class DiscoveryDbContext
{
    static partial void ConfigureNetwork(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SiteNetworkProbeConfig>(entity =>
        {
            entity.ToTable("site_network_probe_configs");
            entity.HasKey(e => e.SiteId);
            entity.Property(e => e.SiteId).HasColumnName("site_id").ValueGeneratedNever();
            entity.Property(e => e.PrimaryAgentId).HasColumnName("primary_agent_id");
            entity.Property(e => e.BackupAgentId).HasColumnName("backup_agent_id");
            entity.Property(e => e.ActiveAgentId).HasColumnName("active_agent_id");
            entity.Property(e => e.ActiveLeaseExpiresAt).HasColumnName("active_lease_expires_at").HasColumnType("timestamptz");
            entity.Property(e => e.FailoverGraceUntilUtc).HasColumnName("failover_grace_until_utc").HasColumnType("timestamptz");
            entity.Property(e => e.AllowedSubnetsJson).HasColumnName("allowed_subnets_json").HasColumnType("jsonb");
            entity.Property(e => e.AllowCgnatOverride).HasColumnName("allow_cgnat_override");
            entity.Property(e => e.DiscoveryScheduleCron).HasColumnName("discovery_schedule_cron").HasMaxLength(64);
            entity.Property(e => e.DefaultPollIntervalSeconds).HasColumnName("default_poll_interval_seconds");
            entity.Property(e => e.GatewayDeviceId).HasColumnName("gateway_device_id");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<NetworkCredentialProfile>(entity =>
        {
            entity.ToTable("network_credential_profiles");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.ClientId).HasColumnName("client_id");
            entity.Property(e => e.SiteId).HasColumnName("site_id");
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(120).IsRequired();
            entity.Property(e => e.Protocol).HasColumnName("protocol").HasMaxLength(16).IsRequired();
            entity.Property(e => e.SnmpPort).HasColumnName("snmp_port");
            entity.Property(e => e.V2cCommunityEnc).HasColumnName("v2c_community_enc");
            entity.Property(e => e.V3Username).HasColumnName("v3_username").HasMaxLength(120);
            entity.Property(e => e.V3SecurityLevel).HasColumnName("v3_security_level").HasMaxLength(24);
            entity.Property(e => e.V3AuthProtocol).HasColumnName("v3_auth_protocol").HasMaxLength(16);
            entity.Property(e => e.V3AuthPassphraseEnc).HasColumnName("v3_auth_passphrase_enc");
            entity.Property(e => e.V3PrivProtocol).HasColumnName("v3_priv_protocol").HasMaxLength(16);
            entity.Property(e => e.V3PrivPassphraseEnc).HasColumnName("v3_priv_passphrase_enc");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by").HasMaxLength(200);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<NetworkDiscoveryCandidate>(entity =>
        {
            entity.ToTable("network_discovery_candidates");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.SiteId).HasColumnName("site_id");
            entity.Property(e => e.IpAddress).HasColumnName("ip_address").HasMaxLength(64).IsRequired();
            entity.Property(e => e.MacAddress).HasColumnName("mac_address").HasMaxLength(32);
            entity.Property(e => e.Hostname).HasColumnName("hostname").HasMaxLength(200);
            entity.Property(e => e.Vendor).HasColumnName("vendor").HasMaxLength(120);
            entity.Property(e => e.SysObjectId).HasColumnName("sys_object_id").HasMaxLength(200);
            entity.Property(e => e.SysDescr).HasColumnName("sys_descr");
            entity.Property(e => e.DetectedCategory).HasColumnName("detected_category").HasMaxLength(40).IsRequired();
            entity.Property(e => e.OpenPortsJson).HasColumnName("open_ports_json").HasColumnType("jsonb");
            entity.Property(e => e.SnmpReachable).HasColumnName("snmp_reachable");
            entity.Property(e => e.MatchedCredentialId).HasColumnName("matched_credential_id");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(24).IsRequired();
            entity.Property(e => e.FirstSeenAt).HasColumnName("first_seen_at").HasColumnType("timestamptz");
            entity.Property(e => e.LastSeenAt).HasColumnName("last_seen_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<NetworkDevice>(entity =>
        {
            entity.ToTable("network_devices");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.ClientId).HasColumnName("client_id");
            entity.Property(e => e.SiteId).HasColumnName("site_id");
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(e => e.IpAddress).HasColumnName("ip_address").HasMaxLength(64).IsRequired();
            entity.Property(e => e.MacAddress).HasColumnName("mac_address").HasMaxLength(32);
            entity.Property(e => e.Category).HasColumnName("category").HasMaxLength(40).IsRequired();
            entity.Property(e => e.Vendor).HasColumnName("vendor").HasMaxLength(120);
            entity.Property(e => e.Model).HasColumnName("model").HasMaxLength(120);
            entity.Property(e => e.SerialNumber).HasColumnName("serial_number").HasMaxLength(120);
            entity.Property(e => e.FirmwareVersion).HasColumnName("firmware_version").HasMaxLength(120);
            entity.Property(e => e.ProfileKey).HasColumnName("profile_key").HasMaxLength(40).IsRequired();
            entity.Property(e => e.CredentialProfileId).HasColumnName("credential_profile_id");
            entity.Property(e => e.ParentDeviceId).HasColumnName("parent_device_id");
            entity.Property(e => e.PollIntervalSeconds).HasColumnName("poll_interval_seconds");
            entity.Property(e => e.IcmpEnabled).HasColumnName("icmp_enabled");
            entity.Property(e => e.TcpPortsJson).HasColumnName("tcp_ports_json").HasColumnType("jsonb");
            entity.Property(e => e.IsEnabled).HasColumnName("is_enabled");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(24).IsRequired();
            entity.Property(e => e.LastSeenAt).HasColumnName("last_seen_at").HasColumnType("timestamptz");
            entity.Property(e => e.LastLatencyMs).HasColumnName("last_latency_ms");
            entity.Property(e => e.PacketLossPct).HasColumnName("packet_loss_pct");
            entity.Property(e => e.UptimeSeconds).HasColumnName("uptime_seconds");
            entity.Property(e => e.ConsecutiveFailures).HasColumnName("consecutive_failures");
            entity.Property(e => e.FailsBeforeAlert).HasColumnName("fails_before_alert");
            entity.Property(e => e.SustainSamples).HasColumnName("sustain_samples");
            entity.Property(e => e.AutoTicketEnabled).HasColumnName("auto_ticket_enabled");
            entity.Property(e => e.SummaryJson).HasColumnName("summary_json").HasColumnType("jsonb");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at").HasColumnType("timestamptz");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<NetworkDeviceInterface>(entity =>
        {
            entity.ToTable("network_device_interfaces");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.NetworkDeviceId).HasColumnName("network_device_id");
            entity.Property(e => e.IfIndex).HasColumnName("if_index");
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(160).IsRequired();
            entity.Property(e => e.Alias).HasColumnName("alias").HasMaxLength(200);
            entity.Property(e => e.MacAddress).HasColumnName("mac_address").HasMaxLength(32);
            entity.Property(e => e.SpeedMbps).HasColumnName("speed_mbps");
            entity.Property(e => e.AdminStatus).HasColumnName("admin_status").HasMaxLength(24);
            entity.Property(e => e.OperStatus).HasColumnName("oper_status").HasMaxLength(24);
            entity.Property(e => e.IsMonitored).HasColumnName("is_monitored");
            entity.Property(e => e.IsUplink).HasColumnName("is_uplink");
            entity.Property(e => e.LastInBps).HasColumnName("last_in_bps");
            entity.Property(e => e.LastOutBps).HasColumnName("last_out_bps");
            entity.Property(e => e.LastErrorsIn).HasColumnName("last_errors_in");
            entity.Property(e => e.LastErrorsOut).HasColumnName("last_errors_out");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<NetworkMetricSample>(entity =>
        {
            entity.ToTable("network_metric_samples");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.NetworkDeviceId).HasColumnName("network_device_id");
            entity.Property(e => e.InterfaceIndex).HasColumnName("interface_index");
            entity.Property(e => e.MetricKey).HasColumnName("metric_key").HasMaxLength(80).IsRequired();
            entity.Property(e => e.ValueDouble).HasColumnName("value_double");
            entity.Property(e => e.CollectedAt).HasColumnName("collected_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<NetworkMetricRollup>(entity =>
        {
            entity.ToTable("network_metric_rollups");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.NetworkDeviceId).HasColumnName("network_device_id");
            entity.Property(e => e.InterfaceIndex).HasColumnName("interface_index");
            entity.Property(e => e.MetricKey).HasColumnName("metric_key").HasMaxLength(80).IsRequired();
            entity.Property(e => e.Granularity).HasColumnName("granularity").HasMaxLength(8).IsRequired();
            entity.Property(e => e.BucketStartUtc).HasColumnName("bucket_start_utc").HasColumnType("timestamptz");
            entity.Property(e => e.MinVal).HasColumnName("min_val");
            entity.Property(e => e.AvgVal).HasColumnName("avg_val");
            entity.Property(e => e.MaxVal).HasColumnName("max_val");
            entity.Property(e => e.SampleCount).HasColumnName("sample_count");
        });

        modelBuilder.Entity<NetworkDeviceEvent>(entity =>
        {
            entity.ToTable("network_device_events");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.NetworkDeviceId).HasColumnName("network_device_id");
            entity.Property(e => e.SiteId).HasColumnName("site_id");
            entity.Property(e => e.Severity).HasColumnName("severity").HasMaxLength(24).IsRequired();
            entity.Property(e => e.EventType).HasColumnName("event_type").HasMaxLength(48).IsRequired();
            entity.Property(e => e.Message).HasColumnName("message").HasMaxLength(1000).IsRequired();
            entity.Property(e => e.SuppressedByParentId).HasColumnName("suppressed_by_parent_id");
            entity.Property(e => e.TicketId).HasColumnName("ticket_id");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });
    }
}
