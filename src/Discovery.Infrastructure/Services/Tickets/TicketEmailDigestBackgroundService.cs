using Discovery.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services.Tickets;

/// <summary>
/// Worker em segundo plano que despacha lotes maduros de notificações
/// agrupadas de chamados (coalesced digest / debounce).
/// </summary>
public sealed class TicketEmailDigestBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<TicketEmailDigestBackgroundService> logger,
    IBackgroundServiceHeartbeat? heartbeat = null) : BackgroundService
{
    private const string ServiceName = "TicketEmailDigestWorker";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeat?.MarkStarted(ServiceName);
        using var timer = new PeriodicTimer(PollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ITicketEmailNotificationService>();
                await service.ProcessDueDigestBatchAsync(20, stoppingToken).ConfigureAwait(false);
                heartbeat?.Heartbeat(ServiceName);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha no ciclo do worker de digest de e-mail de chamados.");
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
