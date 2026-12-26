using System.Text.Json;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Recovery.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;

/// <summary>
/// Recuperação de fábrica do agente (CommandType.Recovery).
///
/// Mesmo recorte de tenant e mesmo contrato de desfecho do descomissionamento:
/// devolve <see cref="AgentRecoveryDispatchDto"/> para a UI distinguir
/// "publicado agora" (Sent) de "ficou na fila" (Queued) — tratar os dois como
/// sucesso prometeria uma recuperação que ainda não começou.
///
/// POR QUE RECOVERY NÃO É UM COMANDO DE ENERGIA:
/// Recovery reinicia apenas o SERVIÇO do agente, nunca o sistema operacional.
/// Por isso ele deliberadamente fica FORA de
/// <c>CommandRedeliveryGuard.IsPowerCommand</c> e de
/// <c>PowerCommandResultClassifier</c> (o ramo <c>isManualPower</c>):
///  - a reentrega PRECISA voltar a tentar se o serviço não subiu (mesma
///    lógica do descomissionamento, que também não é terminal no dedupe);
///  - a confirmação antecipada de energia existe para o reboot não gerar um
///    laço de reentregas — aqui o handler responde rápido, ANTES de reiniciar,
///    e o ack acontece normalmente.
/// </summary>
public sealed class RecoveryAgentCommandHandler(
    IAgentRepository agentRepo,
    IAgentCommandDispatcher dispatcher,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    ILogger<RecoveryAgentCommandHandler> logger
) : IRequestHandler<RecoveryAgentCommand, Result<AgentRecoveryDispatchDto>>
{
    public async ValueTask<Result<AgentRecoveryDispatchDto>> Handle(RecoveryAgentCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null)
            return Result<AgentRecoveryDispatchDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Execute);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<AgentRecoveryDispatchDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        // Auditoria: quem pediu e por quê. Mesma convenção do descomissionamento
        // (o payload carrega a autoria; o dispatcher não escreve auditoria).
        var payload = JsonSerializer.Serialize(new
        {
            requestedBy = string.IsNullOrWhiteSpace(cmd.RequestedBy) ? "console" : cmd.RequestedBy,
            reason = cmd.Reason,
            includeTempCache = cmd.IncludeTempCache,
            restartService = cmd.RestartService
        });

        var command = new AgentCommand
        {
            AgentId = cmd.AgentId,
            CommandType = CommandType.Recovery,
            Payload = payload
        };

        // Sem gate de status: o comando é SEMPRE persistido (Status=Pending
        // quando o NATS está fora ou o agente está offline) e o
        // PendingCommandRedeliveryService o reenvia quando o agente voltar.
        // Um gate antecipado perderia o comando para sempre.
        CommandDispatchOutcome outcome;
        try
        {
            var dispatched = await dispatcher.DispatchWithOutcomeAsync(command, ct);
            outcome = dispatched.Outcome;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Falha de dispatch não pode virar 500: o comando já pode ter sido
            // persistido como Pending e a reentrega o alcança depois.
            logger.LogWarning(
                ex,
                "Falha ao enviar o comando de recuperação para o agente {AgentId}.",
                cmd.AgentId);
            outcome = CommandDispatchOutcome.Queued;
        }

        var dto = outcome == CommandDispatchOutcome.Sent
            ? new AgentRecoveryDispatchDto(
                Sent: true,
                Queued: false,
                Message: "Comando de recuperação enviado ao agente.")
            : new AgentRecoveryDispatchDto(
                Sent: false,
                Queued: true,
                Message: "Agente sem conexão no momento: o comando de recuperação ficou na fila e será entregue assim que ele reconectar.");

        return Result<AgentRecoveryDispatchDto>.Success(dto);
    }
}
