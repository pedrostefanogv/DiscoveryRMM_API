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
    public async Task Start_IsBlockedByCallsPolicy_AndByWebRtcGate()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var session = await SeedAsync(db, owner, agentId);
        var baseParts = Parts(db);
        var noPolicy = Service(db, baseParts, new PolicyGate(false));
        var blocked = await noPolicy.StartAsync(session.Id, owner, CancellationToken.None);
        Assert.That(blocked.IsFailure && blocked.Errors[0].Message == "calls_disabled", Is.True);

        var noWebRtc = Service(db, baseParts, new PolicyGate(true, webRtcEnabled: false));
        var blockedWebRtc = await noWebRtc.StartAsync(session.Id, owner, CancellationToken.None);
        Assert.That(blockedWebRtc.IsFailure && blockedWebRtc.Errors[0].Message == "webrtc_disabled", Is.True);
        Assert.That(db.SupportCalls.Count(), Is.Zero, "falha de gate não pode deixar chamada pendurada");

        var started = await Service(db, baseParts, new PolicyGate(true)).StartAsync(session.Id, owner, CancellationToken.None);
        Assert.That(started.IsSuccess, Is.True);
        var rtcOff = Service(db, Parts(db), new PolicyGate(true, webRtcEnabled: false));
        var acceptDenied = await rtcOff.AcceptAsync(started.Value!.Id, agentId, CancellationToken.None);
        Assert.That(acceptDenied.IsFailure && acceptDenied.Errors[0].Message == "webrtc_disabled", Is.True);
        Assert.That((await new SupportCallRepository(db).GetByIdAsync(started.Value.Id))!.Status, Is.EqualTo(SupportCallStatus.Ringing));
    }

    [Test]
    public async Task Lifecycle_StartAcceptJoinInviteJoinEnd_EnforcesRosterAndGeneration()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var guest1 = Guid.NewGuid(); var guest2 = Guid.NewGuid(); var outsider = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId, guest1, guest2);
        var parts = Parts(db);
        var notifications = new CallNotificationRecorder(); var nats = new FakeNatsCredentials();
        var svc = Service(db, parts, new PolicyGate(true), notifications, nats);

        var start = await svc.StartAsync(session.Id, owner, CancellationToken.None);
        Assert.That(start.IsSuccess, Is.True, start.IsFailure ? start.Errors[0].Message : null);
        var call = start.Value!;
        Assert.That(call.Status, Is.EqualTo("Ringing"));
        Assert.That(call.Participants.Select(p => p.Role), Is.EquivalentTo(new[] { "Host", "EndUser" }));
        var currentForSession = await svc.GetCurrentForSessionAsync(session.Id, owner, CancellationToken.None);
        var currentForAgent = await svc.GetCurrentForAgentAsync(agentId, CancellationToken.None);
        Assert.That(currentForSession.Value!.Capabilities?.CallAvailable, Is.True);
        Assert.That(currentForAgent.Value!.Capabilities?.CallAvailable, Is.True);
        Assert.That(currentForSession.Value.Capabilities!.WebRtcSource, Is.EqualTo("Global"));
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
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);
        var ownerJoin = await svc.JoinAsync(call.Id, owner, null, CancellationToken.None);
        await svc.InviteGuestAsync(call.Id, guest, owner, CancellationToken.None);
        var guestJoin = await svc.JoinAsync(call.Id, guest, null, CancellationToken.None);
        Assert.That(ownerJoin.IsSuccess && guestJoin.IsSuccess, Is.True);

        var emergency = Service(db, Parts(db), new PolicyGate(true, emergencyDisabled: true));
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
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);

        var notifications = new CallNotificationRecorder();
        var deniedSvc = Service(db, Parts(db), new PolicyGate(false), notifications);
        var denied = await deniedSvc.InviteGuestAsync(call.Id, guest, owner, CancellationToken.None);

        Assert.That(denied.IsFailure && denied.Errors[0].Message == "calls_disabled", Is.True);
        Assert.That(db.SupportCallParticipants.AsNoTracking().Any(p => p.CallId == call.Id && p.UserId == guest), Is.False, "gate não pode deixar convite parcial");
        Assert.That(notifications.Requests.Any(n => n.EventType == "support_call_invite"), Is.False);

        var rtcDenied = await Service(db, Parts(db), new PolicyGate(true, webRtcEnabled: false), notifications)
            .InviteGuestAsync(call.Id, guest, owner, CancellationToken.None);
        Assert.That(rtcDenied.IsFailure && rtcDenied.Errors[0].Message == "webrtc_disabled", Is.True);
        Assert.That(db.SupportCallParticipants.AsNoTracking().Any(p => p.CallId == call.Id && p.UserId == guest), Is.False);
    }

    [Test]
    public async Task GuestDeclineInvite_IsSemantic_Idempotent_DoesNotEndCall_AndNotifiesHost()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var guest = Guid.NewGuid(); var guest2 = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId, guest, guest2);
        var notifications = new CallNotificationRecorder();
        var svc = Service(db, Parts(db), new PolicyGate(true), notifications);
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);
        var invited = await svc.InviteGuestAsync(call.Id, guest, owner, CancellationToken.None);
        var versionAfterInvite = invited.Value!.Version;

        var declined = await svc.DeclineInviteAsync(call.Id, guest, CancellationToken.None);

        Assert.That(declined.IsSuccess, Is.True, declined.IsFailure ? declined.Errors[0].Message : null);
        Assert.That(declined.Value!.Status, Is.EqualTo("Active"), "recusar convite não encerra a chamada dos demais");
        Assert.That(declined.Value.Version, Is.EqualTo(versionAfterInvite + 1));
        var row = await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == guest);
        Assert.Multiple(() =>
        {
            Assert.That(row.Status, Is.EqualTo(SupportCallParticipantStatus.Declined));
            Assert.That(row.DeclinedAt, Is.Not.Null);
            Assert.That(row.LeftAt, Is.Null, "recusa de convite não pode reutilizar a semântica de /leave");
            Assert.That(row.ExpiresAt, Is.Null);
        });
        Assert.That(notifications.Requests.Any(n => n.EventType == "support_call_declined" && n.RecipientUserId == owner
            && n.Title == "Convite de chamada recusado"), Is.True, "Host deve receber a recusa do convite");
        Assert.That((await svc.GetPendingInvitesAsync(guest, CancellationToken.None)).Value!, Is.Empty);

        var again = await svc.DeclineInviteAsync(call.Id, guest, CancellationToken.None);
        Assert.That(again.IsSuccess, Is.True, "recusar duas vezes é idempotente");
        Assert.That(again.Value!.Version, Is.EqualTo(declined.Value.Version), "idempotência não incrementa versão nova");

        // Regressão: recusar → reinvitar → entrar não pode deixar DeclinedAt antigo
        // num participante ativo.
        var reinvited = await svc.InviteGuestAsync(call.Id, guest, owner, CancellationToken.None);
        Assert.That(reinvited.IsSuccess, Is.True);
        var afterReinvite = await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == guest);
        Assert.That(afterReinvite.Status, Is.EqualTo(SupportCallParticipantStatus.Invited));
        Assert.That(afterReinvite.DeclinedAt, Is.Null, "reinvite precisa limpar o DeclinedAt anterior");
        var rejoined = await svc.JoinAsync(call.Id, guest, null, CancellationToken.None);
        Assert.That(rejoined.IsSuccess, Is.True, rejoined.IsFailure ? rejoined.Errors[0].Message : null);
        var afterRejoin = await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == guest);
        Assert.Multiple(() =>
        {
            Assert.That(afterRejoin.Status, Is.EqualTo(SupportCallParticipantStatus.Active));
            Assert.That(afterRejoin.DeclinedAt, Is.Null, "participante ativo não carrega recusa antiga");
        });

        var hostAttempt = await svc.DeclineInviteAsync(call.Id, owner, CancellationToken.None);
        Assert.That(hostAttempt.IsFailure && hostAttempt.Errors[0].Message == "not_guest_invite", Is.True);
        var outsider = await svc.DeclineInviteAsync(call.Id, Guid.NewGuid(), CancellationToken.None);
        Assert.That(outsider.IsFailure && outsider.Errors[0].Message == "not_guest_invite", Is.True);

        await svc.InviteGuestAsync(call.Id, guest2, owner, CancellationToken.None);
        var acceptedInvite = await svc.JoinAsync(call.Id, guest2, null, CancellationToken.None);
        Assert.That(acceptedInvite.IsSuccess, Is.True);
        var tooLate = await svc.DeclineInviteAsync(call.Id, guest2, CancellationToken.None);
        Assert.That(tooLate.IsFailure && tooLate.Errors[0].Message == "invite_not_pending", Is.True);
        Assert.That((await new SupportCallRepository(db).GetByIdAsync(call.Id))!.Status, Is.EqualTo(SupportCallStatus.Active));
    }

    [Test]
    public async Task Join_WhenWebRtcIsDisabled_ReturnsWebrtcDisabledWithoutChangingLease()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);
        var before = await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == owner);

        var disabled = Service(db, Parts(db), new PolicyGate(true, webRtcEnabled: false));
        var failed = await disabled.JoinAsync(call.Id, owner, null, CancellationToken.None);
        var after = await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == owner);

        Assert.That(failed.IsFailure && failed.Errors[0].Message == "webrtc_disabled", Is.True);
        Assert.That(after.Generation, Is.EqualTo(before.Generation), "WebRTC desligado não pode avançar a geração");
        Assert.That(after.LeaseExpiresAt, Is.Null, "WebRTC desligado não pode persistir lease");
    }

    [Test]
    public async Task AgentCurrentCapabilities_UseCallScope_ThenFallbackToAgentSiteWithoutCall()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var gate = new PolicyGate(true);
        var svc = Service(db, Parts(db), gate);
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);

        // O agent muda de site com a chamada ainda ativa. Join/heartbeat e a UI
        // precisam continuar vendo o escopo persistido na chamada.
        var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
        var newSite = new Site { Id = Guid.NewGuid(), ClientId = session.ClientId, Name = "Site novo", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.Sites.Add(newSite); agent.SiteId = newSite.Id; await db.SaveChangesAsync();

        var currentWithCall = await svc.GetCurrentForAgentAsync(agentId, CancellationToken.None);
        Assert.That(currentWithCall.IsSuccess && currentWithCall.Value!.HasCall, Is.True);
        Assert.That(gate.LastSiteId, Is.EqualTo(session.SiteId), "capabilities da chamada usam o site persistido, não o site atual do agent");
        Assert.That(gate.LastClientId, Is.EqualTo(session.ClientId));

        await svc.EndAsync(call.Id, owner, null, CancellationToken.None);
        var currentWithoutCall = await svc.GetCurrentForAgentAsync(agentId, CancellationToken.None);
        Assert.That(currentWithoutCall.IsSuccess && currentWithoutCall.Value!.HasCall, Is.False);
        Assert.That(gate.LastSiteId, Is.EqualTo(newSite.Id), "sem chamada, o fallback é o site atual do agent");
    }

    [Test]
    public async Task Join_WithoutTurn_ReturnsStunOnly_AndStillAllowsPeerToPeerAttempt()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true, webRtcPolicy: TestWebRtcPolicy(includeTurn: false)));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);

        var joined = await svc.JoinAsync(call.Id, owner, null, CancellationToken.None);

        Assert.That(joined.IsSuccess, Is.True, joined.IsFailure ? joined.Errors[0].Message : null);
        Assert.That(joined.Value!.IceServers, Has.All.Matches<Discovery.Core.Cqrs.Tickets.Chat.Dtos.SupportCallIceServerDto>(s => s.Username is null));
        Assert.That(joined.Value.IceServers, Has.Some.Matches<Discovery.Core.Cqrs.Tickets.Chat.Dtos.SupportCallIceServerDto>(s => s.Urls.All(u => u.StartsWith("stun:"))));
    }

    [Test]
    public void SharedIceBuilder_HonorsStaticCredentials_OrHmacFromRemoteAccessSecret()
    {
        var builder = new WebRtcIceServerBuilder();
        var now = new DateTimeOffset(2026, 12, 19, 22, 0, 0, TimeSpan.Zero);
        var participantId = Guid.NewGuid();
        var turn = builder.Build(TestWebRtcPolicy(), participantId, TestTurnSecret, now).Single(s => s.Username is not null);
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(TestTurnSecret));
        var expected = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(turn.Username!)));
        Assert.Multiple(() =>
        {
            Assert.That(turn.Urls, Has.Some.EqualTo("turns:turn.exemplo.test:5349"));
            Assert.That(turn.Credential, Is.EqualTo(expected));
            Assert.That(turn.Username, Does.EndWith($":{participantId:N}"));
            Assert.That(turn.Username, Does.StartWith(now.AddHours(1).ToUnixTimeSeconds() + ":"));
        });

        var fixedTurn = builder.Build(TestWebRtcPolicy(staticTurn: true), Guid.NewGuid(), TestTurnSecret, now).Single(s => s.Username is not null);
        Assert.Multiple(() =>
        {
            Assert.That(fixedTurn.Username, Is.EqualTo("turn-user"));
            Assert.That(fixedTurn.Credential, Is.EqualTo("turn-pass"));
        });

        var noTurn = builder.Build(TestWebRtcPolicy(includeTurn: false), participantId, TestTurnSecret, now);
        Assert.That(noTurn, Has.All.Matches<WebRtcIceServerCredential>(s => s.Username is null));

        var disabled = TestWebRtcPolicy(staticTurn: true);
        disabled.Enabled = false;
        Assert.That(builder.Build(disabled, participantId, TestTurnSecret, now), Is.Empty,
            "WebRTC desligado não pode vazar credenciais STUN/TURN");
    }

    [Test]
    public async Task LeaveAndEnd_OnClosedCall_StillRejectUnauthorizedUsersAndAgents()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var outsider = Guid.NewGuid(); var otherAgent = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.EndAsync(call.Id, owner, null, CancellationToken.None);

        var leaveByOutsider = await svc.LeaveAsync(call.Id, outsider, null, CancellationToken.None);
        var leaveByOtherAgent = await svc.LeaveAsync(call.Id, null, otherAgent, CancellationToken.None);
        var endByOutsider = await svc.EndAsync(call.Id, outsider, null, CancellationToken.None);
        var endByOtherAgent = await svc.EndAsync(call.Id, null, otherAgent, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(leaveByOutsider.IsFailure && leaveByOutsider.Errors[0].Code == "Forbidden", Is.True);
            Assert.That(leaveByOtherAgent.IsFailure && leaveByOtherAgent.Errors[0].Code == "NotFound", Is.True);
            Assert.That(endByOutsider.IsFailure && endByOutsider.Errors[0].Code == "Forbidden", Is.True);
            Assert.That(endByOtherAgent.IsFailure && endByOtherAgent.Errors[0].Code == "NotFound", Is.True);
        });
    }

    [Test]
    public async Task Decline_PersistsEndUserDeclinedStatusAndTimestamp()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;

        var declined = await svc.DeclineAsync(call.Id, agentId, CancellationToken.None);

        Assert.That(declined.IsSuccess, Is.True);
        var endUser = await db.SupportCallParticipants.AsNoTracking()
            .SingleAsync(p => p.CallId == call.Id && p.Role == SupportCallParticipantRole.EndUser);
        Assert.Multiple(() =>
        {
            Assert.That(endUser.Status, Is.EqualTo(SupportCallParticipantStatus.Declined));
            Assert.That(endUser.DeclinedAt, Is.Not.Null);
        });
    }

    [Test]
    public async Task Heartbeat_RejectsUserWhoseChatMembershipWasRevoked()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var guest = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId, guest);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);
        await svc.InviteGuestAsync(call.Id, guest, owner, CancellationToken.None);
        var joined = await svc.JoinAsync(call.Id, guest, null, CancellationToken.None);
        Assert.That(joined.IsSuccess, Is.True);

        var chatParticipant = await db.TicketChatParticipants.SingleAsync(p => p.SessionId == session.Id && p.UserId == guest);
        chatParticipant.Status = TicketChatParticipantStatus.Removed;
        await db.SaveChangesAsync();

        var hb = await svc.HeartbeatAsync(call.Id, guest, null, joined.Value!.Generation, CancellationToken.None);
        Assert.That(hb.IsFailure && hb.Errors[0].Code == "Forbidden", Is.True);
    }

    [Test]
    public async Task Emergency_AlsoEndsRingingCallsImmediately()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        Assert.That(call.Status, Is.EqualTo("Ringing"));

        var emergency = Service(db, Parts(db), new PolicyGate(true, emergencyDisabled: true));
        var ended = await emergency.EnforceEmergencyDisabledAsync(CancellationToken.None);
        var after = await new SupportCallRepository(db).GetByIdAsync(call.Id);

        Assert.That(ended, Is.EqualTo(1));
        Assert.That(after!.Status, Is.EqualTo(SupportCallStatus.Ended));
        Assert.That(after.EndReason, Is.EqualTo("emergency_disabled"));
    }

    [Test]
    public async Task AgentStart_CreatesActiveCallWithHostInvited_NotifiesOwner_IsIdempotent_AndHostCanJoin()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid(); var otherAgent = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var notifications = new CallNotificationRecorder();
        var svc = Service(db, Parts(db), new PolicyGate(true), notifications);

        var started = await svc.StartFromAgentAsync(agentId, CancellationToken.None);

        Assert.That(started.IsSuccess, Is.True, started.IsFailure ? started.Errors[0].Message : null);
        var call = started.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(call.Status, Is.EqualTo("Active"), "o iniciador já consente, não fica Ringing");
            Assert.That(call.InitiatedByUserId, Is.EqualTo(owner));
            Assert.That(call.AcceptedAt, Is.Not.Null);
            Assert.That(call.StartedAt, Is.Not.Null);
            Assert.That(call.Participants.Single(p => p.Role == "Host").UserId, Is.EqualTo(owner));
            Assert.That(call.Participants.Single(p => p.Role == "Host").Status, Is.EqualTo("Invited"));
            Assert.That(call.Participants.Single(p => p.Role == "EndUser").AgentId, Is.EqualTo(agentId));
            Assert.That(call.Participants.Single(p => p.Role == "EndUser").Status, Is.EqualTo("Active"));
        });
        var persisted = await new SupportCallRepository(db).GetByIdAsync(call.Id);
        Assert.That(persisted!.ClientId, Is.EqualTo(session.ClientId));
        Assert.That(persisted.SiteId, Is.EqualTo(session.SiteId));
        Assert.That(notifications.Requests.Count(n => n.EventType == "support_call_requested"), Is.EqualTo(1));
        var notice = notifications.Requests.Single(n => n.EventType == "support_call_requested");
        Assert.That(notice.RecipientUserId, Is.EqualTo(owner));
        Assert.That(notice.Title, Does.Contain("Pessoa atendida"));
        var payload = System.Text.Json.JsonSerializer.Serialize(notice.Payload);
        Assert.That(payload, Does.Contain("iniciadoPor").And.Contain("agent"));

        var again = await svc.StartFromAgentAsync(agentId, CancellationToken.None);
        Assert.That(again.IsSuccess && again.Value!.Id == call.Id, Is.True, "start repetido devolve a chamada aberta");
        Assert.That(db.SupportCalls.Count(), Is.EqualTo(1));
        Assert.That(notifications.Requests.Count(n => n.EventType == "support_call_requested"), Is.EqualTo(1), "idempotência não notifica de novo");

        var current = await svc.GetCurrentForAgentAsync(agentId, CancellationToken.None);
        Assert.That(current.IsSuccess && current.Value!.HasCall && current.Value.Call!.Id == call.Id, Is.True);
        Assert.That(current.Value!.Capabilities?.CallAvailable, Is.True);
        var foreign = await svc.GetCurrentForAgentAsync(otherAgent, CancellationToken.None);
        Assert.That(foreign.Value!.HasCall, Is.False);
        var foreignStart = await svc.StartFromAgentAsync(otherAgent, CancellationToken.None);
        Assert.That(foreignStart.IsFailure && foreignStart.Errors[0].Message == "session_not_found", Is.True);

        var hostJoin = await svc.JoinAsync(call.Id, owner, null, CancellationToken.None);
        Assert.That(hostJoin.IsSuccess, Is.True, hostJoin.IsFailure ? hostJoin.Errors[0].Message : null);
        Assert.That(hostJoin.Value!.Role, Is.EqualTo("Host"));
        var hostRow = await db.SupportCallParticipants.AsNoTracking().SingleAsync(p => p.CallId == call.Id && p.UserId == owner);
        Assert.That(hostRow.Status, Is.EqualTo(SupportCallParticipantStatus.Active));
        var agentJoin = await svc.JoinAsync(call.Id, null, agentId, CancellationToken.None);
        Assert.That(agentJoin.IsSuccess, Is.True, agentJoin.IsFailure ? agentJoin.Errors[0].Message : null);
        Assert.That(agentJoin.Value!.Role, Is.EqualTo("EndUser"));
    }

    [Test]
    public async Task AgentStart_RequiresActiveSession_GateAndActiveOwner()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var notifications = new CallNotificationRecorder();

        var disabled = await Service(db, Parts(db), new PolicyGate(false), notifications).StartFromAgentAsync(agentId, CancellationToken.None);
        Assert.That(disabled.IsFailure && disabled.Errors[0].Message == "calls_disabled", Is.True);
        var noRtc = await Service(db, Parts(db), new PolicyGate(true, webRtcEnabled: false), notifications).StartFromAgentAsync(agentId, CancellationToken.None);
        Assert.That(noRtc.IsFailure && noRtc.Errors[0].Message == "webrtc_disabled", Is.True);

        var missing = await Service(db, Parts(db), new PolicyGate(true), notifications).StartFromAgentAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.That(missing.IsFailure && missing.Errors[0].Message == "session_not_found", Is.True);

        session.Status = TicketChatSessionStatus.Pending; await db.SaveChangesAsync();
        var pending = await Service(db, Parts(db), new PolicyGate(true), notifications).StartFromAgentAsync(agentId, CancellationToken.None);
        Assert.That(pending.IsFailure && pending.Errors[0].Message == "session_not_active", Is.True);
        session.Status = TicketChatSessionStatus.Active; await db.SaveChangesAsync();

        var ownerRow = await db.TicketChatParticipants.SingleAsync(p => p.SessionId == session.Id && p.UserId == owner);
        ownerRow.Status = TicketChatParticipantStatus.Removed; await db.SaveChangesAsync();
        var noOwner = await Service(db, Parts(db), new PolicyGate(true), notifications).StartFromAgentAsync(agentId, CancellationToken.None);
        Assert.That(noOwner.IsFailure && noOwner.Errors[0].Message == "no_active_owner", Is.True);

        Assert.That(db.SupportCalls.Count(), Is.Zero, "nenhum início rejeitado pode deixar chamada pendurada");
        Assert.That(notifications.Requests.Any(n => n.EventType == "support_call_requested"), Is.False);
    }

    [Test]
    public async Task AgentStart_EndUserHasInitialLease_AndExpireStaleEndsCallIfAgentNeverJoins()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var before = DateTime.UtcNow;

        var started = await svc.StartFromAgentAsync(agentId, CancellationToken.None);

        Assert.That(started.IsSuccess, Is.True, started.IsFailure ? started.Errors[0].Message : null);
        var callId = started.Value!.Id;
        var endUser = await db.SupportCallParticipants.AsNoTracking()
            .SingleAsync(p => p.CallId == callId && p.Role == SupportCallParticipantRole.EndUser);
        var host = await db.SupportCallParticipants.AsNoTracking()
            .SingleAsync(p => p.CallId == callId && p.Role == SupportCallParticipantRole.Host);
        Assert.Multiple(() =>
        {
            Assert.That(endUser.Status, Is.EqualTo(SupportCallParticipantStatus.Active));
            Assert.That(endUser.LeaseExpiresAt, Is.Not.Null, "EndUser Ativo precisa de lease inicial para a manutenção expirar");
            Assert.That(endUser.LeaseExpiresAt!.Value, Is.GreaterThanOrEqualTo(before.AddSeconds(110)));
            Assert.That(endUser.LeaseExpiresAt.Value, Is.LessThanOrEqualTo(DateTime.UtcNow.AddSeconds(130)));
            Assert.That(host.Status, Is.EqualTo(SupportCallParticipantStatus.Invited));
            Assert.That(host.LeaseExpiresAt, Is.Null);
            Assert.That(host.ExpiresAt, Is.EqualTo(started.Value.RingExpiresAt));
        });

        var affected = await svc.ExpireStaleAsync(endUser.LeaseExpiresAt.Value.AddSeconds(1), CancellationToken.None);

        Assert.That(affected, Is.EqualTo(1));
        var ended = await new SupportCallRepository(db).GetByIdAsync(callId);
        Assert.Multiple(() =>
        {
            Assert.That(ended!.Status, Is.EqualTo(SupportCallStatus.Ended));
            Assert.That(ended.EndReason, Is.EqualTo("lease_expired"));
            Assert.That(ended.Participants.Single(p => p.Role == SupportCallParticipantRole.EndUser).Status, Is.EqualTo(SupportCallParticipantStatus.Left));
            Assert.That(ended.Participants.Single(p => p.Role == SupportCallParticipantRole.Host).Status, Is.EqualTo(SupportCallParticipantStatus.Expired));
            Assert.That(ended.Participants.All(p => p.LeaseExpiresAt is null), Is.True);
        });
        Assert.That((await svc.GetCurrentForAgentAsync(agentId, CancellationToken.None)).Value!.HasCall, Is.False);
    }

    [Test]
    public async Task Accept_EndUserAlsoGetsInitialLease_AndExpiresIfAgentNeverJoins()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var call = (await svc.StartAsync(session.Id, owner, CancellationToken.None)).Value!;
        await svc.AcceptAsync(call.Id, agentId, CancellationToken.None);
        var endUser = await db.SupportCallParticipants.AsNoTracking()
            .SingleAsync(p => p.CallId == call.Id && p.Role == SupportCallParticipantRole.EndUser);
        Assert.That(endUser.Status, Is.EqualTo(SupportCallParticipantStatus.Active));
        Assert.That(endUser.LeaseExpiresAt, Is.Not.Null);

        var affected = await svc.ExpireStaleAsync(endUser.LeaseExpiresAt!.Value.AddSeconds(1), CancellationToken.None);

        Assert.That(affected, Is.EqualTo(1));
        var ended = await new SupportCallRepository(db).GetByIdAsync(call.Id);
        Assert.That(ended!.Status, Is.EqualTo(SupportCallStatus.Ended));
        Assert.That(ended.EndReason, Is.EqualTo("lease_expired"));
    }

    [Test]
    public async Task AgentStart_HostInviteDeadline_ExpireStaleEndsCallWhileEndUserLeaseIsStillValid()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var started = await svc.StartFromAgentAsync(agentId, CancellationToken.None);
        var callId = started.Value!.Id;
        var call = await db.SupportCalls.SingleAsync(c => c.Id == callId);
        call.RingExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();

        var affected = await svc.ExpireStaleAsync(DateTime.UtcNow, CancellationToken.None);

        Assert.That(affected, Is.EqualTo(1));
        var ended = await new SupportCallRepository(db).GetByIdAsync(callId);
        Assert.Multiple(() =>
        {
            Assert.That(ended!.Status, Is.EqualTo(SupportCallStatus.Ended));
            Assert.That(ended.EndReason, Is.EqualTo("host_invite_expired"), "Host que nunca entra não pode manter a chamada aberta para sempre");
            Assert.That(ended.Participants.Single(p => p.Role == SupportCallParticipantRole.Host).Status, Is.EqualTo(SupportCallParticipantStatus.Expired));
            Assert.That(ended.Participants.Single(p => p.Role == SupportCallParticipantRole.EndUser).Status, Is.EqualTo(SupportCallParticipantStatus.Left));
        });
    }

    [Test]
    public async Task AgentStart_LateHostJoin_IsRejected_AndOwnerInitiatedActiveCallIsNotAffectedByHostDeadline()
    {
        using var db = CreateDb();
        var owner = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var session = await SeedAsync(db, owner, agentId);
        var svc = Service(db, Parts(db), new PolicyGate(true));
        var started = await svc.StartFromAgentAsync(agentId, CancellationToken.None);
        var callId = started.Value!.Id;
        var call = await db.SupportCalls.SingleAsync(c => c.Id == callId);
        call.RingExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();

        var lateJoin = await svc.JoinAsync(callId, owner, null, CancellationToken.None);

        Assert.That(lateJoin.IsFailure && lateJoin.Errors[0].Message == "host_invite_expired", Is.True);
        var ended = await new SupportCallRepository(db).GetByIdAsync(callId);
        Assert.That(ended!.Status, Is.EqualTo(SupportCallStatus.Ended));
        Assert.That(ended.EndReason, Is.EqualTo("host_invite_expired"));

        using var db2 = CreateDb();
        var owner2 = Guid.NewGuid(); var agentId2 = Guid.NewGuid();
        var session2 = await SeedAsync(db2, owner2, agentId2);
        var svc2 = Service(db2, Parts(db2), new PolicyGate(true));
        var normal = (await svc2.StartAsync(session2.Id, owner2, CancellationToken.None)).Value!;
        await svc2.AcceptAsync(normal.Id, agentId2, CancellationToken.None);
        var normalCall = await db2.SupportCalls.SingleAsync(c => c.Id == normal.Id);
        normalCall.RingExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await db2.SaveChangesAsync();

        var affected = await svc2.ExpireStaleAsync(DateTime.UtcNow, CancellationToken.None);

        Assert.That(affected, Is.Zero, "fluxo Owner-inicia tem Host Active; o prazo de convite do Host não o atinge");
        Assert.That((await new SupportCallRepository(db2).GetByIdAsync(normal.Id))!.Status, Is.EqualTo(SupportCallStatus.Active));
    }

    private const string TestTurnSecret = "segredo-compartilhado-webrtc-123";

    private static RemoteAccessWebRtcPolicy TestWebRtcPolicy(bool includeTurn = true, bool staticTurn = false)
    {
        var ice = new WebRtcIceOptions
        {
            StunUrls = ["stun:stun.exemplo.test:3478"],
            TurnUrls = includeTurn ? ["turns:turn.exemplo.test:5349"] : []
        };
        if (staticTurn) { ice.TurnUsername = "turn-user"; ice.TurnCredential = "turn-pass"; }
        return new RemoteAccessWebRtcPolicy { Enabled = true, Ice = ice };
    }

    private static SupportCallService Service(DiscoveryDbContext db, (TicketChatRepository chats, TicketChatParticipantRepository parts) repos, ISupportCallsPolicyGate gate,
        CallNotificationRecorder? notifications = null, FakeNatsCredentials? nats = null)
        => new(new SupportCallRepository(db), repos.chats, repos.parts, new TicketChatAccessGuard(repos.parts), gate,
            new WebRtcIceServerBuilder(), new AgentRepository(db), new SiteRepository(db), new NameResolver(),
            nats ?? new FakeNatsCredentials(), notifications ?? new CallNotificationRecorder(), NullLogger<SupportCallService>.Instance,
            Options.Create(new RemoteAccessOptions { Nats = new RemoteAccessNatsOptions { JwtSigningKey = TestTurnSecret } }),
            Options.Create(new SupportCallMediaOptions { RingTimeoutSeconds = 30, InviteTtlMinutes = 30, JoinLeaseSeconds = 120, MaxParticipants = 4 }));

    private static (TicketChatRepository chats, TicketChatParticipantRepository parts) Parts(DiscoveryDbContext db) => (new TicketChatRepository(db), new TicketChatParticipantRepository(db));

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

    private sealed class PolicyGate(bool available, bool emergencyDisabled = false, bool webRtcEnabled = true,
        RemoteAccessWebRtcPolicy? webRtcPolicy = null) : ISupportCallsPolicyGate
    {
        private readonly RemoteAccessWebRtcPolicy _webRtcPolicy = webRtcPolicy ?? TestWebRtcPolicy();
        public Guid? LastClientId { get; private set; }
        public Guid? LastSiteId { get; private set; }

        public Task<SupportCallsAvailability> GetAvailabilityAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
            => Task.FromResult(new SupportCallsAvailability(available && !emergencyDisabled, available, emergencyDisabled, ConfigurationPriorityType.Global,
                emergencyDisabled ? SupportCallsAvailability.EmergencyDisabledReason : available ? SupportCallsAvailability.AvailableReason : SupportCallsAvailability.PolicyDisabledReason));
        public Task EnsureAvailableAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
            => available && !emergencyDisabled ? Task.CompletedTask : throw new SupportCallsUnavailableException(GetAvailabilityAsync(clientId, siteId, ct).Result);

        public Task<SupportCallCapabilities> GetCapabilitiesAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
        {
            LastClientId = clientId; LastSiteId = siteId;
            var callAvailable = available && !emergencyDisabled && webRtcEnabled;
            var reason = emergencyDisabled ? SupportCallsAvailability.EmergencyDisabledReason
                : !available ? "calls_disabled"
                : !webRtcEnabled ? "webrtc_disabled" : SupportCallsAvailability.AvailableReason;
            return Task.FromResult(new SupportCallCapabilities(webRtcEnabled, available, emergencyDisabled, callAvailable, reason,
                "Global", "Global", _webRtcPolicy));
        }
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
