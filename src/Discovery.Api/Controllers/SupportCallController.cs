using Discovery.Api.Filters;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Discovery.Api.Controllers;

/// <summary>Chamadas de voz/vídeo do suporte — lado do atendente.</summary>
[ApiController]
[Route("api/v{version:apiVersion}/support-chat")]
public sealed class SupportCallController(
    ISupportCallService calls,
    ISupportCallRepository callRepository,
    ITicketChatRepository chatRepository,
    ITicketChatAccessGuard chatAccessGuard,
    ITicketAccessGuard ticketAccessGuard) : ControllerBase
{
    private Guid? CurrentUserId => HttpContext.Items["UserId"] as Guid?;

    [HttpPost("sessions/{sessionId:guid}/calls")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Start(Guid sessionId, CancellationToken ct)
    {
        if (CurrentUserId is null) return Unauthorized();
        if (!await CanAccessSessionAsync(sessionId, ActionType.Edit, ct)) return NotFound();
        return Map(await calls.StartAsync(sessionId, CurrentUserId, ct));
    }

    [HttpGet("sessions/{sessionId:guid}/calls/current")]
    [RequirePermission(ResourceType.SupportChat, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> Current(Guid sessionId, CancellationToken ct)
    {
        if (CurrentUserId is null) return Unauthorized();
        if (!await CanAccessSessionAsync(sessionId, ActionType.View, ct)) return NotFound();
        return Map(await calls.GetCurrentForSessionAsync(sessionId, CurrentUserId, ct));
    }

    [HttpGet("calls/invites/pending")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Pending(CancellationToken ct)
    {
        if (CurrentUserId is not { } userId) return Unauthorized();
        return Map(await calls.GetPendingInvitesAsync(userId, ct));
    }

    [HttpPost("calls/{callId:guid}/participants")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Invite(Guid callId, [FromBody] InviteSupportCallGuestRequest request, CancellationToken ct)
    {
        if (CurrentUserId is null) return Unauthorized();
        if (!await CanAccessCallAsync(callId, ActionType.Edit, ct)) return NotFound();
        return Map(await calls.InviteGuestAsync(callId, request?.UserId ?? Guid.Empty, CurrentUserId, ct));
    }

    [HttpPost("calls/{callId:guid}/join")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Join(Guid callId, CancellationToken ct)
    {
        if (CurrentUserId is null) return Unauthorized();
        if (!await CanAccessCallAsync(callId, ActionType.Edit, ct)) return NotFound();
        return Map(await calls.JoinAsync(callId, CurrentUserId, null, ct));
    }

    [HttpPost("calls/{callId:guid}/heartbeat")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Heartbeat(Guid callId, [FromBody] SupportCallHeartbeatRequest request, CancellationToken ct)
    {
        if (CurrentUserId is null) return Unauthorized();
        if (!await CanAccessCallAsync(callId, ActionType.Edit, ct)) return NotFound();
        return Map(await calls.HeartbeatAsync(callId, CurrentUserId, null, request?.Generation ?? 0, ct));
    }

    [HttpPost("calls/{callId:guid}/leave")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Leave(Guid callId, CancellationToken ct)
    {
        if (CurrentUserId is null) return Unauthorized();
        if (!await CanAccessCallAsync(callId, ActionType.Edit, ct)) return NotFound();
        return Map(await calls.LeaveAsync(callId, CurrentUserId, null, ct));
    }

    /// <summary>Recusa do convite de chamada (Guest). Não encerra a chamada dos demais.</summary>
    [HttpPost("calls/{callId:guid}/decline")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeclineInvite(Guid callId, CancellationToken ct)
    {
        if (CurrentUserId is null) return Unauthorized();
        if (!await CanAccessCallAsync(callId, ActionType.Edit, ct)) return NotFound();
        return Map(await calls.DeclineInviteAsync(callId, CurrentUserId, ct));
    }

    [HttpPost("calls/{callId:guid}/end")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> End(Guid callId, CancellationToken ct)
    {
        if (CurrentUserId is null) return Unauthorized();
        if (!await CanAccessCallAsync(callId, ActionType.Edit, ct)) return NotFound();
        return Map(await calls.EndAsync(callId, CurrentUserId, null, ct));
    }

    private async Task<bool> CanAccessSessionAsync(Guid sessionId, ActionType action, CancellationToken ct)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (session is null) return false;
        if (!await chatAccessGuard.HasActiveMembershipAsync(session.Id, CurrentUserId, ct))
            return false;
        return session.TicketId is not { } ticketId
            || await ticketAccessGuard.CanAccessTicketAsync(ticketId, action, ct);
    }

    private async Task<bool> CanAccessCallAsync(Guid callId, ActionType action, CancellationToken ct)
    {
        var call = await callRepository.GetByIdAsync(callId, ct);
        return call is not null && await CanAccessSessionAsync(call.ChatSessionId, action, ct);
    }

    private IActionResult Map<T>(Result<T> result) where T : notnull
    {
        if (result.IsSuccess) return Ok(result.Value);
        var error = result.Errors[0];
        return error.Code switch
        {
            "NotFound" => NotFound(new { code = error.Message, error = Describe(error.Message) }),
            "Forbidden" => StatusCode(403, new { code = error.Message, error = Describe(error.Message) }),
            "Conflict" => Conflict(new { code = error.Message, error = Describe(error.Message) }),
            "Validation" => BadRequest(new { code = error.Message, error = error.Message, field = error.Field }),
            _ => BadRequest(new { code = error.Message, error = Describe(error.Message) })
        };
    }

    private static string Describe(string code) => code switch
    {
        "session_not_active" => "A conversa não está ativa.",
        "not_owner" => "Somente o responsável pela conversa pode iniciar ou gerenciar a chamada.",
        "not_host" => "Somente o anfitrião ativo da chamada pode convidar.",
        "target_not_collaborator" => "O convidado precisa ser um colaborador ativo desta conversa.",
        "already_in_call" => "Este usuário já está na chamada ou foi convidado.",
        "participant_limit" => "A chamada atingiu o limite de participantes.",
        "invite_expired" => "O convite para a chamada expirou.",
        "not_guest_invite" => "Este usuário não é o convidado deste convite de chamada.",
        "invite_not_pending" => "Este convite não está mais pendente.",
        "call_not_active" => "A chamada ainda não foi aceita.",
        "call_ended" => "A chamada já terminou.",
        "calls_disabled" => "As chamadas de suporte estão desativadas para este escopo.",
        "webrtc_disabled" => "As chamadas de suporte estão desativadas porque o WebRTC está desligado neste escopo.",
        "call_not_found" => "Chamada não encontrada.",
        "signaling_unavailable" => "Não foi possível emitir a credencial de sinalização da chamada.",
        "stale_generation" => "Esta janela foi substituída por uma sessão mais recente da chamada.",
        "lease_expired" => "O lease da chamada expirou; entre novamente.",
        "host_invite_expired" => "O prazo para o responsável entrar na chamada expirou.",
        "emergency_disabled" => "As chamadas foram bloqueadas emergencialmente e esta chamada foi encerrada.",
        "call_concurrency" => "Outra chamada foi iniciada ao mesmo tempo. Atualize o estado da conversa.",
        "concurrent_update" => "A chamada foi alterada por outra janela. Atualize o estado e tente novamente.",
        _ => "Não foi possível concluir a operação."
    };
}
