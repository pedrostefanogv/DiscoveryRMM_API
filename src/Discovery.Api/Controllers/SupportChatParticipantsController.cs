using Discovery.Api.Filters;
using Discovery.Core.Cqrs.Tickets.Chat.Commands;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Cqrs.Tickets.Chat.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Mediator;
using Microsoft.AspNetCore.Mvc;

namespace Discovery.Api.Controllers;

/// <summary>
/// Apoio interno da conversa: o Owner convida colaboradores; o convidado aceita
/// antes de receber qualquer acesso. A membership ativa é checada em toda rota,
/// e uma sessão vinculada a chamado continua exigindo a ACL do chamado.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/support-chat")]
public sealed class SupportChatParticipantsController(
    IMediator mediator,
    ITicketChatRepository chatRepository,
    ITicketChatParticipantRepository participantRepository,
    ITicketChatAccessGuard chatAccessGuard,
    ITicketAccessGuard ticketAccessGuard,
    ISupportChatCandidateDirectory candidateDirectory) : ControllerBase
{
    private Guid? CurrentUserId => HttpContext.Items["UserId"] as Guid?;
    private string CurrentUserName => User?.Identity?.Name ?? (HttpContext.Items["Username"] as string) ?? "suporte";

    [HttpGet("sessions/{sessionId:guid}/participants")]
    [RequirePermission(ResourceType.SupportChat, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> List(Guid sessionId, CancellationToken ct)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (session is null || !await CanReadAsync(session, ct)) return NotFound();
        return (await mediator.Send(new GetTicketChatParticipantsQuery(sessionId), ct)).ToActionResult();
    }

    /// <summary>
    /// Candidatos a apoio: usuários ATIVOS com SupportChat.Edit efetivo no escopo
    /// do chat. Não exige Users.View e devolve somente identidade mínima.
    /// </summary>
    [HttpGet("sessions/{sessionId:guid}/collaborator-candidates")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CollaboratorCandidates(Guid sessionId, [FromQuery] string? query, [FromQuery] int? limit, CancellationToken ct)
    {
        if (CurrentUserId is not { } requesterId) return Unauthorized();
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (session is null || !await CanManageAsync(session, ct)) return NotFound();
        var candidates = await candidateDirectory.FindEligibleAsync(
            session.ClientId, session.SiteId, query, limit ?? 20, requesterId, ct);
        return Ok(candidates);
    }

    [HttpPost("sessions/{sessionId:guid}/participants")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Invite(Guid sessionId, [FromBody] InviteTicketChatParticipantRequest request, CancellationToken ct)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (session is null || !await CanManageAsync(session, ct)) return NotFound();
        var result = await mediator.Send(new InviteTicketChatParticipantCommand(sessionId, request?.UserId ?? Guid.Empty, CurrentUserId, CurrentUserName), ct);
        return result.IsFailure ? MapFailure(result) : Ok(result.Value);
    }

    [HttpDelete("sessions/{sessionId:guid}/participants/{userId:guid}")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Remove(Guid sessionId, Guid userId, CancellationToken ct)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (session is null || !await CanManageAsync(session, ct)) return NotFound();
        var result = await mediator.Send(new RemoveTicketChatParticipantCommand(sessionId, userId, CurrentUserId, CurrentUserName), ct);
        return result.IsFailure ? MapFailure(result) : Ok(result.Value);
    }

    [HttpGet("invites/pending")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Pending(CancellationToken ct)
    {
        if (CurrentUserId is not { } userId) return Unauthorized();
        return (await mediator.Send(new GetPendingTicketChatInvitesQuery(userId), ct)).ToActionResult();
    }

    [HttpPost("invites/{participantId:guid}/accept")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Accept(Guid participantId, CancellationToken ct)
    {
        if (CurrentUserId is not { } userId) return Unauthorized();
        var invite = await participantRepository.GetByIdAsync(participantId, ct);
        if (invite is null || invite.UserId != userId) return NotFound();

        var session = await chatRepository.GetByIdAsync(invite.SessionId, ct);
        if (session is null) return NotFound();
        if (session.TicketId is { } ticketId
            && !await ticketAccessGuard.CanAccessTicketAsync(ticketId, ActionType.Edit, ct))
            return NotFound();

        if (!await candidateDirectory.IsEligibleAsync(userId, session.ClientId, session.SiteId, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "target_not_eligible", error = Describe("target_not_eligible") });

        var result = await mediator.Send(new AcceptTicketChatParticipantInviteCommand(participantId, userId), ct);
        return result.IsFailure ? MapFailure(result) : Ok(result.Value);
    }

    [HttpPost("invites/{participantId:guid}/decline")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Decline(Guid participantId, CancellationToken ct)
    {
        if (CurrentUserId is not { } userId) return Unauthorized();
        var result = await mediator.Send(new DeclineTicketChatParticipantInviteCommand(participantId, userId), ct);
        return result.IsFailure ? MapFailure(result) : Ok(result.Value);
    }

    private async Task<bool> CanReadAsync(TicketChatSession session, CancellationToken ct)
        => await chatAccessGuard.HasActiveMembershipAsync(session.Id, CurrentUserId, ct)
           && (session.TicketId is not { } ticketId
               || await ticketAccessGuard.CanAccessTicketAsync(ticketId, ActionType.View, ct));

    private async Task<bool> CanManageAsync(TicketChatSession session, CancellationToken ct)
        => await chatAccessGuard.IsActiveOwnerAsync(session.Id, CurrentUserId, ct)
           && (session.TicketId is not { } ticketId
               || await ticketAccessGuard.CanAccessTicketAsync(ticketId, ActionType.Edit, ct));

    private IActionResult MapFailure<T>(Discovery.Core.Cqrs.Result<T> result) where T : notnull
    {
        var error = result.Errors[0];
        if (string.Equals(error.Code, "Conflict", StringComparison.Ordinal))
            return Conflict(new { code = error.Message, error = Describe(error.Message) });
        if (string.Equals(error.Code, "Forbidden", StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status403Forbidden, new { code = error.Message, error = Describe(error.Message) });
        return result.ToActionResult();
    }

    private static string Describe(string code) => code switch
    {
        "not_owner" => "Somente o responsável pela conversa pode fazer isso.",
        "already_participant" => "Este usuário já participa da conversa.",
        "invite_expired" => "O convite expirou. Peça um novo convite ao responsável.",
        "session_not_active" => "A conversa não está ativa.",
        "target_not_collaborator" => "O novo responsável precisa ser um colaborador ativo da conversa.",
        "target_not_eligible" => "O usuário não está ativo ou não tem permissão de edição do chat neste escopo.",
        "concurrent_update" => "O convite foi alterado simultaneamente. Atualize e tente novamente.",
        "participant_limit" => "O limite de colaboradores ativos desta conversa foi atingido.",
        _ => "Não foi possível concluir a operação."
    };
}
