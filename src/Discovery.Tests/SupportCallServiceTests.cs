using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.DTOs;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.NKeys;
using NUnit.Framework;

namespace Discovery.Tests;

[TestFixture]
public class SupportCallServiceTests
{
    [Test]
    public async Task Start_IsBlockedByPolicy_AndWhenTurnIsMissing()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var session = await SeedAsync(db, owner, agentId);
        var baseParts = Parts(db);
        var ice = Ice(configured: false);

        var noPolicy = Service(db, baseParts, new PolicyGate(false), ice);
        var blocked = await noPolicy.StartAsync(session.Id, owner, CancellationToken.None);
        Assert.That(blocked.IsFailure && blocked.Errors[0].Message == "calls_disabled", Is.True);

        var noTurn = Service(db, baseParts, new PolicyGate(true), ice);
        var blockedTurn = await noTurn.StartAsync(session.Id, owner, CancellationToken.None);
        Assert.That(blockedTurn.IsFailure && blockedTurn.Errors[0].Message == "turn_unavailable", Is.True);
        Assert.That(db.SupportCalls.Count(), Is.Zero, "falha de gate não pode deixar chamada pendurada");
    }

    [Test]
    public async Task Lifecycle_StartAcceptJoinInviteJoinEnd_EnforcesRosterAndGeneration()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var guest1 = Guid.NewGuid(); var guest2 = Guid.NewGuid(); var outsider = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId, guest1, guest2);
        var parts = Parts(db); var ice = Ice(configured: true);
        var notifications = new CallNotificationRecorder(); var nats = new FakeNatsCredentials();
        var svc = Service(db, parts, new PolicyGate(true), ice, notifications, nats);

        var start = await svc.StartAsync(session.Id, owner, CancellationToken.None);
        Assert.That(start.IsSuccess, Is.True, start.IsFailure ? start.Errors[0].Message : null);
        var call = start.Value!;
        Assert.That(call.Status, Is.EqualTo("Ringing"));
        Assert.That(call.Participants.Select(p => p.Role), Is.EquivalentTo(new[] { "Host", "EndUser" }));
        Assert.That((await svc.JoinAsync(call.Id, owner, null, CancellationToken.None)).IsFailure, Is.True, "host não recebe mídia antes do aceite");

        var accepted = await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);
        Assert.That(accepted.IsSuccess && accepted.Value!.Status == "Active", Is.True, accepted.IsFailure ? accepted.Errors[0].Message : null);
        Assert.That((await svc.AcceptAsync(call.Id, Guid.NewGuid(), CancellationToken.None)).IsFailure, Is.True, "outro agent não aceita a chamada");
        Assert.That(notifications.Requests.Any(n => n.EventType == "support_call_ringing" && n.RecipientAgentId == agentId), Is.True);
        Assert.That(notifications.Requests.Any(n => n.EventType == "support_call_accepted" && n.RecipientUserId == owner), Is.True);

        var hostJoin = await svc.JoinAsync(call.Id, owner, null, CancellationToken.None);
        var agentJoin = await svc.JoinAsync(call.Id, null, agentId, CancellationToken.None);
        Assert.That(hostJoin.IsSuccess && agentJoin.IsSuccess, Is.True, hostJoin.IsFailure ? hostJoin.Errors[0].Message : agentJoin.FailureMessage());
        Assert.That(hostJoin.Value!.Generation, Is.EqualTo(1));
        Assert.That(hostJoin.Value.IceServers.Single(s => s.Username is not null).Credential, Is.Not.Empty);
        Assert.That(hostJoin.Value.Signal.OutboundSubject, Does.EndWith($".{hostJoin.Value.ParticipantId:N}.out"));
        Assert.That(hostJoin.Value.Signal.InboundSubject, Does.EndWith(".*.out"));
        Assert.That(hostJoin.Value.Signal.PublishSubjects, Is.EqualTo(new[] { hostJoin.Value.Signal.OutboundSubject }));
        Assert.That(hostJoin.Value.Signal.SubscribeSubjects, Is.EqualTo(new[] { hostJoin.Value.Signal.InboundSubject }));
        Assert.That(nats.LastPublishSubjects, Is.EqualTo(new[] { agentJoin.Value!.Signal.OutboundSubject }), "agent/console só publica no próprio outbox");

        var firstInvite = await svc.InviteGuestAsync(call.Id, guest1, owner, CancellationToken.None);
        var secondInvite = await svc.InviteGuestAsync(call.Id, guest2, owner, CancellationToken.None);
        Assert.That(firstInvite.IsSuccess && secondInvite.IsSuccess, Is.True, firstInvite.IsFailure ? firstInvite.Errors[0].Message : secondInvite.FailureMessage());
        Assert.That(notifications.Requests.Any(n => n.EventType == "support_call_invite" && n.RecipientUserId == guest1), Is.True);
        Assert.That((await svc.InviteGuestAsync(call.Id, outsider, owner, CancellationToken.None)).IsFailure, Is.True, "usuário sem membership no chat não entra na chamada");
        Assert.That((await svc.InviteGuestAsync(call.Id, guest1, guest2, CancellationToken.None)).IsFailure, Is.True, "convidado não convida");

        var guestJoin = await svc.JoinAsync(call.Id, guest1, null, CancellationToken.None);
        Assert.That(guestJoin.IsSuccess && guestJoin.Value!.Generation == 1, Is.True, guestJoin.IsFailure ? guestJoin.Errors[0].Message : null);
        var resumed = await svc.JoinAsync(call.Id, guest1, null, CancellationToken.None);
        Assert.That(resumed.IsSuccess && resumed.Value!.Generation == 2, Is.True, "retomar gera lease novo e invalida a geração anterior");
        Assert.That(db.SupportCallParticipants.Count(p => p.Status == SupportCallParticipantStatus.Active), Is.EqualTo(3));

        var heartbeat = await svc.HeartbeatAsync(call.Id, guest1, null, resumed.Value!.Generation, CancellationToken.None);
        Assert.That(heartbeat.IsSuccess, Is.True, heartbeat.IsFailure ? heartbeat.Errors[0].Message : null);
        var staleHeartbeat = await svc.HeartbeatAsync(call.Id, guest1, null, guestJoin.Value!.Generation, CancellationToken.None);
        Assert.That(staleHeartbeat.IsFailure && staleHeartbeat.Errors[0].Message == "stale_generation", Is.True);

        // Lease vencido de convidado o tira da malha, mas NÃO encerra uma chamada
        // válida entre Host e pessoa atendida.
        var guestRow = await db.SupportCallParticipants.SingleAsync(p => p.CallId == call.Id && p.UserId == guest1);
        guestRow.LeaseExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        await svc.ExpireStaleAsync(DateTime.UtcNow, CancellationToken.None);
        var afterExpiry = await svc.GetCurrentForSessionAsync(session.Id, owner, CancellationToken.None);
        Assert.That(afterExpiry.IsSuccess, Is.True);
        Assert.That(afterExpiry.Value!.Call!.Status, Is.EqualTo("Active"));
        Assert.That((await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == guest1)).Status, Is.EqualTo(SupportCallParticipantStatus.Left));

        var ended = await svc.EndAsync(call.Id, owner, null, CancellationToken.None);
        Assert.That(ended.IsSuccess && ended.Value!.Status == "Ended", Is.True, ended.IsFailure ? ended.Errors[0].Message : null);
        var endedAgain = await svc.EndAsync(call.Id, owner, null, CancellationToken.None);
        Assert.That(endedAgain.IsSuccess && endedAgain.Value!.Status == "Ended", Is.True, "encerrar é idempotente");
        Assert.That((await svc.JoinAsync(call.Id, owner, null, CancellationToken.None)).IsFailure, Is.True);
    }

    [Test]
    public async Task Emergency_EndsActiveCall_InvalidatesLeases_AndDeniesHeartbeat()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var guest = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId, guest);
        var svc = Service(db, Parts(db), new PolicyGate(true), Ice(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);
        var ownerJoin = await svc.JoinAsync(call.Id, owner, null, CancellationToken.None);
        await svc.InviteGuestAsync(call.Id, guest, owner, CancellationToken.None);
        var guestJoin = await svc.JoinAsync(call.Id, guest, null, CancellationToken.None);
        Assert.That(ownerJoin.IsSuccess && guestJoin.IsSuccess, Is.True);

        var emergency = Service(db, Parts(db), new PolicyGate(true, emergencyDisabled: true), Ice(true));
        var ended = await emergency.EnforceEmergencyDisabledAsync(CancellationToken.None);
        var after = await new SupportCallRepository(db).GetByIdAsync(call.Id);

        Assert.That(ended, Is.EqualTo(1));
        Assert.That(after!.Status, Is.EqualTo(SupportCallStatus.Ended));
        Assert.That(after.EndReason, Is.EqualTo("emergency_disabled"));
        Assert.That(after.Participants.All(p => p.LeaseExpiresAt is null), Is.True);
        Assert.That(after.Participants.All(p => p.Status is SupportCallParticipantStatus.Left or SupportCallParticipantStatus.Expired), Is.True);

        var hb = await emergency.HeartbeatAsync(call.Id, guest, null, guestJoin.Value!.Generation, CancellationToken.None);
        Assert.That(hb.IsFailure && hb.Errors[0].Message == "emergency_disabled", Is.True);
    }

    [Test]
    public async Task Invite_IsGatedBeforeWritingOrNotifying()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var guest = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId, guest);
        var svc = Service(db, Parts(db), new PolicyGate(true), Ice(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);

        var notifications = new CallNotificationRecorder();
        var deniedSvc = Service(db, Parts(db), new PolicyGate(false), Ice(true), notifications);
        var denied = await deniedSvc.InviteGuestAsync(call.Id, guest, owner, CancellationToken.None);

        Assert.That(denied.IsFailure && denied.Errors[0].Message == "calls_disabled", Is.True);
        Assert.That(db.SupportCallParticipants.AsNoTracking().Any(p => p.CallId == call.Id && p.UserId == guest), Is.False, "gate não pode deixar convite parcial");
        Assert.That(notifications.Requests.Any(n => n.EventType == "support_call_invite"), Is.False);
    }

    [Test]
    public async Task Join_BuildsIceBeforePersistingLeaseAndGeneration()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true), Ice(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);
        var before = await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == owner);

        var broken = Service(db, Parts(db), new PolicyGate(true), new LateTurnFailureIce());
        var failed = await broken.JoinAsync(call.Id, owner, null, CancellationToken.None);
        var after = await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == owner);

        Assert.That(failed.IsFailure && failed.Errors[0].Message == "turn_unavailable", Is.True);
        Assert.That(after.Generation, Is.EqualTo(before.Generation), "falha de ICE não pode avançar a geração");
        Assert.That(after.LeaseExpiresAt, Is.Null, "falha de ICE não pode persistir lease");
    }

    [Test]
    public void Configuration_AllowsAbsentTurn_ButRejectsTurnWithoutSecretOrWrongScheme()
    {
        Assert.That(new SupportCallMediaOptions().ValidateConfiguration(), Is.Empty, "TURN ausente é permitido; só bloqueia a chamada no gate");
        Assert.That(new SupportCallMediaOptions { TurnUrls = ["turn:relay.exemplo.test:3478"] }.ValidateConfiguration(), Is.Not.Empty);
        Assert.That(new SupportCallMediaOptions { TurnUrls = ["stun:nao-e-turn:3478"], TurnSharedSecret = "segredo-proprio-123" }.ValidateConfiguration(), Is.Not.Empty);
        Assert.That(new SupportCallMediaOptions { TurnUrls = ["turns:relay.exemplo.test:5349"], TurnSharedSecret = "segredo-proprio-123" }.ValidateConfiguration(), Is.Empty);
    }

    [Test]
    public void Ice_UsesDedicatedSecretAndShortLivedHmac()
    {
        var svc = Ice(configured: true);
        var now = new DateTime(2026, 12, 19, 22, 0, 0, DateTimeKind.Utc);
        var callId = Guid.NewGuid(); var participantId = Guid.NewGuid();
        var turn = svc.CreateIceServers(callId, participantId, now).Single(s => s.Username is not null);
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes("segredo-de-teste-proprio-123"));
        var expected = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(turn.Username!)));
        Assert.Multiple(() =>
        {
            Assert.That(turn.Urls, Has.Some.EqualTo("turns:turn.exemplo.test:5349"));
            Assert.That(turn.Credential, Is.EqualTo(expected));
            Assert.That(turn.Username, Does.EndWith($":{callId:N}.{participantId:N}"));
            Assert.That(turn.Username, Does.StartWith(new DateTimeOffset(now).AddHours(1).ToUnixTimeSeconds() + ":"));
        });
        Assert.Throws<SupportCallMediaUnavailableException>(() => Ice(configured: false).CreateIceServers(callId, participantId, now));
    }

    private static SupportCallService Service(DiscoveryDbContext db, (TicketChatRepository chats, TicketChatParticipantRepository parts) repos, ISupportCallsPolicyGate gate, ISupportCallIceService ice,
        CallNotificationRecorder? notifications = null, FakeNatsCredentials? nats = null)
        => new(new SupportCallRepository(db), repos.chats, new TicketChatAccessGuard(repos.parts), gate, ice, new NameResolver(), nats ?? new FakeNatsCredentials(), notifications ?? new CallNotificationRecorder(), NullLogger<SupportCallService>.Instance, Options.Create(new SupportCallMediaOptions
        {
            TurnUrls = ["turns:turn.exemplo.test:5349"], TurnSharedSecret = "segredo-de-teste-proprio-123", TurnCredentialTtlMinutes = 60,
            RingTimeoutSeconds = 30, InviteTtlMinutes = 30, JoinLeaseSeconds = 120, MaxParticipants = 4
        }));

    private static (TicketChatRepository chats, TicketChatParticipantRepository parts) Parts(DiscoveryDbContext db) => (new TicketChatRepository(db), new TicketChatParticipantRepository(db));

    private static SupportCallIceService Ice(bool configured) => new(Options.Create(new SupportCallMediaOptions
    {
        TurnUrls = configured ? ["turns:turn.exemplo.test:5349"] : [],
        TurnSharedSecret = configured ? "segredo-de-teste-proprio-123" : string.Empty, TurnCredentialTtlMinutes = 60
    }));

    private static async Task<TicketChatSession> SeedAsync(DiscoveryDbContext db, Guid owner, Guid agentId, params Guid[] collaborators)
    {
        var now = DateTime.UtcNow; var clientId = Guid.NewGuid(); var siteId = Guid.NewGuid();
        db.Clients.Add(new Client { Id = clientId, Name = "Cliente", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Sites.Add(new Site { Id = siteId, ClientId = clientId, Name = "Site", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.Agents.Add(new Agent { Id = agentId, SiteId = siteId, Hostname = "PC", DisplayName = "PC", Status = AgentStatus.Online, CreatedAt = now, UpdatedAt = now });
        var session = new TicketChatSession { Id = Guid.NewGuid(), AgentId = agentId, ClientId = clientId, SiteId = siteId, Status = TicketChatSessionStatus.Active, StartedByUserId = owner, StartedByName = "Owner", StartedAt = now, CreatedAt = now, UpdatedAt = now };
        db.TicketChatSessions.Add(session);
        db.TicketChatParticipants.Add(new TicketChatParticipant { Id = Guid.NewGuid(), SessionId = session.Id, UserId = owner, Role = TicketChatParticipantRole.Owner, Status = TicketChatParticipantStatus.Active, CreatedAt = now, UpdatedAt = now });
        foreach (var id in collaborators)
            db.TicketChatParticipants.Add(new TicketChatParticipant { Id = Guid.NewGuid(), SessionId = session.Id, UserId = id, Role = TicketChatParticipantRole.Collaborator, Status = TicketChatParticipantStatus.Active, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return session;
    }

    private static DiscoveryDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>().UseInMemoryDatabase($"support-calls-{Guid.NewGuid():N}").Options;
        return new CallsTestDb(options);
    }

    private sealed class PolicyGate(bool available, bool emergencyDisabled = false) : ISupportCallsPolicyGate
    {
        public Task<SupportCallsAvailability> GetAvailabilityAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
            => Task.FromResult(new SupportCallsAvailability(available && !emergencyDisabled, available, emergencyDisabled, ConfigurationPriorityType.Global,
                emergencyDisabled ? SupportCallsAvailability.EmergencyDisabledReason : available ? SupportCallsAvailability.AvailableReason : SupportCallsAvailability.PolicyDisabledReason));
        public Task EnsureAvailableAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
            => available && !emergencyDisabled ? Task.CompletedTask : throw new SupportCallsUnavailableException(GetAvailabilityAsync(clientId, siteId, ct).Result);
    }

    /// <summary>Simula TURN presente no gate e quebrado na montagem do ICE (corrida de config).</summary>
    private sealed class LateTurnFailureIce : ISupportCallIceService
    {
        public void EnsureTurnAvailable() { }
        public IReadOnlyList<Discovery.Core.Cqrs.Tickets.Chat.Dtos.SupportCallIceServerDto> CreateIceServers(Guid callId, Guid participantId, DateTime nowUtc)
            => throw new SupportCallMediaUnavailableException("turn_unavailable");
    }

    private sealed class NameResolver : IChatUserNameResolver
    {
        public Task<string> ResolveAsync(Guid? userId, string fallback, CancellationToken ct = default) => Task.FromResult(string.IsNullOrWhiteSpace(fallback) ? "Suporte" : fallback);
    }

    private sealed class CallNotificationRecorder : INotificationService
    {
        public List<NotificationPublishRequest> Requests { get; } = [];
        public Task<AppNotification> PublishAsync(NotificationPublishRequest request, CancellationToken cancellationToken = default)
        { Requests.Add(request); return Task.FromResult(new AppNotification()); }
        public Task<IReadOnlyList<AppNotification>> GetRecentAsync(Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null, string? topic = null, NotificationSeverity? severity = null, bool? isRead = null, int limit = 50) => Task.FromResult<IReadOnlyList<AppNotification>>([]);
        public Task<bool> MarkAsReadAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null) => Task.FromResult(false);
        public Task<bool> DeleteAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null) => Task.FromResult(false);
    }

    private sealed class FakeNatsCredentials : INatsCredentialsService
    {
        private readonly KeyPair _user = KeyPair.CreatePair(PrefixByte.User);
        public string[] LastPublishSubjects { get; private set; } = [];
        public string[] LastSubscribeSubjects { get; private set; } = [];

        public Task<(string Jwt, string NkeySeed, DateTime ExpiresAtUtc)> IssueSessionCredentialsAsync(string[] publishSubjects, string[] subscribeSubjects, int ttlMinutes, string traceLabel, CancellationToken ct = default)
        {
            LastPublishSubjects = publishSubjects; LastSubscribeSubjects = subscribeSubjects;
            return Task.FromResult(("jwt-de-teste", _user.GetSeed(), DateTime.UtcNow.AddMinutes(ttlMinutes)));
        }
        public Task<NatsCredentialsResponse> IssueForAgentAsync(Guid agentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<NatsCredentialsResponse> IssueForUserAsync(Guid userId, UserScopeAccess scopeAccess, Guid? clientId, Guid? siteId, CancellationToken ct = default, UserScopeAccess? remoteDebugScopeAccess = null, IReadOnlyList<string>? remoteDebugPublishSubjects = null, IReadOnlyList<string>? remoteDebugSubscribeSubjects = null) => throw new NotSupportedException();
        public Task<(string Jwt, DateTime ExpiresAtUtc)> IssueUserJwtForAgentAsync(string userPublicKey, Guid agentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(string Jwt, DateTime ExpiresAtUtc)> IssueUserJwtForUserAsync(string userPublicKey, Guid userId, UserScopeAccess scopeAccess, CancellationToken ct = default, UserScopeAccess? remoteDebugScopeAccess = null) => throw new NotSupportedException();
        public Task<(string Jwt, DateTime ExpiresAtUtc)> IssueSessionJwtForPublicKeyAsync(string userPublicKey, string[] publishSubjects, string[] subscribeSubjects, int ttlMinutes, string traceLabel, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class CallsTestDb(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowed = new HashSet<Type> { typeof(Client), typeof(Site), typeof(Agent), typeof(TicketChatSession), typeof(TicketChatParticipant), typeof(SupportCall), typeof(SupportCallParticipant) };
            foreach (var type in typeof(Client).Assembly.GetTypes().Where(t => t.IsClass && t.Namespace?.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal) == true && !allowed.Contains(t))) modelBuilder.Ignore(type);
            modelBuilder.Entity<Client>().HasKey(x => x.Id);
            modelBuilder.Entity<Site>().HasKey(x => x.Id);
            modelBuilder.Entity<Agent>().HasKey(x => x.Id);
            modelBuilder.Entity<TicketChatSession>(e => { e.HasKey(x => x.Id); e.Property(x => x.Status).HasConversion<string>(); e.Ignore(x => x.Messages); });
            modelBuilder.Entity<TicketChatParticipant>(e => { e.HasKey(x => x.Id); e.Property(x => x.Role).HasConversion<string>(); e.Property(x => x.Status).HasConversion<string>(); e.HasOne(x => x.Session).WithMany().HasForeignKey(x => x.SessionId); });
            modelBuilder.Entity<SupportCall>(e => { e.HasKey(x => x.Id); e.Property(x => x.Status).HasConversion<string>(); e.Property(x => x.Version).IsConcurrencyToken(); e.HasOne(x => x.ChatSession).WithMany().HasForeignKey(x => x.ChatSessionId); e.HasMany(x => x.Participants).WithOne(x => x.Call).HasForeignKey(x => x.CallId); });
            modelBuilder.Entity<SupportCallParticipant>(e => { e.HasKey(x => x.Id); e.Property(x => x.Role).HasConversion<string>(); e.Property(x => x.Status).HasConversion<string>(); });
        }
    }
}

internal static class SupportCallTestExtensions
{
    public static string? FailureMessage<T>(this Discovery.Core.Cqrs.Result<T> result) where T : notnull
        => result.IsFailure ? result.Errors[0].Message : null;
}
