using Discovery.Core.Cqrs.Patches;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Resolve o estado efetivo de aprovação de cada atualização de um agente:
///
/// 1. Regras explícitas (patch_approvals) por escopo Agent → Site → Client →
///    Global; a mais específica vence e, em empate, Deny vence Approve.
/// 2. Sem regra explícita, a política aplicável (Site → Client → Global) pode
///    auto-aprovar por severidade/classificação.
/// 3. Caso contrário: Unknown ("aguardando aprovação").
///
/// O resultado é denormalizado em approval_state/approval_source/status para
/// que filtros e contadores de frota não precisem de joins caros.
/// </summary>
public sealed class PatchApprovalResolver(DiscoveryDbContext db) : IPatchApprovalResolver
{
    public async Task<int> RecomputeForAgentAsync(Guid agentId, CancellationToken ct = default)
    {
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(item => item.Id == agentId, ct);
        if (agent is null)
            return 0;

        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(item => item.Id == agent.SiteId, ct);
        if (site is null)
            return 0;

        return await RecomputeForAgentAsync(agentId, site.Id, site.ClientId, ct);
    }

    public async Task<int> RecomputeForAgentAsync(Guid agentId, Guid siteId, Guid clientId, CancellationToken ct = default)
    {
        var approvals = await db.PatchApprovals
            .AsNoTracking()
            .Where(rule =>
                rule.ScopeType == PatchApprovalScopeType.Global ||
                (rule.ScopeType == PatchApprovalScopeType.Client && rule.ClientId == clientId) ||
                (rule.ScopeType == PatchApprovalScopeType.Site && rule.SiteId == siteId) ||
                (rule.ScopeType == PatchApprovalScopeType.Agent && rule.AgentId == agentId))
            .ToListAsync(ct);

        var policies = await db.PatchPolicies
            .AsNoTracking()
            .Where(policy =>
                policy.ScopeType == PatchApprovalScopeType.Global ||
                (policy.ScopeType == PatchApprovalScopeType.Client && policy.ClientId == clientId) ||
                (policy.ScopeType == PatchApprovalScopeType.Site && policy.SiteId == siteId))
            .ToListAsync(ct);

        var effectivePolicy = policies
            .OrderByDescending(policy => (int)policy.ScopeType)
            .FirstOrDefault();

        var rows = await db.AgentWindowsUpdates
            .Where(update => update.AgentId == agentId && update.IsPresent)
            .ToListAsync(ct);

        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(item => item.Id == agentId, ct);
        PatchRing? effectiveRing = null;
        if (agent?.PatchRingId is Guid ringId)
        {
            effectiveRing = await db.PatchRings.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == ringId && r.IsActive, ct);
        }
        else
        {
            effectiveRing = await db.PatchRings.AsNoTracking()
                .Where(r => r.IsActive && r.IsDefault &&
                            (r.ScopeType == PatchApprovalScopeType.Global ||
                             (r.ScopeType == PatchApprovalScopeType.Client && r.ClientId == clientId) ||
                             (r.ScopeType == PatchApprovalScopeType.Site && r.SiteId == siteId)))
                .OrderByDescending(r => (int)r.ScopeType)
                .FirstOrDefaultAsync(ct);
        }

        var pins = await db.PatchPackagePins
            .AsNoTracking()
            .Where(p =>
                p.ScopeType == PatchApprovalScopeType.Global ||
                (p.ScopeType == PatchApprovalScopeType.Client && p.ClientId == clientId) ||
                (p.ScopeType == PatchApprovalScopeType.Site && p.SiteId == siteId) ||
                (p.ScopeType == PatchApprovalScopeType.Agent && p.AgentId == agentId))
            .ToListAsync(ct);

        var groupKeys = rows.Select(r => r.GroupKey).Distinct().ToList();
        var rollouts = groupKeys.Count == 0
            ? []
            : await db.PatchRingRollouts
                .AsNoTracking()
                .Where(r => groupKeys.Contains(r.GroupKey) &&
                            (r.ScopeType == PatchApprovalScopeType.Global ||
                             (r.ScopeType == PatchApprovalScopeType.Client && r.ClientId == clientId) ||
                             (r.ScopeType == PatchApprovalScopeType.Site && r.SiteId == siteId)))
                .ToListAsync(ct);

        return await ApplyAsync(agentId, rows, approvals, effectivePolicy, effectiveRing, pins, rollouts, ct);
    }

    public async Task<int> RecomputeForGroupKeyAsync(string groupKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupKey))
            return 0;

        var agentIds = await db.AgentWindowsUpdates
            .AsNoTracking()
            .Where(update => update.GroupKey == groupKey && update.IsPresent)
            .Select(update => update.AgentId)
            .Distinct()
            .ToListAsync(ct);

        var total = 0;
        foreach (var agentId in agentIds)
            total += await RecomputeForAgentAsync(agentId, ct);
        return total;
    }

    /// <summary>
    /// Recalcula o escopo. Mudanças de política afetam apenas agentes COM
    /// pendências — varrer a frota inteira na hora do save estourava o tempo de
    /// resposta. O job diário de manutenção reconcilia o restante.
    /// </summary>
    public async Task<int> RecomputeForScopeAsync(
        PatchApprovalScopeType scopeType,
        Guid? scopeId,
        CancellationToken ct = default)
    {
        Guid? clientId = null;
        Guid? siteId = null;
        Guid? agentId = null;

        switch (scopeType)
        {
            case PatchApprovalScopeType.Agent:
                agentId = scopeId;
                break;
            case PatchApprovalScopeType.Site:
                siteId = scopeId;
                break;
            case PatchApprovalScopeType.Client:
                clientId = scopeId;
                break;
            case PatchApprovalScopeType.Global:
                break;
        }

        if (scopeType == PatchApprovalScopeType.Agent)
            return agentId.HasValue ? await RecomputeForAgentAsync(agentId.Value, ct) : 0;

        const int maxAgentsPerRun = 1000;
        // Restringe ao escopo via o mesmo join de frota (inclui filtro de agente
        // deletado e client/site).
        var scopedAgentIds = await db.AgentWindowsUpdates
            .AsNoTracking()
            .Where(update => update.IsPresent && update.IsPending)
            .Join(db.Agents.AsNoTracking(), update => update.AgentId, agent => agent.Id,
                (update, agent) => new { update, agent })
            .Join(db.Sites.AsNoTracking(), pair => pair.agent.SiteId, site => site.Id,
                (pair, site) => new { pair.update, pair.agent, site })
            .Where(pair => pair.agent.DeletedAt == null &&
                           (clientId == null || pair.site.ClientId == clientId) &&
                           (siteId == null || pair.site.Id == siteId))
            .Select(pair => pair.update.AgentId)
            .Distinct()
            .Take(maxAgentsPerRun)
            .ToListAsync(ct);

        var total = 0;
        foreach (var id in scopedAgentIds)
            total += await RecomputeForAgentAsync(id, ct);
        return total;
    }

    /// <summary>
    /// Recalcula os contadores do snapshot do agente (rollup da aba
    /// "Atualizações" e do dashboard).
    ///
    /// Origem de terceiros (D22): quando a política efetiva do agente NÃO inclui
    /// "third_party", as linhas choco/winget não contam — os contadores do
    /// snapshot precisam medir o MESMO universo que as listas da frota (que já
    /// filtram a origem), senão a aba anunciaria "12 pendentes" para uma tabela
    /// que mostra 1.
    /// </summary>
    public async Task RefreshSnapshotCountsAsync(Guid agentId, CancellationToken ct = default)
    {
        var policy = await Cqrs.Patches.PatchThirdPartyVisibility.GetEffectivePolicyForAgentAsync(db, agentId, ct);
        await RefreshSnapshotCountsCoreAsync(agentId, policy, ct);
    }

    private async Task RefreshSnapshotCountsCoreAsync(Guid agentId, PatchPolicy? effectivePolicy, CancellationToken ct)
    {
        var countsQuery = db.AgentWindowsUpdates
            .AsNoTracking()
            .Where(update => update.AgentId == agentId && update.IsPresent);

        if (!PatchSourcePolicy.AllowsThirdParty(effectivePolicy?.Sources))
            countsQuery = countsQuery.Where(update =>
                update.Source == null ||
                (update.Source != "choco" && update.Source != "winget"));

        var counts = await countsQuery
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Pending = group.Count(update => update.IsPending),
                Installed = group.Count(update => update.IsInstalled),
                Denied = group.Count(update => update.IsPending &&
                    update.ApprovalState == PatchApprovalState.Denied)
            })
            .FirstOrDefaultAsync(ct);

        var snapshot = await db.AgentWindowsUpdateSnapshots
            .FirstOrDefaultAsync(item => item.AgentId == agentId, ct);
        if (snapshot is null)
        {
            snapshot = new AgentWindowsUpdateSnapshot { AgentId = agentId };
            db.AgentWindowsUpdateSnapshots.Add(snapshot);
        }

        snapshot.PendingCount = counts?.Pending ?? 0;
        snapshot.InstalledCount = counts?.Installed ?? 0;
        snapshot.DeniedCount = counts?.Denied ?? 0;
        snapshot.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task<int> ApplyAsync(
        Guid agentId,
        IReadOnlyList<AgentWindowsUpdate> rows,
        IReadOnlyList<PatchApproval> approvals,
        PatchPolicy? policy,
        PatchRing? effectiveRing,
        IReadOnlyList<PatchPackagePin> pins,
        IReadOnlyList<PatchRingRollout> rollouts,
        CancellationToken ct)
    {
        var changed = 0;
        var now = DateTime.UtcNow;

        foreach (var row in rows)
        {
            var (state, source) = ResolveApproval(row, approvals, policy, effectiveRing, pins, rollouts, now);
            var status = ResolveStatus(row, state);

            if (row.ApprovalState == state && row.ApprovalSource == source && row.Status == status)
                continue;

            row.ApprovalState = state;
            row.ApprovalSource = source;
            row.Status = status;
            row.UpdatedAt = now;
            changed++;
        }

        if (changed > 0)
            await db.SaveChangesAsync(ct);
        else
            return 0;

        await RefreshSnapshotCountsCoreAsync(agentId, policy, ct);
        return changed;
    }

    private static (PatchApprovalState State, string? Source) ResolveApproval(
        AgentWindowsUpdate update,
        IReadOnlyList<PatchApproval> approvals,
        PatchPolicy? policy,
        PatchRing? effectiveRing,
        IReadOnlyList<PatchPackagePin> pins,
        IReadOnlyList<PatchRingRollout> rollouts,
        DateTime now)
    {
        var candidates = approvals
            .Where(rule => string.Equals(rule.UpdateKey, update.GroupKey, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(rule => (int)rule.ScopeType)
            .ThenByDescending(rule => rule.UpdatedAt)
            .ThenBy(rule => rule.Action == PatchApprovalActionType.Deny ? 0 : 1)
            .ToList();

        var winner = candidates.FirstOrDefault();
        if (winner is not null)
        {
            return winner.Action == PatchApprovalActionType.Deny
                ? (PatchApprovalState.Denied, "rule")
                : (PatchApprovalState.Approved, "rule");
        }

        // Pin de pacote Winget bloqueia auto-aprovação no escopo.
        if (pins.Any(p =>
                string.Equals(p.PackageId, update.UpdateKey, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.PackageId, update.GroupKey, StringComparison.OrdinalIgnoreCase)))
        {
            return (PatchApprovalState.Unknown, "pin");
        }

        // Kill-switch global/escopo bloqueia auto-aprovação.
        var matchingRollout = rollouts
            .Where(r => string.Equals(r.GroupKey, update.GroupKey, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => (int)r.ScopeType)
            .FirstOrDefault();

        if (matchingRollout is not null &&
            matchingRollout.Status is PatchRingRolloutStatus.Killed or PatchRingRolloutStatus.PausedByHealth or PatchRingRolloutStatus.PausedByOperator)
        {
            return (PatchApprovalState.Unknown, "ring_paused");
        }

        // Auto-aprovação por política passa antes pelo gate de deferral por
        // idade de publicação (D09). Regras explícitas acima NÃO são afetadas:
        // aprovação manual do operador vence o deferral por decisão de produto.
        if (policy is not null && AutoApproveMatches(update, policy))
        {
            var effectiveDeferralDays = effectiveRing?.DeferralDays ?? policy.DeferralDays;

            // Deferral por idade só se aplica a update de OS: apps de terceiros
            // raramente têm data de publicação no inventário, e aplicar o gate
            // fail-closed (D09) os reteria para sempre. Para terceiros, o
            // controle é o duplo consentimento (D22) — já checado acima.
            if (!PatchSourcePolicy.IsThirdPartySource(update.Source) &&
                !IsDeferralSatisfied(update, effectiveDeferralDays, now))
                return (PatchApprovalState.Unknown, null);

            // Gate de promoção do anel para ring_order > 0.
            if (effectiveRing is not null && effectiveRing.RingOrder > 0)
            {
                var ringReleased = matchingRollout is not null &&
                                   (matchingRollout.Status == PatchRingRolloutStatus.Promoted ||
                                    (matchingRollout.CurrentRingId == effectiveRing.Id &&
                                     matchingRollout.Status is PatchRingRolloutStatus.Deploying or PatchRingRolloutStatus.Soaking));
                if (!ringReleased)
                    return (PatchApprovalState.Unknown, "ring_gate");
            }

            return (PatchApprovalState.AutoApproved, effectiveRing is not null ? $"ring:{effectiveRing.Name}" : "policy");
        }

        return (PatchApprovalState.Unknown, null);
    }

    /// <summary>
    /// Gate de deferral por idade de publicação (decisão D09, fail-closed).
    ///
    /// Com <c>DeferralDays &gt; 0</c>, o update só pode ser AUTO-aprovado pela
    /// política depois de <c>PublishedAt + DeferralDays</c>. Antes disso ele
    /// permanece Unknown ("aguardando aprovação"): a frota segura o patch recém
    /// publicado até o mercado sinalizar estabilidade, e o operador ainda pode
    /// aprovar manualmente se quiser antecipar.
    ///
    /// FAIL-CLOSED: sem <c>PublishedAt</c> não há como provar a idade do update,
    /// então ele NÃO é auto-aprovado (retorna false). Preferimos reter demais a
    /// aprovar pela política um patch de idade desconhecida.
    ///
    /// Aprovação manual explícita (linha em <c>patch_approvals</c> com
    /// <c>Action = Approve</c>) continua vencendo o deferral: esse caminho é
    /// resolvido antes, no bloco de regras explícitas de <see cref="ResolveApproval"/>,
    /// porque o operador decidiu conscientemente sobre aquele update.
    ///
    /// <c>DeferralDays &lt;= 0</c> = sem deferral (comportamento anterior).
    /// </summary>
    private static bool IsDeferralSatisfied(AgentWindowsUpdate update, int deferralDays, DateTime now)
    {
        if (deferralDays <= 0)
            return true;

        if (!update.PublishedAt.HasValue)
            return false;

        return update.PublishedAt.Value.AddDays(deferralDays) <= now;
    }

    private static bool AutoApproveMatches(
        AgentWindowsUpdate update,
        PatchPolicy policy)
    {
        // Consentimento de ORIGEM (WU-19/WU-20, D22): app de terceiros só é
        // auto-aprovado com duplo consentimento; update de OS respeita "os".
        // Aprovação MANUAL continua possível para qualquer origem (operador
        // decide caso a caso), mas sem consentimento não há automação.
        if (PatchSourcePolicy.IsWaaSFeatureSource(update.Source))
            return false;

        if (PatchSourcePolicy.IsThirdPartySource(update.Source))
        {
            if (!PatchSourcePolicy.ThirdPartyConsented(policy.Sources, policy.AllowThirdPartyApps))
                return false;
            // O gerenciador de pacote (choco/winget) e o download direto validam
            // o próprio artefato: não há catálogo curado como pré-requisito.
        }
        else if (!PatchSourcePolicy.AllowsOs(policy.Sources))
        {
            return false;
        }

        // Updates opcionais/previas nao devem ser auto-aprovados apenas por
        // severidade generica: exigem classificacao explicita ou aprovacao manual.
        if (!update.IsOptional)
        {
            var severities = PatchJson.ParseStringArray(policy.AutoApproveSeverities);
            if (severities.Count > 0 && !string.IsNullOrWhiteSpace(update.Severity) &&
                severities.Any(value => string.Equals(value, update.Severity, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        var classifications = PatchJson.ParseStringArray(policy.AutoApproveClassifications);
        if (classifications.Count > 0 && !string.IsNullOrWhiteSpace(update.Classification) &&
            classifications.Any(value =>
                string.Equals(value, update.Classification, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static PatchUpdateStatus ResolveStatus(AgentWindowsUpdate update, PatchApprovalState state)
    {
        if (update.IsInstalled)
            return PatchUpdateStatus.Installed;

        if (update.Status == PatchUpdateStatus.Installing && state != PatchApprovalState.Denied)
            return PatchUpdateStatus.Installing;

        // Falha recente não pode ser "apagada" pelo recálculo de aprovação: o
        // operador precisa ver o erro até o próximo scan/retentativa.
        if (update.Status == PatchUpdateStatus.Failed && state != PatchApprovalState.Denied)
            return PatchUpdateStatus.Failed;

        return state switch
        {
            PatchApprovalState.Denied => PatchUpdateStatus.Denied,
            PatchApprovalState.Approved or PatchApprovalState.AutoApproved => PatchUpdateStatus.Approved,
            _ => PatchUpdateStatus.Pending
        };
    }

}
