using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Avalia a cada 15 min a saúde dos rollouts de patch em anéis (soak time,
/// auto-pause por taxa de falha ou offline pós-reboot, auto-promoção) e
/// reconcilia auto-atribuição de agentes por AgentLabel.
/// </summary>
[DisallowConcurrentExecution]
public sealed class PatchRingEvaluatorJob : IJob
{
    public static readonly JobKey Key = new("patch-ring-evaluator", "patches");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var logger = context.GetLogger<PatchRingEvaluatorJob>();
        var ct = context.CancellationToken;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();

        try
        {
            var now = DateTime.UtcNow;

            var activeRings = await db.PatchRings
                .AsNoTracking()
                .Where(r => r.IsActive)
                .OrderBy(r => r.RingOrder)
                .ToListAsync(ct);

            if (activeRings.Count == 0)
                return;

            // 1. Reconciliar auto-atribuição de agentes (somente quando !PatchRingManualOverride).
            await ReconcileAgentRingAssignmentsAsync(db, activeRings, ct);

            // 1b. Auto-criar rollouts (iniciando no anel 0) para GroupKeys pendentes sem rollout.
            await EnsureRolloutsExistAsync(db, activeRings, now, ct);

            // 2. Avaliar rollouts ativos.
            var rollouts = await db.PatchRingRollouts
                .Where(r => r.Status == PatchRingRolloutStatus.Pending ||
                            r.Status == PatchRingRolloutStatus.Deploying ||
                            r.Status == PatchRingRolloutStatus.Soaking)
                .ToListAsync(ct);

            if (rollouts.Count == 0)
                return;

            var ringById = activeRings.ToDictionary(r => r.Id);

            foreach (var rollout in rollouts)
            {
                if (ct.IsCancellationRequested)
                    break;

                if (!rollout.CurrentRingId.HasValue || !ringById.TryGetValue(rollout.CurrentRingId.Value, out var currentRing))
                    continue;

                var scopedRings = activeRings
                    .Where(r => r.ScopeType == rollout.ScopeType &&
                                r.ClientId == rollout.ClientId &&
                                r.SiteId == rollout.SiteId)
                    .OrderBy(r => r.RingOrder)
                    .ToList();

                var nextRing = scopedRings.FirstOrDefault(r => r.RingOrder > currentRing.RingOrder);

                var updatesInRing = await db.AgentWindowsUpdates
                    .AsNoTracking()
                    .Join(db.Agents.AsNoTracking(), u => u.AgentId, a => a.Id, (u, a) => new { u, a })
                    .Where(x => x.a.DeletedAt == null &&
                                x.a.PatchRingId == currentRing.Id &&
                                x.u.GroupKey == rollout.GroupKey &&
                                x.u.IsPresent)
                    .Select(x => x.u)
                    .ToListAsync(ct);

                var agentIds = updatesInRing.Select(u => u.AgentId).Distinct().ToList();
                var agentsById = await db.Agents
                    .AsNoTracking()
                    .Where(a => agentIds.Contains(a.Id))
                    .ToDictionaryAsync(a => a.Id, ct);

                var eval = PatchRingHealthEvaluator.Evaluate(
                    rollout,
                    new PatchRingHealthEvaluator.RolloutEvaluationInput(
                        updatesInRing, agentsById, currentRing, nextRing, now));

                var previousStatus = rollout.Status;
                var previousRingId = rollout.CurrentRingId;

                rollout.Status = eval.NextStatus;
                rollout.CurrentRingId = eval.NextRingId;
                rollout.EligibleAgents = eval.EligibleAgents;
                rollout.SucceededAgents = eval.SucceededAgents;
                rollout.FailedAgents = eval.FailedAgents;
                rollout.OfflinePostRebootAgents = eval.OfflinePostRebootAgents;
                rollout.SoakStartedAt = eval.SoakStartedAt;
                rollout.SoakEndsAt = eval.SoakEndsAt;
                rollout.PauseReason = eval.PauseReason;
                rollout.UpdatedAt = now;

                if (eval.AuditAction is not null)
                {
                    db.PatchRingRolloutAudits.Add(new PatchRingRolloutAudit
                    {
                        Id = Guid.NewGuid(),
                        RolloutId = rollout.Id,
                        Action = eval.AuditAction,
                        FromStatus = previousStatus,
                        ToStatus = eval.NextStatus,
                        FromRingId = previousRingId,
                        ToRingId = eval.NextRingId,
                        Reason = eval.PauseReason ?? $"Avaliação automática ({eval.AuditAction})",
                        ActorName = "system:patch-ring-evaluator",
                        CreatedAt = now
                    });

                    logger.LogInformation(
                        "Patch ring rollout {RolloutId} ({GroupKey}): {Action} ({From} -> {To})",
                        rollout.Id, rollout.GroupKey, eval.AuditAction, previousStatus, eval.NextStatus);
                }
            }

            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "PatchRingEvaluatorJob falhou.");
        }
    }

    private static async Task ReconcileAgentRingAssignmentsAsync(
        DiscoveryDbContext db,
        IReadOnlyList<PatchRing> activeRings,
        CancellationToken ct)
    {
        var labelIds = activeRings
            .Where(r => r.AutoAssignLabelId.HasValue)
            .Select(r => r.AutoAssignLabelId!.Value)
            .Distinct()
            .ToList();

        var labelTextById = labelIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.AgentLabels
                .AsNoTracking()
                .Where(l => labelIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id, l => l.Label, ct);

        var agents = await db.Agents
            .Where(a => a.DeletedAt == null && !a.PatchRingManualOverride)
            .ToListAsync(ct);

        if (agents.Count == 0)
            return;

        var agentIds = agents.Select(a => a.Id).ToList();
        var agentLabelsMap = await db.AgentLabels
            .AsNoTracking()
            .Where(l => agentIds.Contains(l.AgentId))
            .GroupBy(l => l.AgentId)
            .ToDictionaryAsync(g => g.Key, g => (IReadOnlyCollection<string>)g.Select(x => x.Label).ToList(), ct);

        var siteClientMap = await db.Sites
            .AsNoTracking()
            .ToDictionaryAsync(s => s.Id, s => s.ClientId, ct);

        var changed = false;
        var now = DateTime.UtcNow;

        foreach (var agent in agents)
        {
            siteClientMap.TryGetValue(agent.SiteId, out var clientId);

            // Escolhe o conjunto de anéis mais específico (Site > Client > Global).
            var siteRings = activeRings.Where(r => r.ScopeType == PatchApprovalScopeType.Site && r.SiteId == agent.SiteId).ToList();
            var clientRings = activeRings.Where(r => r.ScopeType == PatchApprovalScopeType.Client && r.ClientId == clientId).ToList();
            var globalRings = activeRings.Where(r => r.ScopeType == PatchApprovalScopeType.Global).ToList();
            var scopedRings = siteRings.Count > 0 ? siteRings : clientRings.Count > 0 ? clientRings : globalRings;

            agentLabelsMap.TryGetValue(agent.Id, out var labels);
            var targetRing = PatchRingHealthEvaluator.SelectDeterministicRingByLabels(
                labels ?? Array.Empty<string>(), scopedRings, labelTextById);

            var targetRingId = targetRing?.Id;
            if (agent.PatchRingId != targetRingId)
            {
                agent.PatchRingId = targetRingId;
                agent.UpdatedAt = now;
                changed = true;
            }
        }

        if (changed)
            await db.SaveChangesAsync(ct);
    }

    private static async Task EnsureRolloutsExistAsync(
        DiscoveryDbContext db,
        IReadOnlyList<PatchRing> activeRings,
        DateTime now,
        CancellationToken ct)
    {
        var globalRing0 = activeRings
            .Where(r => r.ScopeType == PatchApprovalScopeType.Global)
            .OrderBy(r => r.RingOrder)
            .FirstOrDefault();

        if (globalRing0 is null)
            return;

        var pendingKeys = await db.AgentWindowsUpdates
            .AsNoTracking()
            .Where(u => u.IsPresent && u.IsPending && !string.IsNullOrEmpty(u.GroupKey))
            .GroupBy(u => u.GroupKey)
            .Select(g => new { GroupKey = g.Key, Source = g.Select(x => x.Source).FirstOrDefault() })
            .Take(200)
            .ToListAsync(ct);

        if (pendingKeys.Count == 0)
            return;

        var existingKeys = (await db.PatchRingRollouts
            .AsNoTracking()
            .Where(r => r.ScopeType == PatchApprovalScopeType.Global)
            .Select(r => r.GroupKey)
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = false;
        foreach (var item in pendingKeys)
        {
            if (existingKeys.Contains(item.GroupKey))
                continue;

            db.PatchRingRollouts.Add(new PatchRingRollout
            {
                Id = Guid.NewGuid(),
                ScopeType = PatchApprovalScopeType.Global,
                GroupKey = item.GroupKey,
                Source = string.Equals(item.Source, "winget", StringComparison.OrdinalIgnoreCase) ? "winget" : "os",
                CurrentRingId = globalRing0.Id,
                Status = PatchRingRolloutStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now
            });
            added = true;
        }

        if (added)
            await db.SaveChangesAsync(ct);
    }
}
