using System.Data;
using System.Linq.Expressions;
using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Pgvector.EntityFrameworkCore;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Entities.Security;
using System.Text;

namespace Discovery.Infrastructure.Data;

public partial class DiscoveryDbContext(DbContextOptions<DiscoveryDbContext> options) : DbContext(options)
{
    /// <summary>
    /// Converte uma coluna jsonb para text no PostgreSQL (CAST(col AS text))
    /// para permitir operações textuais como ILIKE. Em providers em memória,
    /// devolve a própria string.
    /// </summary>
    public static string? JsonbAsText(string? jsonb) => jsonb;

    public DbSet<Client> Clients => Set<Client>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentCommand> AgentCommands => Set<AgentCommand>();
    public DbSet<AgentHardwareInfo> AgentHardwareInfos => Set<AgentHardwareInfo>();
    public DbSet<AgentToken> AgentTokens => Set<AgentToken>();

    // Inventário de Windows Server (roles, RAID/BMC, Hyper-V, cluster, Storage/RDS).
    public DbSet<AgentWindowsRole> AgentWindowsRoles => Set<AgentWindowsRole>();
    public DbSet<AgentRaidController> AgentRaidControllers => Set<AgentRaidController>();
    public DbSet<AgentVirtualMachine> AgentVirtualMachines => Set<AgentVirtualMachine>();
    public DbSet<AgentCluster> AgentClusters => Set<AgentCluster>();
    public DbSet<AgentStoragePool> AgentStoragePools => Set<AgentStoragePool>();
    public DbSet<AgentRdsSession> AgentRdsSessions => Set<AgentRdsSession>();
    public DbSet<ConfigurationAudit> ConfigurationAudits => Set<ConfigurationAudit>();
    public DbSet<ClientConfiguration> ClientConfigurations => Set<ClientConfiguration>();
    public DbSet<DeployToken> DeployTokens => Set<DeployToken>();
    public DbSet<EntityNote> EntityNotes => Set<EntityNote>();
    public DbSet<LogEntry> Logs => Set<LogEntry>();
    public DbSet<ServerConfiguration> ServerConfigurations => Set<ServerConfiguration>();
    public DbSet<SiteConfiguration> SiteConfigurations => Set<SiteConfiguration>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<TicketComment> TicketComments => Set<TicketComment>();
    public DbSet<TicketAiSummary> TicketAiSummaries => Set<TicketAiSummary>();
    public DbSet<TicketAccessLink> TicketAccessLinks => Set<TicketAccessLink>();
    public DbSet<TicketEmailPendingEvent> TicketEmailPendingEvents => Set<TicketEmailPendingEvent>();
    public DbSet<EmailInboundLog> EmailInboundLogs => Set<EmailInboundLog>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<WorkflowState> WorkflowStates => Set<WorkflowState>();
    public DbSet<WorkflowTransition> WorkflowTransitions => Set<WorkflowTransition>();
    public DbSet<SoftwareCatalog> SoftwareCatalogs => Set<SoftwareCatalog>();
    public DbSet<AgentSoftwareInventory> AgentSoftwareInventories => Set<AgentSoftwareInventory>();

    // New DbSets for ticket enhancements
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<WorkflowProfile> WorkflowProfiles => Set<WorkflowProfile>();
    public DbSet<TicketActivityLog> TicketActivityLogs => Set<TicketActivityLog>();
    public DbSet<TicketSavedView> TicketSavedViews => Set<TicketSavedView>();
    public DbSet<ReportTemplate> ReportTemplates => Set<ReportTemplate>();
    public DbSet<ReportTemplateHistory> ReportTemplateHistories => Set<ReportTemplateHistory>();
    public DbSet<ReportExecution> ReportExecutions => Set<ReportExecution>();
    public DbSet<ReportSchedule> ReportSchedules => Set<ReportSchedule>();
    public DbSet<ReportExplorer> ReportExplorers => Set<ReportExplorer>();
    public DbSet<DisplayDevice> DisplayDevices => Set<DisplayDevice>();
    public DbSet<DisplayPairingCode> DisplayPairingCodes => Set<DisplayPairingCode>();

    // CMDB (Onda 2)
    public DbSet<Asset> Assets => Set<Asset>();
    public DbSet<AssetExpirationAlert> AssetExpirationAlerts => Set<AssetExpirationAlert>();
    public DbSet<AssetTicketLink> AssetTicketLinks => Set<AssetTicketLink>();

    // Mini-PSA (Onda 2)
    public DbSet<ClientContract> ClientContracts => Set<ClientContract>();
    public DbSet<ClientHourPack> ClientHourPacks => Set<ClientHourPack>();
    public DbSet<ClientHourBankLedger> ClientHourBankLedgers => Set<ClientHourBankLedger>();
    public DbSet<WorklogClosing> WorklogClosings => Set<WorklogClosing>();
    public DbSet<WorklogClosingItem> WorklogClosingItems => Set<WorklogClosingItem>();

    // Probe SNMP / Rede (Onda 3)
    public DbSet<SiteNetworkProbeConfig> SiteNetworkProbeConfigs => Set<SiteNetworkProbeConfig>();
    public DbSet<NetworkCredentialProfile> NetworkCredentialProfiles => Set<NetworkCredentialProfile>();
    public DbSet<NetworkDiscoveryCandidate> NetworkDiscoveryCandidates => Set<NetworkDiscoveryCandidate>();
    public DbSet<NetworkDevice> NetworkDevices => Set<NetworkDevice>();
    public DbSet<NetworkDeviceInterface> NetworkDeviceInterfaces => Set<NetworkDeviceInterface>();
    public DbSet<NetworkMetricSample> NetworkMetricSamples => Set<NetworkMetricSample>();
    public DbSet<NetworkMetricRollup> NetworkMetricRollups => Set<NetworkMetricRollup>();
    public DbSet<NetworkDeviceEvent> NetworkDeviceEvents => Set<NetworkDeviceEvent>();
    public DbSet<AppNotification> AppNotifications => Set<AppNotification>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();

    // AI Chat & MCP
    public DbSet<AiChatSession> AiChatSessions => Set<AiChatSession>();
    public DbSet<AiChatMessage> AiChatMessages => Set<AiChatMessage>();
    public DbSet<AiChatJob> AiChatJobs => Set<AiChatJob>();
    public DbSet<McpToolPolicy> McpToolPolicies => Set<McpToolPolicy>();
    public DbSet<McpToolAuditLog> McpToolAuditLogs => Set<McpToolAuditLog>();
    public DbSet<AppApprovalRule> AppApprovalRules => Set<AppApprovalRule>();
    public DbSet<AppApprovalAudit> AppApprovalAudits => Set<AppApprovalAudit>();
    public DbSet<AutomationScriptDefinition> AutomationScriptDefinitions => Set<AutomationScriptDefinition>();
    public DbSet<AutomationScriptAudit> AutomationScriptAudits => Set<AutomationScriptAudit>();
    public DbSet<AutomationTaskDefinition> AutomationTaskDefinitions => Set<AutomationTaskDefinition>();
    public DbSet<AutomationTaskAudit> AutomationTaskAudits => Set<AutomationTaskAudit>();
    public DbSet<AutomationExecutionReport> AutomationExecutionReports => Set<AutomationExecutionReport>();
    public DbSet<SyncPingDelivery> SyncPingDeliveries => Set<SyncPingDelivery>();
    public DbSet<AgentRelease> AgentReleases => Set<AgentRelease>();
    public DbSet<AgentReleaseArtifact> AgentReleaseArtifacts => Set<AgentReleaseArtifact>();
    public DbSet<AgentUpdateEvent> AgentUpdateEvents => Set<AgentUpdateEvent>();
    public DbSet<AgentUpdateBuild> AgentUpdateBuilds => Set<AgentUpdateBuild>();
    public DbSet<AppPackage> AppPackages => Set<AppPackage>();
    public DbSet<AgentLabelRule> AgentLabelRules => Set<AgentLabelRule>();
    public DbSet<AgentLabel> AgentLabels => Set<AgentLabel>();
    public DbSet<AgentLabelRuleMatch> AgentLabelRuleMatches => Set<AgentLabelRuleMatch>();
    public DbSet<AgentLabelRuleVersion> AgentLabelRuleVersions => Set<AgentLabelRuleVersion>();
    public DbSet<AgentLabelProtectedLabel> AgentLabelProtectedLabels => Set<AgentLabelProtectedLabel>();
    public DbSet<AgentLabelChangeLog> AgentLabelChangeLogs => Set<AgentLabelChangeLog>();
    public DbSet<AgentLabelSuppression> AgentLabelSuppressions => Set<AgentLabelSuppression>();
    public DbSet<CustomFieldDefinition> CustomFieldDefinitions => Set<CustomFieldDefinition>();
    public DbSet<CustomFieldValue> CustomFieldValues => Set<CustomFieldValue>();
    public DbSet<CustomFieldExecutionAccess> CustomFieldExecutionAccesses => Set<CustomFieldExecutionAccess>();
    public DbSet<CustomFieldTemplate> CustomFieldTemplates => Set<CustomFieldTemplate>();

    // Auto Ticket
    public DbSet<AutoTicketRule> AutoTicketRules => Set<AutoTicketRule>();
    public DbSet<AutoTicketRuleExecution> AutoTicketRuleExecutions => Set<AutoTicketRuleExecution>();
    public DbSet<AlertCorrelationLock> AlertCorrelationLocks => Set<AlertCorrelationLock>();
    public DbSet<AgentMonitoringEvent> AgentMonitoringEvents => Set<AgentMonitoringEvent>();
    public DbSet<AutoTicketSuggestion> AutoTicketSuggestions => Set<AutoTicketSuggestion>();

    // Sensores (monitoramento: estado + séries + eventos)
    public DbSet<SensorDefinition> SensorDefinitions => Set<SensorDefinition>();
    public DbSet<AgentSensorState> AgentSensorStates => Set<AgentSensorState>();
    public DbSet<AgentSensorSample> AgentSensorSamples => Set<AgentSensorSample>();
    public DbSet<AgentSensorRollup> AgentSensorRollups => Set<AgentSensorRollup>();
    public DbSet<AgentSensorEvent> AgentSensorEvents => Set<AgentSensorEvent>();

    // Agent Alerts (PSADT)
    public DbSet<AgentAlertDefinition> AgentAlertDefinitions => Set<AgentAlertDefinition>();
    public DbSet<TicketAlertRule> TicketAlertRules => Set<TicketAlertRule>();
    public DbSet<TicketEscalationRule> TicketEscalationRules => Set<TicketEscalationRule>();
    public DbSet<TicketWatcher> TicketWatchers => Set<TicketWatcher>();
    public DbSet<TicketAutomationLink> TicketAutomationLinks => Set<TicketAutomationLink>();
    public DbSet<SlaCalendar> SlaCalendars => Set<SlaCalendar>();
    public DbSet<SlaCalendarHoliday> SlaCalendarHolidays => Set<SlaCalendarHoliday>();

    // Gerenciador de patches do Windows (WUA)
    public DbSet<AgentWindowsUpdate> AgentWindowsUpdates => Set<AgentWindowsUpdate>();
    public DbSet<AgentWindowsUpdateSnapshot> AgentWindowsUpdateSnapshots => Set<AgentWindowsUpdateSnapshot>();
    public DbSet<PatchApproval> PatchApprovals => Set<PatchApproval>();
    public DbSet<PatchApprovalAudit> PatchApprovalAudits => Set<PatchApprovalAudit>();
    public DbSet<PatchPolicy> PatchPolicies => Set<PatchPolicy>();
    public DbSet<PatchOsState> PatchOsStates => Set<PatchOsState>();
    public DbSet<PatchRing> PatchRings => Set<PatchRing>();
    public DbSet<PatchRingRollout> PatchRingRollouts => Set<PatchRingRollout>();
    public DbSet<PatchRingRolloutAudit> PatchRingRolloutAudits => Set<PatchRingRolloutAudit>();
    public DbSet<PatchPackagePin> PatchPackagePins => Set<PatchPackagePin>();

    // Knowledge Base
    public DbSet<KnowledgeArticle> KnowledgeArticles => Set<KnowledgeArticle>();
    public DbSet<KnowledgeArticlePage> KnowledgeArticlePages => Set<KnowledgeArticlePage>();
    public DbSet<KnowledgeArticleChunk> KnowledgeArticleChunks => Set<KnowledgeArticleChunk>();
    public DbSet<KnowledgeArticleVersion> KnowledgeArticleVersions => Set<KnowledgeArticleVersion>();
    public DbSet<TicketKnowledgeLink> TicketKnowledgeLinks => Set<TicketKnowledgeLink>();
    public DbSet<TicketMergeRecord> TicketMergeRecords => Set<TicketMergeRecord>();
    public DbSet<TicketRelation> TicketRelations => Set<TicketRelation>();
    public DbSet<TicketWorklog> TicketWorklogs => Set<TicketWorklog>();
    public DbSet<TicketApproval> TicketApprovals => Set<TicketApproval>();
    public DbSet<TicketMacro> TicketMacros => Set<TicketMacro>();
    public DbSet<TicketTemplate> TicketTemplates => Set<TicketTemplate>();
    public DbSet<TicketAnswer> TicketAnswers => Set<TicketAnswer>();
    public DbSet<DepartmentMember> DepartmentMembers => Set<DepartmentMember>();
    public DbSet<NotificationChannel> NotificationChannels => Set<NotificationChannel>();
    public DbSet<KnowledgeEmbeddingQueueItem> KnowledgeEmbeddingQueueItems => Set<KnowledgeEmbeddingQueueItem>();

    // Triagem por IA na auto-atribuição
    public DbSet<TechnicianMetricsSnapshot> TechnicianMetricsSnapshots => Set<TechnicianMetricsSnapshot>();
    public DbSet<TicketAssignmentDecision> TicketAssignmentDecisions => Set<TicketAssignmentDecision>();
    public DbSet<AiAssignmentQueueItem> AiAssignmentQueueItems => Set<AiAssignmentQueueItem>();
    public DbSet<TechnicianSkillSuggestion> TechnicianSkillSuggestions => Set<TechnicianSkillSuggestion>();
    public DbSet<AiWeightSuggestion> AiWeightSuggestions => Set<AiWeightSuggestion>();

    // Ciclos agendados por escopo
    public DbSet<ProcessingScopeState> ProcessingScopeStates => Set<ProcessingScopeState>();

    // Hardware inventory (reports): SEM DbSets — M052 removeu as tabelas dedicadas
    // (disk_infos/network_adapter_infos/listening_port_infos/printer_infos) e nunca
    // houve migration para elas. Os datasets derivam do JSON em agent_hardware_info
    // (ReportHardwareDatasetTests); as classes DiskInfo/... são usadas apenas como
    // DTO (HardwareInventoryParser). Mapeá-las aqui faz o SchemaDriftHealthCheck
    // reportar /health 503 (incidente do update de 2026-10-31 16:25).

    // AI Provider Credentials
    public DbSet<AiProviderCredential> AiProviderCredentials => Set<AiProviderCredential>();

    // Object Storage & Attachments (genérico para qualquer escopo)
    public DbSet<Attachment> Attachments => Set<Attachment>();

    // Histórico persistido da manutenção física do banco
    public DbSet<DatabaseMaintenanceRun> DatabaseMaintenanceRuns => Set<DatabaseMaintenanceRun>();

    // Identity & Security
    public DbSet<User> Users => Set<User>();
    public DbSet<UserGroup> UserGroups => Set<UserGroup>();
    public DbSet<UserGroupMembership> UserGroupMemberships => Set<UserGroupMembership>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<UserGroupRole> UserGroupRoles => Set<UserGroupRole>();
    public DbSet<UserMfaKey> UserMfaKeys => Set<UserMfaKey>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<AuthAuditLog> AuthAuditLogs => Set<AuthAuditLog>();

    // P2P
    public DbSet<P2pAgentTelemetry> P2pAgentTelemetries => Set<P2pAgentTelemetry>();
    public DbSet<P2pArtifactPresence> P2pArtifactPresences => Set<P2pArtifactPresence>();
    public DbSet<P2pSeedPlan> P2pSeedPlans => Set<P2pSeedPlan>();
    public DbSet<P2pArtifactManifest> P2pArtifactManifests => Set<P2pArtifactManifest>();
    public DbSet<P2pPreloadCampaign> P2pPreloadCampaigns => Set<P2pPreloadCampaign>();

    // Remote Sessions (Acesso Remoto Nativo)
    public DbSet<RemoteSession> RemoteSessions => Set<RemoteSession>();
    public DbSet<RemoteSessionAudit> RemoteSessionAudits => Set<RemoteSessionAudit>();
    public DbSet<RemoteSessionRecording> RemoteSessionRecordings => Set<RemoteSessionRecording>();
    public DbSet<RemoteTerminalRecording> RemoteTerminalRecordings => Set<RemoteTerminalRecording>();

    // Chat de suporte vinculado ao chamado (Site <-> NATS <-> Agent)
    public DbSet<TicketChatSession> TicketChatSessions => Set<TicketChatSession>();
    public DbSet<TicketChatMessage> TicketChatMessages => Set<TicketChatMessage>();
    public DbSet<TicketChatMessageAttachment> TicketChatMessageAttachments => Set<TicketChatMessageAttachment>();
    public DbSet<TicketChatParticipant> TicketChatParticipants => Set<TicketChatParticipant>();
    public DbSet<SupportCall> SupportCalls => Set<SupportCall>();
    public DbSet<SupportCallParticipant> SupportCallParticipants => Set<SupportCallParticipant>();

    // Fila persistente / histórico de envio de e-mails
    public DbSet<EmailOutboxMessage> EmailOutboxMessages => Set<EmailOutboxMessage>();

    // Portal do Cliente & SSO
    public DbSet<ClientIdentityProvider> ClientIdentityProviders => Set<ClientIdentityProvider>();
    public DbSet<ClientUser> ClientUsers => Set<ClientUser>();
    public DbSet<ClientUserExternalIdentity> ClientUserExternalIdentities => Set<ClientUserExternalIdentity>();
    public DbSet<ClientUserSession> ClientUserSessions => Set<ClientUserSession>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureDateTimeConversion(modelBuilder);
        modelBuilder.HasPostgresExtension("vector");

        // Infrastructure
        ConfigureP2pEntities(modelBuilder);
        ConfigureIdentity(modelBuilder);

        // Domain entities (in domain order)
        ConfigureCoreEntities(modelBuilder);
        ConfigureInventory(modelBuilder);
        ConfigureTickets(modelBuilder);
        ConfigureIdempotency(modelBuilder);
        ConfigureKnowledge(modelBuilder);
        ConfigureConfigurations(modelBuilder);
        ConfigureReports(modelBuilder);
        ConfigureTokensAndNotes(modelBuilder);
        ConfigureAutomation(modelBuilder);
        ConfigureCustomFields(modelBuilder);

        // AI Chat & MCP
        ConfigureAiChat(modelBuilder);
        ConfigureAiAssignment(modelBuilder);
        ConfigureBackgroundProcessing(modelBuilder);

        // Attachments
        ConfigureAttachments(modelBuilder);

        // Histórico da manutenção do banco
        ConfigureMaintenanceRuns(modelBuilder);

        // Remote sessions (acesso remoto nativo)
        ConfigureRemoteSessions(modelBuilder);

        // Política de consentimento de acesso remoto por usuário/grupo
        ConfigureRemoteConsent(modelBuilder);

        // Chat de suporte vinculado ao chamado
        ConfigureTicketChat(modelBuilder);
        ConfigureSupportCalls(modelBuilder);

        // Gerenciador de patches do Windows (WUA)
        ConfigurePatches(modelBuilder);

        // Sensores de monitoramento (estado + séries + eventos)
        ConfigureSensors(modelBuilder);

        // Central de Arquivos S3 (managed_files, share/upload links, access logs)
        ConfigureFiles(modelBuilder);

        // Portal do Cliente & SSO
        ConfigurePortal(modelBuilder);

        // CMDB & Mini-PSA (Onda 2)
        ConfigureAssetsAndBilling(modelBuilder);

        // Probe SNMP / Rede (Onda 3)
        ConfigureNetwork(modelBuilder);

        modelBuilder.Entity<ReportExplorer>(entity =>
        {
            entity.ToTable("report_explorers");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(e => e.Visibility).HasColumnName("visibility").HasMaxLength(16).IsRequired().HasDefaultValue(ReportExplorer.VisibilityPrivate);
            entity.Property(e => e.Kind).HasColumnName("kind").HasMaxLength(16).IsRequired().HasDefaultValue(ReportExplorer.KindReport);
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(e => e.Description).HasColumnName("description").HasMaxLength(2000);
            entity.Property(e => e.QueryDefinitionJson).HasColumnName("query_definition_json").HasColumnType("jsonb").IsRequired().HasDefaultValue("{}");
            entity.Property(e => e.WidgetsJson).HasColumnName("widgets_json").HasColumnType("jsonb").IsRequired().HasDefaultValue("[]");
            entity.Property(e => e.LinkedTemplateId).HasColumnName("linked_template_id");
            entity.Property(e => e.IsArchived).HasColumnName("is_archived").HasDefaultValue(false);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(e => e.UpdatedByUserId).HasColumnName("updated_by_user_id");

            entity.HasOne<ReportTemplate>()
                .WithMany()
                .HasForeignKey(e => e.LinkedTemplateId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(e => new { e.OwnerUserId, e.UpdatedAt }).HasDatabaseName("ix_report_explorers_owner_updated");
            entity.HasIndex(e => new { e.Visibility, e.UpdatedAt }).HasDatabaseName("ix_report_explorers_visibility_updated");
            entity.HasIndex(e => e.LinkedTemplateId).HasDatabaseName("ix_report_explorers_linked_template");
        });

        modelBuilder.Entity<DisplayDevice>(entity =>
        {
            entity.ToTable("display_devices");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(150).IsRequired();
            entity.Property(e => e.LocationLabel).HasColumnName("location_label").HasMaxLength(150);
            entity.Property(e => e.TokenHash).HasColumnName("token_hash").HasMaxLength(64).IsRequired();
            entity.Property(e => e.TokenPrefix).HasColumnName("token_prefix").HasMaxLength(16).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
            entity.Property(e => e.ExpirationMode).HasColumnName("expiration_mode").HasMaxLength(24).IsRequired();
            entity.Property(e => e.OfflineRevokeMinutes).HasColumnName("offline_revoke_minutes");
            entity.Property(e => e.RevokeReason).HasColumnName("revoke_reason").HasMaxLength(32);
            entity.Property(e => e.AuthorizedByUserId).HasColumnName("authorized_by_user_id");
            entity.Property(e => e.AuthorizedScopeJson).HasColumnName("authorized_scope_json").HasColumnType("jsonb");
            entity.Property(e => e.ClientId).HasColumnName("client_id");
            entity.Property(e => e.SiteId).HasColumnName("site_id");
            entity.Property(e => e.PrimaryExplorerId).HasColumnName("primary_explorer_id");
            entity.Property(e => e.PlaylistJson).HasColumnName("playlist_json").HasColumnType("jsonb");
            entity.Property(e => e.RefreshIntervalSeconds).HasColumnName("refresh_interval_seconds");
            entity.Property(e => e.Theme).HasColumnName("theme").HasMaxLength(24);
            entity.Property(e => e.MaskSensitiveFields).HasColumnName("mask_sensitive_fields");
            entity.Property(e => e.ConfigVersion).HasColumnName("config_version");
            entity.Property(e => e.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamptz");
            entity.Property(e => e.LastSeenAt).HasColumnName("last_seen_at").HasColumnType("timestamptz");
            entity.Property(e => e.LastPairedAt).HasColumnName("last_paired_at").HasColumnType("timestamptz");
            entity.Property(e => e.LastIpChangedAt).HasColumnName("last_ip_changed_at").HasColumnType("timestamptz");
            entity.Property(e => e.LastIp).HasColumnName("last_ip").HasMaxLength(64);
            entity.Property(e => e.UserAgent).HasColumnName("user_agent").HasMaxLength(300);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(e => e.RevokedAt).HasColumnName("revoked_at").HasColumnType("timestamptz");
            entity.Property(e => e.RevokedByUserId).HasColumnName("revoked_by_user_id");
            entity.Property(e => e.ArchivedAt).HasColumnName("archived_at").HasColumnType("timestamptz");
            entity.HasIndex(e => e.TokenHash).IsUnique().HasDatabaseName("ux_display_devices_token_hash");
        });

        modelBuilder.Entity<DisplayPairingCode>(entity =>
        {
            entity.ToTable("display_pairing_codes");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.UserCode).HasColumnName("user_code").HasMaxLength(16).IsRequired();
            entity.Property(e => e.DeviceSecretHash).HasColumnName("device_secret_hash").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
            entity.Property(e => e.FailedAttempts).HasColumnName("failed_attempts");
            entity.Property(e => e.DisplayDeviceId).HasColumnName("display_device_id");
            entity.Property(e => e.ApprovedByUserId).HasColumnName("approved_by_user_id");
            entity.Property(e => e.ApprovedAt).HasColumnName("approved_at").HasColumnType("timestamptz");
            entity.Property(e => e.ClientIp).HasColumnName("client_ip").HasMaxLength(64);
            entity.Property(e => e.UserAgent).HasColumnName("user_agent").HasMaxLength(300);
            entity.Property(e => e.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamptz");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<EmailOutboxMessage>(b =>
        {
            b.ToTable("email_outbox_messages");
            b.HasKey(x => x.Id);
            b.Property(x => x.ToAddress).HasMaxLength(320).IsRequired();
            b.Property(x => x.ToDisplayName).HasMaxLength(200);
            b.Property(x => x.FromAddress).HasMaxLength(320);
            b.Property(x => x.FromName).HasMaxLength(200);
            b.Property(x => x.ReplyTo).HasMaxLength(320);
            b.Property(x => x.Subject).HasMaxLength(500).IsRequired();
            b.Property(x => x.Status).HasMaxLength(32).IsRequired();
            b.Property(x => x.Transport).HasMaxLength(32);
            b.Property(x => x.MessageId).HasMaxLength(500);
            b.Property(x => x.Source).HasMaxLength(64);
            b.Property(x => x.HeadersJson).HasColumnName("headers_json").HasColumnType("jsonb");
            b.HasIndex(x => x.TicketId);
        });

        modelBuilder.Entity<TicketAccessLink>(b =>
        {
            b.ToTable("ticket_access_links");
            b.HasKey(x => x.Id);
            b.Property(x => x.RecipientEmail).HasMaxLength(320).IsRequired();
            b.Property(x => x.TokenHash).HasMaxLength(128).IsRequired();
            b.Property(x => x.OtpCodeHash).HasMaxLength(128);
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.HasIndex(x => x.TicketId);
        });

        modelBuilder.Entity<TicketEmailPendingEvent>(b =>
        {
            b.ToTable("ticket_email_pending_events");
            b.HasKey(x => x.Id);
            b.Property(x => x.RecipientEmail).HasMaxLength(320).IsRequired();
            b.Property(x => x.RecipientName).HasMaxLength(200);
            b.Property(x => x.EventType).HasMaxLength(32).IsRequired();
            b.Property(x => x.ActorName).HasMaxLength(200);
            b.Property(x => x.Status).HasMaxLength(32).IsRequired();
            b.HasIndex(x => new { x.Status, x.SendAfterUtc });
            b.HasIndex(x => new { x.TicketId, x.RecipientEmail, x.Status });
        });

        modelBuilder.Entity<EmailInboundLog>(b =>
        {
            b.ToTable("email_inbound_logs");
            b.HasKey(x => x.Id);
            b.Property(x => x.MessageId).HasMaxLength(255).IsRequired();
            b.Property(x => x.FromAddress).HasMaxLength(320).IsRequired();
            b.Property(x => x.Subject).HasMaxLength(500);
            b.Property(x => x.Status).HasMaxLength(48).IsRequired();
            b.Property(x => x.Reason).HasMaxLength(1000);
            b.HasIndex(x => x.MessageId).IsUnique();
            b.HasIndex(x => x.TicketId);
        });

        modelBuilder.HasDbFunction(typeof(DiscoveryDbContext).GetMethod(nameof(JsonbAsText), [typeof(string)])!)
            .HasTranslation(args => new SqlUnaryExpression(
                ExpressionType.Convert,
                args[0],
                typeof(string),
                new StringTypeMapping("text", DbType.String)));

        // Fallback convention: ensure any entity/column not explicitly mapped also uses snake_case.
        ApplySnakeCaseFallback(modelBuilder);
    }

    // ── Infrastructure (defined in partial files) ─────────────────────────

    static partial void ConfigureDateTimeConversion(ModelBuilder modelBuilder);
    static partial void ConfigureP2pEntities(ModelBuilder modelBuilder);
    static partial void ConfigureIdentity(ModelBuilder modelBuilder);
    static partial void ConfigureCoreEntities(ModelBuilder modelBuilder);
    static partial void ConfigureInventory(ModelBuilder modelBuilder);
    static partial void ConfigureTickets(ModelBuilder modelBuilder);
    static partial void ConfigureIdempotency(ModelBuilder modelBuilder);
    static partial void ConfigureKnowledge(ModelBuilder modelBuilder);
    static partial void ConfigureConfigurations(ModelBuilder modelBuilder);
    static partial void ConfigureReports(ModelBuilder modelBuilder);
    static partial void ConfigureTokensAndNotes(ModelBuilder modelBuilder);
    static partial void ConfigureAutomation(ModelBuilder modelBuilder);
    static partial void ConfigureCustomFields(ModelBuilder modelBuilder);
    static partial void ConfigureAiChat(ModelBuilder modelBuilder);
    static partial void ConfigureAiAssignment(ModelBuilder modelBuilder);
    static partial void ConfigureBackgroundProcessing(ModelBuilder modelBuilder);
    static partial void ConfigureAttachments(ModelBuilder modelBuilder);
    static partial void ConfigureMaintenanceRuns(ModelBuilder modelBuilder);
    static partial void ConfigureRemoteSessions(ModelBuilder modelBuilder);
    static partial void ConfigureRemoteConsent(ModelBuilder modelBuilder);
    static partial void ConfigureTicketChat(ModelBuilder modelBuilder);
    static partial void ConfigureSupportCalls(ModelBuilder modelBuilder);
    static partial void ConfigurePatches(ModelBuilder modelBuilder);
    static partial void ConfigureSensors(ModelBuilder modelBuilder);
    static partial void ConfigureFiles(ModelBuilder modelBuilder);
    static partial void ConfigurePortal(ModelBuilder modelBuilder);
    static partial void ConfigureAssetsAndBilling(ModelBuilder modelBuilder);
    static partial void ConfigureNetwork(ModelBuilder modelBuilder);

    private static void ApplySnakeCaseFallback(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var tableName = entityType.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName))
                continue;

            var snakeTableName = ToSnakeCase(tableName);
            if (!string.Equals(tableName, snakeTableName, StringComparison.Ordinal))
                entityType.SetTableName(snakeTableName);

            var tableIdentifier = StoreObjectIdentifier.Table(entityType.GetTableName()!, entityType.GetSchema());
            foreach (var property in entityType.GetProperties())
            {
                var columnName = property.GetColumnName(tableIdentifier);
                if (string.IsNullOrWhiteSpace(columnName))
                    continue;

                var snakeColumnName = ToSnakeCase(columnName);
                if (!string.Equals(columnName, snakeColumnName, StringComparison.Ordinal))
                    property.SetColumnName(snakeColumnName);
            }
        }
    }

    private static string ToSnakeCase(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return value;

        var sb = new StringBuilder(value.Length + 8);

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (c == '-' || c == ' ')
            {
                sb.Append('_');
                continue;
            }

            if (!char.IsUpper(c))
            {
                sb.Append(c);
                continue;
            }

            if (i > 0)
            {
                var previous = value[i - 1];
                var hasNext = i + 1 < value.Length;
                var next = hasNext ? value[i + 1] : '\0';

                var shouldInsertUnderscore =
                    previous != '_' &&
                    (char.IsLower(previous) || char.IsDigit(previous) || (hasNext && char.IsLower(next)));

                if (shouldInsertUnderscore)
                    sb.Append('_');
            }

            sb.Append(char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }
}
