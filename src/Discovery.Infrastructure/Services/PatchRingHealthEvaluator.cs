using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Avaliação determinística de saúde, promoção e circuit-breaker dos anéis de patch.
/// Isolado do job Quartz para facilitar testes unitários puros e reutilização.
/// </summary>
public static class PatchRingHealthEvaluator
{
    public sealed record RolloutEvaluationInput(
        IReadOnlyList<AgentWindowsUpdate> UpdatesInRing,
        IReadOnlyDictionary<Guid, Agent> AgentsById,
        PatchRing CurrentRing,
        PatchRing? NextRing,
        DateTime NowUtc);

    public sealed record RolloutEvaluationResult(
        string NextStatus,
        Guid? NextRingId,
        int EligibleAgents,
        int SucceededAgents,
        int FailedAgents,
        int OfflinePostRebootAgents,
        DateTime? SoakStartedAt,
        DateTime? SoakEndsAt,
        string? PauseReason,
        string? AuditAction);

    public static RolloutEvaluationResult Evaluate(
        PatchRingRollout rollout,
        RolloutEvaluationInput input)
    {
        var eligible = input.UpdatesInRing.Select(u => u.AgentId).Distinct().ToList();
        var eligibleCount = eligible.Count;

        var succeeded = input.UpdatesInRing
            .Where(u => u.IsInstalled || u.Status == PatchUpdateStatus.Installed)
            .Select(u => u.AgentId)
            .Distinct()
            .Count();

        // Exclui falhas transient ainda dentro do backoff para não disparar falso-positivo.
        var failed = input.UpdatesInRing
            .Where(u => u.Status == PatchUpdateStatus.Failed &&
                        !(string.Equals(u.FailureClass, PatchFailureClassifier.Transient, StringComparison.OrdinalIgnoreCase) &&
                          u.AttemptCount < PatchFailureClassifier.MaxTransientAttempts &&
                          u.NextAttemptAt.HasValue && u.NextAttemptAt.Value > input.NowUtc) &&
                        !string.Equals(u.FailureClass, "deferred_app_in_use", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(u.FailureClass, "user_scope_skipped", StringComparison.OrdinalIgnoreCase))
            .Select(u => u.AgentId)
            .Distinct()
            .Count();

        var offlinePostReboot = 0;
        var postRebootThreshold = TimeSpan.FromMinutes(Math.Max(1, input.CurrentRing.PostRebootOfflineMinutes));
        var twoHoursAgo = input.NowUtc.AddHours(-2);

        foreach (var update in input.UpdatesInRing)
        {
            var installRef = update.InstalledAt ?? update.InstallStartedAt;
            if (!installRef.HasValue || installRef.Value < twoHoursAgo)
                continue;

            if (input.AgentsById.TryGetValue(update.AgentId, out var agent) &&
                agent.Status == AgentStatus.Offline &&
                agent.LastSeenAt.HasValue &&
                (input.NowUtc - agent.LastSeenAt.Value) > postRebootThreshold)
            {
                offlinePostReboot++;
            }
        }

        // Kill-switch ou pausa manual do operador não é sobrescrita automaticamente.
        if (rollout.Status is PatchRingRolloutStatus.Killed or PatchRingRolloutStatus.PausedByOperator)
        {
            return new RolloutEvaluationResult(
                rollout.Status, rollout.CurrentRingId, eligibleCount, succeeded, failed, offlinePostReboot,
                rollout.SoakStartedAt, rollout.SoakEndsAt, rollout.PauseReason, null);
        }

        // Circuit-breaker: host offline pós-reboot.
        if (input.CurrentRing.AutoPauseOnBreach && offlinePostReboot > 0)
        {
            return new RolloutEvaluationResult(
                PatchRingRolloutStatus.PausedByHealth,
                rollout.CurrentRingId,
                eligibleCount, succeeded, failed, offlinePostReboot,
                rollout.SoakStartedAt, rollout.SoakEndsAt,
                $"Auto-pause: {offlinePostReboot} agente(s) offline há mais de {input.CurrentRing.PostRebootOfflineMinutes} min pós-reboot.",
                "auto_pause_offline_post_reboot");
        }

        // Circuit-breaker: taxa de falha acima do limite do anel.
        if (input.CurrentRing.AutoPauseOnBreach && eligibleCount > 0 && failed > 0)
        {
            var failureRate = (decimal)failed * 100m / eligibleCount;
            if (failureRate > input.CurrentRing.MaxFailureRatePercent)
            {
                return new RolloutEvaluationResult(
                    PatchRingRolloutStatus.PausedByHealth,
                    rollout.CurrentRingId,
                    eligibleCount, succeeded, failed, offlinePostReboot,
                    rollout.SoakStartedAt, rollout.SoakEndsAt,
                    $"Auto-pause: taxa de falha {failureRate:F1}% excede limite de {input.CurrentRing.MaxFailureRatePercent:F1}%.",
                    "auto_pause_failure_rate");
            }
        }

        var soakStarted = rollout.SoakStartedAt;
        var soakEnds = rollout.SoakEndsAt;

        // Se todos elegíveis terminaram (ou ao menos 1 sucesso e 0 pendentes instalando), inicia soak.
        if (rollout.Status is PatchRingRolloutStatus.Pending or PatchRingRolloutStatus.Deploying)
        {
            if (succeeded > 0 && succeeded + failed >= eligibleCount && eligibleCount > 0)
            {
                soakStarted ??= input.NowUtc;
                soakEnds ??= soakStarted.Value.AddHours(Math.Max(0, input.CurrentRing.SoakHours));
                return new RolloutEvaluationResult(
                    PatchRingRolloutStatus.Soaking,
                    rollout.CurrentRingId,
                    eligibleCount, succeeded, failed, offlinePostReboot,
                    soakStarted, soakEnds, null, "enter_soak");
            }
            return new RolloutEvaluationResult(
                PatchRingRolloutStatus.Deploying,
                rollout.CurrentRingId,
                eligibleCount, succeeded, failed, offlinePostReboot,
                soakStarted, soakEnds, null, null);
        }

        // Avalia conclusão do soak time.
        if (rollout.Status == PatchRingRolloutStatus.Soaking && soakEnds.HasValue && soakEnds.Value <= input.NowUtc)
        {
            if (input.NextRing is null)
            {
                return new RolloutEvaluationResult(
                    PatchRingRolloutStatus.Promoted,
                    rollout.CurrentRingId,
                    eligibleCount, succeeded, failed, offlinePostReboot,
                    soakStarted, soakEnds, null, "completed_final_ring");
            }

            if (input.NextRing.RequireManualPromotion)
            {
                return new RolloutEvaluationResult(
                    PatchRingRolloutStatus.AwaitingManualGate,
                    input.NextRing.Id,
                    eligibleCount, succeeded, failed, offlinePostReboot,
                    soakStarted, soakEnds,
                    $"Aguardando aprovação manual para promover ao anel '{input.NextRing.Name}'.",
                    "awaiting_manual_gate");
            }

            return new RolloutEvaluationResult(
                PatchRingRolloutStatus.Deploying,
                input.NextRing.Id,
                eligibleCount, succeeded, failed, offlinePostReboot,
                null, null, null, "auto_promote");
        }

        return new RolloutEvaluationResult(
            rollout.Status, rollout.CurrentRingId, eligibleCount, succeeded, failed, offlinePostReboot,
            soakStarted, soakEnds, rollout.PauseReason, null);
    }

    /// <summary>
    /// Resolve de forma determinística o único anel de um agente a partir das labels,
    /// escolhendo sempre o menor <see cref="PatchRing.RingOrder"/>.
    /// </summary>
    public static PatchRing? SelectDeterministicRingByLabels(
        IReadOnlyCollection<string> agentLabels,
        IReadOnlyList<PatchRing> activeRings,
        IReadOnlyDictionary<Guid, string> labelTextById)
    {
        if (agentLabels.Count == 0 || activeRings.Count == 0)
            return activeRings.FirstOrDefault(r => r.IsDefault);

        var matched = activeRings
            .Where(r => r.AutoAssignLabelId.HasValue &&
                        labelTextById.TryGetValue(r.AutoAssignLabelId.Value, out var labelText) &&
                        agentLabels.Any(al => string.Equals(al, labelText, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(r => r.RingOrder)
            .FirstOrDefault();

        return matched ?? activeRings.FirstOrDefault(r => r.IsDefault);
    }
}
