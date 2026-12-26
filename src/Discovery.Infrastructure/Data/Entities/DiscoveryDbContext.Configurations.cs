using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

// ── Configuration: Server, Client, Site, Audit ──
//    Includes: ServerConfiguration, ClientConfiguration, SiteConfiguration,
//    ConfigurationAudit

public partial class DiscoveryDbContext
{
    static partial void ConfigureConfigurations(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ServerConfiguration>(entity =>
        {
            entity.ToTable("server_configurations");
            entity.HasKey(config => config.Id);

            entity.Property(config => config.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(config => config.RecoveryEnabled).HasColumnName("recovery_enabled");
            entity.Property(config => config.DiscoveryEnabled).HasColumnName("discovery_enabled");
            entity.Property(config => config.P2PFilesEnabled).HasColumnName("p2p_files_enabled");
            entity.Property(config => config.TpmRecoveryEnabled).HasColumnName("tpm_recovery_enabled");
            entity.Property(config => config.CloudBootstrapEnabled).HasColumnName("cloud_bootstrap_enabled");
            entity.Property(config => config.SupportEnabled).HasColumnName("support_enabled");
            entity.Property(config => config.SupportCallsEnabled).HasColumnName("support_calls_enabled");
            entity.Property(config => config.SupportCallsEmergencyDisabled).HasColumnName("support_calls_emergency_disabled");
            entity.Property(config => config.ChatAIEnabled).HasColumnName("chat_ai_enabled");
            entity.Property(config => config.KnowledgeBaseEnabled).HasColumnName("knowledge_base_enabled");
            entity.Property(config => config.UpdatesTabEnabled).HasColumnName("updates_tab_enabled");
            entity.Property(config => config.FilesTabEnabled).HasColumnName("files_tab_enabled");
            entity.Property(config => config.MaintenanceBannerEnabled).HasColumnName("maintenance_banner_enabled");
            entity.Property(config => config.MaintenanceBannerMessage).HasColumnName("maintenance_banner_message").HasMaxLength(500);
            entity.Property(config => config.PublicDownloadPageEnabled).HasColumnName("public_download_page_enabled");
            entity.Property(config => config.PublicDownloadZeroTouchEnabled).HasColumnName("public_download_zero_touch_enabled");
            entity.Property(config => config.PublicDownloadTitle).HasColumnName("public_download_title").HasMaxLength(200);
            entity.Property(config => config.PublicDownloadDescription).HasColumnName("public_download_description").HasMaxLength(2000);
            entity.Property(config => config.AgentHomeTab).HasColumnName("agent_home_tab").HasMaxLength(64);
            entity.Property(config => config.ZeroTouchEnabled).HasColumnName("zero_touch_enabled");
            entity.Property(config => config.KnowledgeEmbeddingEnabled).HasColumnName("knowledge_embedding_enabled");
            entity.Property(config => config.McpToolCallsPerMinute).HasColumnName("mcp_tool_calls_per_minute");
            // Kill switches de feature (CFG-A).
            entity.Property(config => config.DepartmentAuthShadowMode).HasColumnName("department_auth_shadow_mode");
            entity.Property(config => config.PushEnabled).HasColumnName("push_enabled");
            entity.Property(config => config.WingetCatalogEnabled).HasColumnName("winget_catalog_enabled");
            entity.Property(config => config.RemoteAccessEnabled).HasColumnName("remote_access_enabled");
            entity.Property(config => config.RemoteAccessRecordingEnabled).HasColumnName("remote_access_recording_enabled");
            entity.Property(config => config.RemoteAccessRecordingAutoDeleteExpired).HasColumnName("remote_access_recording_auto_delete_expired");
            entity.Property(config => config.AutomaticLoggingEnabled).HasColumnName("automatic_logging_enabled");
            // Allowlist de proxy do acesso remoto (herdável) + flag que torna as
            // entradas GLOBAIS inertes até liberação explícita.
            entity.Property(config => config.RemoteProxyPolicyJson).HasColumnName("remote_proxy_policy_json");
            entity.Property(config => config.RemoteProxyGlobalEntriesEnabled).HasColumnName("remote_proxy_global_entries_enabled");
            // Política de WebRTC do acesso remoto (herdável) + kill switch.
            // Default "{}"/false = todo o tráfego pelo NATS (comportamento atual).
            entity.Property(config => config.RemoteAccessWebRtcPolicyJson).HasColumnName("remote_access_webrtc_policy_json");
            entity.Property(config => config.RemoteAccessWebRtcEnabled).HasColumnName("remote_access_webrtc_enabled");
            entity.Property(config => config.OpenTelemetryEnabled).HasColumnName("open_telemetry_enabled");
            entity.Property(config => config.MigrationsRunOnStartup).HasColumnName("migrations_run_on_startup");
            entity.Property(config => config.RealtimeContractMode).HasColumnName("realtime_contract_mode").HasMaxLength(16);
            entity.Property(config => config.AppStorePolicy).HasColumnName("app_store_policy").HasConversion<int>();
            entity.Property(config => config.InventoryIntervalHours).HasColumnName("inventory_interval_hours");
            entity.Property(config => config.AgentUpdatePolicyJson).HasColumnName("agent_update_policy_json");
            entity.Property(config => config.MaintenanceWindowJson).HasColumnName("maintenance_window_json").HasColumnType("jsonb");
            entity.Property(config => config.McpToolPolicyJson).HasColumnName("mcp_tool_policy_json").HasColumnType("jsonb");
            entity.Property(config => config.AgentHeartbeatIntervalSeconds).HasColumnName("agent_heartbeat_interval_seconds");
            entity.Property(config => config.AgentOnlineGraceSeconds).HasColumnName("agent_online_grace_seconds");
            entity.Property(config => config.BrandingSettingsJson).HasColumnName("branding_settings_json");
            entity.Property(config => config.AIIntegrationSettingsJson).HasColumnName("ai_integration_settings_json");
            entity.Property(config => config.NatsEnabled).HasColumnName("nats_enabled");
            entity.Property(config => config.NatsAuthEnabled).HasColumnName("nats_auth_enabled");
            entity.Property(config => config.NatsAgentJwtTtlMinutes).HasColumnName("nats_agent_jwt_ttl_minutes");
            entity.Property(config => config.NatsUserJwtTtlMinutes).HasColumnName("nats_user_jwt_ttl_minutes");
            entity.Property(config => config.NatsUseScopedSubjects).HasColumnName("nats_use_scoped_subjects");
            entity.Property(config => config.NatsServerHostInternal).HasColumnName("nats_server_host_internal");
            entity.Property(config => config.NatsServerHostExternal).HasColumnName("nats_server_host_external");
            entity.Property(config => config.NatsUseWssExternal).HasColumnName("nats_use_wss_external");
            entity.Property(config => config.NatsWebSocketExternalUrl).HasColumnName("nats_web_socket_external_url");
            entity.Property(config => config.ReportingSettingsJson).HasColumnName("reporting_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.RetentionSettingsJson).HasColumnName("retention_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.SensorsSettingsJson).HasColumnName("sensors_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.TicketAttachmentSettingsJson).HasColumnName("ticket_attachment_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.BackgroundProcessingSettingsJson).HasColumnName("background_processing_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.ObjectStorageBucketName).HasColumnName("object_storage_bucket_name");
            entity.Property(config => config.ObjectStorageEndpoint).HasColumnName("object_storage_endpoint");
            entity.Property(config => config.ObjectStorageInternal).HasColumnName("object_storage_internal");
            entity.Property(config => config.AttachmentCommentMaxFileSizeBytes).HasColumnName("attachment_comment_max_file_size_bytes");
            entity.Property(config => config.AttachmentCommentAllowedContentTypes).HasColumnName("attachment_comment_allowed_content_types");
            entity.Property(config => config.AttachmentTicketMaxFileSizeBytes).HasColumnName("attachment_ticket_max_file_size_bytes");
            entity.Property(config => config.AttachmentTicketAllowedContentTypes).HasColumnName("attachment_ticket_allowed_content_types");
            entity.Property(config => config.AttachmentTicketTotalQuotaBytes).HasColumnName("attachment_ticket_total_quota_bytes");
            entity.Property(config => config.ObjectStorageRegion).HasColumnName("object_storage_region");
            entity.Property(config => config.ObjectStorageAccessKey).HasColumnName("object_storage_access_key");
            entity.Property(config => config.ObjectStorageSecretKey).HasColumnName("object_storage_secret_key");
            entity.Property(config => config.ObjectStorageUrlTtlHours).HasColumnName("object_storage_url_ttl_hours");
            entity.Property(config => config.ObjectStorageUsePathStyle).HasColumnName("object_storage_use_path_style");
            entity.Property(config => config.ObjectStorageSslVerify).HasColumnName("object_storage_ssl_verify");
            entity.Property(config => config.LockedFieldsJson).HasColumnName("locked_fields_json");
            entity.Property(config => config.AutoTicketPolicyJson).HasColumnName("auto_ticket_policy_json").HasColumnType("jsonb");
            entity.Property(config => config.RemoteConsentMode).HasColumnName("remote_consent_mode").HasConversion<int>();
            entity.Property(config => config.RemoteConsentTimeoutSeconds).HasColumnName("remote_consent_timeout_seconds");
            entity.Property(config => config.RemoteConsentTimeoutAction).HasColumnName("remote_consent_timeout_action").HasConversion<int>();
            entity.Property(config => config.RemoteConsentShowBanner).HasColumnName("remote_consent_show_banner");
            entity.Property(config => config.RemoteConsentMessage).HasColumnName("remote_consent_message").HasMaxLength(500);
            entity.Property(config => config.RemoteConsentBannerText).HasColumnName("remote_consent_banner_text").HasMaxLength(500);
            // ── Envio de e-mail (SMTP) — servidor é a base da herança ──
            // Blob em jsonb (mesmo tratamento de maintenance_window_json). Os
            // segredos NÃO estão dentro dele: ficam nas três colunas cifradas
            // abaixo, para não vazarem em export/import nem em log de blob.
            entity.Property(config => config.EmailEnabled).HasColumnName("email_enabled");
            entity.Property(config => config.EmailSettingsJson).HasColumnName("email_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailTestModeEnabled).HasColumnName("email_test_mode_enabled");
            entity.Property(config => config.EmailTestRecipients).HasColumnName("email_test_recipients").HasMaxLength(2000);
            entity.Property(config => config.EmailDefaultFromAddress).HasColumnName("email_default_from_address").HasMaxLength(320);
            entity.Property(config => config.EmailRateLimitPerMinute).HasColumnName("email_rate_limit_per_minute");
            entity.Property(config => config.EmailAllowInsecureTransport).HasColumnName("email_allow_insecure_transport");
            entity.Property(config => config.EmailUsernameEncrypted).HasColumnName("email_username_encrypted");
            entity.Property(config => config.EmailPasswordEncrypted).HasColumnName("email_password_encrypted");
            entity.Property(config => config.EmailApiTokenEncrypted).HasColumnName("email_api_token_encrypted");
            entity.Property(config => config.TicketEmailSettingsJson).HasColumnName("ticket_email_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailInboundSettingsJson).HasColumnName("email_inbound_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailInboundUsernameEncrypted).HasColumnName("email_inbound_username_encrypted");
            entity.Property(config => config.EmailInboundPasswordEncrypted).HasColumnName("email_inbound_password_encrypted");
            entity.Property(config => config.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(config => config.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(config => config.CreatedBy).HasColumnName("created_by").HasMaxLength(256);
            entity.Property(config => config.UpdatedBy).HasColumnName("updated_by").HasMaxLength(256);
            entity.Property(config => config.Version).HasColumnName("version");
            entity.Property(config => config.CurrentEmbeddingDimensions).HasColumnName("current_embedding_dimensions");
        });

        modelBuilder.Entity<ClientConfiguration>(entity =>
        {
            entity.ToTable("client_configurations");
            entity.HasKey(config => config.Id);
            entity.HasIndex(config => config.ClientId).IsUnique();

            entity.Property(config => config.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(config => config.ClientId).HasColumnName("client_id");
            entity.Property(config => config.RecoveryEnabled).HasColumnName("recovery_enabled");
            entity.Property(config => config.DiscoveryEnabled).HasColumnName("discovery_enabled");
            entity.Property(config => config.P2PFilesEnabled).HasColumnName("p2p_files_enabled");
            entity.Property(config => config.TpmRecoveryEnabled).HasColumnName("tpm_recovery_enabled");
            entity.Property(config => config.CloudBootstrapEnabled).HasColumnName("cloud_bootstrap_enabled");
            entity.Property(config => config.SupportEnabled).HasColumnName("support_enabled");
            entity.Property(config => config.SupportCallsEnabled).HasColumnName("support_calls_enabled");
            entity.Property(config => config.ChatAIEnabled).HasColumnName("chat_ai_enabled");
            entity.Property(config => config.KnowledgeBaseEnabled).HasColumnName("knowledge_base_enabled");
            entity.Property(config => config.UpdatesTabEnabled).HasColumnName("updates_tab_enabled");
            entity.Property(config => config.FilesTabEnabled).HasColumnName("files_tab_enabled");
            entity.Property(config => config.MaintenanceBannerEnabled).HasColumnName("maintenance_banner_enabled");
            entity.Property(config => config.MaintenanceBannerMessage).HasColumnName("maintenance_banner_message").HasMaxLength(500);
            entity.Property(config => config.AgentHomeTab).HasColumnName("agent_home_tab").HasMaxLength(64);
            entity.Property(config => config.ZeroTouchEnabled).HasColumnName("zero_touch_enabled");
            entity.Property(config => config.KnowledgeEmbeddingEnabled).HasColumnName("knowledge_embedding_enabled");
            entity.Property(config => config.McpToolCallsPerMinute).HasColumnName("mcp_tool_calls_per_minute");
            // Kill switches de feature herdáveis (CFG-A). OpenTelemetryEnabled,
            // MigrationsRunOnStartup e RealtimeContractMode NÃO existem aqui: são
            // do servidor inteiro.
            entity.Property(config => config.DepartmentAuthShadowMode).HasColumnName("department_auth_shadow_mode");
            entity.Property(config => config.PushEnabled).HasColumnName("push_enabled");
            entity.Property(config => config.WingetCatalogEnabled).HasColumnName("winget_catalog_enabled");
            entity.Property(config => config.RemoteAccessEnabled).HasColumnName("remote_access_enabled");
            entity.Property(config => config.RemoteAccessRecordingEnabled).HasColumnName("remote_access_recording_enabled");
            entity.Property(config => config.RemoteAccessRecordingAutoDeleteExpired).HasColumnName("remote_access_recording_auto_delete_expired");
            entity.Property(config => config.AutomaticLoggingEnabled).HasColumnName("automatic_logging_enabled");
            // Allowlist de proxy do acesso remoto (null = herda do servidor).
            // A flag de entradas globais NÃO existe aqui: ela é só do servidor.
            entity.Property(config => config.RemoteProxyPolicyJson).HasColumnName("remote_proxy_policy_json");
            // Política de WebRTC (null = herda do servidor) + kill switch herdável.
            entity.Property(config => config.RemoteAccessWebRtcPolicyJson).HasColumnName("remote_access_webrtc_policy_json");
            entity.Property(config => config.RemoteAccessWebRtcEnabled).HasColumnName("remote_access_webrtc_enabled");
            entity.Property(config => config.AppStorePolicy).HasColumnName("app_store_policy").HasConversion<int?>();
            entity.Property(config => config.AIIntegrationSettingsJson).HasColumnName("ai_integration_settings_json");
            entity.Property(config => config.BackgroundProcessingSettingsJson).HasColumnName("background_processing_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.InventoryIntervalHours).HasColumnName("inventory_interval_hours");
            entity.Property(config => config.AgentUpdatePolicyJson).HasColumnName("agent_update_policy_json");
            entity.Property(config => config.MaintenanceWindowJson).HasColumnName("maintenance_window_json").HasColumnType("jsonb");
            entity.Property(config => config.McpToolPolicyJson).HasColumnName("mcp_tool_policy_json").HasColumnType("jsonb");
            entity.Property(config => config.AgentHeartbeatIntervalSeconds).HasColumnName("agent_heartbeat_interval_seconds");
            entity.Property(config => config.AgentOnlineGraceSeconds).HasColumnName("agent_online_grace_seconds");
            entity.Property(config => config.LockedFieldsJson).HasColumnName("locked_fields_json");
            entity.Property(config => config.AutoTicketPolicyJson).HasColumnName("auto_ticket_policy_json").HasColumnType("jsonb");
            entity.Property(config => config.RemoteConsentMode).HasColumnName("remote_consent_mode").HasConversion<int?>();
            entity.Property(config => config.RemoteConsentTimeoutSeconds).HasColumnName("remote_consent_timeout_seconds");
            entity.Property(config => config.RemoteConsentTimeoutAction).HasColumnName("remote_consent_timeout_action").HasConversion<int?>();
            entity.Property(config => config.RemoteConsentShowBanner).HasColumnName("remote_consent_show_banner");
            entity.Property(config => config.RemoteConsentMessage).HasColumnName("remote_consent_message").HasMaxLength(500);
            entity.Property(config => config.RemoteConsentBannerText).HasColumnName("remote_consent_banner_text").HasMaxLength(500);
            // ── Envio de e-mail (SMTP) — tudo NULLABLE: null = herda servidor ──
            entity.Property(config => config.EmailEnabled).HasColumnName("email_enabled");
            entity.Property(config => config.EmailSettingsJson).HasColumnName("email_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailTestModeEnabled).HasColumnName("email_test_mode_enabled");
            entity.Property(config => config.EmailTestRecipients).HasColumnName("email_test_recipients").HasMaxLength(2000);
            entity.Property(config => config.EmailDefaultFromAddress).HasColumnName("email_default_from_address").HasMaxLength(320);
            entity.Property(config => config.EmailRateLimitPerMinute).HasColumnName("email_rate_limit_per_minute");
            entity.Property(config => config.EmailAllowInsecureTransport).HasColumnName("email_allow_insecure_transport");
            entity.Property(config => config.EmailUsernameEncrypted).HasColumnName("email_username_encrypted");
            entity.Property(config => config.EmailPasswordEncrypted).HasColumnName("email_password_encrypted");
            entity.Property(config => config.EmailApiTokenEncrypted).HasColumnName("email_api_token_encrypted");
            entity.Property(config => config.TicketEmailSettingsJson).HasColumnName("ticket_email_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailInboundSettingsJson).HasColumnName("email_inbound_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailInboundUsernameEncrypted).HasColumnName("email_inbound_username_encrypted");
            entity.Property(config => config.EmailInboundPasswordEncrypted).HasColumnName("email_inbound_password_encrypted");
            entity.Property(config => config.ClientPortalEnabled).HasColumnName("client_portal_enabled");
            entity.Property(config => config.AgentUserAuthMode).HasColumnName("agent_user_auth_mode").HasMaxLength(24);
            entity.Property(config => config.AdAgentAssertionEnabled).HasColumnName("ad_agent_assertion_enabled");
            entity.Property(config => config.AdAllowedDomains).HasColumnName("ad_allowed_domains").HasColumnType("text");
            entity.Property(config => config.RequireStrongSsoForApprovals).HasColumnName("require_strong_sso_for_approvals");
            entity.Property(config => config.AgentSilentSsoEnabled).HasColumnName("agent_silent_sso_enabled");
            entity.Property(config => config.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(config => config.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(config => config.CreatedBy).HasColumnName("created_by").HasMaxLength(256);
            entity.Property(config => config.UpdatedBy).HasColumnName("updated_by").HasMaxLength(256);
            entity.Property(config => config.Version).HasColumnName("version");

            entity.HasOne<Client>().WithMany().HasForeignKey(config => config.ClientId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SiteConfiguration>(entity =>
        {
            entity.ToTable("site_configurations");
            entity.HasKey(config => config.Id);
            entity.HasIndex(config => config.SiteId).IsUnique();

            entity.Property(config => config.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(config => config.SiteId).HasColumnName("site_id");
            entity.Property(config => config.ClientId).HasColumnName("client_id");
            entity.Property(config => config.RecoveryEnabled).HasColumnName("recovery_enabled");
            entity.Property(config => config.DiscoveryEnabled).HasColumnName("discovery_enabled");
            entity.Property(config => config.P2PFilesEnabled).HasColumnName("p2p_files_enabled");
            entity.Property(config => config.TpmRecoveryEnabled).HasColumnName("tpm_recovery_enabled");
            entity.Property(config => config.SupportEnabled).HasColumnName("support_enabled");
            entity.Property(config => config.SupportCallsEnabled).HasColumnName("support_calls_enabled");
            entity.Property(config => config.ChatAIEnabled).HasColumnName("chat_ai_enabled");
            entity.Property(config => config.KnowledgeBaseEnabled).HasColumnName("knowledge_base_enabled");
            entity.Property(config => config.UpdatesTabEnabled).HasColumnName("updates_tab_enabled");
            entity.Property(config => config.FilesTabEnabled).HasColumnName("files_tab_enabled");
            entity.Property(config => config.MaintenanceBannerEnabled).HasColumnName("maintenance_banner_enabled");
            entity.Property(config => config.MaintenanceBannerMessage).HasColumnName("maintenance_banner_message").HasMaxLength(500);
            entity.Property(config => config.AgentHomeTab).HasColumnName("agent_home_tab").HasMaxLength(64);
            entity.Property(config => config.ZeroTouchEnabled).HasColumnName("zero_touch_enabled");
            entity.Property(config => config.KnowledgeEmbeddingEnabled).HasColumnName("knowledge_embedding_enabled");
            entity.Property(config => config.McpToolCallsPerMinute).HasColumnName("mcp_tool_calls_per_minute");
            // Kill switches de feature herdáveis (CFG-A) — mesmos do cliente.
            entity.Property(config => config.DepartmentAuthShadowMode).HasColumnName("department_auth_shadow_mode");
            entity.Property(config => config.PushEnabled).HasColumnName("push_enabled");
            entity.Property(config => config.WingetCatalogEnabled).HasColumnName("winget_catalog_enabled");
            entity.Property(config => config.RemoteAccessEnabled).HasColumnName("remote_access_enabled");
            entity.Property(config => config.RemoteAccessRecordingEnabled).HasColumnName("remote_access_recording_enabled");
            entity.Property(config => config.RemoteAccessRecordingAutoDeleteExpired).HasColumnName("remote_access_recording_auto_delete_expired");
            entity.Property(config => config.AutomaticLoggingEnabled).HasColumnName("automatic_logging_enabled");
            // Allowlist de proxy do acesso remoto (null = herda de cliente/servidor).
            entity.Property(config => config.RemoteProxyPolicyJson).HasColumnName("remote_proxy_policy_json");
            // Política de WebRTC (null = herda de cliente/servidor) + kill switch.
            entity.Property(config => config.RemoteAccessWebRtcPolicyJson).HasColumnName("remote_access_webrtc_policy_json");
            entity.Property(config => config.RemoteAccessWebRtcEnabled).HasColumnName("remote_access_webrtc_enabled");
            entity.Property(config => config.AppStorePolicy).HasColumnName("app_store_policy").HasConversion<int?>();
            entity.Property(config => config.AIIntegrationSettingsJson).HasColumnName("ai_integration_settings_json");
            entity.Property(config => config.InventoryIntervalHours).HasColumnName("inventory_interval_hours");
            entity.Property(config => config.AgentUpdatePolicyJson).HasColumnName("agent_update_policy_json");
            entity.Property(config => config.MaintenanceWindowJson).HasColumnName("maintenance_window_json").HasColumnType("jsonb");
            entity.Property(config => config.McpToolPolicyJson).HasColumnName("mcp_tool_policy_json").HasColumnType("jsonb");
            entity.Property(config => config.AgentOnlineGraceSeconds).HasColumnName("agent_online_grace_seconds");
            entity.Property(config => config.Timezone).HasColumnName("timezone").HasMaxLength(100);
            entity.Property(config => config.Location).HasColumnName("location").HasMaxLength(500);
            entity.Property(config => config.ContactPerson).HasColumnName("contact_person").HasMaxLength(256);
            entity.Property(config => config.ContactEmail).HasColumnName("contact_email").HasMaxLength(256);
            entity.Property(config => config.LockedFieldsJson).HasColumnName("locked_fields_json");
            entity.Property(config => config.AutoTicketPolicyJson).HasColumnName("auto_ticket_policy_json").HasColumnType("jsonb");
            entity.Property(config => config.RemoteConsentMode).HasColumnName("remote_consent_mode").HasConversion<int?>();
            entity.Property(config => config.RemoteConsentTimeoutSeconds).HasColumnName("remote_consent_timeout_seconds");
            entity.Property(config => config.RemoteConsentTimeoutAction).HasColumnName("remote_consent_timeout_action").HasConversion<int?>();
            entity.Property(config => config.RemoteConsentShowBanner).HasColumnName("remote_consent_show_banner");
            entity.Property(config => config.RemoteConsentMessage).HasColumnName("remote_consent_message").HasMaxLength(500);
            entity.Property(config => config.RemoteConsentBannerText).HasColumnName("remote_consent_banner_text").HasMaxLength(500);
            // ── Envio de e-mail (SMTP) — tudo NULLABLE: null = herda servidor ──
            entity.Property(config => config.EmailEnabled).HasColumnName("email_enabled");
            entity.Property(config => config.EmailSettingsJson).HasColumnName("email_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailTestModeEnabled).HasColumnName("email_test_mode_enabled");
            entity.Property(config => config.EmailTestRecipients).HasColumnName("email_test_recipients").HasMaxLength(2000);
            entity.Property(config => config.EmailDefaultFromAddress).HasColumnName("email_default_from_address").HasMaxLength(320);
            entity.Property(config => config.EmailRateLimitPerMinute).HasColumnName("email_rate_limit_per_minute");
            entity.Property(config => config.EmailAllowInsecureTransport).HasColumnName("email_allow_insecure_transport");
            entity.Property(config => config.EmailUsernameEncrypted).HasColumnName("email_username_encrypted");
            entity.Property(config => config.EmailPasswordEncrypted).HasColumnName("email_password_encrypted");
            entity.Property(config => config.EmailApiTokenEncrypted).HasColumnName("email_api_token_encrypted");
            entity.Property(config => config.TicketEmailSettingsJson).HasColumnName("ticket_email_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailInboundSettingsJson).HasColumnName("email_inbound_settings_json").HasColumnType("jsonb");
            entity.Property(config => config.EmailInboundUsernameEncrypted).HasColumnName("email_inbound_username_encrypted");
            entity.Property(config => config.EmailInboundPasswordEncrypted).HasColumnName("email_inbound_password_encrypted");
            entity.Property(config => config.ClientPortalEnabled).HasColumnName("client_portal_enabled");
            entity.Property(config => config.AgentUserAuthMode).HasColumnName("agent_user_auth_mode").HasMaxLength(24);
            entity.Property(config => config.AdAgentAssertionEnabled).HasColumnName("ad_agent_assertion_enabled");
            entity.Property(config => config.AdAllowedDomains).HasColumnName("ad_allowed_domains").HasColumnType("text");
            entity.Property(config => config.RequireStrongSsoForApprovals).HasColumnName("require_strong_sso_for_approvals");
            entity.Property(config => config.AgentSilentSsoEnabled).HasColumnName("agent_silent_sso_enabled");
            entity.Property(config => config.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(config => config.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(config => config.CreatedBy).HasColumnName("created_by").HasMaxLength(256);
            entity.Property(config => config.UpdatedBy).HasColumnName("updated_by").HasMaxLength(256);
            entity.Property(config => config.Version).HasColumnName("version");

            entity.HasOne<Site>().WithMany().HasForeignKey(config => config.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Client>().WithMany().HasForeignKey(config => config.ClientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ConfigurationAudit>(entity =>
        {
            entity.ToTable("configuration_audits");
            entity.HasKey(audit => audit.Id);
            entity.HasIndex(audit => new { audit.EntityType, audit.EntityId, audit.ChangedAt }).HasDatabaseName("ix_configuration_audits_entity");

            entity.Property(audit => audit.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(audit => audit.EntityType).HasColumnName("entity_type").HasConversion<string>().HasMaxLength(50);
            entity.Property(audit => audit.EntityId).HasColumnName("entity_id");
            entity.Property(audit => audit.FieldName).HasColumnName("field_name").HasMaxLength(256);
            entity.Property(audit => audit.OldValue).HasColumnName("old_value");
            entity.Property(audit => audit.NewValue).HasColumnName("new_value");
            entity.Property(audit => audit.Reason).HasColumnName("reason").HasMaxLength(1000);
            entity.Property(audit => audit.ChangedBy).HasColumnName("changed_by").HasMaxLength(256);
            entity.Property(audit => audit.ChangedAt).HasColumnName("changed_at").HasColumnType("timestamptz");
            entity.Property(audit => audit.IpAddress).HasColumnName("ip_address").HasMaxLength(64);
            entity.Property(audit => audit.EntityVersion).HasColumnName("entity_version");
            entity.Property(audit => audit.PrevHash).HasColumnName("prev_hash");
            entity.Property(audit => audit.EntryHash).HasColumnName("entry_hash");
        });
    }
}
