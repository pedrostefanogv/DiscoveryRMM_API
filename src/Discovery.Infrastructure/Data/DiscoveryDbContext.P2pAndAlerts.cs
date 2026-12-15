using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

/// <summary>
/// P2P, Auto-Ticket, Monitoring, Agent Alerts, Ticket escalation/watch/remote-session/automation-link, and SLA calendar configurations.
/// </summary>
public partial class DiscoveryDbContext
{
    static partial void ConfigureP2pEntities(ModelBuilder modelBuilder)
    {
        // ── P2P ──────────────────────────────────────────────────────────────

        modelBuilder.Entity<P2pAgentTelemetry>(e =>
        {
            e.ToTable("p2p_agent_telemetry");
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(t => t.AgentId).HasColumnName("agent_id");
            e.Property(t => t.SiteId).HasColumnName("site_id");
            e.Property(t => t.ClientId).HasColumnName("client_id");
            e.Property(t => t.CollectedAt).HasColumnName("collected_at").HasColumnType("timestamptz");
            e.Property(t => t.ReceivedAt).HasColumnName("received_at").HasColumnType("timestamptz");
            e.Property(t => t.PublishedArtifacts).HasColumnName("published_artifacts");
            e.Property(t => t.ReplicationsStarted).HasColumnName("replications_started");
            e.Property(t => t.ReplicationsSucceeded).HasColumnName("replications_succeeded");
            e.Property(t => t.ReplicationsFailed).HasColumnName("replications_failed");
            e.Property(t => t.BytesServed).HasColumnName("bytes_served");
            e.Property(t => t.BytesDownloaded).HasColumnName("bytes_downloaded");
            e.Property(t => t.QueuedReplications).HasColumnName("queued_replications");
            e.Property(t => t.ActiveReplications).HasColumnName("active_replications");
            e.Property(t => t.AutoDistributionRuns).HasColumnName("auto_distribution_runs");
            e.Property(t => t.CatalogRefreshRuns).HasColumnName("catalog_refresh_runs");
            e.Property(t => t.ChunkedDownloads).HasColumnName("chunked_downloads");
            e.Property(t => t.ChunksDownloaded).HasColumnName("chunks_downloaded");
            e.Property(t => t.PreloadSkippedFinalState).HasColumnName("preload_skipped_final_state");
            e.Property(t => t.PlanTotalAgents).HasColumnName("plan_total_agents");
            e.Property(t => t.PlanConfiguredPercent).HasColumnName("plan_configured_percent");
            e.Property(t => t.PlanMinSeeds).HasColumnName("plan_min_seeds");
            e.Property(t => t.PlanSelectedSeeds).HasColumnName("plan_selected_seeds");
            // ── Colunas de telemetria enriquecida ──
            e.Property(t => t.HostCpuPercent).HasColumnName("host_cpu_percent");
            e.Property(t => t.HostMemoryPercent).HasColumnName("host_memory_percent");
            e.Property(t => t.HostDiskBusyPercent).HasColumnName("host_disk_busy_percent");
            e.Property(t => t.HostCpuCores).HasColumnName("host_cpu_cores");
            e.Property(t => t.HostRamGB).HasColumnName("host_ram_gb");
            e.Property(t => t.KnownPeers).HasColumnName("known_peers");
            e.Property(t => t.ConnectedPeers).HasColumnName("connected_peers");
            e.HasIndex(t => new { t.AgentId, t.CollectedAt }).HasDatabaseName("ix_p2p_telemetry_agent_time");
            // Um snapshot por (agent, collected_at): reenvio de outbox/restart não duplica.
            e.HasIndex(t => new { t.AgentId, t.CollectedAt }).IsUnique().HasDatabaseName("ux_p2p_telemetry_agent_collected");
            e.HasIndex(t => new { t.SiteId, t.CollectedAt }).HasDatabaseName("ix_p2p_telemetry_site_time");
            e.HasIndex(t => new { t.ClientId, t.CollectedAt }).HasDatabaseName("ix_p2p_telemetry_client_time");
            // Consultas de ops/dashboard filtram por received_at (relógio do servidor).
            e.HasIndex(t => t.ReceivedAt).HasDatabaseName("ix_p2p_telemetry_received_at");
            e.HasIndex(t => new { t.SiteId, t.ReceivedAt }).HasDatabaseName("ix_p2p_telemetry_site_received");
            e.HasIndex(t => new { t.ClientId, t.ReceivedAt }).HasDatabaseName("ix_p2p_telemetry_client_received");
        });

        modelBuilder.Entity<P2pArtifactPresence>(e =>
        {
            e.ToTable("p2p_artifact_presence");
            e.HasKey(p => new { p.ArtifactId, p.AgentId });
            e.Property(p => p.ArtifactId).HasColumnName("artifact_id");
            e.Property(p => p.AgentId).HasColumnName("agent_id");
            e.Property(p => p.SiteId).HasColumnName("site_id");
            e.Property(p => p.ClientId).HasColumnName("client_id");
            e.Property(p => p.ArtifactName).HasColumnName("artifact_name").HasMaxLength(260);
            e.Property(p => p.IdIsSynthetic).HasColumnName("id_is_synthetic");
            e.Property(p => p.LastSeenAt).HasColumnName("last_seen_at").HasColumnType("timestamptz");
            e.HasIndex(p => new { p.ArtifactId, p.LastSeenAt }).HasDatabaseName("ix_p2p_presence_artifact_time");
            e.HasIndex(p => new { p.SiteId, p.LastSeenAt }).HasDatabaseName("ix_p2p_presence_site_time");
            e.HasIndex(p => new { p.ClientId, p.LastSeenAt }).HasDatabaseName("ix_p2p_presence_client_time");
        });

        modelBuilder.Entity<P2pSeedPlan>(e =>
        {
            e.ToTable("p2p_seed_plan");
            e.HasKey(p => p.SiteId);
            e.Property(p => p.SiteId).HasColumnName("site_id").ValueGeneratedNever();
            e.Property(p => p.ClientId).HasColumnName("client_id");
            e.Property(p => p.TotalAgents).HasColumnName("total_agents");
            e.Property(p => p.ConfiguredPercent).HasColumnName("configured_percent");
            e.Property(p => p.MinSeeds).HasColumnName("min_seeds");
            e.Property(p => p.SelectedSeeds).HasColumnName("selected_seeds");
            e.Property(p => p.GeneratedAt).HasColumnName("generated_at").HasColumnType("timestamptz");
            e.HasIndex(p => p.ClientId).HasDatabaseName("ix_p2p_seed_plan_client");
        });

        modelBuilder.Entity<P2pPreloadCampaign>(e =>
        {
            e.ToTable("p2p_preload_campaigns");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(c => c.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            e.Property(c => c.PackageId).HasColumnName("package_id").HasMaxLength(255).IsRequired();
            e.Property(c => c.InstallationType).HasColumnName("installation_type").HasMaxLength(32).IsRequired();
            e.Property(c => c.Version).HasColumnName("version").HasMaxLength(100);
            e.Property(c => c.ActionType).HasColumnName("action_type").HasMaxLength(64);
            e.Property(c => c.ForceCache).HasColumnName("force_cache");
            e.Property(c => c.PinArtifact).HasColumnName("pin_artifact");
            e.Property(c => c.RespectMaintenanceWindow).HasColumnName("respect_maintenance_window");
            e.Property(c => c.ReadinessThresholdPercent).HasColumnName("readiness_threshold_percent");
            e.Property(c => c.ScopeType).HasColumnName("scope_type").HasMaxLength(32).IsRequired();
            e.Property(c => c.ClientId).HasColumnName("client_id");
            e.Property(c => c.SiteId).HasColumnName("site_id");
            e.Property(c => c.AgentIdsJson).HasColumnName("agent_ids_json").HasColumnType("text");
            e.Property(c => c.IncludeTagsJson).HasColumnName("include_tags_json").HasColumnType("text");
            e.Property(c => c.ExcludeTagsJson).HasColumnName("exclude_tags_json").HasColumnType("text");
            e.Property(c => c.TotalTargeted).HasColumnName("total_targeted");
            e.Property(c => c.DispatchedCount).HasColumnName("dispatched_count");
            e.Property(c => c.QueuedCount).HasColumnName("queued_count");
            e.Property(c => c.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            e.Property(c => c.LinkedTaskId).HasColumnName("linked_task_id");
            e.Property(c => c.CreatedBy).HasColumnName("created_by").HasMaxLength(200);
            e.Property(c => c.CreatedAtUtc).HasColumnName("created_at_utc").HasColumnType("timestamptz");
            e.Property(c => c.LastDispatchedAtUtc).HasColumnName("last_dispatched_at_utc").HasColumnType("timestamptz");
            e.Property(c => c.UpdatedAtUtc).HasColumnName("updated_at_utc").HasColumnType("timestamptz");
            e.HasIndex(c => new { c.Status, c.CreatedAtUtc }).HasDatabaseName("ix_p2p_preload_campaigns_status_created");
            e.HasIndex(c => new { c.ClientId, c.SiteId }).HasDatabaseName("ix_p2p_preload_campaigns_scope");
        });

        modelBuilder.Entity<P2pArtifactManifest>(e =>
        {
            e.ToTable("p2p_artifact_manifest");
            e.HasKey(m => m.ArtifactId);
            e.Property(m => m.ArtifactId).HasColumnName("artifact_id").ValueGeneratedNever();
            e.Property(m => m.ClientId).HasColumnName("client_id");
            e.Property(m => m.ManifestJson).HasColumnName("manifest_json").HasColumnType("text");
            e.Property(m => m.Sha256).HasColumnName("sha256").HasMaxLength(64);
            e.Property(m => m.TotalSize).HasColumnName("total_size");
            e.Property(m => m.ChunkSize).HasColumnName("chunk_size");
            e.Property(m => m.TotalChunks).HasColumnName("total_chunks");
            e.Property(m => m.GeneratedBy).HasColumnName("generated_by");
            e.Property(m => m.GeneratedAt).HasColumnName("generated_at").HasColumnType("timestamptz");
            e.Property(m => m.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            e.HasIndex(m => m.ClientId).HasDatabaseName("ix_p2p_manifest_client");
        });

        // ── Auto Ticket Rules ────────────────────────────────────────────────

        modelBuilder.Entity<AutoTicketRule>(entity =>
        {
            entity.ToTable("auto_ticket_rules");
            entity.HasKey(rule => rule.Id);
            entity.HasIndex(rule => new { rule.ScopeLevel, rule.IsEnabled }).HasDatabaseName("ix_auto_ticket_rules_scope_enabled");
            entity.HasIndex(rule => rule.AlertCodeFilter).HasDatabaseName("ix_auto_ticket_rules_alert_code");
            entity.Property(rule => rule.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(rule => rule.Name).HasColumnName("name").HasMaxLength(200);
            entity.Property(rule => rule.IsEnabled).HasColumnName("is_enabled");
            entity.Property(rule => rule.PriorityOrder).HasColumnName("priority_order");
            entity.Property(rule => rule.ScopeLevel).HasColumnName("scope_level").HasConversion<int>();
            entity.Property(rule => rule.ScopeId).HasColumnName("scope_id");
            entity.Property(rule => rule.AlertCodeFilter).HasColumnName("alert_code_filter").HasMaxLength(200);
            entity.Property(rule => rule.SourceFilter).HasColumnName("source_filter").HasConversion<int?>();
            entity.Property(rule => rule.SeverityMin).HasColumnName("severity_min").HasConversion<int?>();
            entity.Property(rule => rule.SeverityMax).HasColumnName("severity_max").HasConversion<int?>();
            entity.Property(rule => rule.MatchLabelsAnyJson).HasColumnName("match_labels_any_json").HasColumnType("jsonb");
            entity.Property(rule => rule.MatchLabelsAllJson).HasColumnName("match_labels_all_json").HasColumnType("jsonb");
            entity.Property(rule => rule.ExcludeLabelsJson).HasColumnName("exclude_labels_json").HasColumnType("jsonb");
            entity.Property(rule => rule.PayloadPredicateJson).HasColumnName("payload_predicate_json").HasColumnType("jsonb");
            entity.Property(rule => rule.Action).HasColumnName("action").HasConversion<int>();
            entity.Property(rule => rule.TargetDepartmentId).HasColumnName("target_department_id");
            entity.Property(rule => rule.TargetWorkflowProfileId).HasColumnName("target_workflow_profile_id");
            entity.Property(rule => rule.TargetCategory).HasColumnName("target_category").HasMaxLength(100);
            entity.Property(rule => rule.TargetPriority).HasColumnName("target_priority").HasConversion<int?>();
            entity.Property(rule => rule.DedupWindowMinutes).HasColumnName("dedup_window_minutes");
            entity.Property(rule => rule.CooldownMinutes).HasColumnName("cooldown_minutes");
            entity.Property(rule => rule.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(rule => rule.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<AlertCorrelationLock>(entity =>
        {
            entity.ToTable("alert_correlation_locks");
            entity.HasKey(correlationLock => correlationLock.DedupKey);
            entity.Property(correlationLock => correlationLock.DedupKey).HasColumnName("dedup_key").HasMaxLength(500).ValueGeneratedNever();
            entity.Property(correlationLock => correlationLock.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamptz");
            entity.Property(correlationLock => correlationLock.LastTicketId).HasColumnName("last_ticket_id");
            entity.Property(correlationLock => correlationLock.LastAlertAt).HasColumnName("last_alert_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<AutoTicketRuleExecution>(entity =>
        {
            entity.ToTable("auto_ticket_rule_executions");
            entity.HasKey(execution => execution.Id);
            entity.HasIndex(execution => execution.MonitoringEventId).HasDatabaseName("ix_auto_ticket_rule_executions_event_id");
            entity.HasIndex(execution => new { execution.AgentId, execution.EvaluatedAt }).HasDatabaseName("ix_auto_ticket_rule_executions_agent_evaluated");
            entity.Property(execution => execution.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(execution => execution.RuleId).HasColumnName("rule_id");
            entity.Property(execution => execution.MonitoringEventId).HasColumnName("monitoring_event_id");
            entity.Property(execution => execution.AgentId).HasColumnName("agent_id");
            entity.Property(execution => execution.EvaluatedAt).HasColumnName("evaluated_at").HasColumnType("timestamptz");
            entity.Property(execution => execution.Decision).HasColumnName("decision").HasConversion<int>();
            entity.Property(execution => execution.Reason).HasColumnName("reason").HasMaxLength(500);
            entity.Property(execution => execution.CreatedTicketId).HasColumnName("created_ticket_id");
            entity.Property(execution => execution.DedupKey).HasColumnName("dedup_key").HasMaxLength(500);
            entity.Property(execution => execution.DedupHit).HasColumnName("dedup_hit");
            entity.Property(execution => execution.PayloadSnapshotJson).HasColumnName("payload_snapshot_json").HasColumnType("jsonb");
        });

        // Livro auditável das sugestões da IA no auto-ticket (M269). Mesmo padrão
        // de ticket_assignment_decisions, usado pela triagem de atribuição.
        modelBuilder.Entity<AutoTicketSuggestion>(entity =>
        {
            entity.ToTable("auto_ticket_suggestions");
            entity.HasKey(suggestion => suggestion.Id);
            entity.HasIndex(suggestion => suggestion.MonitoringEventId)
                .HasDatabaseName("ix_auto_ticket_suggestions_event_id");
            entity.HasIndex(suggestion => new { suggestion.Field, suggestion.CreatedAt })
                .HasDatabaseName("ix_auto_ticket_suggestions_field_created");
            entity.Property(suggestion => suggestion.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(suggestion => suggestion.RuleExecutionId).HasColumnName("rule_execution_id");
            entity.Property(suggestion => suggestion.MonitoringEventId).HasColumnName("monitoring_event_id");
            entity.Property(suggestion => suggestion.TicketId).HasColumnName("ticket_id");
            entity.Property(suggestion => suggestion.AgentId).HasColumnName("agent_id");
            entity.Property(suggestion => suggestion.Field).HasColumnName("field").HasConversion<int>();
            entity.Property(suggestion => suggestion.SuggestedValue).HasColumnName("suggested_value").HasMaxLength(500);
            entity.Property(suggestion => suggestion.AppliedValue).HasColumnName("applied_value").HasMaxLength(500);
            entity.Property(suggestion => suggestion.Confidence).HasColumnName("confidence");
            entity.Property(suggestion => suggestion.Mode).HasColumnName("mode");
            entity.Property(suggestion => suggestion.StrategySource).HasColumnName("strategy_source").HasMaxLength(50);
            entity.Property(suggestion => suggestion.Rationale).HasColumnName("rationale").HasMaxLength(1000);
            entity.Property(suggestion => suggestion.Model).HasColumnName("model").HasMaxLength(200);
            entity.Property(suggestion => suggestion.TokensUsed).HasColumnName("tokens_used");
            entity.Property(suggestion => suggestion.Applied).HasColumnName("applied");
            entity.Property(suggestion => suggestion.NotAppliedReason).HasColumnName("not_applied_reason").HasMaxLength(500);
            entity.Property(suggestion => suggestion.OverriddenAt).HasColumnName("overridden_at").HasColumnType("timestamptz");
            entity.Property(suggestion => suggestion.OverriddenByUserId).HasColumnName("overridden_by_user_id");
            entity.Property(suggestion => suggestion.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<AgentMonitoringEvent>(entity =>
        {
            entity.ToTable("agent_monitoring_events");
            entity.HasKey(monitoringEvent => monitoringEvent.Id);
            entity.HasIndex(monitoringEvent => new { monitoringEvent.AgentId, monitoringEvent.AlertCode, monitoringEvent.OccurredAt }).HasDatabaseName("ix_monitoring_events_agent_code_occurred");
            entity.HasIndex(monitoringEvent => new { monitoringEvent.ClientId, monitoringEvent.OccurredAt }).HasDatabaseName("ix_monitoring_events_client_occurred");
            entity.Property(monitoringEvent => monitoringEvent.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(monitoringEvent => monitoringEvent.ClientId).HasColumnName("client_id");
            entity.Property(monitoringEvent => monitoringEvent.SiteId).HasColumnName("site_id");
            entity.Property(monitoringEvent => monitoringEvent.AgentId).HasColumnName("agent_id");
            entity.Property(monitoringEvent => monitoringEvent.AlertCode).HasColumnName("alert_code").HasMaxLength(200);
            entity.Property(monitoringEvent => monitoringEvent.Severity).HasColumnName("severity").HasConversion<int>();
            entity.Property(monitoringEvent => monitoringEvent.Title).HasColumnName("title").HasMaxLength(200);
            entity.Property(monitoringEvent => monitoringEvent.Message).HasColumnName("message").HasMaxLength(2000);
            entity.Property(monitoringEvent => monitoringEvent.MetricKey).HasColumnName("metric_key").HasMaxLength(200);
            entity.Property(monitoringEvent => monitoringEvent.MetricValue).HasColumnName("metric_value").HasPrecision(18, 4);
            entity.Property(monitoringEvent => monitoringEvent.PayloadJson).HasColumnName("payload_json").HasColumnType("jsonb");
            entity.Property(monitoringEvent => monitoringEvent.LabelsSnapshotJson).HasColumnName("labels_snapshot_json").HasColumnType("jsonb");
            entity.Property(monitoringEvent => monitoringEvent.Source).HasColumnName("source").HasConversion<int>();
            entity.Property(monitoringEvent => monitoringEvent.SourceRefId).HasColumnName("source_ref_id");
            entity.Property(monitoringEvent => monitoringEvent.CorrelationId).HasColumnName("correlation_id").HasMaxLength(128);
            entity.Property(monitoringEvent => monitoringEvent.OccurredAt).HasColumnName("occurred_at").HasColumnType("timestamptz");
            entity.Property(monitoringEvent => monitoringEvent.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });

        // ── Agent Alerts (PSADT) ─────────────────────────────────────────────

        modelBuilder.Entity<AgentAlertDefinition>(entity =>
        {
            entity.ToTable("agent_alert_definitions");
            entity.HasKey(alert => alert.Id);
            entity.HasIndex(alert => alert.Status).HasDatabaseName("ix_agent_alerts_status");
            entity.HasIndex(alert => new { alert.Status, alert.ScheduledAt }).HasDatabaseName("ix_agent_alerts_status_scheduled_at");
            entity.HasIndex(alert => new { alert.ScopeType, alert.ScopeClientId }).HasDatabaseName("ix_agent_alerts_scope_client");
            entity.HasIndex(alert => new { alert.ScopeType, alert.ScopeSiteId }).HasDatabaseName("ix_agent_alerts_scope_site");
            entity.HasIndex(alert => alert.ScopeAgentId).HasDatabaseName("ix_agent_alerts_scope_agent");
            entity.HasIndex(alert => alert.TicketId).HasDatabaseName("ix_agent_alerts_ticket_id");
            entity.Property(alert => alert.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(alert => alert.Title).HasColumnName("title").HasMaxLength(200);
            entity.Property(alert => alert.Message).HasColumnName("message").HasMaxLength(2000);
            entity.Property(alert => alert.AlertType).HasColumnName("alert_type").HasConversion<int>();
            entity.Property(alert => alert.TimeoutSeconds).HasColumnName("timeout_seconds");
            entity.Property(alert => alert.ActionsJson).HasColumnName("actions_json").HasColumnType("jsonb");
            entity.Property(alert => alert.DefaultAction).HasColumnName("default_action").HasMaxLength(100);
            entity.Property(alert => alert.Icon).HasColumnName("icon").HasMaxLength(50);
            entity.Property(alert => alert.ScopeType).HasColumnName("scope_type").HasConversion<int>();
            entity.Property(alert => alert.ScopeAgentId).HasColumnName("scope_agent_id");
            entity.Property(alert => alert.ScopeSiteId).HasColumnName("scope_site_id");
            entity.Property(alert => alert.ScopeClientId).HasColumnName("scope_client_id");
            entity.Property(alert => alert.ScopeLabelName).HasColumnName("scope_label_name").HasMaxLength(120);
            entity.Property(alert => alert.Status).HasColumnName("status").HasConversion<int>();
            entity.Property(alert => alert.ScheduledAt).HasColumnName("scheduled_at").HasColumnType("timestamptz");
            entity.Property(alert => alert.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamptz");
            entity.Property(alert => alert.DispatchedAt).HasColumnName("dispatched_at").HasColumnType("timestamptz");
            entity.Property(alert => alert.DispatchedCount).HasColumnName("dispatched_count");
            entity.Property(alert => alert.TicketId).HasColumnName("ticket_id");
            entity.Property(alert => alert.CreatedBy).HasColumnName("created_by").HasMaxLength(256);
            entity.Property(alert => alert.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(alert => alert.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        // ── Ticket: Alerts, Escalation, Watchers, Remote Sessions, Automation Links ──

        modelBuilder.Entity<TicketAlertRule>(entity =>
        {
            entity.ToTable("ticket_alert_rules");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).HasColumnName("id");
            entity.Property(r => r.WorkflowStateId).HasColumnName("workflow_state_id");
            entity.Property(r => r.Title).HasColumnName("title").HasMaxLength(200);
            entity.Property(r => r.Message).HasColumnName("message").HasMaxLength(2000);
            entity.Property(r => r.AlertType).HasColumnName("alert_type").HasConversion<int>();
            entity.Property(r => r.TimeoutSeconds).HasColumnName("timeout_seconds");
            entity.Property(r => r.ActionsJson).HasColumnName("actions_json").HasColumnType("jsonb");
            entity.Property(r => r.DefaultAction).HasColumnName("default_action").HasMaxLength(100);
            entity.Property(r => r.Icon).HasColumnName("icon").HasMaxLength(50);
            entity.Property(r => r.ScopePreference).HasColumnName("scope_preference").HasConversion<int>();
            entity.Property(r => r.IsEnabled).HasColumnName("is_enabled");
            entity.Property(r => r.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(r => r.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.HasIndex(r => r.WorkflowStateId).HasDatabaseName("ix_ticket_alert_rules_workflow_state_id");
            entity.HasIndex(r => r.IsEnabled).HasDatabaseName("ix_ticket_alert_rules_is_enabled");
        });

        modelBuilder.Entity<TicketEscalationRule>(entity =>
        {
            entity.ToTable("ticket_escalation_rules");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(r => r.WorkflowProfileId).HasColumnName("workflow_profile_id");
            entity.Property(r => r.Name).HasColumnName("name").HasMaxLength(200);
            entity.Property(r => r.TriggerAtSlaPercent).HasColumnName("trigger_at_sla_percent").HasDefaultValue(0);
            entity.Property(r => r.TriggerAtHoursBefore).HasColumnName("trigger_at_hours_before").HasDefaultValue(0);
            entity.Property(r => r.ReassignToUserId).HasColumnName("reassign_to_user_id");
            entity.Property(r => r.ReassignToDepartmentId).HasColumnName("reassign_to_department_id");
            entity.Property(r => r.BumpPriority).HasColumnName("bump_priority").HasDefaultValue(false);
            entity.Property(r => r.NotifyAssignee).HasColumnName("notify_assignee").HasDefaultValue(true);
            entity.Property(r => r.IsActive).HasColumnName("is_active").HasDefaultValue(true);
            entity.Property(r => r.EscalationCooldownMinutes).HasColumnName("escalation_cooldown_minutes").HasDefaultValue(360);
            entity.Property(r => r.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(r => r.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.HasIndex(r => r.WorkflowProfileId).HasDatabaseName("ix_ticket_escalation_rules_profile_id");
            entity.HasIndex(r => r.IsActive).HasDatabaseName("ix_ticket_escalation_rules_is_active");
        });

        modelBuilder.Entity<TicketWatcher>(entity =>
        {
            entity.ToTable("ticket_watchers");
            entity.HasKey(w => w.Id);
            entity.Property(w => w.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(w => w.TicketId).HasColumnName("ticket_id");
            entity.Property(w => w.UserId).HasColumnName("user_id");
            entity.Property(w => w.AddedBy).HasColumnName("added_by").HasMaxLength(255);
            entity.Property(w => w.AddedAt).HasColumnName("added_at").HasColumnType("timestamptz");
            entity.HasIndex(w => w.TicketId).HasDatabaseName("ix_ticket_watchers_ticket_id");
            entity.HasIndex(w => new { w.TicketId, w.UserId }).IsUnique().HasDatabaseName("uq_ticket_watchers_ticket_user");
        });

        modelBuilder.Entity<TicketAutomationLink>(entity =>
        {
            entity.ToTable("ticket_automation_links");
            entity.HasKey(l => l.Id);
            entity.Property(l => l.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(l => l.TicketId).HasColumnName("ticket_id");
            entity.Property(l => l.AutomationTaskDefinitionId).HasColumnName("automation_task_definition_id");
            entity.Property(l => l.Status).HasColumnName("status");
            entity.Property(l => l.RequestedBy).HasColumnName("requested_by").HasMaxLength(255);
            entity.Property(l => l.ReviewedBy).HasColumnName("reviewed_by").HasMaxLength(255);
            entity.Property(l => l.Note).HasColumnName("note").HasMaxLength(2000);
            entity.Property(l => l.RequestedAt).HasColumnName("requested_at").HasColumnType("timestamptz");
            entity.Property(l => l.ReviewedAt).HasColumnName("reviewed_at").HasColumnType("timestamptz");
            entity.HasIndex(l => l.TicketId).HasDatabaseName("ix_ticket_automation_links_ticket_id");
            entity.HasOne(l => l.Ticket).WithMany().HasForeignKey(l => l.TicketId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(l => l.AutomationTask).WithMany().HasForeignKey(l => l.AutomationTaskDefinitionId).OnDelete(DeleteBehavior.Restrict);
        });

        // ── SLA Calendars ────────────────────────────────────────────────────

        modelBuilder.Entity<SlaCalendar>(entity =>
        {
            entity.ToTable("sla_calendars");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(c => c.Name).HasColumnName("name").HasMaxLength(255);
            entity.Property(c => c.ClientId).HasColumnName("client_id");
            entity.Property(c => c.Timezone).HasColumnName("timezone").HasMaxLength(100);
            entity.Property(c => c.WorkDayStartHour).HasColumnName("work_day_start_hour");
            entity.Property(c => c.WorkDayEndHour).HasColumnName("work_day_end_hour");
            entity.Property(c => c.WorkDaysJson).HasColumnName("work_days_json").HasMaxLength(50);
            entity.Property(c => c.IsDefault).HasColumnName("is_default").HasDefaultValue(false);
            entity.Property(c => c.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(c => c.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.HasMany(c => c.Holidays).WithOne(h => h.Calendar).HasForeignKey(h => h.CalendarId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SlaCalendarHoliday>(entity =>
        {
            entity.ToTable("sla_calendar_holidays");
            entity.HasKey(h => h.Id);
            entity.Property(h => h.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(h => h.CalendarId).HasColumnName("calendar_id");
            entity.Property(h => h.Date).HasColumnName("date").HasColumnType("date");
            entity.Property(h => h.Name).HasColumnName("name").HasMaxLength(255);
            entity.Property(h => h.HolidayTypeValue).HasColumnName("holiday_type").HasDefaultValue(0);
            entity.Ignore(h => h.HolidayType);
            entity.Property(h => h.RelativeMonth).HasColumnName("relative_month");
            entity.Property(h => h.RelativeDayOfWeek).HasColumnName("relative_day_of_week");
            entity.Property(h => h.RelativeOccurrence).HasColumnName("relative_occurrence");
            entity.Property(h => h.RelativeMethodValue).HasColumnName("relative_method");
            entity.Ignore(h => h.RelativeMethod);
            entity.HasIndex(h => h.CalendarId).HasDatabaseName("ix_sla_calendar_holidays_calendar_id");
        });
    }
}
