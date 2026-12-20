using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Discovery.Api.Controllers;

/// <summary>Chamadas de suporte — lado da máquina atendida (agent-auth). Não cria sessão de chat.</summary>
[ApiController]
[Route("api/v{version:apiVersion}/agent-auth/me/support-chat/calls")]
[AllowAnonymous]
public sealed class AgentSupportCallController(ISupportCallService calls) : ControllerBase
{
    private bool TryGetAgentId(out Guid agentId)
    {
        if (HttpContext.Items["AgentId"] is Guid id) { agentId = id; return true; }
        agentId = Guid.Empty; return false;
    }

    [HttpGet("current")]
    public async Task<IActionResult> Current(CancellationToken ct)
        => TryGetAgentId(out var agentId) ? Map(await calls.GetCurrentForAgentAsync(agentId, ct)) : Unauthorized();

    [HttpPost("{callId:guid}/accept")]
    public async Task<IActionResult> Accept(Guid callId, CancellationToken ct)
        => TryGetAgentId(out var agentId) ? Map(await calls.AcceptAsync(callId, agentId, ct)) : Unauthorized();

    [HttpPost("{callId:guid}/decline")]
    public async Task<IActionResult> Decline(Guid callId, CancellationToken ct)
        => TryGetAgentId(out var agentId) ? Map(await calls.DeclineAsync(callId, agentId, ct)) : Unauthorized();

    [HttpPost("{callId:guid}/join")]
    public async Task<IActionResult> Join(Guid callId, CancellationToken ct)
        => TryGetAgentId(out var agentId) ? Map(await calls.JoinAsync(callId, null, agentId, ct)) : Unauthorized();

    [HttpPost("{callId:guid}/heartbeat")]
    public async Task<IActionResult> Heartbeat(Guid callId, [FromBody] SupportCallHeartbeatRequest request, CancellationToken ct)
        => TryGetAgentId(out var agentId) ? Map(await calls.HeartbeatAsync(callId, null, agentId, request?.Generation ?? 0, ct)) : Unauthorized();

    [HttpPost("{callId:guid}/leave")]
    public async Task<IActionResult> Leave(Guid callId, CancellationToken ct)
        => TryGetAgentId(out var agentId) ? Map(await calls.LeaveAsync(callId, null, agentId, ct)) : Unauthorized();

    [HttpPost("{callId:guid}/end")]
    public async Task<IActionResult> End(Guid callId, CancellationToken ct)
        => TryGetAgentId(out var agentId) ? Map(await calls.EndAsync(callId, null, agentId, ct)) : Unauthorized();

    private IActionResult Map<T>(Result<T> result) where T : notnull
    {
        if (result.IsSuccess) return Ok(result.Value);
        var error = result.Errors[0];
        return error.Code switch
        {
            "NotFound" => NotFound(new { code = error.Message, error = "Chamada não encontrada." }),
            "Forbidden" => StatusCode(403, new { code = error.Message, error = "Operação não permitida para este participante." }),
            "Conflict" => Conflict(new { code = error.Message, error = Describe(error.Message) }),
            "Validation" => BadRequest(new { code = error.Message, error = error.Message, field = error.Field }),
            _ => BadRequest(new { code = error.Message, error = Describe(error.Message) })
        };
    }

    private static string Describe(string code) => code switch
    {
        "call_not_ringing" => "A chamada não está mais tocando.",
        "ring_expired" => "A chamada expirou antes do aceite.",
        "call_already_active" => "A chamada já foi aceita.",
        "call_not_active" => "A chamada ainda não está ativa.",
        "call_ended" => "A chamada já terminou.",
        "session_not_active" => "A conversa de suporte não está ativa.",
        "calls_disabled" => "As chamadas de suporte estão desativadas para este escopo.",
        "turn_unavailable" => "As chamadas estão indisponíveis: não há relay TURN próprio configurado.",
        "signaling_unavailable" => "Não foi possível emitir a credencial de sinalização da chamada.",
        "stale_generation" => "Esta sessão da chamada foi substituída por outra mais recente.",
        "lease_expired" => "O lease da chamada expirou; entre novamente.",
        "emergency_disabled" => "As chamadas foram bloqueadas emergencialmente e esta chamada foi encerrada.",
        "concurrent_update" => "A chamada foi alterada por outra janela. Atualize o estado e tente novamente.",
        "turn_config_invalid" => "A configuração de TURN das chamadas é inválida.",
        _ => "Não foi possível concluir a operação."
    };
}
