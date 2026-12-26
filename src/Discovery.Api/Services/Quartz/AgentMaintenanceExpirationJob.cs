using Discovery.Core.Cqrs.Agents.Maintenance.Commands;
using Discovery.Core.Interfaces;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Desativa automaticamente o modo de manutenção de agentes cujo
/// <c>MaintenanceUntilUtc</c> expirou e dispara <c>SyncPing</c> + evento de
/// dashboard para retomada imediata do monitoramento.
/// </summary>
[DisallowConcurrentExecution]
public sealed class AgentMaintenanceExpirationJob : IJob
{
    public static readonly JobKey Key = new("agent-maintenance-expiration", "agents");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var logger = context.GetLogger<AgentMaintenanceExpirationJob>();
        var ct = context.CancellationToken;

        await using var scope = scopeFactory.CreateAsyncScope();
        var agentRepo = scope.ServiceProvider.GetRequiredService<IAgentRepository>();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        try
        {
            var expiredIds = await agentRepo.GetExpiredMaintenanceAgentIdsAsync(DateTime.UtcNow, ct);
            if (expiredIds.Count == 0)
                return;

            var result = await mediator.Send(
                new SetScopeMaintenanceCommand(
                    ScopeType: "Bulk",
                    ScopeId: null,
                    AgentIds: expiredIds,
                    Enabled: false,
                    Reason: "Expiração automática da manutenção programada",
                    UntilUtc: null,
                    ChangedByUserId: Guid.Empty,
                    SkipAuthorization: true),
                ct);

            if (result.IsSuccess)
            {
                logger.LogInformation(
                    "Modo de manutenção expirado automaticamente para {Count} agente(s).",
                    result.Value!.AffectedCount);
            }
            else
            {
                logger.LogWarning(
                    "Falha ao expirar modo de manutenção automaticamente: {Error}",
                    result.Errors[0].Message);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Erro ao executar AgentMaintenanceExpirationJob");
        }
    }
}
