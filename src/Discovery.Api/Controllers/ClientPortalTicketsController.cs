using Discovery.Api.Filters;
using Discovery.Core.Cqrs.Configurations.Queries;
using Discovery.Core.Cqrs.Tickets.Commands;
using Discovery.Core.Cqrs.Tickets.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/portal")]
[AllowAnonymous]
[RequireClientUserAuth]
public sealed class ClientPortalTicketsController(
    DiscoveryDbContext db,
    IMediator mediator,
    IClientUserRepository clientUserRepo,
    ITicketRepository ticketRepo,
    ITicketCommandService ticketCommandService,
    ITicketQueryService ticketQueryService,
    ITicketSubmissionService ticketSubmissionService,
    IDepartmentCustomFieldService departmentCustomFieldService,
    IWorkflowRepository workflowRepo,
    ITicketApprovalRepository approvalRepo,
    IAttachmentService attachmentService,
    IAttachmentRepository attachmentRepo,
    IActivityLogService activityLog,
    INotificationService notificationService,
    IConfigurationResolver configurationResolver,
    IAgentMessaging? agentMessaging = null) : ControllerBase
{
    private Guid ClientUserId => (Guid)HttpContext.Items["ClientUserId"]!;
    private Guid ClientId => (Guid)HttpContext.Items["ClientUserClientId"]!;
    private string AuthMethod => HttpContext.Items["ClientUserAuthMethod"] as string ?? "oidc";

    [HttpGet("tickets")]
    public async Task<IActionResult> ListTickets(
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 25,
        [FromQuery] bool? isClosed = null,
        [FromQuery] string? text = null,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var safeLimit = Math.Clamp(limit, 1, 100);
        var query = BuildVisibleTicketsQuery(user);

        if (isClosed.HasValue)
            query = isClosed.Value ? query.Where(t => t.ClosedAt != null) : query.Where(t => t.ClosedAt == null);

        if (!string.IsNullOrWhiteSpace(text))
        {
            var term = text.Trim().ToLowerInvariant();
            query = query.Where(t =>
                t.Title.ToLower().Contains(term)
                || t.Description.ToLower().Contains(term)
                || (t.Category != null && t.Category.ToLower().Contains(term)));
        }

        if (CursorPaginationHelper.TryDecodeCreatedAtCursor(cursor, out var cursorCreatedAt, out var cursorId))
            query = CursorPaginationHelper.ApplyCreatedAtCursor(query, cursorCreatedAt, cursorId, t => t.CreatedAt, t => t.Id);

        var rows = await query
            .OrderByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id)
            .Take(safeLimit + 1)
            .ToListAsync(ct);

        var hasMore = rows.Count > safeLimit;
        var pageRows = hasMore ? rows.Take(safeLimit).ToList() : rows;
        var nextCursor = hasMore && pageRows.Count > 0
            ? CursorPaginationHelper.EncodeCreatedAtCursor(pageRows[^1].CreatedAt, pageRows[^1].Id)
            : null;

        var states = (await workflowRepo.GetStatesAsync(ClientId)).ToDictionary(s => s.Id);
        var items = pageRows.Select(t => ToPortalTicketDto(t, states.GetValueOrDefault(t.WorkflowStateId))).ToList();

        return Ok(new CursorPageDto<PortalTicketDto>(items, items.Count, cursor, nextCursor, hasMore, safeLimit));
    }

    [HttpGet("tickets/{id:guid}")]
    public async Task<IActionResult> GetTicket(Guid id, CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        var state = await db.WorkflowStates.AsNoTracking().FirstOrDefaultAsync(s => s.Id == ticket.WorkflowStateId, ct);
        return Ok(ToPortalTicketDto(ticket, state));
    }

    [HttpPost("tickets")]
    public async Task<IActionResult> CreateTicket(
        [FromBody] PortalCreateTicketRequestDto request,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        Guid? siteId = request.SiteId;
        if (siteId.HasValue && siteId.Value != Guid.Empty)
        {
            var validSite = await db.Sites.AsNoTracking()
                .AnyAsync(s => s.Id == siteId.Value && s.ClientId == ClientId && s.IsActive, ct);
            if (!validSite)
                return BadRequest(new { error = "Site inválido para este cliente." });
        }
        else
        {
            siteId = user.DefaultSiteId;
        }

        if (request.DepartmentId.HasValue && request.DepartmentId.Value != Guid.Empty)
        {
            var deptValid = await db.Departments.AsNoTracking()
                .AnyAsync(d => d.Id == request.DepartmentId.Value
                    && d.IsActive
                    && (d.ClientId == null || d.ClientId == ClientId), ct);
            if (!deptValid)
                return BadRequest(new { error = "Departamento inválido para este cliente." });
        }

        var submission = await ticketSubmissionService.PrepareAsync(
            new TicketSubmissionRequest(
                ClientId,
                request.DepartmentId,
                request.TemplateId,
                request.Title,
                request.Description,
                request.Category,
                request.Priority.ToString(),
                request.CustomFieldValues,
                request.TemplateAnswers),
            ct);

        if (!submission.IsValid)
        {
            return BadRequest(new
            {
                errors = submission.Errors.Select(e => new { e.FieldName, e.ErrorMessage })
            });
        }

        if (string.IsNullOrWhiteSpace(submission.Title) || submission.Title.Length > 200)
            return BadRequest(new { error = "Título é obrigatório (máximo 200 caracteres)." });
        if (submission.Description.Length > 8000)
            return BadRequest(new { error = "Descrição excede 8000 caracteres." });

        var priority = Enum.TryParse<TicketPriority>(submission.Priority, ignoreCase: true, out var parsedPrio)
            ? parsedPrio
            : request.Priority;

        try
        {
            var created = await ticketCommandService.CreateTicketAsync(
                title: submission.Title,
                description: submission.Description,
                priority: priority,
                clientId: ClientId,
                siteId: siteId,
                agentId: null,
                departmentId: submission.DepartmentId,
                workflowProfileId: null,
                assignedToUserId: null,
                category: submission.Category,
                ct: ct,
                submissionSnapshotMarkdown: submission.SnapshotMarkdown,
                templateId: submission.TemplateId,
                templateName: submission.TemplateName,
                requesterUserId: null,
                requesterClientUserId: ClientUserId,
                requesterAuthMethod: AuthMethod);

            if (submission.CustomFieldValues.Count > 0 && submission.DepartmentId.HasValue)
            {
                await departmentCustomFieldService.SaveTicketFieldValuesAsync(
                    created.Id, submission.DepartmentId.Value,
                    submission.CustomFieldValues, updatedBy: $"portal:{ClientUserId}", ct);
            }

            if (submission.Answers is { Count: > 0 })
            {
                await ticketSubmissionService.SaveTemplateAnswersAsync(
                    created.Id, submission.TemplateId, submission.Answers, ct);
            }

            var state = await db.WorkflowStates.AsNoTracking().FirstOrDefaultAsync(s => s.Id == created.WorkflowStateId, ct);
            var dto = ToPortalTicketDto(created, state);
            return CreatedAtAction(nameof(GetTicket), new { id = created.Id }, dto);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("tickets/options")]
    public async Task<IActionResult> GetTicketOptions(CancellationToken ct = default)
    {
        var sites = await db.Sites.AsNoTracking()
            .Where(s => s.ClientId == ClientId && s.IsActive)
            .OrderBy(s => s.Name)
            .Select(s => new PortalTicketSiteOptionDto(s.Id, s.Name))
            .ToListAsync(ct);

        var departments = await db.Departments.AsNoTracking()
            .Where(d => d.IsActive && (d.ClientId == ClientId || d.ClientId == null))
            .OrderBy(d => d.Name)
            .Select(d => new PortalTicketDepartmentOptionDto(d.Id, d.Name, d.Description))
            .ToListAsync(ct);

        return Ok(new PortalTicketOptionsResponseDto(sites, departments));
    }

    [HttpGet("ticket-templates")]
    public async Task<IActionResult> ListTemplates([FromQuery] Guid? departmentId = null, CancellationToken ct = default)
    {
        var query = db.TicketTemplates.AsNoTracking()
            .Where(t => t.DeletedAt == null && t.IsActive && (t.ClientId == ClientId || t.ClientId == null));

        if (departmentId.HasValue && departmentId.Value != Guid.Empty)
            query = query.Where(t => t.DepartmentId == null || t.DepartmentId == departmentId.Value);

        var templates = await query
            .OrderBy(t => t.Title)
            .ThenBy(t => t.Name)
            .Select(t => new PortalTicketTemplateDto(
                t.Id,
                t.Name,
                t.Title,
                t.Description,
                t.Priority,
                t.Category,
                t.DepartmentId,
                t.QuestionsJson,
                t.CustomFieldDefaultsJson))
            .ToListAsync(ct);

        return Ok(templates);
    }

    [HttpGet("tickets/departments/{departmentId:guid}/form-schema")]
    public async Task<IActionResult> GetDepartmentFormSchema(Guid departmentId, CancellationToken ct = default)
    {
        var dept = await db.Departments.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == departmentId && (d.ClientId == null || d.ClientId == ClientId), ct);
        if (dept is null)
            return NotFound(new { error = "Departamento não encontrado." });

        var schema = await departmentCustomFieldService.GetPublicSchemaForDepartmentAsync(departmentId, ct);
        return Ok(schema);
    }

    [HttpGet("tickets/workflow-states")]
    public async Task<IActionResult> GetWorkflowStates(CancellationToken ct = default)
    {
        var states = await workflowRepo.GetStatesAsync(ClientId);
        return Ok(states);
    }

    [HttpGet("tickets/{id:guid}/comments")]
    public async Task<IActionResult> ListComments(
        Guid id,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        // NUNCA expor comentários internos no Portal do Cliente
        var comments = await ticketQueryService.GetCommentsAsync(id, cursor, limit, includeInternal: false, ct);
        return Ok(comments);
    }

    [HttpPost("tickets/{id:guid}/comments")]
    public async Task<IActionResult> AddComment(
        Guid id,
        [FromBody] PortalAddCommentRequestDto request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Content))
            return BadRequest(new { error = "Conteúdo do comentário é obrigatório." });

        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        if (ticket.ClosedAt.HasValue)
            return BadRequest(new { error = "Chamado encerrado. Reabra o chamado para comentar." });

        var authorName = !string.IsNullOrWhiteSpace(user.FullName) ? user.FullName : user.Email;

        // IsInternal é SEMPRE false no portal do cliente
        var comment = await ticketCommandService.AddCommentAsync(
            ticketId: id,
            content: request.Content.Trim(),
            isInternal: false,
            userId: null,
            userName: authorName,
            ct: ct,
            authorClientUserId: ClientUserId);

        return Ok(new PortalAddCommentResponseDto(
            Id: comment.Id,
            CommentId: comment.Id,
            TicketId: comment.TicketId,
            Author: comment.Author,
            AuthorClientUserId: comment.AuthorClientUserId,
            AuthorAuthMethod: AuthMethod,
            Content: comment.Content,
            IsInternal: false,
            CreatedAt: comment.CreatedAt));
    }

    [HttpPost("tickets/{id:guid}/reopen")]
    public async Task<IActionResult> ReopenTicket(
        Guid id,
        [FromBody] PortalReopenTicketRequestDto? request = null,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        var result = await mediator.Send(new ReopenTicketCommand(id, request?.Reason, null), ct);
        if (result.IsFailure || result.Value is null)
            return BadRequest(new { error = result.Errors.FirstOrDefault()?.Message ?? "Não foi possível reabrir o chamado." });

        var refreshed = await ticketRepo.GetByIdAsync(id);
        var state = refreshed is null ? null : await db.WorkflowStates.AsNoTracking().FirstOrDefaultAsync(s => s.Id == refreshed.WorkflowStateId, ct);
        return Ok(refreshed is not null ? ToPortalTicketDto(refreshed, state) : result.Value);
    }

    [HttpPost("tickets/{id:guid}/rate")]
    public async Task<IActionResult> RateTicket(
        Guid id,
        [FromBody] PortalRateTicketRequestDto request,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        var ratedBy = !string.IsNullOrWhiteSpace(user.FullName) ? user.FullName : user.Email;
        var result = await mediator.Send(new RateTicketCommand(id, request.Rating, request.Feedback, null, ratedBy), ct);
        if (result.IsFailure || result.Value is null)
            return BadRequest(new { error = result.Errors.FirstOrDefault()?.Message ?? "Não foi possível registrar a avaliação." });

        var refreshed = await ticketRepo.GetByIdAsync(id);
        var state = refreshed is null ? null : await db.WorkflowStates.AsNoTracking().FirstOrDefaultAsync(s => s.Id == refreshed.WorkflowStateId, ct);
        return Ok(refreshed is not null ? ToPortalTicketDto(refreshed, state) : result.Value);
    }

    [HttpGet("tickets/{id:guid}/attachments")]
    public async Task<IActionResult> ListAttachments(
        Guid id,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        var result = await mediator.Send(new GetTicketAttachmentsQuery(id, cursor, limit), ct);
        return result.IsSuccess ? Ok(result.Value) : BadRequest(new { error = result.Errors.FirstOrDefault()?.Message });
    }

    [HttpPost("tickets/{id:guid}/attachments/presigned-upload")]
    public async Task<IActionResult> PrepareAttachmentUpload(
        Guid id,
        [FromBody] PortalPresignedUploadRequestDto req,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        var settingsResult = await mediator.Send(new GetTicketAttachmentSettingsQuery(), ct);
        if (settingsResult.IsFailure || settingsResult.Value is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos de chamados estão desabilitados." });

        if (string.IsNullOrWhiteSpace(req.FileName) || string.IsNullOrWhiteSpace(req.ContentType))
            return BadRequest(new { error = "Nome e tipo do arquivo são obrigatórios." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxLargeFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo inválido. Máximo permitido: {settings.MaxLargeFileSizeBytes} bytes." });

        var result = await attachmentService.PreparePresignedUploadAsync(
            "Ticket", id, ClientId, req.FileName, req.ContentType, req.SizeBytes,
            settings.PresignedUploadUrlTtlMinutes, ct);

        return Ok(result);
    }

    [HttpPost("tickets/{id:guid}/attachments/complete-upload")]
    public async Task<IActionResult> CompleteAttachmentUpload(
        Guid id,
        [FromBody] PortalCompleteUploadRequestDto req,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        var settingsResult = await mediator.Send(new GetTicketAttachmentSettingsQuery(), ct);
        if (settingsResult.IsFailure || settingsResult.Value is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos de chamados estão desabilitados." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxLargeFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo inválido. Máximo permitido: {settings.MaxLargeFileSizeBytes} bytes." });

        try
        {
            var attachment = await attachmentService.CompletePresignedUploadAsync(
                req.AttachmentId, "Ticket", id, ClientId,
                req.FileName, req.ContentType, req.SizeBytes, req.ObjectKey,
                $"client_user:{ClientUserId}", ct);

            if (attachment.SizeBytes > settings.MaxLargeFileSizeBytes)
            {
                await attachmentService.DeleteAttachmentAsync(attachment.Id, ct);
                return StatusCode(StatusCodes.Status413RequestEntityTooLarge,
                    new { error = $"Arquivo excede o tamanho máximo permitido ({settings.MaxLargeFileSizeBytes} bytes)." });
            }

            return Ok(attachment);
        }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpGet("tickets/{id:guid}/attachments/{attachmentId:guid}/download")]
    public async Task<IActionResult> DownloadAttachment(
        Guid id,
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, id, ct);
        if (ticket is null)
            return NotFound();

        var attachment = await attachmentRepo.GetByIdAsync(attachmentId, ct);
        if (attachment is null
            || attachment.IsDeleted
            || !string.Equals(attachment.EntityType, "Ticket", StringComparison.OrdinalIgnoreCase)
            || attachment.EntityId != id)
        {
            return NotFound();
        }

        try
        {
            var stream = await attachmentService.DownloadAttachmentAsync(attachmentId, ct);
            var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
                ? "application/octet-stream"
                : attachment.ContentType;
            return File(stream, contentType, attachment.FileName);
        }
        catch (FileNotFoundException) { return NotFound(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Não foi possível baixar o arquivo." });
        }
    }

    // ── Approvals (ClientUser) ───────────────────────────────────────────────

    [HttpGet("approvals")]
    public async Task<IActionResult> ListApprovals(CancellationToken ct = default)
    {
        var rows = await (
            from a in db.TicketApprovals.AsNoTracking()
            join t in db.Tickets.AsNoTracking() on a.TicketId equals t.Id
            join reqUser in db.Users.AsNoTracking() on a.RequestedByUserId equals reqUser.Id into reqJoin
            from reqUser in reqJoin.DefaultIfEmpty()
            where a.ApproverClientUserId == ClientUserId
               && t.ClientId == ClientId
               && t.DeletedAt == null
            orderby a.CreatedAt descending
            select new PortalApprovalItemDto(
                a.Id,
                a.TicketId,
                t.Title,
                a.Title,
                a.Reason,
                a.Status.ToString(),
                reqUser != null ? (!string.IsNullOrWhiteSpace(reqUser.FullName) ? reqUser.FullName : reqUser.Login) : null,
                a.ApproverClientUserId,
                a.DecisionComment,
                a.PauseSla,
                a.BlockCloseUntilApproved,
                a.CreatedAt,
                a.DecidedAt))
            .Take(100)
            .ToListAsync(ct);

        return Ok(rows);
    }

    [HttpPost("approvals/{approvalId:guid}/decide")]
    public async Task<IActionResult> DecideApproval(
        Guid approvalId,
        [FromBody] PortalDecideApprovalRequestDto request,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var approval = await db.TicketApprovals.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == approvalId, ct);
        if (approval is null)
            return NotFound();

        var ticket = await ticketRepo.GetByIdAsync(approval.TicketId);
        if (ticket is null || ticket.ClientId != ClientId)
            return NotFound();

        if (approval.ApproverClientUserId != ClientUserId)
            return Forbid();

        if (approval.Status != TicketApprovalStatus.Pending)
            return Conflict(new { error = "Esta aprovação já foi finalizada." });

        // Guarda 4: require_strong_sso_for_approvals
        var resolvedConfig = await configurationResolver.ResolveForScopeAsync(ClientId, ticket.SiteId);
        if (resolvedConfig.RequireStrongSsoForApprovals
            && string.Equals(AuthMethod, "ad_agent_asserted", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                code = "strong_sso_required",
                message = "Esta aprovação exige autenticação forte via provedor SSO (OIDC ou SAML 2.0)."
            });
        }

        var comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim();
        if (comment is { Length: > 1000 })
            return BadRequest(new { error = "O comentário da decisão deve ter no máximo 1000 caracteres." });

        var now = DateTime.UtcNow;
        var newStatus = request.Approved ? TicketApprovalStatus.Approved : TicketApprovalStatus.Rejected;
        var updated = await approvalRepo.TryDecideByClientUserAsync(
            approvalId, ticket.Id, newStatus, ClientUserId, comment, now, ct);

        if (!updated)
            return Conflict(new { error = "Esta aprovação já foi finalizada." });

        await TryResumeSlaAfterApprovalChangeAsync(ticket, now, ct);

        var approverDisplay = !string.IsNullOrWhiteSpace(user.FullName) ? user.FullName : user.Email;
        var actionLabel = request.Approved ? "aprovada" : "rejeitada";
        var commentSuffix = string.IsNullOrWhiteSpace(comment) ? "" : $" — {comment}";

        await activityLog.LogActivityAsync(
            ticket.Id,
            request.Approved ? TicketActivityType.ApprovalApproved : TicketActivityType.ApprovalRejected,
            null,
            "Pending",
            newStatus.ToString(),
            $"Aprovação '{approval.Title}' {actionLabel} por {approverDisplay} (Portal){commentSuffix}");

        if (ticket.AssignedToUserId.HasValue)
        {
            try
            {
                await notificationService.PublishAsync(new NotificationPublishRequest(
                    EventType: request.Approved ? "ticket.approval_approved" : "ticket.approval_rejected",
                    Topic: "tickets",
                    Title: request.Approved ? "Aprovação concedida" : "Aprovação rejeitada",
                    Message: $"{approverDisplay} {(request.Approved ? "aprovou" : "rejeitou")} '{approval.Title}' no chamado \"{ticket.Title}\"{commentSuffix}.",
                    Severity: request.Approved ? NotificationSeverity.Informational : NotificationSeverity.Warning,
                    Payload: new { ticketId = ticket.Id, ticketTitle = ticket.Title, approvalId = approval.Id, approved = request.Approved },
                    RecipientUserId: ticket.AssignedToUserId.Value), ct);
            }
            catch { /* best-effort */ }
        }

        if (agentMessaging is not null)
        {
            try
            {
                await agentMessaging.PublishDashboardEventAsync(
                    DashboardEventMessage.Create(
                        "TicketActivity",
                        new { ticketId = ticket.Id, action = request.Approved ? "approval_approved" : "approval_rejected" },
                        ticket.ClientId,
                        ticket.SiteId),
                    ct);
            }
            catch { /* best-effort */ }
        }

        return Ok(new PortalApprovalItemDto(
            Id: approval.Id,
            TicketId: approval.TicketId,
            TicketTitle: ticket.Title,
            Title: approval.Title,
            Reason: approval.Reason,
            Status: newStatus.ToString(),
            RequestedByName: null,
            ApproverClientUserId: approval.ApproverClientUserId,
            DecisionComment: comment,
            PauseSla: approval.PauseSla,
            BlockCloseUntilApproved: approval.BlockCloseUntilApproved,
            CreatedAt: approval.CreatedAt,
            DecidedAt: now));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private IQueryable<Ticket> BuildVisibleTicketsQuery(ClientUser user)
    {
        var query = db.Tickets.AsNoTracking()
            .Where(t => t.DeletedAt == null && t.ClientId == ClientId);

        if (string.Equals(user.PortalRole, "client_manager", StringComparison.OrdinalIgnoreCase))
            return query;

        if (string.Equals(user.PortalRole, "site_manager", StringComparison.OrdinalIgnoreCase) && user.DefaultSiteId.HasValue)
        {
            var siteId = user.DefaultSiteId.Value;
            return query.Where(t => t.RequesterClientUserId == user.Id || t.SiteId == siteId);
        }

        return query.Where(t => t.RequesterClientUserId == user.Id);
    }

    private Task<Ticket?> FindVisibleTicketAsync(ClientUser user, Guid ticketId, CancellationToken ct)
        => BuildVisibleTicketsQuery(user).FirstOrDefaultAsync(t => t.Id == ticketId, ct);

    private async Task TryResumeSlaAfterApprovalChangeAsync(Ticket ticket, DateTime now, CancellationToken ct)
    {
        if (!ticket.SlaHoldStartedAt.HasValue)
            return;

        if (await approvalRepo.HasPendingSlaPauseAsync(ticket.Id, ct))
            return;

        var statePausesSla = await db.WorkflowStates.AsNoTracking()
            .Where(s => s.Id == ticket.WorkflowStateId)
            .Select(s => s.PausesSla)
            .FirstOrDefaultAsync(ct);
        if (statePausesSla)
            return;

        var elapsed = SlaHold.ElapsedSeconds(ticket.SlaHoldStartedAt, now);
        await ticketRepo.TryResumeSlaHoldAsync(ticket.Id, ticket.SlaHoldStartedAt.Value, elapsed, ct);
    }

    private static PortalTicketDto ToPortalTicketDto(Ticket t, WorkflowState? state)
        => new(
            Id: t.Id,
            ClientId: t.ClientId,
            SiteId: t.SiteId,
            AgentId: t.AgentId,
            DepartmentId: t.DepartmentId,
            WorkflowStateId: t.WorkflowStateId,
            WorkflowStateName: state?.Name,
            WorkflowStateColor: state?.Color,
            Title: t.Title,
            Description: t.Description,
            Priority: t.Priority,
            Category: t.Category,
            CreatedAt: t.CreatedAt,
            UpdatedAt: t.UpdatedAt,
            ClosedAt: t.ClosedAt,
            Rating: t.Rating,
            RatingFeedback: t.RatingFeedback,
            RatedAt: t.RatedAt,
            TemplateId: t.TemplateId,
            TemplateName: t.TemplateName,
            SubmissionSnapshotMarkdown: t.SubmissionSnapshotMarkdown,
            RequesterClientUserId: t.RequesterClientUserId,
            RequesterAuthMethod: t.RequesterAuthMethod);
}
