using System.Reflection;
using Discovery.Api.Controllers;
using Discovery.Core.Cqrs.Support.Templates;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Identity;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.Support;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

/// <summary>
/// Testes do sistema de aprovações de tickets:
/// autorização em DecideApproval/CancelApproval, validações, criação automática via template,
/// retomada de SLA e bloqueio de fechamento após cancelamento.
/// </summary>
public class TicketApprovalTests
{
    private static readonly Guid ClientId = Guid.NewGuid();
    private static readonly Guid StateOpenId = Guid.NewGuid();
    private static readonly Guid StateClosedId = Guid.NewGuid();

    // ── TicketWorkflowService ────────────────────────────────────────────────

    [Test]
    public async Task Workflow_ShouldRejectClosing_WhenTemplateRequiresApprovalAndOnlyCancelledExists()
    {
        var templateId = Guid.NewGuid();
        var ticket = NewTicket();
        ticket.TemplateId = templateId;

        var workflowRepo = new FakeWorkflowRepo(StateOpenId, StateClosedId);
        var approvalRepo = new InMemoryApprovalRepo(
            template: new TicketTemplate
            {
                Id = templateId,
                Name = "acesso_vpn",
                Title = "Acesso VPN",
                RequiresApproval = true,
                BlockCloseUntilApproved = true
            },
            approvals:
            [
                new TicketApproval
                {
                    Id = Guid.NewGuid(),
                    TicketId = ticket.Id,
                    Title = "Aprovação cancelada",
                    Status = TicketApprovalStatus.Cancelled,
                    ApproverUserId = Guid.NewGuid(),
                    CreatedAt = DateTime.UtcNow
                }
            ]);

        var svc = new TicketWorkflowService(
            new SingleTicketRepo(ticket),
            workflowRepo,
            NoopProxy<ISlaService>.Create(),
            new RecordingActivityLogService(),
            NoopProxy<ITicketAlertRuleRepository>.Create(),
            NoopProxy<IAlertDispatchService>.Create(),
            NoopProxy<INotificationService>.Create(),
            NullLogger<TicketWorkflowService>.Instance,
            approvalRepository: approvalRepo);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.TransitionAsync(ticket.Id, StateClosedId, null));
        Assert.That(ex?.Message, Does.Contain("modelo que exige aprovação"));
    }

    // ── TicketCommandService (aprovação automática via template) ────────────

    [Test]
    public async Task CommandService_ShouldCreateAutomaticApprovalAndStartSlaHold_WhenTemplateHasActiveApprover()
    {
        var approverId = Guid.NewGuid();
        var requesterId = Guid.NewGuid();
        var templateId = Guid.NewGuid();

        await using var db = CreateDb();
        db.Users.Add(new User { Id = approverId, Login = "gestor", FullName = "Gestor Infra", IsActive = true });
        await db.SaveChangesAsync();

        var ticketRepo = new SingleTicketRepo(null);
        var activityLog = new RecordingActivityLogService();
        var notification = new RecordingNotificationService();
        var approvalRepo = new InMemoryApprovalRepo(
            template: new TicketTemplate
            {
                Id = templateId,
                Name = "acesso_servidor",
                Title = "Acesso ao Servidor",
                RequiresApproval = true,
                DefaultApproverUserId = approverId,
                PauseSlaOnApproval = true,
                BlockCloseUntilApproved = true,
                ApprovalPrompt = "Validar com gestor de infra"
            });

        var svc = new TicketCommandService(
            ticketRepo,
            activityLog,
            notification,
            new FakeWorkflowRepo(StateOpenId, StateClosedId),
            NoopProxy<IWorkflowProfileRepository>.Create(),
            NoopProxy<ISlaService>.Create(),
            NoopProxy<ITicketAutoAssignmentService>.Create(),
            NoopProxy<IMediator>.Create(),
            new UserRepository(db),
            NoopProxy<ITicketAssignmentOverrideTracker>.Create(),
            NoopProxy<IDepartmentService>.Create(),
            NoopProxy<IDepartmentTeamResolver>.Create(),
            approvalRepository: approvalRepo,
            logger: NullLogger<TicketCommandService>.Instance);

        var ticket = await svc.CreateTicketAsync(
            "Acesso ao Servidor", "Preciso de acesso", TicketPriority.Medium,
            ClientId, null, null, null, null, null, null,
            templateId: templateId, requesterUserId: requesterId);

        Assert.Multiple(() =>
        {
            Assert.That(approvalRepo.Approvals, Has.Count.EqualTo(1));
            var created = approvalRepo.Approvals[0];
            Assert.That(created.TicketId, Is.EqualTo(ticket.Id));
            Assert.That(created.ApproverUserId, Is.EqualTo(approverId));
            Assert.That(created.Reason, Is.EqualTo("Validar com gestor de infra"));
            Assert.That(created.PauseSla, Is.True);
            Assert.That(ticketRepo.TryStartHoldCalls, Is.EqualTo(1));
            Assert.That(ticket.SlaHoldStartedAt, Is.Not.Null);
            Assert.That(activityLog.Activities.Any(a => a.Type == TicketActivityType.ApprovalRequested), Is.True);
            Assert.That(notification.Requests.Any(r => r.EventType == "ticket.approval_requested" && r.RecipientUserId == approverId), Is.True);
        });
    }

    [Test]
    public async Task CommandService_ShouldNotFailTicketCreation_WhenTemplateApproverIsInactive()
    {
        var approverId = Guid.NewGuid();
        var templateId = Guid.NewGuid();
        await using var db = CreateDb();
        db.Users.Add(new User { Id = approverId, Login = "inativo", IsActive = false });
        await db.SaveChangesAsync();

        var approvalRepo = new InMemoryApprovalRepo(
            template: new TicketTemplate
            {
                Id = templateId,
                Name = "acesso_inativo",
                Title = "Acesso",
                RequiresApproval = true,
                DefaultApproverUserId = approverId
            });

        var svc = new TicketCommandService(
            new SingleTicketRepo(null),
            new RecordingActivityLogService(),
            new RecordingNotificationService(),
            new FakeWorkflowRepo(StateOpenId, StateClosedId),
            NoopProxy<IWorkflowProfileRepository>.Create(),
            NoopProxy<ISlaService>.Create(),
            NoopProxy<ITicketAutoAssignmentService>.Create(),
            NoopProxy<IMediator>.Create(),
            new UserRepository(db),
            NoopProxy<ITicketAssignmentOverrideTracker>.Create(),
            NoopProxy<IDepartmentService>.Create(),
            NoopProxy<IDepartmentTeamResolver>.Create(),
            approvalRepository: approvalRepo,
            logger: NullLogger<TicketCommandService>.Instance);

        var ticket = await svc.CreateTicketAsync(
            "Acesso", "Desc", TicketPriority.Low, ClientId, null, null, null, null, null, null,
            templateId: templateId);

        Assert.That(ticket, Is.Not.Null);
        Assert.That(approvalRepo.Approvals, Is.Empty);
    }

    // ── TicketsController: Autorização e Validações ──────────────────────────

    [Test]
    public async Task DecideApproval_ShouldReturnForbid_WhenUserHasOnlyViewAndIsNotApprover()
    {
        await using var db = CreateDb();
        var viewerId = Guid.NewGuid();
        var approverId = Guid.NewGuid();
        var ticket = NewTicket();
        var approval = new TicketApproval
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            Title = "Aprovar deploy",
            Status = TicketApprovalStatus.Pending,
            ApproverUserId = approverId,
            CreatedAt = DateTime.UtcNow
        };
        db.Tickets.Add(ticket);
        db.TicketApprovals.Add(approval);
        await db.SaveChangesAsync();

        var controller = BuildController(
            ticket, viewerId, hasDeletePermission: false,
            canViewUserIds: [viewerId, approverId]);

        var result = await controller.DecideApproval(
            ticket.Id,
            approval.Id,
            new DecideTicketApprovalRequestDto(true, "Tentativa indevida"),
            db,
            new TicketApprovalRepository(db),
            new RecordingNotificationService(),
            new RecordingActivityLogService());

        Assert.That(result, Is.TypeOf<ForbidResult>());
    }

    [Test]
    public async Task DecideApproval_ShouldApproveAndLogApprovalApproved_WhenUserIsApprover()
    {
        await using var db = CreateDb();
        var approverId = Guid.NewGuid();
        var requesterId = Guid.NewGuid();
        var ticket = NewTicket();
        ticket.SlaHoldStartedAt = DateTime.UtcNow.AddMinutes(-5);
        var approval = new TicketApproval
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            Title = "Aprovar deploy",
            Status = TicketApprovalStatus.Pending,
            RequestedByUserId = requesterId,
            ApproverUserId = approverId,
            PauseSla = true,
            CreatedAt = DateTime.UtcNow
        };
        db.Tickets.Add(ticket);
        db.WorkflowStates.Add(new WorkflowState { Id = StateOpenId, Name = "Aberto", PausesSla = false });
        db.TicketApprovals.Add(approval);
        await db.SaveChangesAsync();

        var ticketRepo = new SingleTicketRepo(ticket);
        var activityLog = new RecordingActivityLogService();
        var notifications = new RecordingNotificationService();
        var controller = BuildController(
            ticket, approverId, hasDeletePermission: false,
            canViewUserIds: [approverId, requesterId],
            ticketRepoOverride: ticketRepo);

        var result = await controller.DecideApproval(
            ticket.Id,
            approval.Id,
            new DecideTicketApprovalRequestDto(true, "Aprovado"),
            db,
            new TicketApprovalRepository(db),
            notifications,
            activityLog);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<OkObjectResult>());
            Assert.That(ticketRepo.TryResumeHoldCalls, Is.EqualTo(1));
            Assert.That(activityLog.Activities.Any(a => a.Type == TicketActivityType.ApprovalApproved), Is.True);
            Assert.That(notifications.Requests.Any(r => r.EventType == "ticket.approval_approved" && r.RecipientUserId == requesterId), Is.True);
        });
    }

    [Test]
    public async Task CancelApproval_ShouldReturnForbid_WhenUserHasEditButIsNotRequesterAndLacksDelete()
    {
        await using var db = CreateDb();
        var otherTechId = Guid.NewGuid();
        var requesterId = Guid.NewGuid();
        var ticket = NewTicket();
        var approval = new TicketApproval
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            Title = "Aprovar compra",
            Status = TicketApprovalStatus.Pending,
            RequestedByUserId = requesterId,
            ApproverUserId = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow
        };
        db.Tickets.Add(ticket);
        db.TicketApprovals.Add(approval);
        await db.SaveChangesAsync();

        var controller = BuildController(
            ticket, otherTechId, hasDeletePermission: false,
            canViewUserIds: [otherTechId, requesterId]);

        var result = await controller.CancelApproval(
            ticket.Id,
            approval.Id,
            db,
            new TicketApprovalRepository(db),
            new RecordingActivityLogService());

        Assert.That(result, Is.TypeOf<ForbidResult>());
    }

    [Test]
    public async Task CreateApproval_ShouldReturnConflict_WhenTicketIsClosed()
    {
        await using var db = CreateDb();
        var actorId = Guid.NewGuid();
        var approverId = Guid.NewGuid();
        db.Users.Add(new User { Id = approverId, Login = "aprovador", FullName = "Aprovador", IsActive = true });

        var ticket = NewTicket();
        ticket.ClosedAt = DateTime.UtcNow;
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();

        var controller = BuildController(
            ticket, actorId, hasDeletePermission: false,
            canViewUserIds: [actorId, approverId]);

        var result = await controller.CreateApproval(
            ticket.Id,
            new CreateTicketApprovalRequestDto("Título", ApproverUserId: approverId),
            db,
            new RecordingNotificationService(),
            new RecordingActivityLogService());

        Assert.That(result, Is.TypeOf<ConflictObjectResult>());
    }

    [Test]
    public async Task CreateApproval_ShouldReturnBadRequest_WhenReasonExceeds1000Chars()
    {
        await using var db = CreateDb();
        var actorId = Guid.NewGuid();
        var approverId = Guid.NewGuid();
        var ticket = NewTicket();
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();

        var controller = BuildController(
            ticket, actorId, hasDeletePermission: false,
            canViewUserIds: [actorId, approverId]);

        var result = await controller.CreateApproval(
            ticket.Id,
            new CreateTicketApprovalRequestDto("Título", ApproverUserId: approverId, Reason: new string('x', 1001)),
            db,
            new RecordingNotificationService(),
            new RecordingActivityLogService());

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateApproval_ShouldReturnBadRequest_WhenApproverLacksTicketAccess()
    {
        await using var db = CreateDb();
        var actorId = Guid.NewGuid();
        var approverId = Guid.NewGuid();
        db.Users.Add(new User { Id = approverId, Login = "sem_acesso", FullName = "Sem Acesso", IsActive = true });

        var ticket = NewTicket();
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();

        var controller = BuildController(
            ticket, actorId, hasDeletePermission: false,
            canViewUserIds: [actorId]); // approverId não tem acesso

        var result = await controller.CreateApproval(
            ticket.Id,
            new CreateTicketApprovalRequestDto("Título", ApproverUserId: approverId),
            db,
            new RecordingNotificationService(),
            new RecordingActivityLogService());

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
    }

    // ── SupportProductivityHandlers (Template validation) ────────────────────

    [Test]
    public async Task CreateTicketTemplate_ShouldRejectInactiveOrMissingDefaultApprover()
    {
        await using var db = CreateDb();
        var handler = new CreateTicketTemplateCommandHandler(db);

        var result = await handler.Handle(
            new CreateTicketTemplateCommand(
                null, null, "tpl_aprov", "Título", "Desc",
                null, null, "{}", "[]", true, "tester",
                RequiresApproval: true,
                DefaultApproverUserId: Guid.NewGuid()),
            CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Validation"));
        Assert.That(result.Errors[0].Message, Does.Contain("aprovador padrão"));
    }

    [Test]
    public async Task CreateTicketTemplate_ShouldRejectApprovalPromptExceeding500Chars()
    {
        await using var db = CreateDb();
        var handler = new CreateTicketTemplateCommandHandler(db);

        var result = await handler.Handle(
            new CreateTicketTemplateCommand(
                null, null, "tpl_prompt", "Título", "Desc",
                null, null, "{}", "[]", true, "tester",
                RequiresApproval: true,
                ApprovalPrompt: new string('a', 501)),
            CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Validation"));
        Assert.That(result.Errors[0].Message, Does.Contain("500 caracteres"));
    }

    // ── Helpers & Fakes ──────────────────────────────────────────────────────

    private static Ticket NewTicket() => new()
    {
        Id = Guid.NewGuid(),
        ClientId = ClientId,
        WorkflowStateId = StateOpenId,
        Title = "Chamado teste",
        Description = "Descrição",
        Priority = TicketPriority.Medium,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private static DiscoveryDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"ticket-approval-tests-{Guid.NewGuid():N}")
            .Options;
        return new ApprovalTestDbContext(options);
    }

    private static TicketsController BuildController(
        Ticket ticket,
        Guid currentUserId,
        bool hasDeletePermission,
        HashSet<Guid> canViewUserIds,
        SingleTicketRepo? ticketRepoOverride = null)
    {
        var controller = new TicketsController(
            NoopProxy<IMediator>.Create(),
            NoopProxy<ISlaService>.Create(),
            NoopProxy<ICustomFieldService>.Create(),
            NoopProxy<ITicketQueryService>.Create(),
            NoopProxy<IAttachmentService>.Create(),
            NoopProxy<IAttachmentRepository>.Create(),
            ticketRepoOverride ?? new SingleTicketRepo(ticket),
            new FakeScopeContext(hasDeletePermission),
            NoopProxy<ITicketAnswerSearchService>.Create(),
            new RecordingNotificationService(),
            new FakeTicketAccessPolicy(canViewUserIds),
            new FakeWorkflowRepo(StateOpenId, StateClosedId),
            NoopProxy<IFileLinkService>.Create(),
            NullLogger<TicketsController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["UserId"] = currentUserId;
        httpContext.Items["Username"] = "tester";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private sealed class ApprovalTestDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowed = new HashSet<Type>
            {
                typeof(Ticket), typeof(TicketApproval), typeof(TicketTemplate),
                typeof(User), typeof(ClientUser), typeof(WorkflowState)
            };
            foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
            {
                if (!allowed.Contains(entity.ClrType))
                    modelBuilder.Ignore(entity.ClrType);
            }

            modelBuilder.Entity<Ticket>(e =>
            {
                e.HasKey(x => x.Id);
            });
            modelBuilder.Entity<TicketApproval>(e =>
            {
                e.HasKey(x => x.Id);
                e.Ignore(x => x.Ticket);
            });
            modelBuilder.Entity<TicketTemplate>(e =>
            {
                e.HasKey(x => x.Id);
            });
            modelBuilder.Entity<User>(e =>
            {
                e.HasKey(x => x.Id);
            });
            modelBuilder.Entity<ClientUser>(e =>
            {
                e.HasKey(x => x.Id);
            });
            modelBuilder.Entity<WorkflowState>(e =>
            {
                e.HasKey(x => x.Id);
            });
        }
    }

    private class NoopProxy<T> : DispatchProxy where T : class
    {
        public static T Create() => DispatchProxy.Create<T, NoopProxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var returnType = targetMethod?.ReturnType;
            if (returnType is null || returnType == typeof(void)) return null;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = returnType.GetGenericArguments()[0];
                var defaultVal = inner.IsValueType ? Activator.CreateInstance(inner) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [defaultVal]);
            }
            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    private sealed class FakeScopeContext(bool hasDeletePermission) : IScopeContext
    {
        public Guid? ResolvedClientId { get; set; }
        public Guid? ResolvedSiteId { get; set; }

        public Task<UserScopeAccess> GetAccessAsync(ResourceType resource, ActionType action)
        {
            if (resource == ResourceType.Tickets && action == ActionType.Delete && !hasDeletePermission)
                return Task.FromResult(new UserScopeAccess { HasGlobalAccess = false });

            return Task.FromResult(new UserScopeAccess { HasGlobalAccess = true });
        }

        public Task<bool> HasGlobalAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(action != ActionType.Delete || hasDeletePermission);

        public void SetUserId(Guid userId) { }
    }

    private sealed class FakeTicketAccessPolicy(HashSet<Guid> canViewUserIds) : ITicketAccessPolicy
    {
        public bool ShadowMode => false;
        public Task<bool> HasGlobalTicketAccessAsync(Guid? userId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<TicketAccessDecision> CanViewAsync(Guid? userId, Ticket ticket, CancellationToken ct = default)
            => Task.FromResult(userId.HasValue && canViewUserIds.Contains(userId.Value)
                ? TicketAccessDecision.Permit("ok")
                : TicketAccessDecision.Deny("denied", "DENIED"));
        public Task<TicketAccessDecision> CanTreatAsync(Guid? userId, Ticket ticket, CancellationToken ct = default)
            => Task.FromResult(TicketAccessDecision.Permit("ok"));
        public Task<TicketAccessDecision> CanCloseAsync(Guid? userId, Ticket ticket, Guid targetStateId, CancellationToken ct = default)
            => Task.FromResult(TicketAccessDecision.Permit("ok"));
        public Task<TicketAccessDecision> CanExecuteOnMachineAsync(Guid? userId, Ticket ticket, CancellationToken ct = default)
            => Task.FromResult(TicketAccessDecision.Permit("ok"));
        public Task<IReadOnlyList<Guid>> GetMemberDepartmentIdsAsync(Guid? userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());
        public TicketAccessDecision ApplyShadow(TicketAccessDecision decision, Guid? userId, Guid ticketId, string action)
            => decision;
    }

    private sealed class InMemoryApprovalRepo(TicketTemplate? template = null, IEnumerable<TicketApproval>? approvals = null) : ITicketApprovalRepository
    {
        public List<TicketApproval> Approvals { get; } = approvals?.ToList() ?? [];

        public Task<IReadOnlyList<TicketApproval>> GetByTicketAsync(Guid ticketId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<TicketApproval>>(Approvals.Where(a => a.TicketId == ticketId).ToList());
        public Task<TicketApproval?> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(Approvals.FirstOrDefault(a => a.Id == id));
        public Task<TicketApproval> AddAsync(TicketApproval approval, CancellationToken ct = default)
        {
            Approvals.Add(approval);
            return Task.FromResult(approval);
        }
        public Task UpdateAsync(TicketApproval approval, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TryDecideAsync(Guid id, Guid ticketId, TicketApprovalStatus newStatus, Guid decidedByUserId, string? comment, DateTime decidedAt, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> TryDecideByClientUserAsync(Guid id, Guid ticketId, TicketApprovalStatus newStatus, Guid decidedByClientUserId, string? comment, DateTime decidedAt, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> TryCancelAsync(Guid id, Guid ticketId, Guid cancelledByUserId, DateTime cancelledAt, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<int> CountPendingBlockingCloseAsync(Guid ticketId, CancellationToken ct = default)
            => Task.FromResult(Approvals.Count(a => a.TicketId == ticketId && a.Status == TicketApprovalStatus.Pending && a.BlockCloseUntilApproved));
        public Task<bool> HasPendingSlaPauseAsync(Guid ticketId, CancellationToken ct = default)
            => Task.FromResult(Approvals.Any(a => a.TicketId == ticketId && a.Status == TicketApprovalStatus.Pending && a.PauseSla));
        public Task<TicketTemplate?> GetTemplateAsync(Guid templateId, CancellationToken ct = default)
            => Task.FromResult(template?.Id == templateId ? template : null);
    }

    private sealed class RecordingActivityLogService : IActivityLogService
    {
        public List<TicketActivityLog> Activities { get; } = [];

        public Task<TicketActivityLog> LogActivityAsync(Guid ticketId, TicketActivityType type, Guid? changedByUserId, string? oldValue, string? newValue, string? comment)
        {
            var entry = new TicketActivityLog
            {
                Id = Guid.NewGuid(),
                TicketId = ticketId,
                Type = type,
                ChangedByUserId = changedByUserId,
                OldValue = oldValue,
                NewValue = newValue,
                Comment = comment,
                CreatedAt = DateTime.UtcNow
            };
            Activities.Add(entry);
            return Task.FromResult(entry);
        }

        public Task<TicketActivityLog> LogStateChangeAsync(Guid ticketId, Guid? changedByUserId, Guid oldStateId, Guid newStateId)
            => LogActivityAsync(ticketId, TicketActivityType.StateChanged, changedByUserId, oldStateId.ToString(), newStateId.ToString(), null);
        public Task<TicketActivityLog> LogAssignmentAsync(Guid ticketId, Guid? changedByUserId, Guid? oldUserId, Guid? newUserId)
            => LogActivityAsync(ticketId, TicketActivityType.Assigned, changedByUserId, oldUserId?.ToString(), newUserId?.ToString(), null);
        public Task<TicketActivityLog> LogPriorityChangeAsync(Guid ticketId, Guid? changedByUserId, string oldPriority, string newPriority)
            => LogActivityAsync(ticketId, TicketActivityType.PriorityChanged, changedByUserId, oldPriority, newPriority, null);
        public Task<TicketActivityLog> LogDepartmentChangeAsync(Guid ticketId, Guid? changedByUserId, string oldDept, string newDept)
            => LogActivityAsync(ticketId, TicketActivityType.DepartmentChanged, changedByUserId, oldDept, newDept, null);
    }

    private sealed class RecordingNotificationService : INotificationService
    {
        public List<NotificationPublishRequest> Requests { get; } = [];

        public Task<AppNotification> PublishAsync(NotificationPublishRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AppNotification { Id = Guid.NewGuid(), EventType = request.EventType, CreatedAt = DateTime.UtcNow });
        }

        public Task<IReadOnlyList<AppNotification>> GetRecentAsync(Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null, string? topic = null, NotificationSeverity? severity = null, bool? isRead = null, int limit = 50)
            => Task.FromResult<IReadOnlyList<AppNotification>>(Array.Empty<AppNotification>());
        public Task<bool> MarkAsReadAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null)
            => Task.FromResult(true);
        public Task<bool> DeleteAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null)
            => Task.FromResult(true);
    }

    private sealed class FakeWorkflowRepo(Guid openId, Guid closedId) : IWorkflowRepository
    {
        private readonly WorkflowState _open = new() { Id = openId, Name = "Aberto", IsInitial = true };
        private readonly WorkflowState _closed = new() { Id = closedId, Name = "Fechado", IsFinal = true };

        public Task<WorkflowState?> GetStateByIdAsync(Guid id) => Task.FromResult<WorkflowState?>(id == openId ? _open : id == closedId ? _closed : null);
        public Task<IEnumerable<WorkflowState>> GetStatesAsync(Guid? clientId = null) => Task.FromResult<IEnumerable<WorkflowState>>([_open, _closed]);
        public Task<WorkflowState?> GetInitialStateAsync(Guid? clientId = null) => Task.FromResult<WorkflowState?>(_open);
        public Task<WorkflowState> CreateStateAsync(WorkflowState state) => throw new NotImplementedException();
        public Task UpdateStateAsync(WorkflowState state) => throw new NotImplementedException();
        public Task DeleteStateAsync(Guid id) => throw new NotImplementedException();
        public Task<bool> HasInitialStateAsync(Guid? clientId, Guid? excludeId = null) => Task.FromResult(true);
        public Task<int> CountTicketsInStateAsync(Guid stateId) => Task.FromResult(0);
        public Task<IEnumerable<WorkflowTransition>> GetTransitionsAsync(Guid? clientId = null) => Task.FromResult<IEnumerable<WorkflowTransition>>(Array.Empty<WorkflowTransition>());
        public Task<IEnumerable<WorkflowTransition>> GetTransitionsFromStateAsync(Guid fromStateId, Guid? clientId = null) => Task.FromResult<IEnumerable<WorkflowTransition>>(Array.Empty<WorkflowTransition>());
        public Task<bool> IsTransitionValidAsync(Guid fromStateId, Guid toStateId, Guid? clientId = null) => Task.FromResult(true);
        public Task<bool> TransitionExistsAsync(Guid fromStateId, Guid toStateId, Guid? clientId) => Task.FromResult(true);
        public Task<WorkflowTransition> CreateTransitionAsync(WorkflowTransition transition) => throw new NotImplementedException();
        public Task DeleteTransitionAsync(Guid id) => throw new NotImplementedException();
    }

    private sealed class SingleTicketRepo(Ticket? ticket) : ITicketRepository
    {
        private Ticket? _ticket = ticket;
        public int TryStartHoldCalls { get; private set; }
        public int TryResumeHoldCalls { get; private set; }

        public Task<Ticket?> GetByIdAsync(Guid id) => Task.FromResult(_ticket?.Id == id ? _ticket : null);
        public Task<IEnumerable<Ticket>> GetByClientIdAsync(Guid clientId, Guid? workflowStateId = null) => Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());
        public Task<IEnumerable<Ticket>> GetByAgentIdAsync(Guid agentId, Guid? workflowStateId = null) => Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());
        public Task<IEnumerable<Ticket>> GetAllAsync(TicketFilterQuery filter) => Task.FromResult<IEnumerable<Ticket>>(Array.Empty<Ticket>());
        public Task<IReadOnlyList<Ticket>> GetAllPageAsync(TicketFilterQuery filter) => Task.FromResult<IReadOnlyList<Ticket>>(Array.Empty<Ticket>());
        public Task<Ticket> CreateAsync(Ticket t) { _ticket = t; return Task.FromResult(t); }
        public Task UpdateAsync(Ticket t) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task RestoreAsync(Guid id) => Task.CompletedTask;
        public Task<Ticket?> GetByIdIncludingDeletedAsync(Guid id) => Task.FromResult(_ticket?.Id == id ? _ticket : null);
        public Task<IEnumerable<TicketComment>> GetCommentsAsync(Guid ticketId) => Task.FromResult<IEnumerable<TicketComment>>(Array.Empty<TicketComment>());
        public Task<IReadOnlyList<TicketComment>> GetCommentsPageAsync(Guid ticketId, string? cursor, int limit) => Task.FromResult<IReadOnlyList<TicketComment>>(Array.Empty<TicketComment>());
        public Task<TicketComment> AddCommentAsync(TicketComment comment) => Task.FromResult(comment);
        public Task<List<Ticket>> GetOpenTicketsWithSlaAsync(int limit = 2000) => Task.FromResult(new List<Ticket>());
        public Task<List<Ticket>> GetOpenWithoutProfileByDepartmentAsync(Guid departmentId, int limit = 500) => Task.FromResult(new List<Ticket>());
        public Task UpdateSlaHoldAsync(Guid id, DateTime? slaHoldStartedAt, int slaPausedSeconds) => Task.CompletedTask;
        public Task<bool> TryStartSlaHoldAsync(Guid id, DateTime holdStartedAt, CancellationToken ct = default)
        {
            TryStartHoldCalls++;
            if (_ticket is not null && _ticket.Id == id && _ticket.SlaHoldStartedAt is null && !_ticket.ClosedAt.HasValue)
            {
                _ticket.SlaHoldStartedAt = holdStartedAt;
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }
        public Task<bool> TryResumeSlaHoldAsync(Guid id, DateTime expectedHoldStartedAt, int elapsedSecondsDelta, CancellationToken ct = default)
        {
            TryResumeHoldCalls++;
            if (_ticket is not null && _ticket.Id == id && _ticket.SlaHoldStartedAt == expectedHoldStartedAt)
            {
                _ticket.SlaHoldStartedAt = null;
                _ticket.SlaPausedSeconds += Math.Max(0, elapsedSecondsDelta);
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }
        public Task UpdateWorkflowStateWithSlaHoldAsync(Guid id, Guid workflowStateId, DateTime? closedAt, DateTime? slaHoldStartedAt, int slaPausedSecondsDelta, bool updateSlaHold) => Task.CompletedTask;
        public Task UpdateFirstRespondedAtAsync(Guid id, DateTime firstRespondedAt) => Task.CompletedTask;
        public Task<TicketKpiResult> GetKpiAsync(Guid? clientId, Guid? departmentId, DateTime? since) => Task.FromResult(new TicketKpiResult(0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<TicketKpiByAssignee>(), Array.Empty<TicketKpiByDepartment>()));
        public Task<TicketKpiResult> GetKpiAsync(TicketFilterQuery filter) => Task.FromResult(new TicketKpiResult(0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<TicketKpiByAssignee>(), Array.Empty<TicketKpiByDepartment>()));
    }
}
