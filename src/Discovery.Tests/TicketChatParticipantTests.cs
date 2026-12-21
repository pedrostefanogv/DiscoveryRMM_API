using Discovery.Core.Cqrs.Tickets.Chat.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Tickets.Chat;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>Regras de membership do apoio interno: convite, aceite, remoção e troca de responsável.</summary>
[TestFixture]
public class TicketChatParticipantTests
{
    private static TicketChatSession Session(Guid owner) => new()
    {
        Id = Guid.NewGuid(), TicketId = null, AgentId = Guid.NewGuid(), ClientId = Guid.NewGuid(), SiteId = Guid.NewGuid(),
        Status = TicketChatSessionStatus.Active, StartedByUserId = owner, StartedByName = "Owner", StartedAt = DateTime.UtcNow
    };

    [Test]
    public async Task InviteThenAccept_ActivatesOnlyTheInviteeMembership()
    {
        var owner = Guid.NewGuid(); var guest = Guid.NewGuid();
        var session = Session(owner);
        var participants = new InMemoryTicketChatParticipantRepository(new TicketChatParticipant
        {
            Id = Guid.NewGuid(), SessionId = session.Id, UserId = owner, Role = TicketChatParticipantRole.Owner,
            Status = TicketChatParticipantStatus.Active, CreatedAt = DateTime.UtcNow
        });
        var chat = new ParticipantTestChatRepository(session);
        var guard = new TicketChatAccessGuard(participants);
        var publisher = new NoopEnvelopePublisher();
        var notifications = new RecordingNotificationRecorder();
        var resolver = new ParticipantNameResolver(new() { [owner] = "Owner", [guest] = "Especialista" });

        var invited = await new InviteTicketChatParticipantCommandHandler(chat, participants, resolver, notifications,
            NullLogger<InviteTicketChatParticipantCommandHandler>.Instance)
            .Handle(new InviteTicketChatParticipantCommand(session.Id, guest, owner, "Owner"), CancellationToken.None);

        Assert.That(invited.IsSuccess, Is.True, invited.IsFailure ? invited.Errors[0].Message : null);
        Assert.That(invited.Value!.Status, Is.EqualTo("Invited"));
        Assert.That(await guard.HasActiveMembershipAsync(session.Id, guest), Is.False, "convite pendente não concede leitura");
        Assert.That(notifications.Requests.Any(n => n.RecipientUserId == guest && n.EventType == "ticket_chat_collaboration_invite"), Is.True);

        var accepted = await new AcceptTicketChatParticipantInviteCommandHandler(chat, participants, publisher, resolver, notifications,
            NullLogger<AcceptTicketChatParticipantInviteCommandHandler>.Instance)
            .Handle(new AcceptTicketChatParticipantInviteCommand(invited.Value.Id, guest), CancellationToken.None);

        Assert.That(accepted.IsSuccess, Is.True, accepted.IsFailure ? accepted.Errors[0].Message : null);
        Assert.That(accepted.Value!.Status, Is.EqualTo("Active"));
        Assert.That(await guard.HasActiveMembershipAsync(session.Id, guest), Is.True);
        Assert.That(await guard.IsActiveOwnerAsync(session.Id, guest), Is.False);
        Assert.That(chat.Messages.Count, Is.EqualTo(1), "entrada no apoio deve gerar evento de sistema no histórico");
        Assert.That(chat.Messages[0].AuthorKind, Is.EqualTo(TicketChatAuthorKind.System));
    }

    [Test]
    public async Task NonOwnerCannotInvite_AndRemovalRevokesMembership()
    {
        var owner = Guid.NewGuid(); var guest = Guid.NewGuid(); var target = Guid.NewGuid();
        var session = Session(owner);
        var guestRow = new TicketChatParticipant { Id = Guid.NewGuid(), SessionId = session.Id, UserId = guest,
            Role = TicketChatParticipantRole.Collaborator, Status = TicketChatParticipantStatus.Active, CreatedAt = DateTime.UtcNow };
        var participants = new InMemoryTicketChatParticipantRepository(
            new TicketChatParticipant { Id = Guid.NewGuid(), SessionId = session.Id, UserId = owner, Role = TicketChatParticipantRole.Owner, Status = TicketChatParticipantStatus.Active, CreatedAt = DateTime.UtcNow },
            guestRow);
        var chat = new ParticipantTestChatRepository(session);
        var guard = new TicketChatAccessGuard(participants);
        var notifications = new RecordingNotificationRecorder();
        var resolver = new ParticipantNameResolver(new() { [owner] = "Owner", [guest] = "Apoio", [target] = "Outro" });

        var denied = await new InviteTicketChatParticipantCommandHandler(chat, participants, resolver, notifications,
            NullLogger<InviteTicketChatParticipantCommandHandler>.Instance)
            .Handle(new InviteTicketChatParticipantCommand(session.Id, target, guest, "Apoio"), CancellationToken.None);
        Assert.That(denied.IsFailure && denied.Errors[0].Message == "not_owner", Is.True);

        var removed = await new RemoveTicketChatParticipantCommandHandler(chat, participants, new NoopEnvelopePublisher(), resolver, notifications,
            NullLogger<RemoveTicketChatParticipantCommandHandler>.Instance)
            .Handle(new RemoveTicketChatParticipantCommand(session.Id, guest, owner, "Owner"), CancellationToken.None);

        Assert.That(removed.IsSuccess, Is.True, removed.IsFailure ? removed.Errors[0].Message : null);
        Assert.That(guestRow.Status, Is.EqualTo(TicketChatParticipantStatus.Removed));
        Assert.That(await guard.HasActiveMembershipAsync(session.Id, guest), Is.False);
        Assert.That(notifications.Requests.Any(n => n.RecipientUserId == guest && n.EventType == "ticket_chat_collaborator_removed"), Is.True);
    }

    [Test]
    public async Task Transfer_RequiresAnAcceptedCollaborator_ThenSwapsOwnerRole()
    {
        var owner = Guid.NewGuid(); var guest = Guid.NewGuid();
        var session = Session(owner);
        var ownerRow = new TicketChatParticipant { Id = Guid.NewGuid(), SessionId = session.Id, UserId = owner,
            Role = TicketChatParticipantRole.Owner, Status = TicketChatParticipantStatus.Active, CreatedAt = DateTime.UtcNow };
        var guestRow = new TicketChatParticipant { Id = Guid.NewGuid(), SessionId = session.Id, UserId = guest,
            Role = TicketChatParticipantRole.Collaborator, Status = TicketChatParticipantStatus.Invited, CreatedAt = DateTime.UtcNow };
        var participants = new InMemoryTicketChatParticipantRepository(ownerRow, guestRow);
        var chat = new ParticipantTestChatRepository(session);
        var publisher = new NoopEnvelopePublisher(); var notifications = new RecordingNotificationRecorder();
        var resolver = new ParticipantNameResolver(new() { [owner] = "Owner", [guest] = "Especialista" });
        var handler = new TransferTicketChatSessionCommandHandler(chat, participants, resolver, publisher, notifications,
            NullLogger<TransferTicketChatSessionCommandHandler>.Instance);

        var denied = await handler.Handle(new TransferTicketChatSessionCommand(session.Id, guest, owner, "Owner"), CancellationToken.None);
        Assert.That(denied.IsFailure && denied.Errors[0].Message == "target_not_collaborator", Is.True, "convidado pendente não assume a conversa");

        guestRow.Status = TicketChatParticipantStatus.Active; guestRow.AcceptedAt = DateTime.UtcNow;
        var ok = await handler.Handle(new TransferTicketChatSessionCommand(session.Id, guest, owner, "Owner"), CancellationToken.None);

        Assert.That(ok.IsSuccess, Is.True, ok.IsFailure ? ok.Errors[0].Message : null);
        Assert.That(session.StartedByUserId, Is.EqualTo(guest));
        Assert.That(guestRow.Role, Is.EqualTo(TicketChatParticipantRole.Owner));
        Assert.That(ownerRow.Role, Is.EqualTo(TicketChatParticipantRole.Collaborator), "o antigo responsável continua no apoio, sem privilégio de gestão");
    }

    [Test]
    public async Task InviteAndAccept_RejectIneligibleTarget_AndHandleConcurrentDbUpdate()
    {
        var owner = Guid.NewGuid(); var ineligible = Guid.NewGuid(); var eligible = Guid.NewGuid();
        var session = Session(owner);
        var participants = new InMemoryTicketChatParticipantRepository(new TicketChatParticipant
        {
            Id = Guid.NewGuid(), SessionId = session.Id, UserId = owner, Role = TicketChatParticipantRole.Owner,
            Status = TicketChatParticipantStatus.Active, CreatedAt = DateTime.UtcNow
        });
        var chat = new ParticipantTestChatRepository(session);
        var resolver = new ParticipantNameResolver(new() { [owner] = "Owner", [ineligible] = "Inativo", [eligible] = "Elegivel" });
        var notifications = new RecordingNotificationRecorder();
        var directory = new FixedEligibilityDirectory(id => id == eligible);

        var inviteHandler = new InviteTicketChatParticipantCommandHandler(chat, participants, resolver, notifications,
            NullLogger<InviteTicketChatParticipantCommandHandler>.Instance, directory);

        var deniedInvite = await inviteHandler.Handle(new InviteTicketChatParticipantCommand(session.Id, ineligible, owner, "Owner"), CancellationToken.None);
        Assert.That(deniedInvite.IsFailure && deniedInvite.Errors[0].Code == "Forbidden" && deniedInvite.Errors[0].Message == "target_not_eligible", Is.True);

        var okInvite = await inviteHandler.Handle(new InviteTicketChatParticipantCommand(session.Id, eligible, owner, "Owner"), CancellationToken.None);
        Assert.That(okInvite.IsSuccess, Is.True);

        // Permissão revogada entre o convite e o aceite: Accept precisa bloquear.
        var revokedDirectory = new FixedEligibilityDirectory(_ => false);
        var acceptHandler = new AcceptTicketChatParticipantInviteCommandHandler(chat, participants, new NoopEnvelopePublisher(), resolver, notifications,
            NullLogger<AcceptTicketChatParticipantInviteCommandHandler>.Instance, revokedDirectory);
        var deniedAccept = await acceptHandler.Handle(new AcceptTicketChatParticipantInviteCommand(okInvite.Value!.Id, eligible), CancellationToken.None);
        Assert.That(deniedAccept.IsFailure && deniedAccept.Errors[0].Code == "Forbidden" && deniedAccept.Errors[0].Message == "target_not_eligible", Is.True);

        // Concorrência em AddAsync deve virar Conflict("concurrent_update") em vez de 500.
        var throwingRepo = new ThrowingAddParticipantRepository(participants);
        var concurrentHandler = new InviteTicketChatParticipantCommandHandler(chat, throwingRepo, resolver, notifications,
            NullLogger<InviteTicketChatParticipantCommandHandler>.Instance, new FixedEligibilityDirectory(_ => true));
        var conflict = await concurrentHandler.Handle(new InviteTicketChatParticipantCommand(session.Id, Guid.NewGuid(), owner, "Owner"), CancellationToken.None);
        Assert.That(conflict.IsFailure && conflict.Errors[0].Code == "Conflict" && conflict.Errors[0].Message == "concurrent_update", Is.True);
    }

    private sealed class FixedEligibilityDirectory(Func<Guid, bool> predicate) : ISupportChatCandidateDirectory
    {
        public Task<IReadOnlyList<Discovery.Core.Cqrs.Tickets.Chat.Dtos.SupportChatCandidateDto>> FindEligibleAsync(
            Guid clientId, Guid? siteId, string? query, int limit, Guid? excludeUserId = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Discovery.Core.Cqrs.Tickets.Chat.Dtos.SupportChatCandidateDto>>([]);
        public Task<bool> IsEligibleAsync(Guid userId, Guid clientId, Guid? siteId, CancellationToken ct = default)
            => Task.FromResult(predicate(userId));
    }

    private sealed class ThrowingAddParticipantRepository(ITicketChatParticipantRepository inner) : ITicketChatParticipantRepository
    {
        public Task<TicketChatParticipant?> GetByIdAsync(Guid participantId, CancellationToken ct = default) => inner.GetByIdAsync(participantId, ct);
        public Task<TicketChatParticipant?> GetAsync(Guid sessionId, Guid userId, CancellationToken ct = default) => inner.GetAsync(sessionId, userId, ct);
        public Task<IReadOnlyList<TicketChatParticipant>> GetForSessionAsync(Guid sessionId, CancellationToken ct = default) => inner.GetForSessionAsync(sessionId, ct);
        public Task<IReadOnlyList<TicketChatParticipant>> GetActiveForSessionAsync(Guid sessionId, CancellationToken ct = default) => inner.GetActiveForSessionAsync(sessionId, ct);
        public Task<IReadOnlyList<TicketChatParticipant>> GetPendingForUserAsync(Guid userId, CancellationToken ct = default) => inner.GetPendingForUserAsync(userId, ct);
        public Task<int> CountActiveCollaboratorsAsync(Guid sessionId, CancellationToken ct = default) => inner.CountActiveCollaboratorsAsync(sessionId, ct);
        public Task AddAsync(TicketChatParticipant participant, CancellationToken ct = default) => throw new Microsoft.EntityFrameworkCore.DbUpdateException("unique violation");
        public Task UpdateAsync(TicketChatParticipant participant, CancellationToken ct = default) => inner.UpdateAsync(participant, ct);
        public Task<int> ExpireInvitedAsync(DateTime nowUtc, CancellationToken ct = default) => inner.ExpireInvitedAsync(nowUtc, ct);
        public Task<int> RevokeCollaboratorsAsync(Guid sessionId, DateTime nowUtc, CancellationToken ct = default) => inner.RevokeCollaboratorsAsync(sessionId, nowUtc, ct);
        public Task<Guid?> GetSessionIdForAttachmentAsync(Guid attachmentId, CancellationToken ct = default) => inner.GetSessionIdForAttachmentAsync(attachmentId, ct);
    }

    private sealed class ParticipantNameResolver(Dictionary<Guid, string> names) : IChatUserNameResolver
    {
        public Task<string> ResolveAsync(Guid? userId, string fallback, CancellationToken cancellationToken = default)
            => Task.FromResult(userId is { } id && names.TryGetValue(id, out var n) ? n : string.IsNullOrWhiteSpace(fallback) ? "suporte" : fallback);
    }

    private sealed class RecordingNotificationRecorder : INotificationService
    {
        public List<NotificationPublishRequest> Requests { get; } = [];
        public Task<AppNotification> PublishAsync(NotificationPublishRequest request, CancellationToken cancellationToken = default)
        { Requests.Add(request); return Task.FromResult(new AppNotification()); }
        public Task<IReadOnlyList<AppNotification>> GetRecentAsync(Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null, string? topic = null, NotificationSeverity? severity = null, bool? isRead = null, int limit = 50) => Task.FromResult<IReadOnlyList<AppNotification>>([]);
        public Task<bool> MarkAsReadAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null) => Task.FromResult(false);
        public Task<bool> DeleteAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null) => Task.FromResult(false);
    }

    private sealed class NoopEnvelopePublisher : ITicketChatEnvelopePublisher
    {
        public Task PublishSessionOpenedAsync(TicketChatSession session, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishMessageToAgentAsync(TicketChatSession session, TicketChatMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSessionEndedAsync(TicketChatSession session, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSessionDeclinedAsync(TicketChatSession session, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishActivitySignalAsync(TicketChatSession session, TicketChatMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishSessionStatusSignalAsync(TicketChatSession session, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ParticipantTestChatRepository(TicketChatSession session) : ITicketChatRepository
    {
        public List<TicketChatMessage> Messages { get; } = [];
        public Task<TicketChatSession?> GetByIdAsync(Guid sessionId, CancellationToken cancellationToken = default) => Task.FromResult<TicketChatSession?>(session.Id == sessionId ? session : null);
        public Task<TicketChatSession?> GetCurrentForTicketAsync(Guid ticketId, CancellationToken cancellationToken = default) => Task.FromResult<TicketChatSession?>(null);
        public Task<TicketChatSession?> GetCurrentForAgentAsync(Guid agentId, CancellationToken cancellationToken = default) => Task.FromResult<TicketChatSession?>(null);
        public Task<TicketChatSession?> GetLatestForTicketAsync(Guid ticketId, CancellationToken cancellationToken = default) => Task.FromResult<TicketChatSession?>(null);
        public Task<TicketChatSession?> GetLatestForAgentAsync(Guid agentId, CancellationToken cancellationToken = default) => Task.FromResult<TicketChatSession?>(null);
        public Task AddSessionAsync(TicketChatSession newSession, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateSessionAsync(TicketChatSession updated, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TicketChatSession>> GetHistoryAsync(Guid ticketId, int skip, int take, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TicketChatSession>>([]);
        public Task<IReadOnlyList<TicketChatMessage>> GetMessagesAsync(Guid sessionId, long afterSequence, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TicketChatMessage>>([]);
        public async Task<(TicketChatMessage Message, bool Created)> AppendMessageAsync(Guid sessionId, TicketChatMessage message, IReadOnlyList<Guid> attachmentIds, CancellationToken cancellationToken = default)
        { message.SequenceNumber = Messages.Count + 1; Messages.Add(message); await Task.CompletedTask; return (message, true); }
        public Task<IReadOnlyList<TicketChatAttachmentRef>> GetAttachmentsForMessagesAsync(IReadOnlyList<Guid> messageIds, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TicketChatAttachmentRef>>([]);
        public Task<IReadOnlyList<TicketChatSession>> GetExpiredPendingAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TicketChatSession>>([]);
        public Task<IReadOnlyList<TicketChatSession>> GetInactiveActiveAsync(DateTime cutoffUtc, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TicketChatSession>>([]);
        public Task<IReadOnlyList<TicketChatSession>> GetActiveForClosedTicketsAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TicketChatSession>>([]);
    }
}
