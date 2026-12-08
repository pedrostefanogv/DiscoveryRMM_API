using Discovery.Core.Configuration;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Api.Services;

/// <summary>
/// Reentrega comandos que o agente ainda não confirmou.
///
/// Motivo: o dispatch por agente publica em NATS core (fire-and-forget). Um
/// agente offline não recebe a mensagem e ela é perdida — o comando ficava
/// "Pending/Sent" eternamente e nada o reexecutava. Aqui os comandos não
/// confirmados (Pending/Sent/Running) são reenviados enquanto o agente estiver
/// online, respeitando uma janela de retenção.
///
/// Segurança contra reexecução: o agente deduplica por CommandId (TTL de 24h),
/// então reenviar não executa o comando duas vezes — apenas garante a entrega.
/// </summary>
public class PendingCommandRedeliveryService(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<NatsCommandRedeliveryOptions> optionsMonitor,
    ILogger<PendingCommandRedeliveryService> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("PendingCommandRedeliveryService iniciado.");

        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var options = optionsMonitor.CurrentValue;
            var window = options.ResolveWindow(DateTime.UtcNow);

            try
            {
                if (options.Enabled)
                    await ProcessAsync(window, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Falha na reentrega de comandos pendentes.");
            }

            try
            {
                await Task.Delay(window.Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("PendingCommandRedeliveryService encerrado.");
    }

    /// <summary>
    /// Agentes elegíveis a receber reentrega: online, INCLUINDO os que estão na
    /// lixeira (continuam rodando na máquina até o uninstall confirmar). A
    /// consulta que alimenta esta lista é
    /// <see cref="IAgentRepository.GetOnlineIncludingTrashedAsync"/> — o
    /// <c>GetOnlineAsync</c> filtra soft-deleted e por isso deixava o agente da
    /// lixeira sem receber o DecommissionAgent.
    /// O filtro por comando acontece em
    /// <see cref="IsRedeliveryAllowedForAgent"/>: um agente na lixeira só deve
    /// receber DecommissionAgent — qualquer outro comando seria contraditório
    /// com a exclusão já commitada no painel.
    /// </summary>
    internal static Guid[] SelectRedeliveryAgentIds(IReadOnlyList<Discovery.Core.Entities.Agent> onlineAgents)
        => onlineAgents
            .Select(agent => agent.Id)
            .ToArray();

    /// <summary>
    /// Guarda de escopo: agente na lixeira só aceita DecommissionAgent. O
    /// restabelecimento da conexão NATS do agente excluído é exatamente o
    /// gatilho que fecha o ciclo de desinstalação remota.
    /// </summary>
    internal static bool IsRedeliveryAllowedForAgent(
        Discovery.Core.Entities.Agent agent, Discovery.Core.Entities.AgentCommand command)
        => agent.DeletedAt is null || command.CommandType == Discovery.Core.Enums.CommandType.DecommissionAgent;

    /// <summary>O que fazer com um candidato depois do veredito da guarda.</summary>
    internal enum RedeliveryAction
    {
        Send,
        Cancel,
        Ignore
    }

    /// <summary>
    /// Traduz o veredito da guarda na ação do laço. Sem guarda (ou com Allow):
    /// reenvia. Com Block: encerra como Cancelled (comportamento histórico) —
    /// exceto quando a própria guarda pede apenas para ignorar
    /// (<see cref="CommandRedeliveryDecision.MarkTerminal"/> = false).
    /// </summary>
    internal static RedeliveryAction ResolveAction(CommandRedeliveryDecision decision)
        => decision.Allowed
            ? RedeliveryAction.Send
            : decision.MarkTerminal
                ? RedeliveryAction.Cancel
                : RedeliveryAction.Ignore;

    private async Task ProcessAsync(NatsCommandRedeliveryWindow window, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var messaging = scope.ServiceProvider.GetRequiredService<IAgentMessaging>();
        var agentRepo = scope.ServiceProvider.GetRequiredService<IAgentRepository>();
        var commandRepo = scope.ServiceProvider.GetRequiredService<ICommandRepository>();

        // A reentrega é cega ao domínio: a guarda (quando registrada) diz se o
        // comando ainda faz sentido — ex.: convite de chat de uma sessão que já
        // terminou, ou comando de energia já publicado (reentrega = novo reboot).
        var redeliveryGuard = scope.ServiceProvider.GetService<ICommandRedeliveryGuard>();

        // Independe do transporte: comando preso além da janela nunca vai chegar.
        await ExpireStaleAsync(scope.ServiceProvider, commandRepo, window, ct);

        // Sem transporte não há o que reenviar: os demais continuam pendentes
        // e entram na próxima varredura.
        if (!messaging.IsConnected)
            return;

        // Inclui agentes na lixeira: é exatamente o agente excluído que precisa
        // receber o DecommissionAgent pendente. GetOnlineAsync (sem os da
        // lixeira) devolvia lista vazia e o comando nunca saía da fila.
        var onlineAgents = await agentRepo.GetOnlineIncludingTrashedAsync(ct);
        var agentIds = SelectRedeliveryAgentIds(onlineAgents);
        if (agentIds.Length == 0)
            return;
        var candidates = await commandRepo.GetRedeliveryCandidatesAsync(
            agentIds, window.CreatedAfterUtc, window.StaleBeforeUtc, window.BatchSize, ct);

        if (candidates.Count == 0)
            return;

        var agentById = onlineAgents.ToDictionary(agent => agent.Id);
        var sent = 0;
        foreach (var command in candidates)
        {
            ct.ThrowIfCancellationRequested();

            // Agente na lixeira: só DecommissionAgent pode ser reentregue (a
            // exclusão já foi commitada; os demais comandos perderam o sentido).
            if (!agentById.TryGetValue(command.AgentId, out var agent)
                || !IsRedeliveryAllowedForAgent(agent, command))
            {
                logger.LogDebug(
                    "Reentrega pulada para o comando {CommandId} ({CommandType}): agente {AgentId} está na lixeira.",
                    command.Id, CommandTypeWireMapper.ToWireValue(command.CommandType), command.AgentId);
                continue;
            }

            if (redeliveryGuard is not null)
            {
                CommandRedeliveryDecision decision;
                try
                {
                    decision = await redeliveryGuard.EvaluateAsync(command, ct);
                }
                catch (Exception ex)
                {
                    // Falha ao avaliar: NÃO reenvia nesta varredura (fail-closed),
                    // mas também não encerra o comando — a próxima varredura tenta
                    // de novo.
                    logger.LogWarning(ex,
                        "Falha ao avaliar a reentrega do comando {CommandId}; envio ignorado nesta varredura.",
                        command.Id);
                    continue;
                }

                if (!decision.Allowed)
                {
                    var reason = decision.Reason ?? "reentrega bloqueada pela política do comando";

                    switch (ResolveAction(decision))
                    {
                        // MarkTerminal=false (ex.: comando de energia já publicado e
                        // provavelmente já executado — o reboot derruba o agente antes
                        // do result/ack): ignora o reenvio e mantém o status. Marcar
                        // Cancelled aqui seria mentir no histórico, dizendo que o
                        // reboot foi cancelado quando ele aconteceu.
                        case RedeliveryAction.Ignore:
                            logger.LogDebug(
                                "Reentrega ignorada (sem encerrar) para o comando {CommandId} ({CommandType}): {Reason}",
                                command.Id, CommandTypeWireMapper.ToWireValue(command.CommandType), reason);
                            continue;

                        case RedeliveryAction.Cancel:
                            await commandRepo.UpdateStatusAsync(
                                command.Id, CommandStatus.Cancelled, command.Result, command.ExitCode, reason);

                            logger.LogInformation(
                                "Reentrega bloqueada para o comando {CommandId} ({CommandType}): {Reason}",
                                command.Id, CommandTypeWireMapper.ToWireValue(command.CommandType), reason);
                            continue;
                    }
                }
            }

            try
            {
                var wireType = CommandTypeWireMapper.ToWireValue(command.CommandType);
                await messaging.SendCommandAsync(command.AgentId, command.Id, wireType, command.Payload);

                // Atualiza SentAt: além de refletir a tentativa, é o que espaça as
                // reentregas (RetryGraceSeconds). Result/ExitCode/ErrorMessage são
                // repassados para não apagar um resultado parcial já gravado.
                await commandRepo.UpdateStatusAsync(
                    command.Id, CommandStatus.Sent, command.Result, command.ExitCode, command.ErrorMessage);
                sent++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Falha ao reentregar comando {CommandId} para o agente {AgentId}.",
                    command.Id, command.AgentId);
            }
        }

        logger.LogInformation(
            "Reentrega de comandos: {Sent}/{Total} reenviado(s) para {Agents} agente(s) online.",
            sent, candidates.Count, agentIds.Length);
    }

    /// <summary>
    /// Encerra comandos que passaram da janela de retenção sem confirmação: sem
    /// isso a linha (e a execução no histórico) fica "pendente" para sempre, sem
    /// que ninguém saiba que nunca será entregue.
    ///
    /// O status do comando pode ser atualizado depois por um resultado tardio,
    /// mas o report de automação tem guarda de estado terminal — nesse caso ele
    /// permanece marcado como não entregue (mensagem explícita).
    /// </summary>
    internal async Task ExpireStaleAsync(
        IServiceProvider serviceProvider,
        ICommandRepository commandRepo,
        NatsCommandRedeliveryWindow window,
        CancellationToken ct)
    {
        var reportRepo = serviceProvider.GetService<IAutomationExecutionReportRepository>();
        var expired = await commandRepo.GetExpiredUnconfirmedAsync(window.CreatedAfterUtc, window.BatchSize, ct);
        if (expired.Count > 0)
        {
            const string reason = "Não entregue: agente offline além da janela de reentrega.";

            foreach (var command in expired)
            {
                ct.ThrowIfCancellationRequested();

                await commandRepo.UpdateStatusAsync(command.Id, CommandStatus.Timeout, null, null, reason);

                // Atualiza a execução correspondente (quando existir) para o histórico
                // não exibir "em andamento" eterno. Idempotente por natureza.
                if (reportRepo is not null)
                {
                    await reportRepo.UpdateResultFromCommandAsync(
                        command.Id, success: false, exitCode: null, errorMessage: reason,
                        resultMetadataJson: null, DateTime.UtcNow);
                }
            }

            logger.LogInformation("Comandos expirados (sem confirmação): {Count}.", expired.Count);
        }

        if (reportRepo is not null)
        {
            const string staleReportReason = "Execução expirada: sem resultado recebido dentro da janela de retenção.";
            var expiredReports = await reportRepo.ExpireStaleAsync(
                window.CreatedAfterUtc, staleReportReason, DateTime.UtcNow, ct);
            if (expiredReports > 0)
            {
                logger.LogInformation(
                    "Execuções de automação órfãs expiradas (sem resultado): {Count}.",
                    expiredReports);
            }
        }
    }
}
