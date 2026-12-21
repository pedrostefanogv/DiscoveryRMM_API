using Discovery.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

public partial class DiscoveryDbContext
{
    static partial void ConfigureSupportCalls(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SupportCall>(entity =>
        {
            entity.ToTable("support_calls");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(c => c.ChatSessionId).HasColumnName("chat_session_id");
            entity.Property(c => c.TicketId).HasColumnName("ticket_id");
            entity.Property(c => c.AgentId).HasColumnName("agent_id");
            entity.Property(c => c.ClientId).HasColumnName("client_id");
            entity.Property(c => c.SiteId).HasColumnName("site_id");
            entity.Property(c => c.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16).IsConcurrencyToken();
            entity.Property(c => c.InitiatedByUserId).HasColumnName("initiated_by_user_id");
            entity.Property(c => c.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(c => c.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(c => c.RingExpiresAt).HasColumnName("ring_expires_at").HasColumnType("timestamptz");
            entity.Property(c => c.AcceptedAt).HasColumnName("accepted_at").HasColumnType("timestamptz");
            entity.Property(c => c.StartedAt).HasColumnName("started_at").HasColumnType("timestamptz");
            entity.Property(c => c.EndedAt).HasColumnName("ended_at").HasColumnType("timestamptz");
            entity.Property(c => c.EndedByUserId).HasColumnName("ended_by_user_id");
            entity.Property(c => c.EndReason).HasColumnName("end_reason").HasMaxLength(64);
            entity.Property(c => c.Version).HasColumnName("version").HasDefaultValue(1).IsConcurrencyToken();

            entity.HasIndex(c => new { c.ChatSessionId, c.Status }).HasDatabaseName("ix_support_calls_session_status");
            entity.HasIndex(c => new { c.AgentId, c.Status }).HasDatabaseName("ix_support_calls_agent_status");
            entity.HasIndex(c => new { c.Status, c.RingExpiresAt }).HasDatabaseName("ix_support_calls_status_ring_expires");
            entity.HasIndex(c => c.ChatSessionId).IsUnique().HasFilter("\"status\" IN ('Ringing', 'Active')").HasDatabaseName("ux_support_calls_open_session");
            entity.HasOne(c => c.ChatSession).WithMany().HasForeignKey(c => c.ChatSessionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(c => c.Participants).WithOne(p => p.Call).HasForeignKey(p => p.CallId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SupportCallParticipant>(entity =>
        {
            entity.ToTable("support_call_participants");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(p => p.CallId).HasColumnName("call_id");
            entity.Property(p => p.UserId).HasColumnName("user_id");
            entity.Property(p => p.AgentId).HasColumnName("agent_id");
            entity.Property(p => p.Role).HasColumnName("role").HasConversion<string>().HasMaxLength(16);
            entity.Property(p => p.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16).IsConcurrencyToken();
            entity.Property(p => p.InvitedByUserId).HasColumnName("invited_by_user_id");
            entity.Property(p => p.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(p => p.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(p => p.AcceptedAt).HasColumnName("accepted_at").HasColumnType("timestamptz");
            entity.Property(p => p.JoinedAt).HasColumnName("joined_at").HasColumnType("timestamptz");
            entity.Property(p => p.LeftAt).HasColumnName("left_at").HasColumnType("timestamptz");
            entity.Property(p => p.DeclinedAt).HasColumnName("declined_at").HasColumnType("timestamptz");
            entity.Property(p => p.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamptz");
            entity.Property(p => p.LeaseExpiresAt).HasColumnName("lease_expires_at").HasColumnType("timestamptz");
            entity.Property(p => p.Generation).HasColumnName("generation").HasDefaultValue(0).IsConcurrencyToken();

            entity.HasIndex(p => new { p.CallId, p.Status }).HasDatabaseName("ix_support_call_participants_call_status");
            entity.HasIndex(p => new { p.UserId, p.Status }).HasDatabaseName("ix_support_call_participants_user_status");
            entity.HasIndex(p => new { p.Status, p.LeaseExpiresAt }).HasDatabaseName("ix_support_call_participants_status_lease_expires");
            entity.HasIndex(p => new { p.CallId, p.UserId }).IsUnique().HasFilter("\"user_id\" IS NOT NULL").HasDatabaseName("ux_support_call_participants_call_user");
            entity.HasIndex(p => new { p.CallId, p.AgentId }).IsUnique().HasFilter("\"agent_id\" IS NOT NULL").HasDatabaseName("ux_support_call_participants_call_agent");
        });
    }
}
