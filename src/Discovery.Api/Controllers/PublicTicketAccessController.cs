using System.Security.Cryptography;
using System.Text;
using Asp.Versioning;
using Discovery.Core.Cqrs.Tickets.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/public/tickets")]
[AllowAnonymous]
public sealed class PublicTicketAccessController(
    DiscoveryDbContext db,
    ITicketAccessLinkService linkService,
    ITicketCommandService ticketCommandService,
    IAttachmentService attachmentService,
    ISecretProtector secretProtector,
    IMediator mediator) : ControllerBase
{
    private const string UnlockCookiePrefix = "rmm_tkt_unlock_";

    public sealed record OtpRequestBody(string Email);
    public sealed record OtpVerifyRequest(string Code);
    public sealed record PublicCommentRequest(string Content);
    public sealed record PublicRateRequest(int Rating, string? Feedback);

    [HttpGet("{token}")]
    public async Task<IActionResult> GetMetadata(string token, CancellationToken ct)
    {
        var link = await linkService.ValidateTokenAsync(token, ct);
        if (link is null)
            return NotFound(new { error = "Link inválido, revogado ou expirado." });

        var ticket = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == link.TicketId && t.DeletedAt == null, ct);
        if (ticket is null)
            return NotFound(new { error = "Chamado não encontrado." });

        var unlocked = !link.RequireOtp || IsCookieUnlocked(link);
        var shortId = ticket.Id.ToString("N")[..8].ToUpperInvariant();

        return Ok(new
        {
            shortId,
            title = unlocked ? ticket.Title : $"Chamado #{shortId}",
            requireOtp = link.RequireOtp,
            unlocked,
            allowComment = link.AllowComment,
            allowAttachments = link.AllowAttachments,
            allowReopen = link.AllowReopen,
            expiresAtUtc = link.ExpiresAtUtc
        });
    }

    [HttpPost("{token}/otp/request")]
    public async Task<IActionResult> RequestOtp(string token, [FromBody] OtpRequestBody? request, CancellationToken ct)
    {
        var link = await linkService.ValidateTokenAsync(token, ct);
        if (link is null)
            return NotFound(new { error = "Link inválido, revogado ou expirado." });

        var email = request?.Email?.Trim();
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            return BadRequest(new { error = "Informe um endereço de e-mail válido." });

        // Anti-enumeração: sempre retorna 200 com mensagem neutra, mesmo se o e-mail
        // não corresponder ao destinatário vinculado ao link (nesse caso nada é enviado).
        await linkService.RequestOtpAsync(token, email, ct);

        return Ok(new
        {
            sent = true,
            message = "Se o e-mail informado estiver vinculado a este chamado, enviaremos o código de verificação em instantes."
        });
    }

    [HttpPost("{token}/otp/verify")]
    public async Task<IActionResult> VerifyOtp(string token, [FromBody] OtpVerifyRequest request, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Code))
            return BadRequest(new { error = "Código obrigatório." });

        var ok = await linkService.VerifyOtpAsync(token, request.Code, ct);
        if (!ok)
            return Unauthorized(new { error = "Código inválido ou expirado." });

        var link = await linkService.ValidateTokenAsync(token, ct);
        if (link is null)
            return NotFound();

        var cookieValue = secretProtector.Protect($"tkt_unlock:{link.Id}:{DateTimeOffset.UtcNow.AddHours(12):O}");
        Response.Cookies.Append(
            UnlockCookiePrefix + link.Id.ToString("N"),
            cookieValue,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = Request.IsHttps,
                Expires = DateTimeOffset.UtcNow.AddHours(12)
            });

        return Ok(new { unlocked = true });
    }

    [HttpGet("{token}/timeline")]
    public async Task<IActionResult> GetTimeline(string token, CancellationToken ct)
    {
        var link = await linkService.ValidateTokenAsync(token, ct);
        if (link is null)
            return NotFound(new { error = "Link inválido, revogado ou expirado." });

        if (link.RequireOtp && !IsCookieUnlocked(link))
            return Unauthorized(new { error = "Verificação por código (OTP) necessária." });

        var ticket = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == link.TicketId && t.DeletedAt == null, ct);
        if (ticket is null)
            return NotFound();

        var state = await db.WorkflowStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == ticket.WorkflowStateId, ct);

        var comments = await db.TicketComments.AsNoTracking()
            .Where(c => c.TicketId == ticket.Id && !c.IsInternal && c.DeletedAt == null)
            .OrderBy(c => c.CreatedAt)
            .Select(c => new
            {
                c.Id,
                c.Author,
                c.Content,
                c.SourceChannel,
                c.CreatedAt
            })
            .ToListAsync(ct);

        link.LastAccessedAtUtc = DateTimeOffset.UtcNow;
        link.AccessCount++;
        await db.SaveChangesAsync(ct);

        return Ok(new
        {
            ticket = new
            {
                id = ticket.Id,
                shortId = ticket.Id.ToString("N")[..8].ToUpperInvariant(),
                ticket.Title,
                ticket.Description,
                stateName = state?.Name ?? "Em andamento",
                isFinal = state?.IsFinal ?? false,
                ticket.CreatedAt,
                ticket.UpdatedAt,
                ticket.ClosedAt,
                ticket.Rating,
                ticket.RatingFeedback
            },
            permissions = new
            {
                link.AllowComment,
                link.AllowAttachments,
                link.AllowReopen
            },
            comments
        });
    }

    [HttpPost("{token}/comments")]
    public async Task<IActionResult> AddComment(string token, [FromBody] PublicCommentRequest request, CancellationToken ct)
    {
        var link = await linkService.ValidateTokenAsync(token, ct);
        if (link is null)
            return NotFound(new { error = "Link inválido, revogado ou expirado." });

        if (link.RequireOtp && !IsCookieUnlocked(link))
            return Unauthorized(new { error = "Verificação por código (OTP) necessária." });

        if (!link.AllowComment)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Comentários não permitidos por este link." });

        var content = request?.Content?.Trim();
        if (string.IsNullOrWhiteSpace(content))
            return BadRequest(new { error = "O comentário não pode estar vazio." });

        if (content.Length > 10_000)
            return BadRequest(new { error = "O comentário excede o limite de 10.000 caracteres." });

        var ticket = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == link.TicketId && t.DeletedAt == null, ct);
        if (ticket is null)
            return NotFound();

        var authorName = await ResolveAuthorNameAsync(ticket, link.RecipientEmail, ct);
        var comment = await ticketCommandService.AddCommentAsync(
            ticket.Id,
            content,
            isInternal: false,
            userId: ticket.RequesterUserId,
            userName: authorName,
            ct: ct,
            authorClientUserId: ticket.RequesterClientUserId);

        var tracked = await db.TicketComments.FirstOrDefaultAsync(c => c.Id == comment.Id, ct);
        if (tracked is not null)
        {
            tracked.SourceChannel = "magic_link";
            await db.SaveChangesAsync(ct);
        }

        return Ok(new
        {
            comment.Id,
            comment.Author,
            comment.Content,
            sourceChannel = "magic_link",
            comment.CreatedAt
        });
    }

    [HttpPost("{token}/attachments")]
    public async Task<IActionResult> UploadAttachment(string token, IFormFile file, CancellationToken ct)
    {
        var link = await linkService.ValidateTokenAsync(token, ct);
        if (link is null)
            return NotFound(new { error = "Link inválido, revogado ou expirado." });

        if (link.RequireOtp && !IsCookieUnlocked(link))
            return Unauthorized(new { error = "Verificação por código (OTP) necessária." });

        if (!link.AllowAttachments)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Envio de anexos não permitido por este link." });

        if (file is null || file.Length == 0)
            return BadRequest(new { error = "Arquivo obrigatório." });

        var ticket = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == link.TicketId && t.DeletedAt == null, ct);
        if (ticket is null)
            return NotFound();

        await using var stream = file.OpenReadStream();
        var saved = await attachmentService.UploadAttachmentAsync(
            "Ticket",
            ticket.Id,
            ticket.ClientId,
            file.FileName,
            stream,
            file.ContentType,
            uploadedBy: link.RecipientEmail,
            cancellationToken: ct);

        return Ok(new { saved.Id, saved.FileName, fileSizeBytes = saved.SizeBytes, saved.ContentType });
    }

    [HttpPost("{token}/reopen")]
    public async Task<IActionResult> Reopen(string token, CancellationToken ct)
    {
        var link = await linkService.ValidateTokenAsync(token, ct);
        if (link is null)
            return NotFound(new { error = "Link inválido, revogado ou expirado." });

        if (link.RequireOtp && !IsCookieUnlocked(link))
            return Unauthorized(new { error = "Verificação por código (OTP) necessária." });

        if (!link.AllowReopen)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Reabertura não permitida por este link." });

        var ticket = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == link.TicketId && t.DeletedAt == null, ct);
        if (ticket is null)
            return NotFound();

        var result = await mediator.Send(
            new ReopenTicketCommand(ticket.Id, $"Reaberto pelo solicitante via link seguro ({link.RecipientEmail}).", ticket.RequesterUserId),
            ct);

        if (!result.IsSuccess)
            return BadRequest(new { error = result.Errors.FirstOrDefault()?.Message ?? "Não foi possível reabrir o chamado." });

        return Ok(new { reopened = true });
    }

    [HttpPost("{token}/rate")]
    public async Task<IActionResult> Rate(string token, [FromBody] PublicRateRequest request, CancellationToken ct)
    {
        var link = await linkService.ValidateTokenAsync(token, ct);
        if (link is null)
            return NotFound(new { error = "Link inválido, revogado ou expirado." });

        if (link.RequireOtp && !IsCookieUnlocked(link))
            return Unauthorized(new { error = "Verificação por código (OTP) necessária." });

        if (request.Rating is < 0 or > 5)
            return BadRequest(new { error = "A avaliação deve ser entre 0 e 5." });

        var ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == link.TicketId && t.DeletedAt == null, ct);
        if (ticket is null)
            return NotFound();

        ticket.Rating = request.Rating;
        ticket.RatingFeedback = string.IsNullOrWhiteSpace(request.Feedback) ? null : request.Feedback.Trim();
        ticket.RatedAt = DateTime.UtcNow;
        ticket.RatedBy = link.RecipientEmail;
        await db.SaveChangesAsync(ct);

        return Ok(new { rated = true, ticket.Rating });
    }

    private bool IsCookieUnlocked(TicketAccessLink link)
    {
        var cookieName = UnlockCookiePrefix + link.Id.ToString("N");
        if (!Request.Cookies.TryGetValue(cookieName, out var raw) || string.IsNullOrWhiteSpace(raw))
            return false;

        try
        {
            var payload = secretProtector.Unprotect(raw);
            if (!payload.StartsWith("tkt_unlock:", StringComparison.Ordinal))
                return false;
            var rest = payload["tkt_unlock:".Length..];
            var sep = rest.IndexOf(':');
            if (sep <= 0) return false;
            var idPart = rest[..sep];
            var expPart = rest[(sep + 1)..];
            return string.Equals(idPart, link.Id.ToString(), StringComparison.OrdinalIgnoreCase)
                && DateTimeOffset.TryParse(expPart, out var exp)
                && exp > DateTimeOffset.UtcNow;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> ResolveAuthorNameAsync(Ticket ticket, string fallbackEmail, CancellationToken ct)
    {
        if (ticket.RequesterClientUserId.HasValue)
        {
            var name = await db.ClientUsers.AsNoTracking()
                .Where(u => u.Id == ticket.RequesterClientUserId.Value)
                .Select(u => u.FullName)
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }

        if (ticket.RequesterUserId.HasValue)
        {
            var name = await db.Users.AsNoTracking()
                .Where(u => u.Id == ticket.RequesterUserId.Value)
                .Select(u => u.FullName)
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }

        return fallbackEmail;
    }
}
