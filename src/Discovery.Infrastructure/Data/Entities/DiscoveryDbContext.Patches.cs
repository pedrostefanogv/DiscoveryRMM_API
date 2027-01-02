using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

// ── Patches: inventário de Windows Update, aprovações, políticas e enforcement ──

public partial class DiscoveryDbContext
{
    static partial void ConfigurePatches(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AgentWindowsUpdate>(entity =>
        {
            entity.ToTable("agent_windows_updates");
            entity.HasKey(update => update.Id);

            entity.HasIndex(update => new { update.AgentId, update.UpdateKey })
                .IsUnique()
                .HasDatabaseName("ux_agent_windows_updates_agent_update");
            entity.HasIndex(update => new { update.AgentId, update.IsPending, update.IsPresent })
                .HasDatabaseName("ix_agent_windows_updates_agent_pending");
            entity.HasIndex(update => update.GroupKey)
                .HasDatabaseName("ix_agent_windows_updates_group_key");
            entity.HasIndex(update => new { update.AgentId, update.GroupKey })
                .HasDatabaseName("ix_agent_windows_updates_agent_group");
            entity.HasIndex(update => update.ApprovalState)
                .HasDatabaseName("ix_agent_windows_updates_approval_state");
            entity.HasIndex(update => update.Status)
                .HasDatabaseName("ix_agent_windows_updates_status");

            entity.Property(update => update.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(update => update.AgentId).HasColumnName("agent_id");
            entity.Property(update => update.UpdateKey).HasColumnName("update_key").HasMaxLength(120);
            entity.Property(update => update.GroupKey).HasColumnName("group_key").HasMaxLength(120);
            entity.Property(update => update.KbIds).HasColumnName("kb_ids").HasColumnType("jsonb");
            entity.Property(update => update.UpdateId).HasColumnName("update_id").HasMaxLength(64);
            entity.Property(update => update.Revision).HasColumnName("revision");
            entity.Property(update => update.Title).HasColumnName("title").HasMaxLength(500);
            entity.Property(update => update.Description).HasColumnName("description").HasMaxLength(2000);
            entity.Property(update => update.Classification).HasColumnName("classification").HasMaxLength(80);
            entity.Property(update => update.UpdateType).HasColumnName("update_type").HasMaxLength(20);
            entity.Property(update => update.Categories).HasColumnName("categories").HasColumnType("jsonb");
            entity.Property(update => update.Severity).HasColumnName("severity").HasMaxLength(40);
            entity.Property(update => update.SeveritySource).HasColumnName("severity_source").HasMaxLength(20);
            entity.Property(update => update.IsPending).HasColumnName("is_pending");
            entity.Property(update => update.IsInstalled).HasColumnName("is_installed");
            entity.Property(update => update.IsHidden).HasColumnName("is_hidden");
            entity.Property(update => update.IsDownloaded).HasColumnName("is_downloaded");
            entity.Property(update => update.IsMandatory).HasColumnName("is_mandatory");
            entity.Property(update => update.IsOptional).HasColumnName("is_optional");
            entity.Property(update => update.RequiresReboot).HasColumnName("requires_reboot");
            entity.Property(update => update.MaxDownloadSize).HasColumnName("max_download_size");
            entity.Property(update => update.MinDownloadSize).HasColumnName("min_download_size");
            entity.Property(update => update.SupportUrl).HasColumnName("support_url").HasMaxLength(1000);
            entity.Property(update => update.PublishedAt).HasColumnName("published_at").HasColumnType("timestamptz");
            entity.Property(update => update.LastDeployedAt).HasColumnName("last_deployed_at").HasColumnType("timestamptz");
            entity.Property(update => update.InstalledAt).HasColumnName("installed_at").HasColumnType("timestamptz");
            entity.Property(update => update.ReportedAt).HasColumnName("reported_at").HasColumnType("timestamptz");
            entity.Property(update => update.InstallStartedAt).HasColumnName("install_started_at").HasColumnType("timestamptz");
            entity.Property(update => update.InstallResultCode).HasColumnName("install_result_code");
            entity.Property(update => update.InstallError).HasColumnName("install_error").HasMaxLength(1000);
            // Retry/classificação de falha (M247, WU-08).
            entity.Property(update => update.FailureClass).HasColumnName("failure_class").HasMaxLength(30);
            entity.Property(update => update.AttemptCount).HasColumnName("attempt_count");
            entity.Property(update => update.NextAttemptAt).HasColumnName("next_attempt_at").HasColumnType("timestamptz");
            entity.Property(update => update.ApprovalState).HasColumnName("approval_state");
            entity.Property(update => update.ApprovalSource).HasColumnName("approval_source").HasMaxLength(30);
            entity.Property(update => update.Status).HasColumnName("status");
            entity.Property(update => update.Source).HasColumnName("source").HasMaxLength(20);
            entity.Property(update => update.Raw).HasColumnName("raw").HasColumnType("jsonb");
            entity.Property(update => update.FirstSeenAt).HasColumnName("first_seen_at").HasColumnType("timestamptz");
            entity.Property(update => update.LastSeenAt).HasColumnName("last_seen_at").HasColumnType("timestamptz");
            entity.Property(update => update.IsPresent).HasColumnName("is_present");
            entity.Property(update => update.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(update => update.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(update => update.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentWindowsUpdateSnapshot>(entity =>
        {
            entity.ToTable("agent_windows_update_snapshots");
            entity.HasKey(snapshot => snapshot.AgentId);
            entity.Property(snapshot => snapshot.AgentId).HasColumnName("agent_id").ValueGeneratedNever();
            entity.Property(snapshot => snapshot.CollectedAt).HasColumnName("collected_at").HasColumnType("timestamptz");
            entity.Property(snapshot => snapshot.ScanStatus).HasColumnName("scan_status").HasMaxLength(20);
            entity.Property(snapshot => snapshot.ScanDurationMs).HasColumnName("scan_duration_ms");
            entity.Property(snapshot => snapshot.ScanError).HasColumnName("scan_error").HasMaxLength(1000);
            entity.Property(snapshot => snapshot.PendingCount).HasColumnName("pending_count");
            entity.Property(snapshot => snapshot.InstalledCount).HasColumnName("installed_count");
            entity.Property(snapshot => snapshot.DeniedCount).HasColumnName("denied_count");
            entity.Property(snapshot => snapshot.PendingReboot).HasColumnName("pending_reboot");
            entity.Property(snapshot => snapshot.PendingRebootReasons).HasColumnName("pending_reboot_reasons").HasColumnType("jsonb");
            entity.Property(snapshot => snapshot.RebootCheckedAt).HasColumnName("reboot_checked_at").HasColumnType("timestamptz");
            // Diagnóstico do scan (bloco opcional "scan") — M239.
            entity.Property(snapshot => snapshot.ScanErrorCode).HasColumnName("scan_error_code").HasColumnType("text");
            entity.Property(snapshot => snapshot.ScanTrigger).HasColumnName("scan_trigger").HasMaxLength(20);
            entity.Property(snapshot => snapshot.ScanSource).HasColumnName("scan_source").HasMaxLength(20);
            entity.Property(snapshot => snapshot.SkippedCount).HasColumnName("skipped_count");
            entity.Property(snapshot => snapshot.SkippedReasons).HasColumnName("skipped_reasons").HasColumnType("jsonb");
            // Sonda de estado (bloco opcional "state" do envelope) — M238.
            entity.Property(snapshot => snapshot.ServiceState).HasColumnName("service_state").HasMaxLength(20);
            entity.Property(snapshot => snapshot.WuOnline).HasColumnName("wu_online");
            entity.Property(snapshot => snapshot.PolicyManaged).HasColumnName("policy_managed");
            entity.Property(snapshot => snapshot.LastInstallSuccessAt).HasColumnName("last_install_success_at").HasColumnType("timestamptz");
            entity.Property(snapshot => snapshot.DownloadInProgress).HasColumnName("download_in_progress");
            entity.Property(snapshot => snapshot.StateHash).HasColumnName("state_hash").HasMaxLength(80);
            entity.Property(snapshot => snapshot.StateChangedAt).HasColumnName("state_changed_at").HasColumnType("timestamptz");
            // Sonda estendida (wsus/auOptions/deferral/active hours/qfe/download) — M239.
            entity.Property(snapshot => snapshot.WsusServer).HasColumnName("wsus_server").HasMaxLength(500);
            entity.Property(snapshot => snapshot.AuOptions).HasColumnName("au_options");
            entity.Property(snapshot => snapshot.NoAutoUpdate).HasColumnName("no_auto_update");
            entity.Property(snapshot => snapshot.DeferralDays).HasColumnName("deferral_days");
            entity.Property(snapshot => snapshot.ActiveHoursStart).HasColumnName("active_hours_start");
            entity.Property(snapshot => snapshot.ActiveHoursEnd).HasColumnName("active_hours_end");
            entity.Property(snapshot => snapshot.QfeInstalledCount).HasColumnName("qfe_installed_count");
            entity.Property(snapshot => snapshot.DownloadPercent).HasColumnName("download_percent");
            // Decisão da política de reboot (M245). Guardada como string para o
            // suporte ler o estado sem decodificar inteiro.
            entity.Property(snapshot => snapshot.RebootAction).HasColumnName("reboot_action")
                .HasMaxLength(30).HasConversion<string>();
            entity.Property(snapshot => snapshot.RebootActionReason).HasColumnName("reboot_action_reason").HasMaxLength(200);
            entity.Property(snapshot => snapshot.RebootActionAt).HasColumnName("reboot_action_at").HasColumnType("timestamptz");
            entity.Property(snapshot => snapshot.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(snapshot => snapshot.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PatchApproval>(entity =>
        {
            entity.ToTable("patch_approvals");
            entity.HasKey(rule => rule.Id);
            entity.HasIndex(rule => new { rule.ScopeType, rule.ScopeId, rule.UpdateKey })
                .IsUnique()
                .HasDatabaseName("ux_patch_approvals_scope_update");
            entity.HasIndex(rule => rule.UpdateKey).HasDatabaseName("ix_patch_approvals_update_key");

            entity.Property(rule => rule.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(rule => rule.ScopeType).HasColumnName("scope_type");
            entity.Property(rule => rule.ScopeId).HasColumnName("scope_id");
            entity.Property(rule => rule.ClientId).HasColumnName("client_id");
            entity.Property(rule => rule.SiteId).HasColumnName("site_id");
            entity.Property(rule => rule.AgentId).HasColumnName("agent_id");
            entity.Property(rule => rule.UpdateKey).HasColumnName("update_key").HasMaxLength(120);
            entity.Property(rule => rule.KbId).HasColumnName("kb_id").HasMaxLength(20);
            entity.Property(rule => rule.Action).HasColumnName("action");
            entity.Property(rule => rule.Reason).HasColumnName("reason").HasMaxLength(500);
            entity.Property(rule => rule.CreatedBy).HasColumnName("created_by").HasMaxLength(200);
            entity.Property(rule => rule.UpdatedBy).HasColumnName("updated_by").HasMaxLength(200);
            entity.Property(rule => rule.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(rule => rule.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<PatchApprovalAudit>(entity =>
        {
            entity.ToTable("patch_approval_audits");
            entity.HasKey(audit => audit.Id);
            entity.HasIndex(audit => audit.ChangedAt).HasDatabaseName("ix_patch_approval_audits_changed_at");
            entity.HasIndex(audit => audit.UpdateKey).HasDatabaseName("ix_patch_approval_audits_update_key");

            entity.Property(audit => audit.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(audit => audit.RuleId).HasColumnName("rule_id");
            entity.Property(audit => audit.ChangeType).HasColumnName("change_type");
            entity.Property(audit => audit.ScopeType).HasColumnName("scope_type");
            entity.Property(audit => audit.ScopeId).HasColumnName("scope_id");
            entity.Property(audit => audit.ClientId).HasColumnName("client_id");
            entity.Property(audit => audit.SiteId).HasColumnName("site_id");
            entity.Property(audit => audit.AgentId).HasColumnName("agent_id");
            entity.Property(audit => audit.UpdateKey).HasColumnName("update_key").HasMaxLength(120);
            entity.Property(audit => audit.KbId).HasColumnName("kb_id").HasMaxLength(20);
            entity.Property(audit => audit.OldAction).HasColumnName("old_action");
            entity.Property(audit => audit.NewAction).HasColumnName("new_action");
            entity.Property(audit => audit.Reason).HasColumnName("reason").HasMaxLength(500);
            entity.Property(audit => audit.ChangedBy).HasColumnName("changed_by").HasMaxLength(200);
            entity.Property(audit => audit.IpAddress).HasColumnName("ip_address").HasMaxLength(64);
            entity.Property(audit => audit.ChangedAt).HasColumnName("changed_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<PatchPolicy>(entity =>
        {
            entity.ToTable("patch_policies");
            entity.HasKey(policy => policy.Id);
            entity.HasIndex(policy => new { policy.ScopeType, policy.ScopeId })
                .IsUnique()
                .HasDatabaseName("ux_patch_policies_scope");

            entity.Property(policy => policy.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(policy => policy.ScopeType).HasColumnName("scope_type");
            entity.Property(policy => policy.ScopeId).HasColumnName("scope_id");
            entity.Property(policy => policy.ClientId).HasColumnName("client_id");
            entity.Property(policy => policy.SiteId).HasColumnName("site_id");
            entity.Property(policy => policy.EnforcementMode).HasColumnName("enforcement_mode");
            entity.Property(policy => policy.AutoApproveClassifications).HasColumnName("auto_approve_classifications").HasColumnType("jsonb");
            entity.Property(policy => policy.AutoApproveSeverities).HasColumnName("auto_approve_severities").HasColumnType("jsonb");
            entity.Property(policy => policy.AutoInstallEnabled).HasColumnName("auto_install_enabled");
            entity.Property(policy => policy.MaintenanceWindowJson).HasColumnName("maintenance_window_json").HasColumnType("jsonb");
            // Deferral por idade (D09/M246) e deadline (D03/M248).
            entity.Property(policy => policy.DeferralDays).HasColumnName("deferral_days");
            entity.Property(policy => policy.DeadlineDays).HasColumnName("deadline_days");
            entity.Property(policy => policy.RebootPolicy).HasColumnName("reboot_policy");
            entity.Property(policy => policy.RebootAllowed).HasColumnName("reboot_allowed");
            // Consentimento de terceiros (D22/M250).
            entity.Property(policy => policy.Sources).HasColumnName("sources").HasColumnType("jsonb");
            entity.Property(policy => policy.AllowThirdPartyApps).HasColumnName("allow_third_party_apps");
            entity.Property(policy => policy.MaxInstallsPerRun).HasColumnName("max_installs_per_run");
            entity.Property(policy => policy.HideDeniedUpdates).HasColumnName("hide_denied_updates");
            entity.Property(policy => policy.UpdatedBy).HasColumnName("updated_by").HasMaxLength(200);
            entity.Property(policy => policy.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(policy => policy.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<PatchOsState>(entity =>
        {
            entity.ToTable("patch_os_states");
            entity.HasKey(state => state.Id);
            entity.HasIndex(state => state.AgentId).HasDatabaseName("ix_patch_os_states_agent");

            entity.Property(state => state.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(state => state.AgentId).HasColumnName("agent_id");
            entity.Property(state => state.CommandId).HasColumnName("command_id");
            entity.Property(state => state.AppliedBy).HasColumnName("applied_by").HasMaxLength(200);
            entity.Property(state => state.AppliedAt).HasColumnName("applied_at").HasColumnType("timestamptz");
            entity.Property(state => state.PreviousJson).HasColumnName("previous_json").HasColumnType("jsonb");
            entity.Property(state => state.AppliedJson).HasColumnName("applied_json").HasColumnType("jsonb");
            entity.Property(state => state.RevertedAt).HasColumnName("reverted_at").HasColumnType("timestamptz");
            entity.Property(state => state.RevertedBy).HasColumnName("reverted_by").HasMaxLength(200);

            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(state => state.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PatchRing>(entity =>
        {
            entity.ToTable("patch_rings");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(r => r.ScopeType).HasColumnName("scope_type");
            entity.Property(r => r.ClientId).HasColumnName("client_id");
            entity.Property(r => r.SiteId).HasColumnName("site_id");
            entity.Property(r => r.Name).HasColumnName("name").HasMaxLength(120).IsRequired();
            entity.Property(r => r.RingOrder).HasColumnName("ring_order");
            entity.Property(r => r.IsDefault).HasColumnName("is_default");
            entity.Property(r => r.DeferralDays).HasColumnName("deferral_days");
            entity.Property(r => r.SoakHours).HasColumnName("soak_hours");
            entity.Property(r => r.MaxFailureRatePercent).HasColumnName("max_failure_rate_percent").HasColumnType("numeric(5,2)");
            entity.Property(r => r.PostRebootOfflineMinutes).HasColumnName("post_reboot_offline_minutes");
            entity.Property(r => r.AutoPauseOnBreach).HasColumnName("auto_pause_on_breach");
            entity.Property(r => r.RequireManualPromotion).HasColumnName("require_manual_promotion");
            entity.Property(r => r.MaintenanceWindowOverrideJson).HasColumnName("maintenance_window_override_json").HasColumnType("jsonb");
            entity.Property(r => r.RebootPolicyOverride).HasColumnName("reboot_policy_override");
            entity.Property(r => r.AutoAssignLabelId).HasColumnName("auto_assign_label_id");
            entity.Property(r => r.IsActive).HasColumnName("is_active");
            entity.Property(r => r.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(r => r.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.HasIndex(r => new { r.ScopeType, r.ClientId, r.SiteId, r.RingOrder }).HasDatabaseName("ix_patch_rings_scope");
        });

        modelBuilder.Entity<PatchRingRollout>(entity =>
        {
            entity.ToTable("patch_ring_rollouts");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(r => r.ScopeType).HasColumnName("scope_type");
            entity.Property(r => r.ClientId).HasColumnName("client_id");
            entity.Property(r => r.SiteId).HasColumnName("site_id");
            entity.Property(r => r.GroupKey).HasColumnName("group_key").HasMaxLength(120).IsRequired();
            entity.Property(r => r.Source).HasColumnName("source").HasMaxLength(20).IsRequired();
            entity.Property(r => r.CurrentRingId).HasColumnName("current_ring_id");
            entity.Property(r => r.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            entity.Property(r => r.SoakStartedAt).HasColumnName("soak_started_at").HasColumnType("timestamptz");
            entity.Property(r => r.SoakEndsAt).HasColumnName("soak_ends_at").HasColumnType("timestamptz");
            entity.Property(r => r.EligibleAgents).HasColumnName("eligible_agents");
            entity.Property(r => r.SucceededAgents).HasColumnName("succeeded_agents");
            entity.Property(r => r.FailedAgents).HasColumnName("failed_agents");
            entity.Property(r => r.OfflinePostRebootAgents).HasColumnName("offline_post_reboot_agents");
            entity.Property(r => r.PauseReason).HasColumnName("pause_reason").HasMaxLength(1000);
            entity.Property(r => r.UpdatedBy).HasColumnName("updated_by").HasMaxLength(200);
            entity.Property(r => r.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(r => r.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<PatchRingRolloutAudit>(entity =>
        {
            entity.ToTable("patch_ring_rollout_audits");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(a => a.RolloutId).HasColumnName("rollout_id");
            entity.Property(a => a.Action).HasColumnName("action").HasMaxLength(48).IsRequired();
            entity.Property(a => a.FromStatus).HasColumnName("from_status").HasMaxLength(32);
            entity.Property(a => a.ToStatus).HasColumnName("to_status").HasMaxLength(32);
            entity.Property(a => a.FromRingId).HasColumnName("from_ring_id");
            entity.Property(a => a.ToRingId).HasColumnName("to_ring_id");
            entity.Property(a => a.Reason).HasColumnName("reason").HasMaxLength(1000);
            entity.Property(a => a.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(a => a.ActorName).HasColumnName("actor_name").HasMaxLength(200);
            entity.Property(a => a.RemoteIp).HasColumnName("remote_ip").HasMaxLength(64);
            entity.Property(a => a.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.HasOne<PatchRingRollout>()
                .WithMany()
                .HasForeignKey(a => a.RolloutId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PatchPackagePin>(entity =>
        {
            entity.ToTable("patch_package_pins");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(p => p.ScopeType).HasColumnName("scope_type");
            entity.Property(p => p.ClientId).HasColumnName("client_id");
            entity.Property(p => p.SiteId).HasColumnName("site_id");
            entity.Property(p => p.AgentId).HasColumnName("agent_id");
            entity.Property(p => p.PackageId).HasColumnName("package_id").HasMaxLength(200).IsRequired();
            entity.Property(p => p.PinnedVersion).HasColumnName("pinned_version").HasMaxLength(80);
            entity.Property(p => p.Reason).HasColumnName("reason").HasMaxLength(500).IsRequired();
            entity.Property(p => p.CreatedBy).HasColumnName("created_by").HasMaxLength(200);
            entity.Property(p => p.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });
    }
}