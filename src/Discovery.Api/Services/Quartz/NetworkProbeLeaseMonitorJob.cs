using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Monitora leases de Probe SNMP por site (>90s expirado).
/// Promove automaticamente o backup_agent_id com janela de graça de 2 minutos
/// para suprimir alertas falsos durante failover.
/// </summary>
[DisallowConcurrentExecution]
public sealed class NetworkProbeLeaseMonitorJob : IJob
{
    public static readonly JobKey Key = new("network-probe-lease-monitor", "network");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var logger = context.GetLogger<NetworkProbeLeaseMonitorJob>();
        var ct = context.CancellationToken;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();

        try
        {
            var now = DateTime.UtcNow;
            var expired = await db.SiteNetworkProbeConfigs
                .Where(c => c.ActiveAgentId != null &&
                            c.ActiveLeaseExpiresAt != null &&
                            c.ActiveLeaseExpiresAt < now)
                .ToListAsync(ct);

            var candidateIds = expired
                .Select(c => c.ActiveAgentId == c.PrimaryAgentId ? c.BackupAgentId : c.PrimaryAgentId)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            var onlineAgents = candidateIds.Count == 0
                ? new HashSet<Guid>()
                : (await db.Agents.AsNoTracking()
                    .Where(a => candidateIds.Contains(a.Id) && a.DeletedAt == null && a.Status == Discovery.Core.Enums.AgentStatus.Online)
                    .Select(a => a.Id)
                    .ToListAsync(ct)).ToHashSet();

            var changed = false;
            foreach (var cfg in expired)
            {
                var nextAgent = cfg.ActiveAgentId == cfg.PrimaryAgentId
                    ? cfg.BackupAgentId
                    : cfg.PrimaryAgentId;

                if (!nextAgent.HasValue || !onlineAgents.Contains(nextAgent.Value))
                    continue;

                var prev = cfg.ActiveAgentId;
                cfg.ActiveAgentId = nextAgent.Value;
                cfg.ActiveLeaseExpiresAt = now.AddSeconds(90);
                cfg.FailoverGraceUntilUtc = now.AddMinutes(2);
                cfg.UpdatedAt = now;
                changed = true;

                logger.LogWarning(
                    "Network probe failover no site {SiteId}: {Prev} -> {Next} (janela de graça 2 min).",
                    cfg.SiteId, prev, nextAgent.Value);
            }

            if (changed)
                await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "NetworkProbeLeaseMonitorJob falhou.");
        }
    }
}
