using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Testa TicketWorkflowService — transições de estado, SLA hold/pause, alertas.
/// </summary>
public class TicketWorkflowServiceTests
{
    private static readonly Guid ClientId = Guid.NewGuid();
    private static readonly Guid OldStateId = Guid.NewGuid();
    private static readonly Guid NewStateId = Guid.NewGuid();

    [Test]
    public async Task TransitionAsync_ShouldUpdateWorkflowState_WhenTransitionIsValid()
    {
        var ticket = CreateTicket();
        var repo = new FakeTicketRepositorySingle(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, isValid: true);
        var slaService = new FakeSlaService();
        var activityLog = new FakeActivityLogService();
        var alertRuleRepo = new FakeTicketAlertRuleRepository();
        var notificationService = new FakeNotificationService();

        var svc = new TicketWorkflowService(
            repo, workflowRepo, slaService, activityLog,
            alertRuleRepo, new FakeAlertDispatchService(),
            notificationService, NullLogger<TicketWorkflowService>.Instance);

        var result = await svc.TransitionAsync(ticket.Id, NewStateId, null);

        Assert.That(result, Is.Not.Null);
        Assert.That(activityLog.RecordedActivities, Has.Count.GreaterThanOrEqualTo(1));
        Assert.That(activityLog.RecordedActivities[0].Type, Is.EqualTo(TicketActivityType.StateChanged));
    }

    [Test]
    public async Task TransitionAsync_ShouldAdoptInitialState_WhenCurrentStateIsOrphan()
    {
        // M3: chamado legado com WorkflowStateId = Guid.Empty não tinha transição
        // válida a partir da origem e não podia ser fechado.
        var ticket = CreateTicket();
        ticket.WorkflowStateId = Guid.Empty;

        var repo = new FakeTicketRepositorySingle(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, isValid: true);
        var activityLog = new FakeActivityLogService();

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), activityLog,
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance);

        var result = await svc.TransitionAsync(ticket.Id, NewStateId, null);

        Assert.That(result, Is.Not.Null);
        Assert.That(ticket.WorkflowStateId, Is.EqualTo(NewStateId));
        var log = activityLog.RecordedActivities
            .Single(a => a.Type == TicketActivityType.StateChanged);
        Assert.That(log.OldValue, Is.EqualTo(OldStateId.ToString()),
            "a origem efetiva deve ser o estado inicial adotado");
    }

    [Test]
    public async Task TransitionAsync_ShouldThrow_WhenTicketNotFound()
    {
        var repo = new FakeTicketRepositorySingle(null);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, true);
        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.TransitionAsync(Guid.NewGuid(), NewStateId, null));
    }

    [Test]
    public async Task TransitionAsync_ShouldThrow_WhenTransitionIsInvalid()
    {
        var ticket = CreateTicket();
        var repo = new FakeTicketRepositorySingle(ticket);
        // Destino intermediário (nem inicial, nem final): sem transição
        // cadastrada a movimentação continua bloqueada.
        var workflowRepo = new FakeWorkflowRepositorySimple(
            OldStateId, NewStateId, isValid: false, newIsFinal: false);
        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.TransitionAsync(ticket.Id, NewStateId, null));
    }

    [Test]
    public async Task TransitionAsync_ShouldAllowFinalState_WithoutExplicitTransition()
    {
        // Regra de produto: qualquer chamado pode ser levado a um estado FINAL
        // (fechar) mesmo sem a transição origem→destino cadastrada.
        var ticket = CreateTicket();
        var repo = new FakeTicketRepositorySingle(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(
            OldStateId, NewStateId, isValid: false, newIsFinal: true);
        var activityLog = new FakeActivityLogService();

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), activityLog,
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance);

        var result = await svc.TransitionAsync(ticket.Id, NewStateId, null);

        Assert.That(result, Is.Not.Null);
        Assert.That(ticket.WorkflowStateId, Is.EqualTo(NewStateId));
        Assert.That(ticket.ClosedAt, Is.Not.Null, "estado final deve preencher ClosedAt");
    }

    [Test]
    public async Task TransitionAsync_ShouldAllowInitialState_WithoutExplicitTransition()
    {
        var ticket = CreateTicket();
        var repo = new FakeTicketRepositorySingle(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(
            OldStateId, NewStateId, isValid: false,
            newIsFinal: false, newIsInitial: true);
        var activityLog = new FakeActivityLogService();

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), activityLog,
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance);

        var result = await svc.TransitionAsync(ticket.Id, NewStateId, null);

        Assert.That(result, Is.Not.Null);
        Assert.That(ticket.WorkflowStateId, Is.EqualTo(NewStateId));
        Assert.That(ticket.ClosedAt, Is.Null, "estado inicial não é final");
    }

    [Test]
    public async Task TransitionAsync_ShouldThrow_WhenTargetStateDoesNotExist()
    {
        var ticket = CreateTicket();
        var repo = new FakeTicketRepositorySingle(ticket);
        // FakeWorkflowRepositorySimple devolve null para um id desconhecido.
        var unknownStateId = Guid.NewGuid();
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, isValid: true);
        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => svc.TransitionAsync(ticket.Id, unknownStateId, null));
    }

    [Test]
    public async Task TransitionAsync_ShouldPauseSla_WhenNewStatePausesSla()
    {
        var ticket = CreateTicket();
        var repo = new FakeTicketRepositorySingle(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(
            OldStateId, NewStateId, true, oldPausesSla: false, newPausesSla: true);
        var slaService = new FakeSlaService();
        var activityLog = new FakeActivityLogService();

        var svc = new TicketWorkflowService(
            repo, workflowRepo, slaService, activityLog,
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance);

        await svc.TransitionAsync(ticket.Id, NewStateId, null);

        Assert.That(repo.SlaHoldStartedAt.HasValue, Is.True);
    }

    [Test]
    public async Task TransitionAsync_ShouldResumeSla_WhenLeavingPauseState()
    {
        var ticket = CreateTicket();
        ticket.SlaHoldStartedAt = DateTime.UtcNow.AddMinutes(-10);
        ticket.SlaPausedSeconds = 100;

        var repo = new FakeTicketRepositorySingle(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(
            OldStateId, NewStateId, true, oldPausesSla: true, newPausesSla: false);
        var slaService = new FakeSlaService();

        var svc = new TicketWorkflowService(
            repo, workflowRepo, slaService, new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance);

        await svc.TransitionAsync(ticket.Id, NewStateId, null);

        Assert.That(repo.SlaHoldStartedAt, Is.Null);
        Assert.That(repo.SlaPausedSeconds, Is.GreaterThan(100));
    }

    [Test]
    public async Task TransitionAsync_ShouldNotifyAssignee_WhenAssigned()
    {
        var ticket = CreateTicket();
        ticket.AssignedToUserId = Guid.NewGuid();
        var repo = new FakeTicketRepositorySingle(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, true);
        var notificationService = new FakeNotificationService();

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            notificationService, NullLogger<TicketWorkflowService>.Instance);

        await svc.TransitionAsync(ticket.Id, NewStateId, null);

        Assert.That(notificationService.PublishedNotifications, Has.Count.EqualTo(1));
        Assert.That(notificationService.PublishedNotifications[0].EventType, Is.EqualTo("ticket.state_changed"));
    }

    [Test]
    public async Task TransitionAsync_ShouldNotifyWatchersAndAgent_DeduplicatingAssigneeAndActor()
    {
        var ticket = CreateTicket();
        var actorId = Guid.NewGuid();
        var assigneeId = Guid.NewGuid();
        var watcherId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        ticket.AssignedToUserId = assigneeId;
        ticket.AgentId = agentId;

        var repo = new FakeTicketRepositorySingle(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, true);
        var notificationService = new FakeNotificationService();
        var watcherRepo = new FakeWatcherRepository([
            new TicketWatcher { TicketId = ticket.Id, UserId = actorId },
            new TicketWatcher { TicketId = ticket.Id, UserId = assigneeId },
            new TicketWatcher { TicketId = ticket.Id, UserId = watcherId },
        ]);

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            notificationService, NullLogger<TicketWorkflowService>.Instance, watcherRepo);

        await svc.TransitionAsync(ticket.Id, NewStateId, actorId);

        Assert.Multiple(() =>
        {
            Assert.That(notificationService.PublishedNotifications, Has.Count.EqualTo(3));
            Assert.That(notificationService.PublishedNotifications.Any(n => n.RecipientUserId == actorId), Is.False);
            Assert.That(notificationService.PublishedNotifications.Count(n => n.RecipientUserId == assigneeId), Is.EqualTo(1));
            Assert.That(notificationService.PublishedNotifications.Count(n => n.RecipientUserId == watcherId), Is.EqualTo(1));
            Assert.That(notificationService.PublishedNotifications.Count(n => n.RecipientAgentId == agentId), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task TransitionAsync_ShouldRejectClosingParent_WhenOpenSubtasksExist()
    {
        var parent = CreateTicket();
        var child = CreateTicket();
        child.ClosedAt = null;

        var repo = new FakeTicketRepositoryMulti(parent, child);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, true);
        var relationRepo = new FakeRelationRepository([
            new TicketRelation
            {
                Id = Guid.NewGuid(),
                SourceTicketId = parent.Id,
                TargetTicketId = child.Id,
                RelationTypeValue = (int)TicketRelationType.ParentOf
            }
        ]);

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance,
            relationRepository: relationRepo);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.TransitionAsync(parent.Id, NewStateId, null));
        Assert.That(ex?.Message, Does.Contain("sub-chamado"));
    }

    [Test]
    public async Task TransitionAsync_ShouldAllowClosingParent_WhenAllSubtasksClosed()
    {
        var parent = CreateTicket();
        var child = CreateTicket();
        child.ClosedAt = DateTime.UtcNow;

        var repo = new FakeTicketRepositoryMulti(parent, child);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, true);
        var relationRepo = new FakeRelationRepository([
            new TicketRelation
            {
                Id = Guid.NewGuid(),
                SourceTicketId = parent.Id,
                TargetTicketId = child.Id,
                RelationTypeValue = (int)TicketRelationType.ParentOf
            }
        ]);

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance,
            relationRepository: relationRepo);

        var updated = await svc.TransitionAsync(parent.Id, NewStateId, null);
        Assert.That(updated.WorkflowStateId, Is.EqualTo(NewStateId));
    }

    [Test]
    public async Task TransitionAsync_ShouldRejectClosing_WhenPendingBlockingApprovalExists()
    {
        var ticket = CreateTicket();
        var repo = new FakeTicketRepositoryMulti(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, true);
        var approvalRepo = new FakeApprovalRepository(blockingCount: 1, hasPendingSlaPause: false);

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance,
            approvalRepository: approvalRepo);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.TransitionAsync(ticket.Id, NewStateId, null));
        Assert.That(ex?.Message, Does.Contain("aprovação"));
    }

    [Test]
    public async Task TransitionAsync_ShouldPreserveSlaHold_WhenPendingApprovalPausesSla()
    {
        var ticket = CreateTicket();
        ticket.SlaHoldStartedAt = DateTime.UtcNow.AddMinutes(-10);
        var repo = new FakeTicketRepositoryMulti(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, false);
        var approvalRepo = new FakeApprovalRepository(blockingCount: 0, hasPendingSlaPause: true);

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance,
            approvalRepository: approvalRepo);

        var updated = await svc.TransitionAsync(ticket.Id, NewStateId, null);
        Assert.That(updated.SlaHoldStartedAt, Is.Not.Null);
    }

    [Test]
    public async Task TransitionAsync_ShouldRejectClosing_WhenTemplateRequiresApprovalAndNoneRequested()
    {
        var templateId = Guid.NewGuid();
        var ticket = CreateTicket();
        ticket.TemplateId = templateId;
        var repo = new FakeTicketRepositoryMulti(ticket);
        var workflowRepo = new FakeWorkflowRepositorySimple(OldStateId, NewStateId, true);
        var approvalRepo = new FakeApprovalRepository(
            blockingCount: 0,
            hasPendingSlaPause: false,
            template: new TicketTemplate
            {
                Id = templateId,
                Name = "criacao_login",
                Title = "Criação de Login",
                RequiresApproval = true,
                BlockCloseUntilApproved = true
            });

        var svc = new TicketWorkflowService(
            repo, workflowRepo, new FakeSlaService(), new FakeActivityLogService(),
            new FakeTicketAlertRuleRepository(), new FakeAlertDispatchService(),
            new FakeNotificationService(), NullLogger<TicketWorkflowService>.Instance,
            approvalRepository: approvalRepo);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.TransitionAsync(ticket.Id, NewStateId, null));
        Assert.That(ex?.Message, Does.Contain("modelo que exige aprovação"));
    }

    private static Ticket CreateTicket()
    {
        return new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = ClientId,
            WorkflowStateId = OldStateId,
            Title = "Test Ticket",
            Description = "Test",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
    }

    // ── Fakes ──

    private sealed class FakeApprovalRepository(
        int blockingCount,
        bool hasPendingSlaPause,
        TicketTemplate? template = null) : ITicketApprovalRepository
    {
        public Task<IReadOnlyList<TicketApproval>> GetByTicketAsync(Guid ticketId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<TicketApproval>>(Array.Empty<TicketApproval>());
        public Task<TicketApproval?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult<TicketApproval?>(null);
        public Task<TicketApproval> AddAsync(TicketApproval approval, CancellationToken ct = default)
            => Task.FromResult(approval);
        public Task UpdateAsync(TicketApproval approval, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<bool> TryDecideAsync(Guid id, Guid ticketId, TicketApprovalStatus newStatus, Guid decidedByUserId, string? comment, DateTime decidedAt, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> TryDecideByClientUserAsync(Guid id, Guid ticketId, TicketApprovalStatus newStatus, Guid decidedByClientUserId, string? comment, DateTime decidedAt, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> TryCancelAsync(Guid id, Guid ticketId, Guid cancelledByUserId, DateTime cancelledAt, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<int> CountPendingBlockingCloseAsync(Guid ticketId, CancellationToken ct = default)
            => Task.FromResult(blockingCount);
        public Task<bool> HasPendingSlaPauseAsync(Guid ticketId, CancellationToken ct = default)
            => Task.FromResult(hasPendingSlaPause);
        public Task<TicketTemplate?> GetTemplateAsync(Guid templateId, CancellationToken ct = default)
            => Task.FromResult(template is not null && template.Id == templateId ? template : null);
    }

    private sealed class FakeTicketRepositoryMulti(params Ticket[] tickets) : ITicketRepository
    {
        private readonly Dictionary<Guid, Ticket> _tickets = tickets.ToDictionary(t => t.Id);

        public Task<Ticket?> GetByIdAsync(Guid id) =>
            Task.FromResult(_tickets.GetValueOrDefault(id));
        public Task<IEnumerable<Ticket>> GetByClientIdAsync(Guid clientId, Guid? workflowStateId = null) =>
            Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());
        public Task<IEnumerable<Ticket>> GetByAgentIdAsync(Guid agentId, Guid? workflowStateId = null) =>
            Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());
        public Task<IEnumerable<Ticket>> GetAllAsync(TicketFilterQuery filter) =>
            Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());
        public Task<IReadOnlyList<Ticket>> GetAllPageAsync(TicketFilterQuery filter) =>
            Task.FromResult<IReadOnlyList<Ticket>>(Array.Empty<Ticket>());
        public Task<Ticket> CreateAsync(Ticket ticket) => Task.FromResult(ticket);
        public Task UpdateAsync(Ticket ticket) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task RestoreAsync(Guid id) => Task.CompletedTask;
        public Task<Ticket?> GetByIdIncludingDeletedAsync(Guid id) =>
            Task.FromResult(_tickets.GetValueOrDefault(id));
        public Task<IEnumerable<TicketComment>> GetCommentsAsync(Guid ticketId) =>
            Task.FromResult<IEnumerable<TicketComment>>(Array.Empty<TicketComment>());
        public Task<IReadOnlyList<TicketComment>> GetCommentsPageAsync(Guid ticketId, string? cursor, int limit) =>
            Task.FromResult<IReadOnlyList<TicketComment>>(Array.Empty<TicketComment>());
        public Task<TicketComment> AddCommentAsync(TicketComment comment) => Task.FromResult(comment);
        public Task<List<Ticket>> GetOpenTicketsWithSlaAsync(int limit = 2000) => Task.FromResult(new List<Ticket>());
        public Task<List<Ticket>> GetOpenWithoutProfileByDepartmentAsync(Guid departmentId, int limit = 500) => Task.FromResult(new List<Ticket>());
        public Task UpdateSlaHoldAsync(Guid id, DateTime? slaHoldStartedAt, int slaPausedSeconds) => Task.CompletedTask;
        public Task<bool> TryStartSlaHoldAsync(Guid id, DateTime holdStartedAt, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TryResumeSlaHoldAsync(Guid id, DateTime expectedHoldStartedAt, int elapsedSecondsDelta, CancellationToken ct = default) => Task.FromResult(true);
        public Task UpdateWorkflowStateWithSlaHoldAsync(
            Guid ticketId, Guid workflowStateId, DateTime? closedAt,
            DateTime? slaHoldStartedAt, int slaPausedSecondsDelta, bool updateHoldStartedAt)
        {
            if (_tickets.TryGetValue(ticketId, out var t))
            {
                t.WorkflowStateId = workflowStateId;
                t.ClosedAt = closedAt;
                t.SlaPausedSeconds += slaPausedSecondsDelta;
                if (updateHoldStartedAt) t.SlaHoldStartedAt = slaHoldStartedAt;
            }
            return Task.CompletedTask;
        }
        public Task<TicketKpiResult> GetKpiAsync(TicketFilterQuery filter)
            => Task.FromResult(new TicketKpiResult(0, 0, 0, 0, 0, 0, 0, 0,
                Array.Empty<TicketKpiByAssignee>(), Array.Empty<TicketKpiByDepartment>()));
        public Task UpdateFirstRespondedAtAsync(Guid id, DateTime firstRespondedAt) => Task.CompletedTask;
        public Task<TicketKpiResult> GetKpiAsync(Guid? clientId, Guid? departmentId, DateTime? since) =>
            Task.FromResult(new TicketKpiResult(0, 0, 0, 0, 0, 0, 0, 0,
                Array.Empty<TicketKpiByAssignee>(), Array.Empty<TicketKpiByDepartment>()));
    }

    private sealed class FakeRelationRepository(IEnumerable<TicketRelation> relations) : ITicketRelationRepository
    {
        public Task<IReadOnlyList<TicketRelation>> GetByTicketAsync(Guid ticketId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TicketRelation>>(
                relations.Where(r => r.SourceTicketId == ticketId || r.TargetTicketId == ticketId).ToList());
        public Task<TicketRelation?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult<TicketRelation?>(null);
        public Task<bool> ExistsAsync(Guid sourceTicketId, Guid targetTicketId, TicketRelationType type, CancellationToken ct = default) =>
            Task.FromResult(false);
        public Task<bool> ExistsReverseAsync(Guid sourceTicketId, Guid targetTicketId, CancellationToken ct = default) =>
            Task.FromResult(false);
        public Task<TicketRelation> AddAsync(TicketRelation relation, CancellationToken ct = default) =>
            Task.FromResult(relation);
        public Task RemoveAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeTicketRepositorySingle : ITicketRepository
    {
        private readonly Ticket? _ticket;
        public DateTime? SlaHoldStartedAt;
        public int SlaPausedSeconds;

        public FakeTicketRepositorySingle(Ticket? ticket) => _ticket = ticket;

        public Task<Ticket?> GetByIdAsync(Guid id) =>
            Task.FromResult(_ticket?.Id == id ? _ticket : null);

        public Task<IEnumerable<Ticket>> GetByClientIdAsync(Guid clientId, Guid? workflowStateId = null) =>
            Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());

        public Task<IEnumerable<Ticket>> GetByAgentIdAsync(Guid agentId, Guid? workflowStateId = null) =>
            Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());

        public Task<IEnumerable<Ticket>> GetAllAsync(TicketFilterQuery filter) =>
            Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());

        public Task<IReadOnlyList<Ticket>> GetAllPageAsync(TicketFilterQuery filter) =>
            Task.FromResult<IReadOnlyList<Ticket>>(Array.Empty<Ticket>());

        public Task<Ticket> CreateAsync(Ticket ticket) => Task.FromResult(ticket);
        public Task UpdateAsync(Ticket ticket) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;

        public Task RestoreAsync(Guid id) => Task.CompletedTask;

        public Task<Ticket?> GetByIdIncludingDeletedAsync(Guid id) =>
            Task.FromResult<Ticket?>(_ticket?.Id == id ? _ticket : null);

        public Task<IEnumerable<TicketComment>> GetCommentsAsync(Guid ticketId) =>
            Task.FromResult<IEnumerable<TicketComment>>(Array.Empty<TicketComment>());
        public Task<IReadOnlyList<TicketComment>> GetCommentsPageAsync(Guid ticketId, string? cursor, int limit) =>
            Task.FromResult<IReadOnlyList<TicketComment>>(Array.Empty<TicketComment>());
        public Task<TicketComment> AddCommentAsync(TicketComment comment) => Task.FromResult(comment);
        public Task<List<Ticket>> GetOpenTicketsWithSlaAsync(int limit = 2000) => Task.FromResult(new List<Ticket>());
        public Task<List<Ticket>> GetOpenWithoutProfileByDepartmentAsync(Guid departmentId, int limit = 500) => Task.FromResult(new List<Ticket>());

        public Task UpdateSlaHoldAsync(Guid id, DateTime? slaHoldStartedAt, int slaPausedSeconds)
        {
            SlaHoldStartedAt = slaHoldStartedAt;
            SlaPausedSeconds = slaPausedSeconds;
            return Task.CompletedTask;
        }

        public Task<bool> TryStartSlaHoldAsync(Guid id, DateTime holdStartedAt, CancellationToken ct = default)
        {
            if (_ticket is not null && _ticket.SlaHoldStartedAt is null && !_ticket.ClosedAt.HasValue)
            {
                _ticket.SlaHoldStartedAt = holdStartedAt;
                SlaHoldStartedAt = holdStartedAt;
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        public Task<bool> TryResumeSlaHoldAsync(Guid id, DateTime expectedHoldStartedAt, int elapsedSecondsDelta, CancellationToken ct = default)
        {
            if (_ticket is not null && _ticket.SlaHoldStartedAt == expectedHoldStartedAt)
            {
                _ticket.SlaHoldStartedAt = null;
                _ticket.SlaPausedSeconds += Math.Max(0, elapsedSecondsDelta);
                SlaHoldStartedAt = null;
                SlaPausedSeconds = _ticket.SlaPausedSeconds;
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        public Task UpdateWorkflowStateWithSlaHoldAsync(Guid id, Guid workflowStateId, DateTime? closedAt, DateTime? slaHoldStartedAt, int slaPausedSecondsDelta, bool updateSlaHold)
        {
            // Espelha o repositório real: a transição persiste estado + fechamento
            // (um único ExecuteUpdate) e SOMA o delta de pausa.
            if (_ticket is not null)
            {
                _ticket.WorkflowStateId = workflowStateId;
                if (closedAt.HasValue) _ticket.ClosedAt = closedAt;
                _ticket.SlaPausedSeconds += slaPausedSecondsDelta;
                if (updateSlaHold) _ticket.SlaHoldStartedAt = slaHoldStartedAt;

                // Campos públicos usados pelas asserções espelham o persistido.
                SlaHoldStartedAt = _ticket.SlaHoldStartedAt;
                SlaPausedSeconds = _ticket.SlaPausedSeconds;
            }
            return Task.CompletedTask;
        }

        public Task<TicketKpiResult> GetKpiAsync(TicketFilterQuery filter)
            => Task.FromResult(new TicketKpiResult(0, 0, 0, 0, 0, 0, 0, 0,
                Array.Empty<TicketKpiByAssignee>(), Array.Empty<TicketKpiByDepartment>()));

        public Task UpdateFirstRespondedAtAsync(Guid id, DateTime firstRespondedAt) => Task.CompletedTask;

        public Task<TicketKpiResult> GetKpiAsync(Guid? clientId, Guid? departmentId, DateTime? since) =>
            Task.FromResult(new TicketKpiResult(0, 0, 0, 0, 0, 0, 0, 0,
                Array.Empty<TicketKpiByAssignee>(), Array.Empty<TicketKpiByDepartment>()));
    }

    private sealed class FakeWorkflowRepositorySimple : IWorkflowRepository
    {
        private readonly bool _isValid;
        private readonly WorkflowState _oldState;
        private readonly WorkflowState _newState;

        public FakeWorkflowRepositorySimple(Guid oldId, Guid newId, bool isValid,
            bool oldPausesSla = false, bool newPausesSla = false,
            bool newIsFinal = true, bool newIsInitial = false)
        {
            _isValid = isValid;
            _oldState = new WorkflowState { Id = oldId, Name = "Old", PausesSla = oldPausesSla };
            _newState = new WorkflowState
            {
                Id = newId,
                Name = "New",
                PausesSla = newPausesSla,
                IsFinal = newIsFinal,
                IsInitial = newIsInitial
            };
        }

        public Task<WorkflowState?> GetStateByIdAsync(Guid id) =>
            Task.FromResult<WorkflowState?>(id == _oldState.Id ? _oldState : id == _newState.Id ? _newState : null);
        public Task<IEnumerable<WorkflowState>> GetStatesAsync(Guid? clientId = null) =>
            Task.FromResult<IEnumerable<WorkflowState>>(new[] { _oldState, _newState });
        public Task<WorkflowState?> GetInitialStateAsync(Guid? clientId = null) =>
            Task.FromResult<WorkflowState?>(_oldState);
        public Task<WorkflowState> CreateStateAsync(WorkflowState state) => throw new NotImplementedException();
        public Task UpdateStateAsync(WorkflowState state) => throw new NotImplementedException();
        public Task DeleteStateAsync(Guid id) => throw new NotImplementedException();
        public Task<bool> HasInitialStateAsync(Guid? clientId, Guid? excludeId = null) => Task.FromResult(false);
        public Task<int> CountTicketsInStateAsync(Guid stateId) => Task.FromResult(0);
        public Task<IEnumerable<WorkflowTransition>> GetTransitionsAsync(Guid? clientId = null) =>
            Task.FromResult<IEnumerable<WorkflowTransition>>(Array.Empty<WorkflowTransition>());
        public Task<IEnumerable<WorkflowTransition>> GetTransitionsFromStateAsync(Guid fromStateId, Guid? clientId = null) =>
            Task.FromResult<IEnumerable<WorkflowTransition>>(Array.Empty<WorkflowTransition>());
        public Task<bool> IsTransitionValidAsync(Guid fromStateId, Guid toStateId, Guid? clientId = null) =>
            Task.FromResult(_isValid);
        public Task<bool> TransitionExistsAsync(Guid fromStateId, Guid toStateId, Guid? clientId) =>
            Task.FromResult(false);
        public Task<WorkflowTransition> CreateTransitionAsync(WorkflowTransition transition) => throw new NotImplementedException();
        public Task DeleteTransitionAsync(Guid id) => throw new NotImplementedException();
    }

    private sealed class FakeSlaService : ISlaService
    {
        public Task<DateTime> CalculateSlaExpiryAsync(Guid workflowProfileId, DateTime createdAt) =>
            Task.FromResult(createdAt.AddHours(24));
        public Task<DateTime> CalculateFirstResponseExpiryAsync(Guid workflowProfileId, DateTime createdAt) =>
            Task.FromResult(createdAt.AddHours(4));
        public Task<(int HoursRemaining, double PercentUsed, bool Breached)> GetSlaStatusAsync(Guid ticketId) =>
            Task.FromResult((24, 0d, false));
        public Task<(int HoursRemaining, double PercentUsed, bool Breached, bool Achieved)> GetFrtStatusAsync(Guid ticketId) =>
            Task.FromResult((4, 0d, false, false));
        public (int HoursRemaining, double PercentUsed, bool Breached, bool Achieved) GetFrtStatus(Ticket ticket, SlaCalendar? calendar) =>
            (4, 0d, false, false);
        public (int HoursRemaining, double PercentUsed, bool Breached) GetSlaStatus(Ticket ticket, SlaCalendar? calendar)
            => (24, 0d, false);
        public Task<TicketSlaContext> GetSlaContextForTicketAsync(Ticket ticket) =>
            Task.FromResult(new TicketSlaContext(null, ISlaService.DefaultWarningThresholdPercent));
        public DateTime? GetEffectiveSlaExpiry(Ticket ticket) => ticket.SlaExpiresAt;
        public Task<bool> CheckAndLogSlaBreachAsync(Guid ticketId) => Task.FromResult(false);
        public Task<bool> CheckAndLogSlaBreachAsync(Ticket ticket) => Task.FromResult(false);
    }

    private sealed class FakeActivityLogService : IActivityLogService
    {
        public List<TicketActivityLog> RecordedActivities { get; } = [];

        private Task<TicketActivityLog> Record(Guid ticketId, TicketActivityType type, Guid? changedByUserId,
            string? oldValue = null, string? newValue = null, string? comment = null)
        {
            var log = new TicketActivityLog
            {
                TicketId = ticketId,
                Type = type,
                CreatedAt = DateTime.UtcNow,
                OldValue = oldValue,
                NewValue = newValue,
                Comment = comment
            };
            RecordedActivities.Add(log);
            return Task.FromResult(log);
        }

        public Task<TicketActivityLog> LogActivityAsync(Guid ticketId, TicketActivityType type, Guid? changedByUserId, string? oldValue, string? newValue, string? comment)
            => Record(ticketId, type, changedByUserId, oldValue, newValue, comment);

        public Task<TicketActivityLog> LogStateChangeAsync(Guid ticketId, Guid? changedByUserId, Guid oldStateId, Guid newStateId)
            => Record(ticketId, TicketActivityType.StateChanged, changedByUserId, oldStateId.ToString(), newStateId.ToString());

        public Task<TicketActivityLog> LogAssignmentAsync(Guid ticketId, Guid? changedByUserId, Guid? oldUserId, Guid? newUserId)
            => Record(ticketId, TicketActivityType.Assigned, changedByUserId, oldUserId?.ToString(), newUserId?.ToString());

        public Task<TicketActivityLog> LogPriorityChangeAsync(Guid ticketId, Guid? changedByUserId, string oldPriority, string newPriority)
            => Record(ticketId, TicketActivityType.PriorityChanged, changedByUserId, oldPriority, newPriority);

        public Task<TicketActivityLog> LogDepartmentChangeAsync(Guid ticketId, Guid? changedByUserId, string oldDept, string newDept)
            => Record(ticketId, TicketActivityType.DepartmentChanged, changedByUserId, oldDept, newDept);
    }

    private sealed class FakeTicketAlertRuleRepository : ITicketAlertRuleRepository
    {
        public Task<TicketAlertRule?> GetByIdAsync(Guid id) => Task.FromResult<TicketAlertRule?>(null);
        public Task<IReadOnlyList<TicketAlertRule>> GetAllAsync() =>
            Task.FromResult<IReadOnlyList<TicketAlertRule>>(Array.Empty<TicketAlertRule>());
        public Task<IReadOnlyList<TicketAlertRule>> GetByWorkflowStateIdAsync(Guid workflowStateId) =>
            Task.FromResult<IReadOnlyList<TicketAlertRule>>(Array.Empty<TicketAlertRule>());
        public Task<TicketAlertRule> CreateAsync(TicketAlertRule rule) => throw new NotImplementedException();
        public Task<TicketAlertRule> UpdateAsync(TicketAlertRule rule) => throw new NotImplementedException();
        public Task<bool> DeleteAsync(Guid id) => throw new NotImplementedException();
    }

    private sealed class FakeAlertDispatchService : IAlertDispatchService
    {
        public Task DispatchAsync(AgentAlertDefinition alertDefinition, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeNotificationService : INotificationService
    {
        public List<NotificationPublishRequest> PublishedNotifications { get; } = [];

        public Task<AppNotification> PublishAsync(NotificationPublishRequest request, CancellationToken cancellationToken = default)
        {
            PublishedNotifications.Add(request);
            return Task.FromResult(new AppNotification
            {
                Id = Guid.NewGuid(),
                EventType = request.EventType,
                Topic = request.Topic,
                Title = request.Title,
                Message = request.Message,
                Severity = request.Severity,
                IsRead = false,
                CreatedAt = DateTime.UtcNow
            });
        }

        public Task<IReadOnlyList<AppNotification>> GetRecentAsync(Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null, string? topic = null, NotificationSeverity? severity = null, bool? isRead = null, int limit = 50)
            => Task.FromResult<IReadOnlyList<AppNotification>>(Array.Empty<AppNotification>());

        public Task<bool> MarkAsReadAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null)
            => Task.FromResult(true);

        public Task<bool> DeleteAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null)
            => Task.FromResult(true);
    }

    private sealed class FakeWatcherRepository(IEnumerable<TicketWatcher> watchers) : ITicketWatcherRepository
    {
        public Task<IEnumerable<TicketWatcher>> GetByTicketAsync(Guid ticketId)
            => Task.FromResult(watchers.Where(w => w.TicketId == ticketId));

        public Task<TicketWatcher?> GetAsync(Guid ticketId, Guid userId)
            => Task.FromResult(watchers.FirstOrDefault(w => w.TicketId == ticketId && w.UserId == userId));

        public Task<TicketWatcher> AddAsync(Guid ticketId, Guid userId, string? addedBy)
            => throw new NotImplementedException();

        public Task RemoveAsync(Guid ticketId, Guid userId)
            => throw new NotImplementedException();
    }
}
