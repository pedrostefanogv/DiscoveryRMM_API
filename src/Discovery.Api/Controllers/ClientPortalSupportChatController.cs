using Discovery.Api.Filters;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Configurations.Queries;
using Discovery.Core.Cqrs.Tickets.Chat.Commands;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Cqrs.Tickets.Chat.Queries;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Portal;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Cqrs.Tickets.Chat;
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
public sealed class ClientPortalSupportChatController(
    DiscoveryDbContext db,
    IMediator mediator,
    IClientUserRepository clientUserRepo,
    ITicketChatRepository chatRepository,
    INatsCredentialsService natsCredentialsService,
    IAttachmentService attachmentService,
    IAttachmentRepository attachmentRepository) : ControllerBase
{
    private const string ChatEntityType = "TicketChat";

    private Guid ClientUserId => (Guid)HttpContext.Items["ClientUserId"]!;
    private Guid ClientId => (Guid)HttpContext.Items["ClientUserClientId"]!;

    [HttpGet("support-chat/sessions")]
    public async Task<IActionResult> ListSessions(CancellationToken ct = default)
    {
        var sessions = await chatRepository.GetByClientUserAsync(ClientId, ClientUserId, ct);
        var dtos = sessions.Select(s => TicketChatMapper.MapSession(s)).ToList();
        return Ok(dtos);
    }

    [HttpPost("support-chat/tickets/{ticketId:guid}/session")]
    public async Task<IActionResult> GetOrCreateTicketSession(Guid ticketId, CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var ticket = await FindVisibleTicketAsync(user, ticketId, ct);
        if (ticket is null)
            return NotFound(new { error = "Chamado não encontrado." });

        var current = await chatRepository.GetCurrentForTicketAsync(ticketId, ct);
        if (current is not null)
        {
            if (current.ClientUserId.HasValue && current.ClientUserId.Value != ClientUserId)
                return NotFound(new { error = "Chamado não encontrado." });

            if (!current.ClientUserId.HasValue)
            {
                current.ClientUserId = ClientUserId;
                await chatRepository.UpdateSessionAsync(current, ct);
            }

            return Ok(TicketChatMapper.MapSession(current));
        }

        var now = DateTime.UtcNow;
        var session = new TicketChatSession
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            AgentId = ticket.AgentId,
            ClientId = ClientId,
            SiteId = ticket.SiteId,
            ClientUserId = ClientUserId,
            InitiatedByKind = "client_user",
            Status = TicketChatSessionStatus.Active,
            StartedAt = now,
            AcceptedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };

        await chatRepository.AddSessionAsync(session, ct);
        return Ok(TicketChatMapper.MapSession(session));
    }

    [HttpGet("support-chat/sessions/{sessionId:guid}/messages")]
    public async Task<IActionResult> ListMessages(
        Guid sessionId,
        [FromQuery] long afterSequence = 0,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (!IsOwnedSession(session))
            return NotFound();

        var result = await mediator.Send(new GetTicketChatMessagesQuery(sessionId, afterSequence, limit), ct);
        return MapResult(result, Ok);
    }

    [HttpPost("support-chat/sessions/{sessionId:guid}/messages")]
    public async Task<IActionResult> SendMessage(
        Guid sessionId,
        [FromBody] PortalSendChatMessageRequestDto request,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(ClientUserId, ClientId, ct);
        if (user is null || !user.IsActive)
            return Unauthorized();

        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (!IsOwnedSession(session))
            return NotFound();

        var authorName = !string.IsNullOrWhiteSpace(user.FullName) ? user.FullName : user.Email;
        var result = await mediator.Send(new SendTicketChatMessageCommand(
            SessionId: sessionId,
            AuthorUserId: null,
            AuthorName: authorName,
            AuthorKind: "enduser",
            Body: request.Body ?? string.Empty,
            AttachmentIds: request.AttachmentIds,
            ClientMessageId: request.ClientMessageId,
            AuthorClientUserId: ClientUserId), ct);

        return MapResult(result, Ok);
    }

    [HttpPost("support-chat/sessions/{sessionId:guid}/attachments/presigned-upload")]
    public async Task<IActionResult> PrepareAttachmentUpload(
        Guid sessionId,
        [FromBody] PortalPresignedUploadRequestDto req,
        CancellationToken ct = default)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (!IsOwnedSession(session))
            return NotFound();

        if (session!.Status != TicketChatSessionStatus.Active)
            return Conflict(new { code = "session_not_active", error = "A conversa não está ativa." });

        var settingsResult = await mediator.Send(new GetTicketAttachmentSettingsQuery(), ct);
        if (settingsResult.IsFailure || settingsResult.Value is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos estão desabilitados." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo inválido. Máximo permitido: {settings.MaxFileSizeBytes} bytes." });

        var entityId = session.TicketId ?? session.Id;
        var entityType = session.TicketId.HasValue ? ChatEntityType : "SupportChat";
        var result = await attachmentService.PreparePresignedUploadAsync(
            entityType, entityId, ClientId, req.FileName, req.ContentType, req.SizeBytes,
            settings.PresignedUploadUrlTtlMinutes, ct);

        return Ok(result);
    }

    [HttpPost("support-chat/sessions/{sessionId:guid}/attachments/complete-upload")]
    public async Task<IActionResult> CompleteAttachmentUpload(
        Guid sessionId,
        [FromBody] PortalCompleteUploadRequestDto req,
        CancellationToken ct = default)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (!IsOwnedSession(session))
            return NotFound();

        if (session!.Status != TicketChatSessionStatus.Active)
            return Conflict(new { code = "session_not_active", error = "A conversa não está ativa." });

        var settingsResult = await mediator.Send(new GetTicketAttachmentSettingsQuery(), ct);
        if (settingsResult.IsFailure || settingsResult.Value is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos estão desabilitados." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo inválido. Máximo permitido: {settings.MaxFileSizeBytes} bytes." });

        var entityId = session.TicketId ?? session.Id;
        var entityType = session.TicketId.HasValue ? ChatEntityType : "SupportChat";

        var attachment = await attachmentService.CompletePresignedUploadAsync(
            req.AttachmentId, entityType, entityId, ClientId,
            req.FileName, req.ContentType, req.SizeBytes, req.ObjectKey,
            $"client_user:{ClientUserId}", ct);

        if (attachment.SizeBytes > settings.MaxFileSizeBytes)
        {
            await attachmentService.DeleteAttachmentAsync(attachment.Id, ct);
            return StatusCode(StatusCodes.Status413RequestEntityTooLarge,
                new { error = $"Arquivo excede o tamanho máximo permitido ({settings.MaxFileSizeBytes} bytes)." });
        }

        return Ok(attachment);
    }

    [HttpGet("support-chat/sessions/{sessionId:guid}/attachments/{attachmentId:guid}")]
    public async Task<IActionResult> DownloadAttachment(
        Guid sessionId,
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (!IsOwnedSession(session))
            return NotFound();

        var attachment = await attachmentRepository.GetByIdAsync(attachmentId, ct);
        var entityId = session!.TicketId ?? session.Id;
        var entityType = session.TicketId.HasValue ? ChatEntityType : "SupportChat";

        if (attachment is null
            || attachment.IsDeleted
            || !string.Equals(attachment.EntityType, entityType, StringComparison.OrdinalIgnoreCase)
            || attachment.EntityId != entityId)
        {
            return NotFound();
        }

        var stream = await attachmentService.DownloadAttachmentAsync(attachmentId, ct);
        var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
            ? "application/octet-stream"
            : attachment.ContentType;
        return File(stream, contentType, attachment.FileName);
    }

    [HttpPost("nats-credentials")]
    public async Task<IActionResult> IssueNatsCredentials(CancellationToken ct = default)
    {
        var creds = await natsCredentialsService.IssueForClientUserAsync(ClientId, ClientUserId, ct);
        return Ok(creds);
    }

    private bool IsOwnedSession(TicketChatSession? session)
        => session is not null
            && session.ClientId == ClientId
            && session.ClientUserId == ClientUserId;

    private Task<Ticket?> FindVisibleTicketAsync(ClientUser user, Guid ticketId, CancellationToken ct)
    {
        var query = db.Tickets.AsNoTracking()
            .Where(t => t.Id == ticketId && t.DeletedAt == null && t.ClientId == ClientId);

        if (string.Equals(user.PortalRole, "client_manager", StringComparison.OrdinalIgnoreCase))
            return query.FirstOrDefaultAsync(ct);

        if (string.Equals(user.PortalRole, "site_manager", StringComparison.OrdinalIgnoreCase) && user.DefaultSiteId.HasValue)
        {
            var siteId = user.DefaultSiteId.Value;
            return query.FirstOrDefaultAsync(t => t.RequesterClientUserId == user.Id || t.SiteId == siteId, ct);
        }

        return query.FirstOrDefaultAsync(t => t.RequesterClientUserId == user.Id, ct);
    }

    private IActionResult MapResult<T>(Result<T> result, Func<T, IActionResult> onSuccess)
        where T : notnull
        => result.Match(onSuccess, errors =>
        {
            var error = errors[0];
            return error.Code switch
            {
                "NotFound" => NotFound(new { error = error.Message }),
                "Forbidden" => StatusCode(403, new { error = error.Message }),
                "Conflict" => Conflict(new { code = error.Message, error = "Operação inválida para o estado atual da conversa." }),
                "Validation" => BadRequest(new { error = error.Message, field = error.Field }),
                _ => BadRequest(new { error = error.Message })
            };
        });
}
