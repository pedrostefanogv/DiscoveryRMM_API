using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

// ── Tickets & Workflow: Ticket, TicketComment, WorkflowState, WorkflowTransition,
//    Department, WorkflowProfile, TicketActivityLog, TicketSavedView ──

public partial class DiscoveryDbContext
{
    static partial void ConfigureTickets(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Ticket>(entity =>
        {
            entity.ToTable("tickets");
            entity.HasKey(ticket => ticket.Id);
            entity.HasIndex(ticket => ticket.ClientId).HasDatabaseName("ix_tickets_client_id");

            entity.Property(ticket => ticket.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(ticket => ticket.ClientId).HasColumnName("client_id");
            entity.Property(ticket => ticket.SiteId).HasColumnName("site_id");
            entity.Property(ticket => ticket.AgentId).HasColumnName("agent_id");
            entity.Property(ticket => ticket.Title).HasColumnName("title").HasMaxLength(500);
            entity.Property(ticket => ticket.Description).HasColumnName("description");
            entity.Property(ticket => ticket.SubmissionSnapshotMarkdown).HasColumnName("submission_snapshot_md");
            entity.Property(ticket => ticket.TemplateId).HasColumnName("template_id");
            entity.Property(ticket => ticket.TemplateName).HasColumnName("template_name").HasMaxLength(200);
            entity.HasIndex(ticket => ticket.TemplateId).HasDatabaseName("ix_tickets_template_id");
            entity.Property(ticket => ticket.WorkflowStateId).HasColumnName("workflow_state_id");
            entity.Property(ticket => ticket.Priority).HasColumnName("priority").HasConversion<int>();
            entity.Property(ticket => ticket.DepartmentId).HasColumnName("department_id");
            entity.Property(ticket => ticket.WorkflowProfileId).HasColumnName("workflow_profile_id");
            entity.Property(ticket => ticket.AssignedToUserId).HasColumnName("assigned_to_user_id");
            entity.Property(ticket => ticket.RequesterUserId).HasColumnName("requester_user_id");
            entity.Property(ticket => ticket.RequesterClientUserId).HasColumnName("requester_client_user_id");
            entity.Property(ticket => ticket.RequesterAuthMethod).HasColumnName("requester_auth_method").HasMaxLength(32);
            entity.Property(ticket => ticket.EmailThreadKey).HasColumnName("email_thread_key").HasMaxLength(64);
            entity.HasIndex(ticket => new { ticket.ClientId, ticket.RequesterClientUserId, ticket.CreatedAt })
                .IsDescending(false, false, true)
                .HasDatabaseName("ix_tickets_client_req_cu_created");
            entity.Property(ticket => ticket.SlaExpiresAt).HasColumnName("sla_expires_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.SlaBreached).HasColumnName("sla_breached");
            entity.Property(ticket => ticket.SlaFirstResponseExpiresAt).HasColumnName("sla_first_response_expires_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.FirstRespondedAt).HasColumnName("first_responded_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.FirstResponseSlaStartedAt).HasColumnName("first_response_sla_started_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.SlaPausedSeconds).HasColumnName("sla_paused_seconds").HasDefaultValue(0);
            entity.Property(ticket => ticket.SlaHoldStartedAt).HasColumnName("sla_hold_started_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.Rating).HasColumnName("rating");
            entity.Property(ticket => ticket.RatingFeedback).HasColumnName("rating_feedback").HasMaxLength(2000);
            entity.Property(ticket => ticket.RatedAt).HasColumnName("rated_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.RatedBy).HasColumnName("rated_by").HasMaxLength(255);
            entity.Property(ticket => ticket.Category).HasColumnName("category").HasMaxLength(100);
            entity.Property(ticket => ticket.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.ClosedAt).HasColumnName("closed_at").HasColumnType("timestamptz");
            entity.Property(ticket => ticket.DeletedAt).HasColumnName("deleted_at").HasColumnType("timestamptz");

            // Concorrência otimista: xmin é a versão de linha do Postgres.
            entity.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").IsRowVersion();

            entity.HasOne<Client>().WithMany().HasForeignKey(ticket => ticket.ClientId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Site>().WithMany().HasForeignKey(ticket => ticket.SiteId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Agent>().WithMany().HasForeignKey(ticket => ticket.AgentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Department>().WithMany().HasForeignKey(ticket => ticket.DepartmentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorkflowProfile>().WithMany().HasForeignKey(ticket => ticket.WorkflowProfileId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TicketComment>(entity =>
        {
            entity.ToTable("ticket_comments");
            entity.HasKey(comment => comment.Id);
            entity.HasIndex(comment => comment.TicketId).HasDatabaseName("ix_ticket_comments_ticket_id");
            // O histórico inclui comentários excluídos (soft delete); o índice
            // evita varredura quando a UI filtra/marca os excluídos.
            entity.HasIndex(comment => comment.DeletedAt).HasDatabaseName("ix_ticket_comments_deleted_at");

            entity.Property(comment => comment.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(comment => comment.TicketId).HasColumnName("ticket_id");
            entity.Property(comment => comment.Author).HasColumnName("author").HasMaxLength(200);
            entity.Property(comment => comment.AuthorClientUserId).HasColumnName("author_client_user_id");
            entity.Property(comment => comment.Content).HasColumnName("content");
            entity.Property(comment => comment.IsInternal).HasColumnName("is_internal");
            entity.Property(comment => comment.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(comment => comment.DeletedAt).HasColumnName("deleted_at").HasColumnType("timestamptz");
            entity.Property(comment => comment.DeletedBy).HasColumnName("deleted_by").HasMaxLength(200);
            entity.Property(comment => comment.SourceChannel).HasColumnName("source_channel").HasMaxLength(32);
            entity.Property(comment => comment.ExternalMessageId).HasColumnName("external_message_id").HasMaxLength(255);
            entity.Property(comment => comment.RawSanitizedContent).HasColumnName("raw_sanitized_content");
            entity.Property(comment => comment.AiAnalysisJson).HasColumnName("ai_analysis_json").HasColumnType("jsonb");

            entity.HasOne<Ticket>().WithMany().HasForeignKey(comment => comment.TicketId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TicketAiSummary>(entity =>
        {
            entity.ToTable("ticket_ai_summaries");
            entity.HasKey(summary => summary.TicketId);
            entity.HasIndex(summary => summary.ClientId).HasDatabaseName("ix_ticket_ai_summaries_client_id");
            entity.HasIndex(summary => summary.DepartmentId).HasDatabaseName("ix_ticket_ai_summaries_department_id");
            entity.HasIndex(summary => new { summary.Status, summary.NextRunAfterUtc }).HasDatabaseName("ix_ticket_ai_summaries_due");

            entity.Property(summary => summary.TicketId).HasColumnName("ticket_id").ValueGeneratedNever();
            entity.Property(summary => summary.ClientId).HasColumnName("client_id");
            entity.Property(summary => summary.SiteId).HasColumnName("site_id");
            entity.Property(summary => summary.DepartmentId).HasColumnName("department_id");
            entity.Property(summary => summary.Category).HasColumnName("category").HasMaxLength(120);
            entity.Property(summary => summary.SummaryKind).HasColumnName("summary_kind").HasMaxLength(24);
            entity.Property(summary => summary.SummaryMarkdown).HasColumnName("summary_markdown");
            entity.Property(summary => summary.SourceContentHash).HasColumnName("source_content_hash").HasMaxLength(64);
            entity.Property(summary => summary.SourceLastActivityAtUtc).HasColumnName("source_last_activity_at_utc").HasColumnType("timestamptz");
            entity.Property(summary => summary.SourceCommentCount).HasColumnName("source_comment_count");
            entity.Property(summary => summary.IncludesInternalNotes).HasColumnName("includes_internal_notes");
            entity.Property(summary => summary.Status).HasColumnName("status").HasMaxLength(32);
            entity.Property(summary => summary.LastError).HasColumnName("last_error").HasMaxLength(500);
            entity.Property(summary => summary.ModelVersion).HasColumnName("model_version").HasMaxLength(120);
            entity.Property(summary => summary.TokensUsed).HasColumnName("tokens_used");
            entity.Property(summary => summary.PromptVersionHash).HasColumnName("prompt_version_hash").HasMaxLength(64);
            entity.Property(summary => summary.Version).HasColumnName("version");
            entity.Property(summary => summary.RagReady).HasColumnName("rag_ready");
            entity.Property(summary => summary.RagIndexedAtUtc).HasColumnName("rag_indexed_at_utc").HasColumnType("timestamptz");
            entity.Property(summary => summary.GeneratedAtUtc).HasColumnName("generated_at_utc").HasColumnType("timestamptz");
            entity.Property(summary => summary.NextRunAfterUtc).HasColumnName("next_run_after_utc").HasColumnType("timestamptz");
            entity.Property(summary => summary.MaxRunAtUtc).HasColumnName("max_run_at_utc").HasColumnType("timestamptz");
            entity.Property(summary => summary.CooldownUntilUtc).HasColumnName("cooldown_until_utc").HasColumnType("timestamptz");
            entity.Property(summary => summary.UpdatedAtUtc).HasColumnName("updated_at_utc").HasColumnType("timestamptz");

            entity.HasOne<Ticket>().WithOne().HasForeignKey<TicketAiSummary>(summary => summary.TicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowState>(entity =>
        {
            entity.ToTable("workflow_states");
            entity.HasKey(state => state.Id);
            entity.HasIndex(state => state.ClientId).HasDatabaseName("ix_workflow_states_client_id");

            entity.Property(state => state.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(state => state.ClientId).HasColumnName("client_id");
            entity.Property(state => state.Name).HasColumnName("name").HasMaxLength(100);
            entity.Property(state => state.Color).HasColumnName("color").HasMaxLength(7);
            entity.Property(state => state.IsInitial).HasColumnName("is_initial");
            entity.Property(state => state.IsFinal).HasColumnName("is_final");
            entity.Property(state => state.SortOrder).HasColumnName("sort_order");
            entity.Property(state => state.PausesSla).HasColumnName("pauses_sla").HasDefaultValue(false);
            entity.Property(state => state.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            entity.HasOne<Client>().WithMany().HasForeignKey(state => state.ClientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowTransition>(entity =>
        {
            entity.ToTable("workflow_transitions");
            entity.HasKey(transition => transition.Id);
            entity.HasIndex(transition => transition.ClientId).HasDatabaseName("ix_workflow_transitions_client_id");
            entity.HasIndex(transition => transition.FromStateId).HasDatabaseName("ix_workflow_transitions_from");

            entity.Property(transition => transition.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(transition => transition.ClientId).HasColumnName("client_id");
            entity.Property(transition => transition.FromStateId).HasColumnName("from_state_id");
            entity.Property(transition => transition.ToStateId).HasColumnName("to_state_id");
            entity.Property(transition => transition.Name).HasColumnName("name").HasMaxLength(100);
            entity.Property(transition => transition.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            entity.HasOne<Client>().WithMany().HasForeignKey(transition => transition.ClientId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorkflowState>().WithMany().HasForeignKey(transition => transition.FromStateId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorkflowState>().WithMany().HasForeignKey(transition => transition.ToStateId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Department>(entity =>
        {
            entity.ToTable("departments");
            entity.HasKey(dept => dept.Id);
            entity.HasIndex(dept => dept.ClientId).HasDatabaseName("ix_departments_client_id");
            entity.HasIndex(dept => dept.IsActive).HasDatabaseName("ix_departments_is_active");
            entity.HasIndex(dept => dept.InheritFromGlobalId).HasDatabaseName("ix_departments_inherit_from_global_id");

            entity.Property(dept => dept.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(dept => dept.ClientId).HasColumnName("client_id");
            entity.Property(dept => dept.Name).HasColumnName("name").HasMaxLength(255);
            entity.Property(dept => dept.Description).HasColumnName("description").HasMaxLength(1000);
            entity.Property(dept => dept.InheritFromGlobalId).HasColumnName("inherit_from_global_id");
            entity.Property(dept => dept.SortOrder).HasColumnName("sort_order");
            entity.Property(dept => dept.IsActive).HasColumnName("is_active");
            entity.Property(dept => dept.AssignmentStrategy).HasColumnName("assignment_strategy");
            entity.Property(dept => dept.AssignmentStrategyOverride).HasColumnName("assignment_strategy_override");
            entity.Property(dept => dept.RoundRobinLastUserId).HasColumnName("round_robin_last_user_id");

            // Triagem por IA
            entity.Property(dept => dept.AiAssignmentMode).HasColumnName("ai_assignment_mode");
            entity.Property(dept => dept.AiAssignmentMinConfidence).HasColumnName("ai_assignment_min_confidence").HasColumnType("numeric(4,3)");
            entity.Property(dept => dept.AiAssignmentFallbackStrategy).HasColumnName("ai_assignment_fallback_strategy");
            entity.Property(dept => dept.AiAssignmentMaxCandidates).HasColumnName("ai_assignment_max_candidates");
            entity.Property(dept => dept.AiAssignmentWeightsJson).HasColumnName("ai_assignment_weights_json").HasColumnType("jsonb");
            entity.Property(dept => dept.AiAssignmentInstructions).HasColumnName("ai_assignment_instructions").HasColumnType("text");
            entity.Property(dept => dept.AiAssignmentUseAffinity).HasColumnName("ai_assignment_use_affinity");
            entity.Property(dept => dept.AiAssignmentMaxOutputTokens).HasColumnName("ai_assignment_max_output_tokens");

            // Overrides de herança campo a campo (NULL = herda do global).
            entity.Property(dept => dept.AiAssignmentModeOverride).HasColumnName("ai_assignment_mode_override");
            entity.Property(dept => dept.AiAssignmentMinConfidenceOverride).HasColumnName("ai_assignment_min_confidence_override").HasColumnType("numeric(4,3)");
            entity.Property(dept => dept.AiAssignmentFallbackStrategyOverride).HasColumnName("ai_assignment_fallback_strategy_override");
            entity.Property(dept => dept.AiAssignmentMaxCandidatesOverride).HasColumnName("ai_assignment_max_candidates_override");
            entity.Property(dept => dept.AiAssignmentWeightsJsonOverride).HasColumnName("ai_assignment_weights_json_override").HasColumnType("jsonb");
            entity.Property(dept => dept.AiAssignmentInstructionsOverride).HasColumnName("ai_assignment_instructions_override").HasColumnType("text");
            entity.Property(dept => dept.AiAssignmentUseAffinityOverride).HasColumnName("ai_assignment_use_affinity_override");
            entity.Property(dept => dept.AiAssignmentMaxOutputTokensOverride).HasColumnName("ai_assignment_max_output_tokens_override");

            // Aprendizado (competências e pesos)
            entity.Property(dept => dept.AiSkillLearningMode).HasColumnName("ai_skill_learning_mode");
            entity.Property(dept => dept.AiSkillMinEvidence).HasColumnName("ai_skill_min_evidence");
            entity.Property(dept => dept.AiSkillMaxTags).HasColumnName("ai_skill_max_tags");
            entity.Property(dept => dept.AiWeightLearningMode).HasColumnName("ai_weight_learning_mode");
            entity.Property(dept => dept.AiWeightMaxDeltaPerCycle).HasColumnName("ai_weight_max_delta_per_cycle").HasColumnType("numeric(4,3)");
            entity.Property(dept => dept.AiWeightCycleDays).HasColumnName("ai_weight_cycle_days");
            entity.Property(dept => dept.AiWeightMin).HasColumnName("ai_weight_min").HasColumnType("numeric(4,3)");
            entity.Property(dept => dept.AiWeightMax).HasColumnName("ai_weight_max").HasColumnType("numeric(4,3)");

            // Overrides dos 8 campos de aprendizado (NULL = herda do global).
            entity.Property(dept => dept.AiSkillLearningModeOverride).HasColumnName("ai_skill_learning_mode_override");
            entity.Property(dept => dept.AiSkillMinEvidenceOverride).HasColumnName("ai_skill_min_evidence_override");
            entity.Property(dept => dept.AiSkillMaxTagsOverride).HasColumnName("ai_skill_max_tags_override");
            entity.Property(dept => dept.AiWeightLearningModeOverride).HasColumnName("ai_weight_learning_mode_override");
            entity.Property(dept => dept.AiWeightMaxDeltaPerCycleOverride).HasColumnName("ai_weight_max_delta_per_cycle_override").HasColumnType("numeric(4,3)");
            entity.Property(dept => dept.AiWeightCycleDaysOverride).HasColumnName("ai_weight_cycle_days_override");
            entity.Property(dept => dept.AiWeightMinOverride).HasColumnName("ai_weight_min_override").HasColumnType("numeric(4,3)");
            entity.Property(dept => dept.AiWeightMaxOverride).HasColumnName("ai_weight_max_override").HasColumnType("numeric(4,3)");
            entity.Property(dept => dept.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(dept => dept.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");

            entity.HasOne<Client>().WithMany().HasForeignKey(dept => dept.ClientId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowProfile>(entity =>
        {
            entity.ToTable("workflow_profiles");
            entity.HasKey(profile => profile.Id);
            entity.HasIndex(profile => profile.DepartmentId).HasDatabaseName("ix_workflow_profiles_dept");
            entity.HasIndex(profile => profile.ClientId).HasDatabaseName("ix_workflow_profiles_client");

            entity.Property(profile => profile.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(profile => profile.ClientId).HasColumnName("client_id");
            entity.Property(profile => profile.DepartmentId).HasColumnName("department_id");
            entity.Property(profile => profile.Name).HasColumnName("name").HasMaxLength(255);
            entity.Property(profile => profile.Description).HasColumnName("description").HasMaxLength(1000);
            entity.Property(profile => profile.SlaHours).HasColumnName("sla_hours");
            entity.Property(profile => profile.FirstResponseSlaHours).HasColumnName("first_response_sla_hours").HasDefaultValue(4);
            entity.Property(profile => profile.DefaultPriority).HasColumnName("default_priority").HasConversion<string>().HasMaxLength(50);
            entity.Property(profile => profile.IsActive).HasColumnName("is_active");
            entity.Property(profile => profile.SlaCalendarId).HasColumnName("sla_calendar_id");
            entity.Property(profile => profile.SlaWarningPercent).HasColumnName("sla_warning_percent");
            entity.Property(profile => profile.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(profile => profile.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");

            entity.HasOne<Client>().WithMany().HasForeignKey(profile => profile.ClientId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Department>().WithMany().HasForeignKey(profile => profile.DepartmentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TicketActivityLog>(entity =>
        {
            entity.ToTable("ticket_activity_logs");
            entity.HasKey(log => log.Id);
            entity.HasIndex(log => log.TicketId).HasDatabaseName("ix_ticket_activity_logs_ticket");
            entity.HasIndex(log => log.CreatedAt).HasDatabaseName("ix_ticket_activity_logs_created").IsDescending();
            entity.HasIndex(log => log.Type).HasDatabaseName("ix_ticket_activity_logs_type");

            entity.Property(log => log.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(log => log.TicketId).HasColumnName("ticket_id");
            entity.Property(log => log.Type).HasColumnName("activity_type").HasConversion<string>().HasMaxLength(50);
            entity.Property(log => log.ChangedByUserId).HasColumnName("changed_by_user_id");
            entity.Property(log => log.OldValue).HasColumnName("old_value").HasMaxLength(1000);
            entity.Property(log => log.NewValue).HasColumnName("new_value").HasMaxLength(1000);
            entity.Property(log => log.Comment).HasColumnName("comment").HasMaxLength(2000);
            entity.Property(log => log.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            entity.HasOne<Ticket>().WithMany().HasForeignKey(log => log.TicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TicketSavedView>(entity =>
        {
            entity.ToTable("ticket_saved_views");
            entity.HasKey(v => v.Id);
            entity.HasIndex(v => v.UserId).HasDatabaseName("ix_ticket_saved_views_user_id");
            entity.HasIndex(v => v.ClientId).HasDatabaseName("ix_ticket_saved_views_client_id");
            entity.HasIndex(v => v.IsShared).HasDatabaseName("ix_ticket_saved_views_is_shared");

            entity.Property(v => v.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(v => v.UserId).HasColumnName("user_id");
            entity.Property(v => v.ClientId).HasColumnName("client_id");
            entity.Property(v => v.Name).HasColumnName("name").HasMaxLength(100);
            entity.Property(v => v.FilterJson).HasColumnName("filter_json").HasColumnType("jsonb");
            entity.Property(v => v.IsShared).HasColumnName("is_shared");
            entity.Property(v => v.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(v => v.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<TicketRelation>(entity =>
        {
            entity.ToTable("ticket_relations");
            entity.HasKey(relation => relation.Id);
            entity.HasIndex(relation => relation.SourceTicketId).HasDatabaseName("ix_ticket_relations_source");
            entity.HasIndex(relation => relation.TargetTicketId).HasDatabaseName("ix_ticket_relations_target");

            entity.Property(relation => relation.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(relation => relation.SourceTicketId).HasColumnName("source_ticket_id");
            entity.Property(relation => relation.TargetTicketId).HasColumnName("target_ticket_id");
            entity.Property(relation => relation.RelationTypeValue).HasColumnName("relation_type");
            entity.Property(relation => relation.CreatedBy).HasColumnName("created_by").HasMaxLength(255);
            entity.Property(relation => relation.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            // FKs para tickets: cascade garante que deletar um chamado limpe as relações.
            entity.HasOne(relation => relation.SourceTicket).WithMany()
                .HasForeignKey(relation => relation.SourceTicketId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(relation => relation.TargetTicket).WithMany()
                .HasForeignKey(relation => relation.TargetTicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TicketWorklog>(entity =>
        {
            entity.ToTable("ticket_worklogs");
            entity.HasKey(w => w.Id);
            entity.HasIndex(w => w.TicketId).HasDatabaseName("ix_ticket_worklogs_ticket_id");

            entity.Property(w => w.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(w => w.TicketId).HasColumnName("ticket_id");
            entity.Property(w => w.UserId).HasColumnName("user_id");
            entity.Property(w => w.Minutes).HasColumnName("minutes");
            entity.Property(w => w.Description).HasColumnName("description").HasMaxLength(1000);
            entity.Property(w => w.IsBillable).HasColumnName("is_billable");
            entity.Property(w => w.WorkDate).HasColumnName("work_date").HasColumnType("timestamptz");
            entity.Property(w => w.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(w => w.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");

            entity.HasOne(w => w.Ticket).WithMany()
                .HasForeignKey(w => w.TicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TicketMergeRecord>(entity =>
        {
            entity.ToTable("ticket_merge_records");
            entity.HasKey(record => record.Id);
            entity.HasIndex(record => record.SourceTicketId).HasDatabaseName("ix_ticket_merge_records_source");
            entity.HasIndex(record => record.TargetTicketId).HasDatabaseName("ix_ticket_merge_records_target");

            entity.Property(record => record.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(record => record.SourceTicketId).HasColumnName("source_ticket_id");
            entity.Property(record => record.TargetTicketId).HasColumnName("target_ticket_id");
            entity.Property(record => record.MergedBy).HasColumnName("merged_by").HasMaxLength(255);
            entity.Property(record => record.Reason).HasColumnName("reason").HasMaxLength(1000);
            entity.Property(record => record.MergedAt).HasColumnName("merged_at").HasColumnType("timestamptz");

            entity.HasOne(record => record.SourceTicket).WithMany()
                .HasForeignKey(record => record.SourceTicketId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(record => record.TargetTicket).WithMany()
                .HasForeignKey(record => record.TargetTicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TicketMacro>(entity =>
        {
            entity.ToTable("ticket_macros");
            entity.HasKey(m => m.Id);
            entity.HasIndex(m => m.ClientId).HasDatabaseName("ix_ticket_macros_client");
            entity.HasIndex(m => m.DepartmentId).HasDatabaseName("ix_ticket_macros_department");
            entity.Property(m => m.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(m => m.ClientId).HasColumnName("client_id");
            entity.Property(m => m.DepartmentId).HasColumnName("department_id");
            entity.Property(m => m.Name).HasColumnName("name").HasMaxLength(200);
            entity.Property(m => m.Description).HasColumnName("description").HasMaxLength(1000);
            entity.Property(m => m.Content).HasColumnName("content");
            entity.Property(m => m.RunbookStepsJson).HasColumnName("runbook_steps_json").HasColumnType("jsonb");
            entity.Property(m => m.IsActive).HasColumnName("is_active");
            entity.Property(m => m.CreatedBy).HasColumnName("created_by").HasMaxLength(255);
            entity.Property(m => m.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(m => m.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<TicketAnswer>(entity =>
        {
            entity.ToTable("ticket_answers");
            entity.HasKey(a => a.Id);
            entity.HasIndex(a => new { a.TicketId, a.QuestionKey })
                .IsUnique()
                .HasDatabaseName("ux_ticket_answers_ticket_question");
            entity.HasIndex(a => new { a.QuestionKey, a.ValueText }).HasDatabaseName("ix_ticket_answers_key_value");
            entity.HasIndex(a => a.TemplateId).HasDatabaseName("ix_ticket_answers_template");

            entity.Property(a => a.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(a => a.TicketId).HasColumnName("ticket_id");
            entity.Property(a => a.TemplateId).HasColumnName("template_id");
            entity.Property(a => a.QuestionKey).HasColumnName("question_key").HasMaxLength(100);
            entity.Property(a => a.QuestionLabel).HasColumnName("question_label").HasMaxLength(200);
            entity.Property(a => a.ValueText).HasColumnName("value_text");
            entity.Property(a => a.ValueJson).HasColumnName("value_json").HasColumnType("jsonb");
            entity.Property(a => a.SortOrder).HasColumnName("sort_order");
            entity.Property(a => a.Embedding).HasColumnName("embedding").HasColumnType("vector(1536)");
            entity.Property(a => a.EmbeddingGeneratedAt).HasColumnName("embedding_generated_at").HasColumnType("timestamptz");
            entity.Property(a => a.IsSensitive).HasColumnName("is_sensitive");
            entity.Property(a => a.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            entity.HasOne<Ticket>().WithMany().HasForeignKey(a => a.TicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TicketTemplate>(entity =>
        {
            entity.ToTable("ticket_templates");
            entity.HasKey(t => t.Id);
            entity.HasIndex(t => t.ClientId).HasDatabaseName("ix_ticket_templates_client");
            entity.HasIndex(t => t.DepartmentId).HasDatabaseName("ix_ticket_templates_department");
            entity.Property(t => t.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(t => t.ClientId).HasColumnName("client_id");
            entity.Property(t => t.DepartmentId).HasColumnName("department_id");
            entity.Property(t => t.Name).HasColumnName("name").HasMaxLength(200);
            entity.Property(t => t.Title).HasColumnName("title").HasMaxLength(500);
            entity.Property(t => t.Description).HasColumnName("description");
            entity.Property(t => t.Priority).HasColumnName("priority").HasConversion<string>().HasMaxLength(50);
            entity.Property(t => t.Category).HasColumnName("category").HasMaxLength(100);
            entity.Property(t => t.CustomFieldDefaultsJson).HasColumnName("custom_field_defaults_json").HasColumnType("jsonb");
            entity.Property(t => t.QuestionsJson).HasColumnName("questions_json").HasColumnType("jsonb");
            entity.Property(t => t.IsActive).HasColumnName("is_active");
            entity.Property(t => t.RequiresApproval).HasColumnName("requires_approval");
            entity.Property(t => t.DefaultApproverUserId).HasColumnName("default_approver_user_id");
            entity.Property(t => t.PauseSlaOnApproval).HasColumnName("pause_sla_on_approval");
            entity.Property(t => t.BlockCloseUntilApproved).HasColumnName("block_close_until_approved");
            entity.Property(t => t.ApprovalPrompt).HasColumnName("approval_prompt").HasMaxLength(500);
            entity.Property(t => t.CreatedBy).HasColumnName("created_by").HasMaxLength(255);
            entity.Property(t => t.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(t => t.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
        });

        modelBuilder.Entity<TicketApproval>(entity =>
        {
            entity.ToTable("ticket_approvals");
            entity.HasKey(a => a.Id);
            entity.HasIndex(a => a.TicketId).HasDatabaseName("ix_ticket_approvals_ticket_id");
            entity.HasIndex(a => new { a.ApproverUserId, a.Status }).HasDatabaseName("ix_ticket_approvals_approver_status");
            entity.HasIndex(a => new { a.ApproverClientUserId, a.Status }).HasDatabaseName("ix_ticket_approvals_approver_cu_status");

            entity.Property(a => a.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(a => a.TicketId).HasColumnName("ticket_id");
            entity.Property(a => a.Title).HasColumnName("title").HasMaxLength(200);
            entity.Property(a => a.Reason).HasColumnName("reason").HasMaxLength(1000);
            entity.Property(a => a.Status).HasColumnName("status").HasConversion<int>();
            entity.Property(a => a.RequestedByUserId).HasColumnName("requested_by_user_id");
            entity.Property(a => a.ApproverUserId).HasColumnName("approver_user_id");
            entity.Property(a => a.ApproverClientUserId).HasColumnName("approver_client_user_id");
            entity.Property(a => a.DecidedByUserId).HasColumnName("decided_by_user_id");
            entity.Property(a => a.DecidedByClientUserId).HasColumnName("decided_by_client_user_id");
            entity.Property(a => a.DecisionComment).HasColumnName("decision_comment").HasMaxLength(1000);
            entity.Property(a => a.PauseSla).HasColumnName("pause_sla");
            entity.Property(a => a.BlockCloseUntilApproved).HasColumnName("block_close_until_approved");
            entity.Property(a => a.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(a => a.DecidedAt).HasColumnName("decided_at").HasColumnType("timestamptz");

            entity.HasOne(a => a.Ticket).WithMany()
                .HasForeignKey(a => a.TicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DepartmentMember>(entity =>
        {
            entity.ToTable("department_members");
            entity.HasKey(m => m.Id);
            entity.HasIndex(m => m.DepartmentId).HasDatabaseName("ix_department_members_department");
            entity.HasIndex(m => new { m.DepartmentId, m.UserId }).IsUnique().HasDatabaseName("ux_department_members_dept_user");
            entity.Property(m => m.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(m => m.DepartmentId).HasColumnName("department_id");
            entity.Property(m => m.UserId).HasColumnName("user_id");
            entity.Property(m => m.IsActive).HasColumnName("is_active");
            entity.Property(m => m.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            // Perfil usado pela triagem por IA
            entity.Property(m => m.SkillTagsJson).HasColumnName("skill_tags_json").HasColumnType("jsonb");
            entity.Property(m => m.SkillLevel).HasColumnName("skill_level");
            entity.Property(m => m.MaxOpenTickets).HasColumnName("max_open_tickets");
            entity.Property(m => m.Weight).HasColumnName("weight").HasColumnType("numeric(4,2)");
            entity.Property(m => m.AcceptsAiAssignment).HasColumnName("accepts_ai_assignment");

            entity.HasOne<Department>().WithMany().HasForeignKey(m => m.DepartmentId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
