using Discovery.Api.Controllers;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Tickets.Chat.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.Tickets.Chat;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>Regressões das correções de segurança, concorrência e performance (Ondas 1-3).</summary>
[TestFixture]
public class AuditRemediationRegressionTests
{
    [Test]
    public async Task SupportCallController_AdHocSession_RejectsNonMember()
    {
        var owner = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        var session = new TicketChatSession
        {
            Id = Guid.NewGuid(), TicketId = null, AgentId = Guid.NewGuid(),
            ClientId = Guid.NewGuid(), SiteId = Guid.NewGuid(),
            Status = TicketChatSessionStatus.Active, StartedByUserId = owner
        };
        var controller = new SupportCallController(
            calls: null!,
            callRepository: null!,
            chatRepository: new SingleSessionChatRepo(session),
            chatAccessGuard: new MembershipGuard((sid, uid) => sid == session.Id && uid == owner),
            ticketAccessGuard: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Items["UserId"] = outsider;

        var result = await controller.Current(session.Id, CancellationToken.None);

        Assert.That(result, Is.InstanceOf<NotFoundResult>());
    }

    [Test]
    public async Task SupportChatController_DownloadAttachment_RejectsCrossSessionTicketAttachment()
    {
        var owner = Guid.NewGuid();
        var ticketId = Guid.NewGuid();
        var sessionA = new TicketChatSession
        {
            Id = Guid.NewGuid(), TicketId = ticketId, AgentId = Guid.NewGuid(),
            ClientId = Guid.NewGuid(), SiteId = Guid.NewGuid(),
            Status = TicketChatSessionStatus.Active, StartedByUserId = owner
        };
        var otherSessionId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var attachment = new Attachment
        {
            Id = attachmentId, EntityType = "TicketChat", EntityId = ticketId,
            FileName = "secret.txt", ContentType = "text/plain"
        };
        var partRepo = new InMemoryTicketChatParticipantRepository { AttachmentSessionId = otherSessionId };

        var controller = new SupportChatController(
            mediator: null!,
            chatRepository: new SingleSessionChatRepo(sessionA),
            chatAccessGuard: new MembershipGuard((_, _) => true),
            agentRepository: null!,
            siteRepository: null!,
            accessGuard: new AllowTicketGuard(),
            scopeContext: null!,
            presenceService: null!,
            attachmentService: null!,
            attachmentRepository: F02NullProxy<IAttachmentRepository>.Create((method, args) =>
                method.Name == nameof(IAttachmentRepository.GetByIdAsync)
                    ? Task.FromResult<Attachment?>(args is [Guid id, ..] && id == attachment.Id ? attachment : null)
                    : null),
            participantRepository: partRepo)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Items["UserId"] = owner;

        var result = await controller.DownloadAttachment(sessionA.Id, attachmentId, CancellationToken.None);

        Assert.That(result, Is.InstanceOf<NotFoundResult>(),
            "anexo pertencente a outra sessão do mesmo ticket não pode ser baixado pela sessão atual");
    }

    [Test]
    public async Task SupportChatController_LinkToTicket_RejectsCollaboratorNonOwner()
    {
        var owner = Guid.NewGuid();
        var collaborator = Guid.NewGuid();
        var session = new TicketChatSession
        {
            Id = Guid.NewGuid(), TicketId = null, AgentId = Guid.NewGuid(),
            ClientId = Guid.NewGuid(), SiteId = Guid.NewGuid(),
            Status = TicketChatSessionStatus.Active, StartedByUserId = owner
        };
        var controller = new SupportChatController(
            mediator: null!,
            chatRepository: new SingleSessionChatRepo(session),
            chatAccessGuard: new MembershipGuard(
                isMember: (_, uid) => uid == owner || uid == collaborator,
                isOwner: (_, uid) => uid == owner),
            agentRepository: null!,
            siteRepository: null!,
            accessGuard: new AllowTicketGuard(),
            scopeContext: null!,
            presenceService: null!,
            attachmentService: null!,
            attachmentRepository: null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Items["UserId"] = collaborator;

        var result = await controller.LinkToTicket(session.Id, new LinkSupportChatToTicketRequest(Title: "Novo"), CancellationToken.None);

        Assert.That(result, Is.InstanceOf<NotFoundResult>());
    }

    [Test]
    public async Task EndTicketChatSession_LogsActualEndedByUserId_NotSessionOwner()
    {
        var ownerId = Guid.NewGuid();
        var collaboratorId = Guid.NewGuid();
        var ticketId = Guid.NewGuid();
        var session = new TicketChatSession
        {
            Id = Guid.NewGuid(), TicketId = ticketId, AgentId = Guid.NewGuid(),
            ClientId = Guid.NewGuid(), SiteId = Guid.NewGuid(),
            Status = TicketChatSessionStatus.Active, StartedByUserId = ownerId
        };
        var activityLog = new CapturingActivityLog();
        var handler = new EndTicketChatSessionCommandHandler(
            new SingleSessionChatRepo(session),
            new NoopPublisher(),
            activityLog,
            NullLogger<EndTicketChatSessionCommandHandler>.Instance);

        var result = await handler.Handle(new EndTicketChatSessionCommand(session.Id, "support", "support_closed", collaboratorId), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(activityLog.LastChangedByUserId, Is.EqualTo(collaboratorId));
    }

    [Test]
    public async Task RemoteSessionPolicyHelper_ResolvesGlobalWhenSiteEmpty_AndDoesNotLeakIceWhenDisabled()
    {
        var policyJson = """{"enabled":true,"kinds":["screen"],"ice":{"stunUrls":["stun:stun.test:3478"],"turnUrls":["turn:turn.test:3478"],"turnUsername":"u","turnCredential":"secret"}}""";
        var resolver = new FakeConfigResolver(policyJson, enabled: false);
        var options = new RemoteAccessOptions
        {
            WebRtc = new RemoteAccessWebRtcBootstrapOptions { Enabled = true, TurnUrls = ["turn:fallback.test:3478"], TurnUsername = "u2", TurnCredential = "s2" }
        };

        var resolved = await RemoteSessionPolicyHelper.ResolveWebRtcPolicyAsync(Guid.Empty, options, resolver, NullLogger.Instance);
        var ice = RemoteSessionPolicyHelper.BuildWebRtcIceServers(resolved, Guid.NewGuid(), options, NullLogger.Instance);

        Assert.Multiple(() =>
        {
            Assert.That(resolver.LastLevel, Is.EqualTo("Server"), "siteId vazio deve resolver política global do servidor");
            Assert.That(resolved.Enabled, Is.False);
            Assert.That(ice, Is.Empty, "com WebRTC desligado, nenhum servidor ICE/TURN deve ser emitido");
        });
    }

    [Test]
    public async Task TicketChatHistoryForUser_FiltersByMembershipAndPaginates_AndExpireInvitedBatches()
    {
        var dbOpts = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"audit-remediation-{Guid.NewGuid():N}").Options;
        await using var db = new MinimalChatDb(dbOpts);

        var ticketId = Guid.NewGuid();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var now = DateTime.UtcNow;

        for (var i = 0; i < 3; i++)
        {
            var s = new TicketChatSession { Id = Guid.NewGuid(), TicketId = ticketId, AgentId = Guid.NewGuid(), ClientId = Guid.NewGuid(), Status = TicketChatSessionStatus.Ended, StartedAt = now.AddMinutes(-10 + i), CreatedAt = now, UpdatedAt = now };
            db.TicketChatSessions.Add(s);
            db.TicketChatParticipants.Add(new TicketChatParticipant { Id = Guid.NewGuid(), SessionId = s.Id, UserId = i == 1 ? userB : userA, Role = TicketChatParticipantRole.Owner, Status = TicketChatParticipantStatus.Active, CreatedAt = now, UpdatedAt = now });
        }
        // Convite vencido para testar ExpireInvitedAsync em lote
        var expiredSession = new TicketChatSession { Id = Guid.NewGuid(), TicketId = ticketId, AgentId = Guid.NewGuid(), ClientId = Guid.NewGuid(), Status = TicketChatSessionStatus.Active, StartedAt = now, CreatedAt = now, UpdatedAt = now };
        db.TicketChatSessions.Add(expiredSession);
        db.TicketChatParticipants.Add(new TicketChatParticipant { Id = Guid.NewGuid(), SessionId = expiredSession.Id, UserId = userB, Role = TicketChatParticipantRole.Collaborator, Status = TicketChatParticipantStatus.Invited, ExpiresAt = now.AddMinutes(-1), CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        var chatRepo = new TicketChatRepository(db);
        var userAHistory = await chatRepo.GetHistoryForUserAsync(ticketId, userA, skip: 0, take: 2);
        Assert.That(userAHistory, Has.Count.EqualTo(2));

        var partRepo = new TicketChatParticipantRepository(db);
        var expiredCount = await partRepo.ExpireInvitedAsync(now);
        Assert.That(expiredCount, Is.EqualTo(1));
    }

    private sealed class MembershipGuard(Func<Guid, Guid?, bool> isMember, Func<Guid, Guid?, bool>? isOwner = null) : ITicketChatAccessGuard
    {
        public Task<bool> HasActiveMembershipAsync(Guid sessionId, Guid? userId, CancellationToken ct = default) => Task.FromResult(isMember(sessionId, userId));
        public Task<bool> IsActiveOwnerAsync(Guid sessionId, Guid? userId, CancellationToken ct = default) => Task.FromResult((isOwner ?? isMember)(sessionId, userId));
    }

    private sealed class AllowTicketGuard : ITicketAccessGuard
    {
        public Task<bool> CanAccessTicketAsync(Guid ticketId, ActionType action, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class SingleSessionChatRepo(TicketChatSession session) : ITicketChatRepository
    {
        public Task<TicketChatSession?> GetByIdAsync(Guid sessionId, CancellationToken ct = default) => Task.FromResult<TicketChatSession?>(sessionId == session.Id ? session : null);
        public Task<TicketChatSession?> GetCurrentForTicketAsync(Guid ticketId, CancellationToken ct = default) => Task.FromResult<TicketChatSession?>(null);
        public Task<TicketChatSession?> GetCurrentForAgentAsync(Guid agentId, CancellationToken ct = default) => Task.FromResult<TicketChatSession?>(null);
        public Task<TicketChatSession?> GetLatestForTicketAsync(Guid ticketId, CancellationToken ct = default) => Task.FromResult<TicketChatSession?>(null);
        public Task<TicketChatSession?> GetLatestForAgentAsync(Guid agentId, CancellationToken ct = default) => Task.FromResult<TicketChatSession?>(null);
        public Task AddSessionAsync(TicketChatSession s, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateSessionAsync(TicketChatSession s, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TicketChatSession>> GetHistoryAsync(Guid ticketId, int skip, int take, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TicketChatSession>>([]);
        public Task<IReadOnlyList<TicketChatMessage>> GetMessagesAsync(Guid sessionId, long afterSequence, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TicketChatMessage>>([]);
        public Task<(TicketChatMessage Message, bool Created)> AppendMessageAsync(Guid sessionId, TicketChatMessage message, IReadOnlyList<Guid> attachmentIds, CancellationToken ct = default) => Task.FromResult((message, true));
        public Task<IReadOnlyList<TicketChatAttachmentRef>> GetAttachmentsForMessagesAsync(IReadOnlyList<Guid> messageIds, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TicketChatAttachmentRef>>([]);
        public Task<IReadOnlyList<TicketChatSession>> GetExpiredPendingAsync(DateTime nowUtc, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TicketChatSession>>([]);
        public Task<IReadOnlyList<TicketChatSession>> GetInactiveActiveAsync(DateTime cutoffUtc, int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TicketChatSession>>([]);
        public Task<IReadOnlyList<TicketChatSession>> GetActiveForClosedTicketsAsync(int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TicketChatSession>>([]);
    }

    private sealed class CapturingActivityLog : IActivityLogService
    {
        public Guid? LastChangedByUserId { get; private set; }
        public Task<TicketActivityLog> LogStateChangeAsync(Guid ticketId, Guid? changedByUserId, Guid oldStateId, Guid newStateId) => throw new NotSupportedException();
        public Task<TicketActivityLog> LogAssignmentAsync(Guid ticketId, Guid? changedByUserId, Guid? oldUserId, Guid? newUserId) => throw new NotSupportedException();
        public Task<TicketActivityLog> LogActivityAsync(Guid ticketId, TicketActivityType type, Guid? changedByUserId, string? oldValue = null, string? newValue = null, string? comment = null)
        { LastChangedByUserId = changedByUserId; return Task.FromResult(new TicketActivityLog()); }
        public Task<TicketActivityLog> LogPriorityChangeAsync(Guid ticketId, Guid? changedByUserId, string oldPriority, string newPriority) => throw new NotSupportedException();
        public Task<TicketActivityLog> LogDepartmentChangeAsync(Guid ticketId, Guid? changedByUserId, string oldDept, string newDept) => throw new NotSupportedException();
    }

    private sealed class NoopPublisher : ITicketChatEnvelopePublisher
    {
        public Task PublishSessionOpenedAsync(TicketChatSession session, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishMessageToAgentAsync(TicketChatSession session, TicketChatMessage message, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishSessionEndedAsync(TicketChatSession session, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishSessionDeclinedAsync(TicketChatSession session, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishActivitySignalAsync(TicketChatSession session, TicketChatMessage message, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishSessionStatusSignalAsync(TicketChatSession session, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeConfigResolver(string policyJson, bool enabled) : IConfigurationResolver
    {
        public string? LastLevel { get; private set; }
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null)
        {
            LastLevel = level;
            if (key == nameof(ServerConfiguration.RemoteAccessWebRtcPolicyJson)) return Task.FromResult((T?)(object)policyJson);
            if (key == nameof(ServerConfiguration.RemoteAccessWebRtcEnabled)) return Task.FromResult((T?)(object)enabled);
            return Task.FromResult(default(T?));
        }
        public Task<ServerConfiguration> GetServerAsync() => throw new NotSupportedException();
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => throw new NotSupportedException();
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => throw new NotSupportedException();
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => throw new NotSupportedException();
        public Task<BrandingSettings> GetBrandingSettingsAsync() => throw new NotSupportedException();
        public Task<AIIntegrationSettings> GetAISettingsAsync() => throw new NotSupportedException();
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => throw new NotSupportedException();
        public Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ValidateInheritanceAsync() => throw new NotSupportedException();
        public void ClearCache() { }
    }

    private sealed class MinimalChatDb(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowed = new HashSet<Type> { typeof(TicketChatSession), typeof(TicketChatParticipant) };
            foreach (var type in typeof(TicketChatSession).Assembly.GetTypes().Where(t => t.IsClass && t.Namespace?.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal) == true && !allowed.Contains(t)))
                modelBuilder.Ignore(type);
            modelBuilder.Entity<TicketChatSession>(e => { e.HasKey(x => x.Id); e.Property(x => x.Status).HasConversion<string>(); e.Ignore(x => x.Messages); });
            modelBuilder.Entity<TicketChatParticipant>(e => { e.HasKey(x => x.Id); e.Property(x => x.Role).HasConversion<string>(); e.Property(x => x.Status).HasConversion<string>(); e.HasOne(x => x.Session).WithMany().HasForeignKey(x => x.SessionId); });
        }
    }
}
