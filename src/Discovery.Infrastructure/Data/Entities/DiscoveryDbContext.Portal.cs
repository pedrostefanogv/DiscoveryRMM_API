using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Data;

// ── Client Portal & SSO: ClientIdentityProvider, ClientUser, ClientUserExternalIdentity, ClientUserSession ──

public partial class DiscoveryDbContext
{
    static partial void ConfigurePortal(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ClientIdentityProvider>(entity =>
        {
            entity.ToTable("client_identity_providers");
            entity.HasKey(p => p.Id);
            entity.HasIndex(p => new { p.ClientId, p.IsEnabled })
                .HasDatabaseName("ix_client_identity_providers_client_enabled");

            entity.Property(p => p.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(p => p.ClientId).HasColumnName("client_id");
            entity.Property(p => p.ProviderType).HasColumnName("provider_type").HasMaxLength(24).IsRequired();
            entity.Property(p => p.DisplayName).HasColumnName("display_name").HasMaxLength(200).IsRequired();
            entity.Property(p => p.IsEnabled).HasColumnName("is_enabled").HasDefaultValue(true);
            entity.Property(p => p.IsDefault).HasColumnName("is_default").HasDefaultValue(false);
            entity.Property(p => p.AllowIdpInitiatedSaml).HasColumnName("allow_idp_initiated_saml").HasDefaultValue(false);
            entity.Property(p => p.JitProvisioningEnabled).HasColumnName("jit_provisioning_enabled").HasDefaultValue(true);
            entity.Property(p => p.AllowedEmailDomainsJson).HasColumnName("allowed_email_domains").HasColumnType("jsonb").HasDefaultValue("[]");
            entity.Property(p => p.AutoLinkByVerifiedEmail).HasColumnName("auto_link_by_verified_email").HasDefaultValue(false);
            entity.Property(p => p.Issuer).HasColumnName("issuer").HasMaxLength(500);
            entity.Property(p => p.MetadataUrl).HasColumnName("metadata_url").HasMaxLength(1000);
            entity.Property(p => p.EncryptedConfiguration).HasColumnName("encrypted_configuration").HasColumnType("text").IsRequired();
            entity.Property(p => p.CertificateThumbprintsJson).HasColumnName("certificate_thumbprints").HasColumnType("jsonb").HasDefaultValue("[]");
            entity.Property(p => p.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(p => p.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");

            entity.HasOne<Client>()
                .WithMany()
                .HasForeignKey(p => p.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ClientUser>(entity =>
        {
            entity.ToTable("client_users");
            entity.HasKey(u => u.Id);
            entity.HasIndex(u => new { u.ClientId, u.NormalizedEmail })
                .IsUnique()
                .HasDatabaseName("ux_client_users_client_email");
            entity.HasIndex(u => new { u.ClientId, u.AdSid })
                .IsUnique()
                .HasFilter("ad_sid IS NOT NULL")
                .HasDatabaseName("ux_client_users_client_ad_sid");

            entity.Property(u => u.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(u => u.ClientId).HasColumnName("client_id");
            entity.Property(u => u.DefaultSiteId).HasColumnName("default_site_id");
            entity.Property(u => u.PortalRole).HasColumnName("portal_role").HasMaxLength(24).HasDefaultValue("member").IsRequired();
            entity.Property(u => u.Email).HasColumnName("email").HasMaxLength(320).IsRequired();
            entity.Property(u => u.NormalizedEmail).HasColumnName("normalized_email").HasMaxLength(320).IsRequired();
            entity.Property(u => u.FullName).HasColumnName("full_name").HasMaxLength(256).IsRequired();
            entity.Property(u => u.DepartmentName).HasColumnName("department_name").HasMaxLength(200);
            entity.Property(u => u.Phone).HasColumnName("phone").HasMaxLength(64);
            entity.Property(u => u.JobTitle).HasColumnName("job_title").HasMaxLength(150);
            entity.Property(u => u.AdSid).HasColumnName("ad_sid").HasMaxLength(128);
            entity.Property(u => u.AdUpn).HasColumnName("ad_upn").HasMaxLength(256);
            entity.Property(u => u.IsActive).HasColumnName("is_active").HasDefaultValue(true);
            entity.Property(u => u.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(u => u.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz");
            entity.Property(u => u.LastLoginAt).HasColumnName("last_login_at").HasColumnType("timestamptz");

            entity.HasOne<Client>()
                .WithMany()
                .HasForeignKey(u => u.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Site>()
                .WithMany()
                .HasForeignKey(u => u.DefaultSiteId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ClientUserExternalIdentity>(entity =>
        {
            entity.ToTable("client_user_external_identities");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.ClientId, e.ProviderId, e.ExternalSubject })
                .IsUnique()
                .HasDatabaseName("ux_client_user_ext_id");

            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(e => e.ClientId).HasColumnName("client_id");
            entity.Property(e => e.ClientUserId).HasColumnName("client_user_id");
            entity.Property(e => e.ProviderId).HasColumnName("provider_id");
            entity.Property(e => e.Issuer).HasColumnName("issuer").HasMaxLength(500).IsRequired();
            entity.Property(e => e.ExternalSubject).HasColumnName("external_subject").HasMaxLength(256).IsRequired();
            entity.Property(e => e.ExternalEmail).HasColumnName("external_email").HasMaxLength(320);
            entity.Property(e => e.RawClaimsSnapshotJson).HasColumnName("raw_claims_snapshot").HasColumnType("jsonb");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(e => e.LastAuthenticatedAt).HasColumnName("last_authenticated_at").HasColumnType("timestamptz");

            entity.HasOne<Client>()
                .WithMany()
                .HasForeignKey(e => e.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ClientUser>()
                .WithMany()
                .HasForeignKey(e => e.ClientUserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ClientIdentityProvider>()
                .WithMany()
                .HasForeignKey(e => e.ProviderId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ClientUserSession>(entity =>
        {
            entity.ToTable("client_user_sessions");
            entity.HasKey(s => s.Id);
            entity.HasIndex(s => s.RefreshTokenHash)
                .HasDatabaseName("ix_client_user_sessions_refresh_hash");
            entity.HasIndex(s => new { s.ClientUserId, s.RevokedAt })
                .HasDatabaseName("ix_client_user_sessions_user_active");

            entity.Property(s => s.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(s => s.ClientUserId).HasColumnName("client_user_id");
            entity.Property(s => s.ClientId).HasColumnName("client_id");
            entity.Property(s => s.AgentId).HasColumnName("agent_id");
            entity.Property(s => s.WindowsSessionSid).HasColumnName("windows_session_sid").HasMaxLength(128);
            entity.Property(s => s.AuthMethod).HasColumnName("auth_method").HasMaxLength(32).IsRequired();
            entity.Property(s => s.AccessTokenHash).HasColumnName("access_token_hash").HasMaxLength(128).IsRequired();
            entity.Property(s => s.RefreshTokenHash).HasColumnName("refresh_token_hash").HasMaxLength(128).IsRequired();
            entity.Property(s => s.IpAddress).HasColumnName("ip_address").HasMaxLength(64);
            entity.Property(s => s.UserAgent).HasColumnName("user_agent").HasMaxLength(512);
            entity.Property(s => s.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(s => s.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamptz");
            entity.Property(s => s.RevokedAt).HasColumnName("revoked_at").HasColumnType("timestamptz");
            entity.Property(s => s.RefreshTokenGracePeriodUntil).HasColumnName("refresh_token_grace_period_until").HasColumnType("timestamptz");

            entity.Ignore(s => s.IsRevoked);
            entity.Ignore(s => s.IsExpired);
            entity.Ignore(s => s.IsValid);
            entity.Ignore(s => s.IsWithinRefreshGracePeriod);

            entity.HasOne<ClientUser>()
                .WithMany()
                .HasForeignKey(s => s.ClientUserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Client>()
                .WithMany()
                .HasForeignKey(s => s.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Agent>()
                .WithMany()
                .HasForeignKey(s => s.AgentId)
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
