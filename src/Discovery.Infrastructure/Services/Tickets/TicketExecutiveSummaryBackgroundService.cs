using Discovery.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services.Tickets;

/// <summary>
/// Worker em segundo plano que processa lotes maduros de resumos executivos de chamados.
/// </summary>
public sealed class TicketExecutiveSummaryBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<TicketExecutiveSummaryBackgroundService> logger,
    IBackgroundServiceHeartbeat? heartbeat = null) : BackgroundService
{
    private const string ServiceName = "TicketExecutiveSummaryWorker";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeat?.MarkStarted(ServiceName);
        using var timer = new PeriodicTimer(PollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ITicketExecutiveSummaryService>();
                await service.ProcessDueBatchAsync(20, stoppingToken).ConfigureAwait(false);
                heartbeat?.Heartbeat(ServiceName);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha no ciclo do worker de resumo executivo de chamados.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
        heartbeat?.MarkStopped(ServiceName);
    }
}
