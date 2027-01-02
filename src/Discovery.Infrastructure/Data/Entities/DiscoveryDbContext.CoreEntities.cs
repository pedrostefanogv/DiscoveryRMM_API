using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

// ── Core domain entities: Client, Site, Agent, AgentCommand, AgentHardwareInfo, LogEntry ──

public partial class DiscoveryDbContext
{
    static partial void ConfigureCoreEntities(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Client>(entity =>
        {
            entity.ToTable("clients");
            entity.HasKey(client => client.Id);

            entity.Property(client => client.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(client => client.Name)
                .HasColumnName("name")
                .HasMaxLength(200);
            entity.Property(client => client.Notes)
                .HasColumnName("notes")
                .HasMaxLength(2000);
            entity.Property(client => client.IsActive)
                .HasColumnName("is_active");
            entity.Property(client => client.PortalSlug)
                .HasColumnName("portal_slug")
                .HasMaxLength(64);
            entity.Property(client => client.PortalCustomDomain)
                .HasColumnName("portal_custom_domain")
                .HasMaxLength(253);
            entity.Property(client => client.PortalCustomDomainVerified)
                .HasColumnName("portal_custom_domain_verified")
                .HasDefaultValue(false);
            entity.HasIndex(client => client.PortalSlug)
                .IsUnique()
                .HasFilter("portal_slug IS NOT NULL")
                .HasDatabaseName("ux_clients_portal_slug");
            entity.HasIndex(client => client.PortalCustomDomain)
                .IsUnique()
                .HasFilter("portal_custom_domain IS NOT NULL")
                .HasDatabaseName("ux_clients_portal_custom_domain");
            entity.Property(client => client.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");
            entity.Property(client => client.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz");
        });

        modelBuilder.Entity<Site>(entity =>
        {
            entity.ToTable("sites");
            entity.HasKey(site => site.Id);
            entity.HasIndex(site => site.ClientId)
                .HasDatabaseName("ix_sites_client_id");

            entity.Property(site => site.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(site => site.ClientId)
                .HasColumnName("client_id");
            entity.Property(site => site.Name)
                .HasColumnName("name")
                .HasMaxLength(200);
            entity.Property(site => site.Notes)
                .HasColumnName("notes")
                .HasMaxLength(2000);
            entity.Property(site => site.IsActive)
                .HasColumnName("is_active");
            entity.Property(site => site.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");
            entity.Property(site => site.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Client>()
                .WithMany()
                .HasForeignKey(site => site.ClientId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Agent>(entity =>
        {
            entity.ToTable("agents");
            entity.HasKey(agent => agent.Id);
            entity.HasIndex(agent => agent.SiteId)
                .HasDatabaseName("ix_agents_site_id");
            entity.HasIndex(agent => agent.Hostname)
                .HasDatabaseName("ix_agents_hostname");
            entity.HasIndex(agent => agent.DeletedAt)
                .HasDatabaseName("ix_agents_deleted_at");
            // Soft delete do Agent. DECISÃO (2026-10-12): o HISTÓRICO relacionado
        // (sessões remotas, sessões de IA, eventos de update) deve SOBREVIVER à
        // lixeira; essas consultas usam AgentId e não atravessam esta navegação.
        // O aviso EF 10622 (RequiredNavigationWithQueryFilterInteraction) é
        // esperado aqui e aceito de propósito — adicionar filtros espelhados nos
        // dependentes esconderia o histórico. A única exceção deliberada é a visão
        // de ROLLOUT de atualizações, que deve esconder agents deletados
        // (AgentUpdateEventRepository.GetRolloutSnapshotsAsync).
        entity.HasQueryFilter(agent => agent.DeletedAt == null);

            entity.Property(agent => agent.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(agent => agent.SiteId)
                .HasColumnName("site_id");
            entity.Property(agent => agent.Hostname)
                .HasColumnName("hostname")
                .HasMaxLength(200);
            entity.Property(agent => agent.DisplayName)
                .HasColumnName("display_name")
                .HasMaxLength(200);
            entity.Property(agent => agent.Status)
                .HasColumnName("status")
                .HasConversion<int>();
            entity.Property(agent => agent.OperatingSystem)
                .HasColumnName("operating_system")
                .HasMaxLength(200);
            entity.Property(agent => agent.OsVersion)
                .HasColumnName("os_version")
                .HasMaxLength(100);
            entity.Property(agent => agent.AgentVersion)
                .HasColumnName("agent_version")
                .HasMaxLength(50);
            entity.Property(agent => agent.CommitHash)
                .HasColumnName("commit_hash")
                .HasMaxLength(64);
            entity.Property(agent => agent.LastIpAddress)
                .HasColumnName("last_ip_address")
                .HasMaxLength(45);
            entity.Property(agent => agent.MacAddress)
                .HasColumnName("mac_address")
                .HasMaxLength(17);
            entity.Property(agent => agent.LoggedUser)
                .HasColumnName("logged_user")
                .HasMaxLength(256);
            entity.Property(agent => agent.LastSeenAt)
                .HasColumnName("last_seen_at")
                .HasColumnType("timestamptz");
            entity.Property(agent => agent.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");
            entity.Property(agent => agent.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz");
            entity.Property(agent => agent.DeletedAt)
                .HasColumnName("deleted_at")
                .HasColumnType("timestamptz");
            entity.Property(agent => agent.ZeroTouchPending)
                .HasColumnName("zero_touch_pending")
                .HasDefaultValue(false);

            entity.Property(agent => agent.TpmEkHash)
                .HasColumnName("tpm_ek_hash")
                .HasMaxLength(64);
            entity.Property(agent => agent.SmbiosUuid)
                .HasColumnName("smbios_uuid")
                .HasMaxLength(64);
            entity.Property(agent => agent.FingerprintHash)
                .HasColumnName("fingerprint_hash")
                .HasMaxLength(64);
            entity.HasIndex(agent => agent.FingerprintHash)
                .HasDatabaseName("ix_agents_fingerprint_hash");

            entity.Property(agent => agent.LastPolicyFingerprint)
                .HasColumnName("last_policy_fingerprint")
                .HasMaxLength(64);
            entity.Property(agent => agent.LastPolicySyncAt)
                .HasColumnName("last_policy_sync_at")
                .HasColumnType("timestamptz");

            entity.Property(agent => agent.MaintenanceEnabled)
                .HasColumnName("maintenance_enabled")
                .HasDefaultValue(false);
            entity.Property(agent => agent.MaintenanceReason)
                .HasColumnName("maintenance_reason")
                .HasMaxLength(500);
            entity.Property(agent => agent.MaintenanceChangedAt)
                .HasColumnName("maintenance_changed_at")
                .HasColumnType("timestamptz");
            entity.Property(agent => agent.MaintenanceChangedByUserId)
                .HasColumnName("maintenance_changed_by_user_id");
            entity.Property(agent => agent.MaintenanceUntilUtc)
                .HasColumnName("maintenance_until_utc")
                .HasColumnType("timestamptz");

            entity.Property(agent => agent.MtlsCertSerial)
                .HasColumnName("mtls_cert_serial")
                .HasMaxLength(128);
            entity.Property(agent => agent.MtlsCertExpiresAtUtc)
                .HasColumnName("mtls_cert_expires_at_utc")
                .HasColumnType("timestamptz");

            entity.Property(agent => agent.HasGraphicalSession)
                .HasColumnName("has_graphical_session")
                .HasDefaultValue(false);
            entity.Property(agent => agent.DisplayServer)
                .HasColumnName("display_server")
                .HasMaxLength(16);

            entity.Property(agent => agent.MachineTypeOverride)
                .HasColumnName("machine_type_override")
                .HasMaxLength(20);
            entity.Property(agent => agent.MachineTypeOverrideAt)
                .HasColumnName("machine_type_override_at")
                .HasColumnType("timestamptz");
            entity.Property(agent => agent.MachineTypeOverrideByUserId)
                .HasColumnName("machine_type_override_by_user_id");

            entity.Property(agent => agent.PatchRingId)
                .HasColumnName("patch_ring_id");
            entity.Property(agent => agent.PatchRingManualOverride)
                .HasColumnName("patch_ring_manual_override")
                .HasDefaultValue(false);

            entity.Ignore(agent => agent.EffectiveStatus);

            entity.HasOne<Site>()
                .WithMany()
                .HasForeignKey(agent => agent.SiteId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AgentCommand>(entity =>
        {
            entity.ToTable("agent_commands");
            entity.HasKey(command => command.Id);
            entity.HasIndex(command => command.AgentId)
                .HasDatabaseName("ix_commands_agent_id");
            entity.HasIndex(command => command.Status)
                .HasDatabaseName("ix_commands_status");

            entity.Property(command => command.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(command => command.AgentId)
                .HasColumnName("agent_id");
            entity.Property(command => command.CommandType)
                .HasColumnName("command_type")
                .HasConversion<int>();
            entity.Property(command => command.Payload)
                .HasColumnName("payload");
            entity.Property(command => command.Status)
                .HasColumnName("status")
                .HasConversion<int>();
            entity.Property(command => command.Result)
                .HasColumnName("result");
            entity.Property(command => command.ExitCode)
                .HasColumnName("exit_code");
            entity.Property(command => command.ErrorMessage)
                .HasColumnName("error_message");
            entity.Property(command => command.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");
            entity.Property(command => command.SentAt)
                .HasColumnName("sent_at")
                .HasColumnType("timestamptz");
            entity.Property(command => command.CompletedAt)
                .HasColumnName("completed_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(command => command.AgentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AgentHardwareInfo>(entity =>
        {
            entity.ToTable("agent_hardware_info");
            entity.HasKey(info => info.Id);
            entity.HasIndex(info => info.AgentId)
                .IsUnique()
                .HasDatabaseName("ix_hardware_agent_id");

            entity.Property(info => info.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(info => info.AgentId).HasColumnName("agent_id");
            entity.Property(info => info.InventoryRaw)
                .HasColumnName("inventory_raw")
                .HasColumnType("jsonb");
            entity.Property(info => info.HardwareComponentsJson)
                .HasColumnName("hardware_components_json")
                .HasColumnType("jsonb");
            entity.Property(info => info.InventorySchemaVersion)
                .HasColumnName("inventory_schema_version")
                .HasMaxLength(50);
            entity.Property(info => info.InventoryCollectedAt)
                .HasColumnName("inventory_collected_at")
                .HasColumnType("timestamptz");
            entity.Property(info => info.Manufacturer)
                .HasColumnName("manufacturer")
                .HasMaxLength(200);
            entity.Property(info => info.Model)
                .HasColumnName("model")
                .HasMaxLength(200);
            entity.Property(info => info.SerialNumber)
                .HasColumnName("serial_number")
                .HasMaxLength(100);
            entity.Property(info => info.MotherboardManufacturer)
                .HasColumnName("motherboard_manufacturer")
                .HasMaxLength(200);
            entity.Property(info => info.MotherboardModel)
                .HasColumnName("motherboard_model")
                .HasMaxLength(200);
            entity.Property(info => info.MotherboardSerialNumber)
                .HasColumnName("motherboard_serial_number")
                .HasMaxLength(100);
            entity.Property(info => info.Processor)
                .HasColumnName("processor")
                .HasMaxLength(300);
            entity.Property(info => info.ProcessorCores).HasColumnName("processor_cores");
            entity.Property(info => info.ProcessorThreads).HasColumnName("processor_threads");
            entity.Property(info => info.ProcessorArchitecture)
                .HasColumnName("processor_architecture")
                .HasMaxLength(20);
            entity.Property(info => info.TotalMemoryBytes).HasColumnName("total_memory_bytes");
            entity.Property(info => info.BiosVersion)
                .HasColumnName("bios_version")
                .HasMaxLength(200);
            entity.Property(info => info.BiosManufacturer)
                .HasColumnName("bios_manufacturer")
                .HasMaxLength(200);
            entity.Property(info => info.BiosDate)
                .HasColumnName("bios_date")
                .HasMaxLength(50);
            entity.Property(info => info.BiosSerialNumber)
                .HasColumnName("bios_serial_number")
                .HasMaxLength(100);
            entity.Property(info => info.OsName)
                .HasColumnName("os_name")
                .HasMaxLength(200);
            entity.Property(info => info.OsVersion)
                .HasColumnName("os_version")
                .HasMaxLength(100);
            entity.Property(info => info.OsBuild)
                .HasColumnName("os_build")
                .HasMaxLength(100);
            entity.Property(info => info.OsArchitecture)
                .HasColumnName("os_architecture")
                .HasMaxLength(20);
            // Identidade do SO (Windows Server / domínio). Todos opcionais: linhas
            // antigas ficam NULL até o próximo sync do agente.
            entity.Property(info => info.OsEdition)
                .HasColumnName("os_edition")
                .HasMaxLength(100);
            entity.Property(info => info.IsServer).HasColumnName("os_is_server");
            entity.Property(info => info.ProductType)
                .HasColumnName("os_product_type")
                .HasMaxLength(50);
            entity.Property(info => info.Domain)
                .HasColumnName("os_domain")
                .HasMaxLength(255);
            entity.Property(info => info.Workgroup)
                .HasColumnName("os_workgroup")
                .HasMaxLength(255);
            entity.Property(info => info.PartOfDomain).HasColumnName("os_part_of_domain");
            // Formato físico da máquina (M294). Opcionais: linhas antigas ficam
            // NULL até o próximo sync e o painel trata NULL como desconhecido.
            entity.Property(info => info.IsLaptop).HasColumnName("is_laptop");
            entity.Property(info => info.MachineType)
                .HasColumnName("machine_type")
                .HasMaxLength(20);
            entity.Property(info => info.ChassisType).HasColumnName("chassis_type");
            entity.Property(info => info.PcSystemType).HasColumnName("pc_system_type");
            entity.Property(info => info.ProcessorTdpWatts).HasColumnName("processor_tdp_watts");
            entity.Property(info => info.ProcessorSocket)
                .HasColumnName("processor_socket")
                .HasMaxLength(50);
            entity.Property(info => info.ProcessorFrequencyGhz).HasColumnName("processor_frequency_ghz");
            entity.Property(info => info.ProcessorReleaseDate)
                .HasColumnName("processor_release_date")
                .HasMaxLength(50);
            entity.Property(info => info.GpuModel)
                .HasColumnName("gpu_model")
                .HasMaxLength(300);
            entity.Property(info => info.GpuMemoryBytes).HasColumnName("gpu_memory_bytes");
            entity.Property(info => info.GpuDriverVersion)
                .HasColumnName("gpu_driver_version")
                .HasMaxLength(100);
            entity.Property(info => info.TotalDisksCount).HasColumnName("total_disks_count");
            entity.Property(info => info.MachineScore).HasColumnName("machine_score");
            entity.Property(info => info.CollectedAt)
                .HasColumnName("collected_at")
                .HasColumnType("timestamptz");
            entity.Property(info => info.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(info => info.AgentId)
                .OnDelete(DeleteBehavior.Restrict);
        });


        // ── Inventário de Windows Server ────────────────────────────────────
        // Tabelas filhas de agents, uma por tipo de dado de servidor. Todas
        // com FK para agents(id) e índice por agent_id (o acesso é sempre
        // "tudo deste agente"). Ver M273_AddWindowsServerInventory.
        modelBuilder.Entity<AgentWindowsRole>(entity =>
        {
            entity.ToTable("agent_windows_roles");
            entity.HasKey(role => role.Id);
            entity.HasIndex(role => role.AgentId)
                .HasDatabaseName("ix_agent_windows_roles_agent_id");

            entity.Property(role => role.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(role => role.AgentId).HasColumnName("agent_id");
            entity.Property(role => role.Name)
                .HasColumnName("name")
                .HasMaxLength(200);
            entity.Property(role => role.DisplayName)
                .HasColumnName("display_name")
                .HasMaxLength(300);
            entity.Property(role => role.Installed).HasColumnName("installed");
            entity.Property(role => role.InstallState)
                .HasColumnName("install_state")
                .HasMaxLength(50);
            entity.Property(role => role.CollectedAt)
                .HasColumnName("collected_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(role => role.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentRaidController>(entity =>
        {
            entity.ToTable("agent_raid_controllers");
            entity.HasKey(raid => raid.Id);
            entity.HasIndex(raid => raid.AgentId)
                .HasDatabaseName("ix_agent_raid_controllers_agent_id");

            entity.Property(raid => raid.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(raid => raid.AgentId).HasColumnName("agent_id");
            entity.Property(raid => raid.Name)
                .HasColumnName("name")
                .HasMaxLength(200);
            entity.Property(raid => raid.Vendor)
                .HasColumnName("vendor")
                .HasMaxLength(200);
            entity.Property(raid => raid.Path)
                .HasColumnName("path")
                .HasMaxLength(500);
            entity.Property(raid => raid.Ok).HasColumnName("ok");
            entity.Property(raid => raid.Error)
                .HasColumnName("error")
                .HasMaxLength(1000);
            entity.Property(raid => raid.Controllers).HasColumnName("controllers");
            entity.Property(raid => raid.VirtualDisks).HasColumnName("virtual_disks");
            entity.Property(raid => raid.PhysicalDisks).HasColumnName("physical_disks");
            entity.Property(raid => raid.DegradedJson)
                .HasColumnName("degraded_json")
                .HasColumnType("jsonb");
            entity.Property(raid => raid.CollectedAt)
                .HasColumnName("collected_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(raid => raid.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentVirtualMachine>(entity =>
        {
            entity.ToTable("agent_virtual_machines");
            entity.HasKey(vm => vm.Id);
            entity.HasIndex(vm => vm.AgentId)
                .HasDatabaseName("ix_agent_virtual_machines_agent_id");

            entity.Property(vm => vm.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(vm => vm.AgentId).HasColumnName("agent_id");
            entity.Property(vm => vm.Name)
                .HasColumnName("name")
                .HasMaxLength(200);
            entity.Property(vm => vm.State)
                .HasColumnName("state")
                .HasMaxLength(50);
            entity.Property(vm => vm.StateCode).HasColumnName("state_code");
            entity.Property(vm => vm.MemoryAssignedMb).HasColumnName("memory_assigned_mb");
            entity.Property(vm => vm.UptimeSeconds).HasColumnName("uptime_seconds");
            entity.Property(vm => vm.Generation).HasColumnName("generation");
            entity.Property(vm => vm.IntegrationServicesVersion)
                .HasColumnName("integration_services_version")
                .HasMaxLength(100);
            entity.Property(vm => vm.CollectedAt)
                .HasColumnName("collected_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(vm => vm.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentCluster>(entity =>
        {
            entity.ToTable("agent_clusters");
            entity.HasKey(cluster => cluster.Id);
            entity.HasIndex(cluster => cluster.AgentId)
                .HasDatabaseName("ix_agent_clusters_agent_id");

            entity.Property(cluster => cluster.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(cluster => cluster.AgentId).HasColumnName("agent_id");
            entity.Property(cluster => cluster.Name)
                .HasColumnName("name")
                .HasMaxLength(200);
            entity.Property(cluster => cluster.NodesJson)
                .HasColumnName("nodes_json")
                .HasColumnType("jsonb");
            entity.Property(cluster => cluster.ResourcesJson)
                .HasColumnName("resources_json")
                .HasColumnType("jsonb");
            entity.Property(cluster => cluster.QuorumType)
                .HasColumnName("quorum_type")
                .HasMaxLength(100);
            entity.Property(cluster => cluster.QuorumResource)
                .HasColumnName("quorum_resource")
                .HasMaxLength(300);
            entity.Property(cluster => cluster.DegradedResources).HasColumnName("degraded_resources");
            entity.Property(cluster => cluster.CollectedAt)
                .HasColumnName("collected_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(cluster => cluster.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentStoragePool>(entity =>
        {
            entity.ToTable("agent_storage_pools");
            entity.HasKey(pool => pool.Id);
            entity.HasIndex(pool => pool.AgentId)
                .HasDatabaseName("ix_agent_storage_pools_agent_id");

            entity.Property(pool => pool.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(pool => pool.AgentId).HasColumnName("agent_id");
            entity.Property(pool => pool.Name)
                .HasColumnName("name")
                .HasMaxLength(200);
            entity.Property(pool => pool.HealthStatus)
                .HasColumnName("health_status")
                .HasMaxLength(50);
            entity.Property(pool => pool.OperationalStatus)
                .HasColumnName("operational_status")
                .HasMaxLength(100);
            entity.Property(pool => pool.SizeGb).HasColumnName("size_gb");
            entity.Property(pool => pool.AllocatedGb).HasColumnName("allocated_gb");
            entity.Property(pool => pool.DiskCount).HasColumnName("disk_count");
            entity.Property(pool => pool.IsPrimordial).HasColumnName("is_primordial");
            entity.Property(pool => pool.CollectedAt)
                .HasColumnName("collected_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(pool => pool.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentRdsSession>(entity =>
        {
            entity.ToTable("agent_rds_sessions");
            entity.HasKey(session => session.Id);
            entity.HasIndex(session => session.AgentId)
                .HasDatabaseName("ix_agent_rds_sessions_agent_id");

            entity.Property(session => session.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(session => session.AgentId).HasColumnName("agent_id");
            entity.Property(session => session.SessionId).HasColumnName("session_id");
            entity.Property(session => session.Username)
                .HasColumnName("username")
                .HasMaxLength(200);
            entity.Property(session => session.State)
                .HasColumnName("state")
                .HasMaxLength(50);
            entity.Property(session => session.SessionType)
                .HasColumnName("session_type")
                .HasMaxLength(50);
            entity.Property(session => session.CollectedAt)
                .HasColumnName("collected_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(session => session.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LogEntry>(entity =>
        {
            entity.ToTable("logs");
            entity.HasKey(log => log.Id);
            entity.HasIndex(log => log.ClientId).HasDatabaseName("ix_logs_client_id");
            entity.HasIndex(log => log.SiteId).HasDatabaseName("ix_logs_site_id");
            entity.HasIndex(log => log.AgentId).HasDatabaseName("ix_logs_agent_id");
            entity.HasIndex(log => log.Type).HasDatabaseName("ix_logs_type");
            entity.HasIndex(log => log.Level).HasDatabaseName("ix_logs_level");
            entity.HasIndex(log => log.CreatedAt).HasDatabaseName("ix_logs_created_at");

            entity.Property(log => log.Id)
                .HasColumnName("id")
                .ValueGeneratedNever();
            entity.Property(log => log.ClientId).HasColumnName("client_id");
            entity.Property(log => log.SiteId).HasColumnName("site_id");
            entity.Property(log => log.AgentId).HasColumnName("agent_id");
            entity.Property(log => log.Type)
                .HasColumnName("log_type")
                .HasConversion<int>();
            entity.Property(log => log.Level)
                .HasColumnName("log_level")
                .HasConversion<int>();
            entity.Property(log => log.Source)
                .HasColumnName("log_source")
                .HasConversion<int>();
            entity.Property(log => log.Message).HasColumnName("message");
            entity.Property(log => log.DataJson)
                .HasColumnName("data_json")
                .HasColumnType("jsonb");
            entity.Property(log => log.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");

            entity.HasOne<Client>()
                .WithMany()
                .HasForeignKey(log => log.ClientId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Site>()
                .WithMany()
                .HasForeignKey(log => log.SiteId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(log => log.AgentId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
