using Discovery.Api.Controllers;
using Discovery.Core.Cqrs.AgentAuth.Tickets;
using Discovery.Core.Cqrs.Tickets.Dtos;
using Discovery.Core.Cqrs.Tickets.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.AgentAuth.Handlers;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Repositories.Portal;
using Discovery.Infrastructure.Services;
using Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Discovery.Tests.Portal.PortalTestHelpers;

namespace Discovery.Tests.Portal;

[TestFixture]
public class ClientPortalTicketsAndApprovalsTests
{
    [Test]
    public async Task Comments_InternalNotesNeverReturnedInPortal_AndPortalCommentsForcedPublic()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme", IsActive = true };
        var state = new WorkflowState { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Open", IsInitial = true };
        var user = CreateClientUser(client.Id, "alice@acme.test", "Alice");

        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            WorkflowStateId = state.Id,
            RequesterClientUserId = user.Id,
            RequesterAuthMethod = "oidc",
            Title = "Printer issue",
            Description = "Won't print",
            Priority = TicketPriority.Medium,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var publicComment = new TicketComment
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            Author = "Tech",
            Content = "We are checking",
            IsInternal = false,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        var internalNote = new TicketComment
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            Author = "Tech",
            Content = "SECRET INTERNAL NOTE: VIP customer",
            IsInternal = true,
            CreatedAt = DateTime.UtcNow.AddMinutes(-3)
        };

        db.Clients.Add(client);
        db.WorkflowStates.Add(state);
        db.ClientUsers.Add(user);
        db.Tickets.Add(ticket);
        db.TicketComments.AddRange(publicComment, internalNote);
        await db.SaveChangesAsync();

        var controller = BuildPortalTicketsController(db, user.Id, client.Id, "oidc", useInMemoryRepoForComments: true);

        // 1. ListComments must never include IsInternal = true
        var listRes = await controller.ListComments(ticket.Id) as OkObjectResult;
        Assert.That(listRes, Is.Not.Null);
        var page = listRes!.Value as CursorPageDto<TicketCommentDto>;
        Assert.Multiple(() =>
        {
            Assert.That(page, Is.Not.Null);
            Assert.That(page!.Items.Select(c => c.Id), Is.EquivalentTo(new[] { publicComment.Id }));
            Assert.That(page.Items.Any(c => c.IsInternal || c.Content.Contains("SECRET INTERNAL")), Is.False);
        });

        // 2. AddComment from portal forces IsInternal = false and records AuthorClientUserId
        var addRes = await controller.AddComment(ticket.Id, new PortalAddCommentRequestDto("Reply from portal")) as OkObjectResult;
        Assert.That(addRes, Is.Not.Null);
        var addedDto = addRes!.Value as PortalAddCommentResponseDto;
        var persisted = await db.TicketComments.AsNoTracking().SingleAsync(c => c.Id == addedDto!.CommentId);

        Assert.Multiple(() =>
        {
            Assert.That(addedDto!.IsInternal, Is.False);
            Assert.That(addedDto.AuthorClientUserId, Is.EqualTo(user.Id));
            Assert.That(persisted.IsInternal, Is.False);
            Assert.That(persisted.AuthorClientUserId, Is.EqualTo(user.Id));
        });
    }

    [Test]
    public async Task Approvals_OnlyAssignedApproverClientUserCanDecide_AnotherClientUserGets403()
    {
        await using var db = CreateDb();
        var client = new Client { Id = Guid.NewGuid(), Name = "Acme", IsActive = true };
        var state = new WorkflowState { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Open", IsInitial = true };
        var approver = CreateClientUser(client.Id, "approver@acme.test", "Approver");
        var otherUser = CreateClientUser(client.Id, "other@acme.test", "Other");
        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            WorkflowStateId = state.Id,
            RequesterClientUserId = otherUser.Id,
            Title = "Access request",
            Description = "VPN",
            Priority = TicketPriority.Medium,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var approval = new TicketApproval
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            Title = "VPN Approval",
            Status = TicketApprovalStatus.Pending,
            ApproverClientUserId = approver.Id,
            CreatedAt = DateTime.UtcNow
        };

        db.Clients.Add(client);
        db.WorkflowStates.Add(state);
        db.ClientUsers.AddRange(approver, otherUser);
        db.Tickets.Add(ticket);
        db.TicketApprovals.Add(approval);
        await db.SaveChangesAsync();

        // 1. Other ClientUser cannot see or decide approver's approval
        var otherCtrl = BuildPortalTicketsController(db, otherUser.Id, client.Id, "oidc");
        var otherList = (await otherCtrl.ListApprovals() as OkObjectResult)!.Value as IReadOnlyList<PortalApprovalItemDto>;
        var otherDecide = await otherCtrl.DecideApproval(approval.Id, new PortalDecideApprovalRequestDto(true, "hijack"));

        Assert.Multiple(() =>
        {
            Assert.That(otherList, Is.Empty);
            Assert.That(otherDecide, Is.TypeOf<ForbidResult>());
        });

        // 2. Assigned ApproverClientUser (with strong SSO oidc) approves cleanly
        var approverCtrl = BuildPortalTicketsController(db, approver.Id, client.Id, "oidc");
        var approverList = (await approverCtrl.ListApprovals() as OkObjectResult)!.Value as IReadOnlyList<PortalApprovalItemDto>;
        var approverDecide = await approverCtrl.DecideApproval(approval.Id, new PortalDecideApprovalRequestDto(true, "Approved by manager")) as OkObjectResult;
        var persisted = await db.TicketApprovals.AsNoTracking().SingleAsync(a => a.Id == approval.Id);

        Assert.Multiple(() =>
        {
            Assert.That(approverList, Has.Count.EqualTo(1));
            Assert.That(approverDecide, Is.Not.Null);
            Assert.That(persisted.Status, Is.EqualTo(TicketApprovalStatus.Approved));
            Assert.That(persisted.DecidedByClientUserId, Is.EqualTo(approver.Id));
            Assert.That(persisted.DecisionComment, Is.EqualTo("Approved by manager"));
        });
    }

    [Test]
    public async Task TicketCreatedOnAgent_IsVisibleInPortalForSameClientUser_AndCrossClientOrOtherUserBlocked()
    {
        await using var db = CreateDb();
        var clientA = new Client { Id = Guid.NewGuid(), Name = "Client A", IsActive = true };
        var siteA = new Site { Id = Guid.NewGuid(), ClientId = clientA.Id, Name = "Site A", IsActive = true };
        var agentA = new Agent { Id = Guid.NewGuid(), SiteId = siteA.Id, Hostname = "PC-A" };
        var stateA = new WorkflowState { Id = Guid.NewGuid(), ClientId = clientA.Id, Name = "Open", IsInitial = true };
        var userA1 = CreateClientUser(clientA.Id, "u1@clienta.test", "User A1");
        var userA2 = CreateClientUser(clientA.Id, "u2@clienta.test", "User A2");

        var clientB = new Client { Id = Guid.NewGuid(), Name = "Client B", IsActive = true };
        var userB = CreateClientUser(clientB.Id, "ub@clientb.test", "User B");

        db.Clients.AddRange(clientA, clientB);
        db.Sites.Add(siteA);
        db.Agents.Add(agentA);
        db.WorkflowStates.Add(stateA);
        db.ClientUsers.AddRange(userA1, userA2, userB);
        await db.SaveChangesAsync();

        var cmdService = BuildTicketCommandService(db);
        var createHandler = new CreateMyTicketHandler(
            new AgentRepository(db),
            new SiteRepository(db),
            cmdService,
            new PassThroughSubmissionService(),
            NoopProxy<IDepartmentCustomFieldService>.Create());

        // Create ticket via Agent channel as userA1 (authMethod = "saml2")
        var createdRes = await createHandler.Handle(
            new CreateMyTicketCommand(
                AgentId: agentA.Id,
                Title: "Laptop keyboard stuck",
                Description: "Key E sticks",
                DepartmentId: null,
                WorkflowProfileId: null,
                Category: "Hardware",
                Priority: "High",
                ClientUserId: userA1.Id,
                AuthMethod: "saml2"),
            CancellationToken.None);

        Assert.That(createdRes.IsSuccess, Is.True);
        var createdTicket = (Ticket)createdRes.Value!;

        // 1. Same ClientUser (userA1) sees it in Portal ListTickets and GetTicket
        var portalA1 = BuildPortalTicketsController(db, userA1.Id, clientA.Id, "saml2");
        var listA1 = ((await portalA1.ListTickets() as OkObjectResult)!.Value as CursorPageDto<PortalTicketDto>)!;
        var getA1 = await portalA1.GetTicket(createdTicket.Id) as OkObjectResult;

        Assert.Multiple(() =>
        {
            Assert.That(listA1.Items.Select(t => t.Id), Is.EquivalentTo(new[] { createdTicket.Id }));
            Assert.That(getA1, Is.Not.Null);
            var dto = (PortalTicketDto)getA1!.Value!;
            Assert.That(dto.RequesterClientUserId, Is.EqualTo(userA1.Id));
            Assert.That(dto.RequesterAuthMethod, Is.EqualTo("saml2"));
        });

        // 2. Another member (userA2) in same client is blocked (404)
        var portalA2 = BuildPortalTicketsController(db, userA2.Id, clientA.Id, "oidc");
        Assert.That(await portalA2.GetTicket(createdTicket.Id), Is.TypeOf<NotFoundResult>());

        // 3. ClientUser from Client B is blocked (404) on GetTicket, ListComments, AddComment
        var portalB = BuildPortalTicketsController(db, userB.Id, clientB.Id, "oidc");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await portalB.GetTicket(createdTicket.Id), Is.TypeOf<NotFoundResult>());
            Assert.That(await portalB.ListComments(createdTicket.Id), Is.TypeOf<NotFoundResult>());
            Assert.That(await portalB.AddComment(createdTicket.Id, new PortalAddCommentRequestDto("cross tenant")), Is.TypeOf<NotFoundResult>());
        });
    }

    private static ClientUser CreateClientUser(Guid clientId, string email, string fullName) => new()
    {
        Id = Guid.NewGuid(),
        ClientId = clientId,
        Email = email,
        NormalizedEmail = email.ToLowerInvariant(),
        FullName = fullName,
        PortalRole = "member",
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private static TicketCommandService BuildTicketCommandService(DiscoveryDbContext db) => new(
        new TicketRepository(db, NoopProxy<IAgentMessaging>.Create()),
        NoopProxy<IActivityLogService>.Create(),
        NoopProxy<INotificationService>.Create(),
        new WorkflowRepository(db),
        NoopProxy<IWorkflowProfileRepository>.Create(),
        NoopProxy<ISlaService>.Create(),
        NoopProxy<ITicketAutoAssignmentService>.Create(),
        NoopProxy<IMediator>.Create(),
        new UserRepository(db),
        NoopProxy<ITicketAssignmentOverrideTracker>.Create(),
        NoopProxy<IDepartmentService>.Create(),
        NoopProxy<IDepartmentTeamResolver>.Create(),
        agentRepository: new AgentRepository(db),
        siteRepository: new SiteRepository(db),
        approvalRepository: new TicketApprovalRepository(db),
        logger: NullLogger<TicketCommandService>.Instance);

    private static ClientPortalTicketsController BuildPortalTicketsController(
        DiscoveryDbContext db,
        Guid clientUserId,
        Guid clientId,
        string authMethod,
        bool useInMemoryRepoForComments = false)
    {
        ITicketRepository ticketRepo = useInMemoryRepoForComments
            ? new InMemoryCommentTicketRepository(db)
            : new TicketRepository(db, NoopProxy<IAgentMessaging>.Create());

        var cmdService = new TicketCommandService(
            ticketRepo,
            NoopProxy<IActivityLogService>.Create(),
            NoopProxy<INotificationService>.Create(),
            new WorkflowRepository(db),
            NoopProxy<IWorkflowProfileRepository>.Create(),
            NoopProxy<ISlaService>.Create(),
            NoopProxy<ITicketAutoAssignmentService>.Create(),
            NoopProxy<IMediator>.Create(),
            new UserRepository(db),
            NoopProxy<ITicketAssignmentOverrideTracker>.Create(),
            NoopProxy<IDepartmentService>.Create(),
            NoopProxy<IDepartmentTeamResolver>.Create(),
            agentRepository: new AgentRepository(db),
            siteRepository: new SiteRepository(db),
            approvalRepository: new TicketApprovalRepository(db),
            logger: NullLogger<TicketCommandService>.Instance);

        var ctrl = new ClientPortalTicketsController(
            db,
            NoopProxy<IMediator>.Create(),
            new ClientUserRepository(db),
            ticketRepo,
            cmdService,
            new TicketQueryService(db),
            new PassThroughSubmissionService(),
            NoopProxy<IDepartmentCustomFieldService>.Create(),
            new WorkflowRepository(db),
            new TicketApprovalRepository(db),
            NoopProxy<IAttachmentService>.Create(),
            NoopProxy<IAttachmentRepository>.Create(),
            NoopProxy<IActivityLogService>.Create(),
            NoopProxy<INotificationService>.Create(),
            CreateConfigurationResolver(db));

        var httpCtx = new DefaultHttpContext();
        httpCtx.Items["ClientUserId"] = clientUserId;
        httpCtx.Items["ClientUserClientId"] = clientId;
        httpCtx.Items["ClientUserAuthMethod"] = authMethod;
        ctrl.ControllerContext = new ControllerContext { HttpContext = httpCtx };
        return ctrl;
    }

    private sealed class InMemoryCommentTicketRepository(DiscoveryDbContext db) : ITicketRepository
    {
        public Task<Ticket?> GetByIdAsync(Guid id) => db.Tickets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && t.DeletedAt == null);
        public Task<IEnumerable<Ticket>> GetByClientIdAsync(Guid clientId, Guid? workflowStateId = null) => throw new NotSupportedException();
        public Task<IEnumerable<Ticket>> GetByAgentIdAsync(Guid agentId, Guid? workflowStateId = null) => throw new NotSupportedException();
        public Task<IEnumerable<Ticket>> GetAllAsync(TicketFilterQuery filter) => throw new NotSupportedException();
        public Task<IReadOnlyList<Ticket>> GetAllPageAsync(TicketFilterQuery filter) => throw new NotSupportedException();
        public Task<Ticket> CreateAsync(Ticket t) => throw new NotSupportedException();
        public Task UpdateAsync(Ticket t) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task RestoreAsync(Guid id) => Task.CompletedTask;
        public Task<Ticket?> GetByIdIncludingDeletedAsync(Guid id) => throw new NotSupportedException();
        public Task<IEnumerable<TicketComment>> GetCommentsAsync(Guid ticketId) => throw new NotSupportedException();
        public Task<IReadOnlyList<TicketComment>> GetCommentsPageAsync(Guid ticketId, string? cursor, int limit) => throw new NotSupportedException();
        public async Task<TicketComment> AddCommentAsync(TicketComment comment)
        {
            if (comment.Id == Guid.Empty) comment.Id = IdGenerator.NewId();
            if (comment.CreatedAt == default) comment.CreatedAt = DateTime.UtcNow;
            db.TicketComments.Add(comment);
            await db.SaveChangesAsync();
            return comment;
        }
        public Task<List<Ticket>> GetOpenTicketsWithSlaAsync(int limit = 2000) => Task.FromResult(new List<Ticket>());
        public Task<List<Ticket>> GetOpenWithoutProfileByDepartmentAsync(Guid departmentId, int limit = 500) => Task.FromResult(new List<Ticket>());
        public Task UpdateSlaHoldAsync(Guid id, DateTime? slaHoldStartedAt, int slaPausedSeconds) => Task.CompletedTask;
        public Task<bool> TryStartSlaHoldAsync(Guid id, DateTime holdStartedAt, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> TryResumeSlaHoldAsync(Guid id, DateTime expectedHoldStartedAt, int elapsedSecondsDelta, CancellationToken ct = default) => Task.FromResult(false);
        public Task UpdateWorkflowStateWithSlaHoldAsync(Guid id, Guid workflowStateId, DateTime? closedAt, DateTime? slaHoldStartedAt, int slaPausedSecondsDelta, bool updateSlaHold) => Task.CompletedTask;
        public Task UpdateFirstRespondedAtAsync(Guid id, DateTime firstRespondedAt) => Task.CompletedTask;
        public Task<TicketKpiResult> GetKpiAsync(Guid? clientId, Guid? departmentId, DateTime? since) => throw new NotSupportedException();
        public Task<TicketKpiResult> GetKpiAsync(TicketFilterQuery filter) => throw new NotSupportedException();
    }

    private sealed class PassThroughSubmissionService : ITicketSubmissionService
    {
        public Task<TicketSubmissionResult> PrepareAsync(TicketSubmissionRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new TicketSubmissionResult(
                request.DepartmentId,
                request.Title ?? string.Empty,
                request.Description ?? string.Empty,
                request.Category,
                request.Priority,
                new Dictionary<Guid, string>(),
                Array.Empty<DepartmentFieldValidationError>(),
                null,
                request.TemplateId));

        public Task SaveTemplateAnswersAsync(Guid ticketId, Guid? templateId, IReadOnlyList<TicketAnswerDraft> answers, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
