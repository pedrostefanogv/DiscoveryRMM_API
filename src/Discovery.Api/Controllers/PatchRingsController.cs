using System.Security.Claims;
using Discovery.Api.Filters;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

/// <summary>
/// Patch Management em Anéis (Onda 1): CRUD de anéis, atribuição em lote de agentes,
/// acompanhamento de rollouts (soak/health gate), ações operacionais auditadas
/// (promote/pause/resume/kill-switch) e pins de pacotes Winget.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/patches/rings")]
[RequirePermission(ResourceType.Patches, ActionType.View, ScopeSource.AccessList)]
public sealed class PatchRingsController(
    DiscoveryDbContext db,
    IScopeContext scopeContext) : ControllerBase
{
    public sealed record UpsertRingRequest(
        PatchApprovalScopeType ScopeType = PatchApprovalScopeType.Global,
        Guid? ClientId = null,
        Guid? SiteId = null,
        string Name = "",
        int RingOrder = 0,
        bool IsDefault = false,
        int DeferralDays = 0,
        int SoakHours = 48,
        decimal MaxFailureRatePercent = 5.0m,
        int PostRebootOfflineMinutes = 30,
        bool AutoPauseOnBreach = true,
        bool RequireManualPromotion = false,
        string? MaintenanceWindowOverrideJson = null,
        PatchRebootPolicy? RebootPolicyOverride = null,
        Guid? AutoAssignLabelId = null,
        bool IsActive = true);

    public sealed record AssignAgentsRequest(
        IReadOnlyList<Guid> AgentIds,
        Guid? RingId,
        bool ManualOverride = true);

    public sealed record RolloutActionRequest(string Reason);

    public sealed record KillSwitchRequest(
        string GroupKey,
        string Reason,
        PatchApprovalScopeType ScopeType = PatchApprovalScopeType.Global,
        Guid? ClientId = null,
        Guid? SiteId = null);

    public sealed record CreatePinRequest(
        PatchApprovalScopeType ScopeType = PatchApprovalScopeType.Global,
        Guid? ClientId = null,
        Guid? SiteId = null,
        Guid? AgentId = null,
        string PackageId = "",
        string? PinnedVersion = null,
        string Reason = "");

    // ── Anéis ──────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> ListRings(
        [FromQuery] PatchApprovalScopeType? scopeType = null,
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.View);
        var query = db.PatchRings.AsNoTracking();

        if (!access.HasGlobalAccess)
        {
            query = query.Where(r =>
                r.ScopeType == PatchApprovalScopeType.Global ||
                (r.ClientId.HasValue && access.AllowedClientIds.Contains(r.ClientId.Value)));
        }

        if (scopeType.HasValue)
            query = query.Where(r => r.ScopeType == scopeType.Value);
        if (clientId.HasValue)
            query = query.Where(r => r.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(r => r.SiteId == siteId.Value);

        var rings = await query.OrderBy(r => r.ScopeType).ThenBy(r => r.RingOrder).ToListAsync(ct);

        var agentCounts = await db.Agents.AsNoTracking()
            .Where(a => a.DeletedAt == null && a.PatchRingId != null)
            .Join(db.Sites.AsNoTracking(), a => a.SiteId, s => s.Id, (a, s) => new { a.PatchRingId, s.ClientId })
            .Where(x => access.HasGlobalAccess || access.AllowedClientIds.Contains(x.ClientId))
            .GroupBy(x => x.PatchRingId!.Value)
            .Select(g => new { RingId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.RingId, x => x.Count, ct);

        return Ok(rings.Select(r => new
        {
            r.Id,
            r.ScopeType,
            r.ClientId,
            r.SiteId,
            r.Name,
            r.RingOrder,
            r.IsDefault,
            r.DeferralDays,
            r.SoakHours,
            r.MaxFailureRatePercent,
            r.PostRebootOfflineMinutes,
            r.AutoPauseOnBreach,
            r.RequireManualPromotion,
            r.MaintenanceWindowOverrideJson,
            r.RebootPolicyOverride,
            r.AutoAssignLabelId,
            r.IsActive,
            agentCount = agentCounts.GetValueOrDefault(r.Id, 0),
            r.CreatedAt,
            r.UpdatedAt
        }));
    }

    [HttpPost]
    [RequirePermission(ResourceType.Patches, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateRing([FromBody] UpsertRingRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { error = "Nome do anel é obrigatório." });

        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.Edit);
        if (!await CanAccessScopeAsync(access, request.ScopeType, request.ClientId, request.SiteId, ct))
            return Forbid();

        var now = DateTime.UtcNow;
        var ring = new PatchRing
        {
            Id = Guid.NewGuid(),
            ScopeType = request.ScopeType,
            ClientId = request.ClientId,
            SiteId = request.SiteId,
            Name = request.Name.Trim(),
            RingOrder = request.RingOrder,
            IsDefault = request.IsDefault,
            DeferralDays = Math.Max(0, request.DeferralDays),
            SoakHours = Math.Max(0, request.SoakHours),
            MaxFailureRatePercent = Math.Clamp(request.MaxFailureRatePercent, 0m, 100m),
            PostRebootOfflineMinutes = Math.Max(1, request.PostRebootOfflineMinutes),
            AutoPauseOnBreach = request.AutoPauseOnBreach,
            RequireManualPromotion = request.RequireManualPromotion,
            MaintenanceWindowOverrideJson = request.MaintenanceWindowOverrideJson,
            RebootPolicyOverride = request.RebootPolicyOverride,
            AutoAssignLabelId = request.AutoAssignLabelId,
            IsActive = request.IsActive,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.PatchRings.Add(ring);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(ListRings), new { id = ring.Id }, ring);
    }

    [HttpPut("{id:guid}")]
    [RequirePermission(ResourceType.Patches, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateRing(Guid id, [FromBody] UpsertRingRequest request, CancellationToken ct = default)
    {
        var ring = await db.PatchRings.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (ring is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.Edit);
        if (!await CanAccessScopeAsync(access, ring.ScopeType, ring.ClientId, ring.SiteId, ct))
            return Forbid();

        ring.Name = string.IsNullOrWhiteSpace(request.Name) ? ring.Name : request.Name.Trim();
        ring.RingOrder = request.RingOrder;
        ring.IsDefault = request.IsDefault;
        ring.DeferralDays = Math.Max(0, request.DeferralDays);
        ring.SoakHours = Math.Max(0, request.SoakHours);
        ring.MaxFailureRatePercent = Math.Clamp(request.MaxFailureRatePercent, 0m, 100m);
        ring.PostRebootOfflineMinutes = Math.Max(1, request.PostRebootOfflineMinutes);
        ring.AutoPauseOnBreach = request.AutoPauseOnBreach;
        ring.RequireManualPromotion = request.RequireManualPromotion;
        ring.MaintenanceWindowOverrideJson = request.MaintenanceWindowOverrideJson;
        ring.RebootPolicyOverride = request.RebootPolicyOverride;
        ring.AutoAssignLabelId = request.AutoAssignLabelId;
        ring.IsActive = request.IsActive;
        ring.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ok(ring);
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Patches, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteRing(Guid id, CancellationToken ct = default)
    {
        var ring = await db.PatchRings.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (ring is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.Edit);
        if (!await CanAccessScopeAsync(access, ring.ScopeType, ring.ClientId, ring.SiteId, ct))
            return Forbid();

        db.PatchRings.Remove(ring);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("assign-agents")]
    [RequirePermission(ResourceType.Patches, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> AssignAgents([FromBody] AssignAgentsRequest request, CancellationToken ct = default)
    {
        if (request.AgentIds is null || request.AgentIds.Count == 0)
            return BadRequest(new { error = "Informe ao menos um agente." });

        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.Edit);
        if (request.RingId.HasValue && !await db.PatchRings.AnyAsync(r => r.Id == request.RingId.Value, ct))
            return NotFound(new { error = "Anel não encontrado." });

        var agents = await db.Agents
            .Where(a => request.AgentIds.Contains(a.Id) && a.DeletedAt == null)
            .Join(db.Sites.AsNoTracking(), a => a.SiteId, s => s.Id, (a, s) => new { a, s.ClientId })
            .Where(x => access.HasGlobalAccess || access.AllowedClientIds.Contains(x.ClientId))
            .Select(x => x.a)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        foreach (var agent in agents)
        {
            agent.PatchRingId = request.RingId;
            agent.PatchRingManualOverride = request.ManualOverride && request.RingId.HasValue;
            agent.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return Ok(new { updated = agents.Count });
    }

    // ── Rollouts & Kill-Switch ─────────────────────────────────────────────

    [HttpGet("rollouts")]
    public async Task<IActionResult> ListRollouts(
        [FromQuery] string? status = null,
        [FromQuery] string? source = null,
        [FromQuery] PatchApprovalScopeType? scopeType = null,
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.View);
        var query = db.PatchRingRollouts.AsNoTracking();

        if (!access.HasGlobalAccess)
        {
            query = query.Where(r =>
                r.ScopeType == PatchApprovalScopeType.Global ||
                (r.ClientId.HasValue && access.AllowedClientIds.Contains(r.ClientId.Value)));
        }

        if (scopeType.HasValue)
            query = query.Where(r => r.ScopeType == scopeType.Value);
        if (clientId.HasValue)
            query = query.Where(r => r.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(r => r.SiteId == siteId.Value);
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(r => r.Status == status);
        if (!string.IsNullOrWhiteSpace(source))
            query = query.Where(r => r.Source == source);

        var items = await query.OrderByDescending(r => r.UpdatedAt).Take(200).ToListAsync(ct);
        var ringIds = items.Where(i => i.CurrentRingId.HasValue).Select(i => i.CurrentRingId!.Value).Distinct().ToList();
        var rings = ringIds.Count == 0
            ? new Dictionary<Guid, (string Name, int Order)>()
            : await db.PatchRings.AsNoTracking()
                .Where(r => ringIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => (r.Name, r.RingOrder), ct);

        return Ok(items.Select(i => new
        {
            i.Id,
            i.ScopeType,
            i.ClientId,
            i.SiteId,
            i.GroupKey,
            i.Source,
            i.CurrentRingId,
            currentRingName = i.CurrentRingId.HasValue && rings.TryGetValue(i.CurrentRingId.Value, out var rn) ? rn.Name : null,
            currentRingOrder = i.CurrentRingId.HasValue && rings.TryGetValue(i.CurrentRingId.Value, out var ro) ? (int?)ro.Item2 : null,
            i.Status,
            i.SoakStartedAt,
            i.SoakEndsAt,
            i.EligibleAgents,
            i.SucceededAgents,
            i.FailedAgents,
            i.OfflinePostRebootAgents,
            i.PauseReason,
            i.UpdatedBy,
            i.CreatedAt,
            i.UpdatedAt
        }));
    }

    [HttpGet("rollouts/audits")]
    public async Task<IActionResult> ListRolloutAudits(
        [FromQuery] Guid? rolloutId = null,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.View);
        var query = db.PatchRingRolloutAudits.AsNoTracking();

        if (!access.HasGlobalAccess)
        {
            var allowedRolloutIds = db.PatchRingRollouts.AsNoTracking()
                .Where(r => r.ScopeType == PatchApprovalScopeType.Global ||
                            (r.ClientId.HasValue && access.AllowedClientIds.Contains(r.ClientId.Value)))
                .Select(r => r.Id);
            query = query.Where(a => allowedRolloutIds.Contains(a.RolloutId));
        }

        if (rolloutId.HasValue)
            query = query.Where(a => a.RolloutId == rolloutId.Value);

        return Ok(await query.OrderByDescending(a => a.CreatedAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct));
    }

    [HttpPost("rollouts/{id:guid}/promote")]
    [RequirePermission(ResourceType.Patches, ActionType.Execute, ScopeSource.AccessList)]
    public Task<IActionResult> PromoteRollout(Guid id, [FromBody] RolloutActionRequest request, CancellationToken ct = default)
        => TransitionRolloutAsync(id, request, "manual_promote", ct);

    [HttpPost("rollouts/{id:guid}/pause")]
    [RequirePermission(ResourceType.Patches, ActionType.Execute, ScopeSource.AccessList)]
    public Task<IActionResult> PauseRollout(Guid id, [FromBody] RolloutActionRequest request, CancellationToken ct = default)
        => TransitionRolloutAsync(id, request, "manual_pause", ct);

    [HttpPost("rollouts/{id:guid}/resume")]
    [RequirePermission(ResourceType.Patches, ActionType.Execute, ScopeSource.AccessList)]
    public Task<IActionResult> ResumeRollout(Guid id, [FromBody] RolloutActionRequest request, CancellationToken ct = default)
        => TransitionRolloutAsync(id, request, "manual_resume", ct);

    [HttpPost("kill-switch")]
    [RequirePermission(ResourceType.Patches, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> KillSwitch([FromBody] KillSwitchRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.GroupKey) || string.IsNullOrWhiteSpace(request.Reason))
            return BadRequest(new { error = "GroupKey e Reason são obrigatórios para Kill-Switch." });

        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.Execute);
        if (!await CanAccessScopeAsync(access, request.ScopeType, request.ClientId, request.SiteId, ct))
            return Forbid();

        var now = DateTime.UtcNow;
        var rollout = await db.PatchRingRollouts.FirstOrDefaultAsync(r =>
            r.GroupKey == request.GroupKey.Trim() &&
            r.ScopeType == request.ScopeType &&
            r.ClientId == request.ClientId &&
            r.SiteId == request.SiteId, ct);

        var prevStatus = rollout?.Status;
        var prevRingId = rollout?.CurrentRingId;

        if (rollout is null)
        {
            rollout = new PatchRingRollout
            {
                Id = Guid.NewGuid(),
                ScopeType = request.ScopeType,
                ClientId = request.ClientId,
                SiteId = request.SiteId,
                GroupKey = request.GroupKey.Trim(),
                Source = request.GroupKey.StartsWith("kb:", StringComparison.OrdinalIgnoreCase) ? "os" : "winget",
                Status = PatchRingRolloutStatus.Killed,
                PauseReason = request.Reason.Trim(),
                UpdatedBy = CurrentActorName(),
                CreatedAt = now,
                UpdatedAt = now
            };
            db.PatchRingRollouts.Add(rollout);
        }
        else
        {
            rollout.Status = PatchRingRolloutStatus.Killed;
            rollout.PauseReason = request.Reason.Trim();
            rollout.UpdatedBy = CurrentActorName();
            rollout.UpdatedAt = now;
        }

        db.PatchRingRolloutAudits.Add(new PatchRingRolloutAudit
        {
            Id = Guid.NewGuid(),
            RolloutId = rollout.Id,
            Action = "kill_switch",
            FromStatus = prevStatus,
            ToStatus = PatchRingRolloutStatus.Killed,
            FromRingId = prevRingId,
            ToRingId = rollout.CurrentRingId,
            Reason = request.Reason.Trim(),
            ActorUserId = CurrentUserId(),
            ActorName = CurrentActorName(),
            RemoteIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);
        return Ok(rollout);
    }

    // ── Pins Winget ────────────────────────────────────────────────────────

    [HttpGet("pins")]
    public async Task<IActionResult> ListPins(
        [FromQuery] PatchApprovalScopeType? scopeType = null,
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.View);
        var query = db.PatchPackagePins.AsNoTracking();
        if (!access.HasGlobalAccess)
        {
            query = query.Where(p =>
                p.ScopeType == PatchApprovalScopeType.Global ||
                (p.ClientId.HasValue && access.AllowedClientIds.Contains(p.ClientId.Value)));
        }
        if (scopeType.HasValue)
            query = query.Where(p => p.ScopeType == scopeType.Value);
        if (clientId.HasValue)
            query = query.Where(p => p.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(p => p.SiteId == siteId.Value);
        return Ok(await query.OrderByDescending(p => p.CreatedAt).ToListAsync(ct));
    }

    [HttpPost("pins")]
    [RequirePermission(ResourceType.Patches, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreatePin([FromBody] CreatePinRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.PackageId) || string.IsNullOrWhiteSpace(request.Reason))
            return BadRequest(new { error = "PackageId e Reason são obrigatórios." });

        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.Edit);
        if (!await CanAccessScopeAsync(access, request.ScopeType, request.ClientId, request.SiteId, ct))
            return Forbid();

        var pin = new PatchPackagePin
        {
            Id = Guid.NewGuid(),
            ScopeType = request.ScopeType,
            ClientId = request.ClientId,
            SiteId = request.SiteId,
            AgentId = request.AgentId,
            PackageId = request.PackageId.Trim(),
            PinnedVersion = string.IsNullOrWhiteSpace(request.PinnedVersion) ? null : request.PinnedVersion.Trim(),
            Reason = request.Reason.Trim(),
            CreatedBy = CurrentActorName(),
            CreatedAt = DateTime.UtcNow
        };
        db.PatchPackagePins.Add(pin);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(ListPins), new { id = pin.Id }, pin);
    }

    [HttpDelete("pins/{id:guid}")]
    [RequirePermission(ResourceType.Patches, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> DeletePin(Guid id, CancellationToken ct = default)
    {
        var pin = await db.PatchPackagePins.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (pin is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.Edit);
        if (!await CanAccessScopeAsync(access, pin.ScopeType, pin.ClientId, pin.SiteId, ct))
            return Forbid();

        db.PatchPackagePins.Remove(pin);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private async Task<IActionResult> TransitionRolloutAsync(
        Guid id,
        RolloutActionRequest request,
        string action,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            return BadRequest(new { error = "Motivo (reason) é obrigatório para auditoria." });

        var rollout = await db.PatchRingRollouts.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rollout is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Patches, ActionType.Execute);
        if (!await CanAccessScopeAsync(access, rollout.ScopeType, rollout.ClientId, rollout.SiteId, ct))
            return Forbid();

        var prevStatus = rollout.Status;
        var prevRingId = rollout.CurrentRingId;
        var now = DateTime.UtcNow;

        switch (action)
        {
            case "manual_pause":
                rollout.Status = PatchRingRolloutStatus.PausedByOperator;
                rollout.PauseReason = request.Reason.Trim();
                break;

            case "manual_resume":
                rollout.Status = rollout.SoakStartedAt.HasValue
                    ? PatchRingRolloutStatus.Soaking
                    : PatchRingRolloutStatus.Deploying;
                rollout.PauseReason = null;
                break;

            case "manual_promote":
                if (rollout.Status == PatchRingRolloutStatus.AwaitingManualGate && rollout.CurrentRingId.HasValue)
                {
                    // CurrentRingId já aponta para o anel que exigia aprovação manual;
                    // apenas libera o deploy nele sem pular o anel.
                    rollout.Status = PatchRingRolloutStatus.Deploying;
                }
                else
                {
                    var rings = await db.PatchRings
                        .AsNoTracking()
                        .Where(r => r.IsActive &&
                                    r.ScopeType == rollout.ScopeType &&
                                    r.ClientId == rollout.ClientId &&
                                    r.SiteId == rollout.SiteId)
                        .OrderBy(r => r.RingOrder)
                        .ToListAsync(ct);

                    var currentOrder = rings.FirstOrDefault(r => r.Id == rollout.CurrentRingId)?.RingOrder ?? -1;
                    var target = rings.FirstOrDefault(r => r.RingOrder > currentOrder);

                    if (target is null)
                    {
                        rollout.Status = PatchRingRolloutStatus.Promoted;
                    }
                    else
                    {
                        rollout.CurrentRingId = target.Id;
                        rollout.Status = PatchRingRolloutStatus.Deploying;
                    }
                }
                rollout.SoakStartedAt = null;
                rollout.SoakEndsAt = null;
                rollout.PauseReason = null;
                break;
        }

        rollout.UpdatedBy = CurrentActorName();
        rollout.UpdatedAt = now;

        db.PatchRingRolloutAudits.Add(new PatchRingRolloutAudit
        {
            Id = Guid.NewGuid(),
            RolloutId = rollout.Id,
            Action = action,
            FromStatus = prevStatus,
            ToStatus = rollout.Status,
            FromRingId = prevRingId,
            ToRingId = rollout.CurrentRingId,
            Reason = request.Reason.Trim(),
            ActorUserId = CurrentUserId(),
            ActorName = CurrentActorName(),
            RemoteIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);
        return Ok(rollout);
    }

    private async Task<bool> CanAccessScopeAsync(
        UserScopeAccess access,
        PatchApprovalScopeType scopeType,
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct)
    {
        if (access.HasGlobalAccess)
            return true;
        if (scopeType == PatchApprovalScopeType.Global)
            return false;
        if (scopeType == PatchApprovalScopeType.Site && siteId.HasValue)
        {
            var ownerClientId = await db.Sites.AsNoTracking()
                .Where(s => s.Id == siteId.Value)
                .Select(s => (Guid?)s.ClientId)
                .FirstOrDefaultAsync(ct);
            return ownerClientId.HasValue && Discovery.Core.Helpers.TenantScopePolicy.Allows(access, ownerClientId.Value, siteId.Value);
        }
        return clientId.HasValue && access.AllowedClientIds.Contains(clientId.Value);
    }

    private Guid? CurrentUserId()
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    private string CurrentActorName()
        => User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.Email) ?? "unknown";
}
