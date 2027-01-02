using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Infrastructure.Services;
using NUnit.Framework;

namespace Discovery.Tests.Patches;

[TestFixture]
public class PatchRingEvaluatorTests
{
    private static PatchRing Ring(int order, string name, bool requireManual = false, int soakHours = 48, decimal maxFail = 5m, int offlineMin = 30, Guid? labelId = null, bool isDefault = false)
        => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            RingOrder = order,
            IsDefault = isDefault,
            SoakHours = soakHours,
            MaxFailureRatePercent = maxFail,
            PostRebootOfflineMinutes = offlineMin,
            AutoPauseOnBreach = true,
            RequireManualPromotion = requireManual,
            AutoAssignLabelId = labelId,
            IsActive = true
        };

    [Test]
    public void Evaluate_CleanSoakComplete_AutoPromotesToNextRing()
    {
        var r0 = Ring(0, "R0 Piloto");
        var r1 = Ring(1, "R1 Canário");
        var now = DateTime.UtcNow;
        var a1 = new Agent { Id = Guid.NewGuid(), Status = AgentStatus.Online, LastSeenAt = now };
        var rollout = new PatchRingRollout
        {
            Id = Guid.NewGuid(),
            GroupKey = "kb:KB5001",
            CurrentRingId = r0.Id,
            Status = PatchRingRolloutStatus.Soaking,
            SoakStartedAt = now.AddHours(-50),
            SoakEndsAt = now.AddHours(-2)
        };
        var updates = new List<AgentWindowsUpdate>
        {
            new() { AgentId = a1.Id, GroupKey = "kb:KB5001", IsInstalled = true, Status = PatchUpdateStatus.Installed, InstalledAt = now.AddHours(-50) }
        };

        var result = PatchRingHealthEvaluator.Evaluate(rollout, new(updates, new Dictionary<Guid, Agent> { [a1.Id] = a1 }, r0, r1, now));

        Assert.That(result.NextStatus, Is.EqualTo(PatchRingRolloutStatus.Deploying));
        Assert.That(result.NextRingId, Is.EqualTo(r1.Id));
        Assert.That(result.AuditAction, Is.EqualTo("auto_promote"));
    }

    [Test]
    public void Evaluate_NextRingRequiresManualGate_SetsAwaitingManualGate()
    {
        var r2 = Ring(2, "R2 Produção");
        var r3 = Ring(3, "R3 Servidores", requireManual: true);
        var now = DateTime.UtcNow;
        var a1 = new Agent { Id = Guid.NewGuid(), Status = AgentStatus.Online, LastSeenAt = now };
        var rollout = new PatchRingRollout
        {
            Id = Guid.NewGuid(),
            GroupKey = "kb:KB5002",
            CurrentRingId = r2.Id,
            Status = PatchRingRolloutStatus.Soaking,
            SoakStartedAt = now.AddHours(-60),
            SoakEndsAt = now.AddHours(-1)
        };
        var updates = new List<AgentWindowsUpdate>
        {
            new() { AgentId = a1.Id, GroupKey = "kb:KB5002", IsInstalled = true, Status = PatchUpdateStatus.Installed, InstalledAt = now.AddHours(-60) }
        };

        var result = PatchRingHealthEvaluator.Evaluate(rollout, new(updates, new Dictionary<Guid, Agent> { [a1.Id] = a1 }, r2, r3, now));

        Assert.That(result.NextStatus, Is.EqualTo(PatchRingRolloutStatus.AwaitingManualGate));
        Assert.That(result.NextRingId, Is.EqualTo(r3.Id));
    }

    [Test]
    public void Evaluate_FailureRateExceedsThreshold_AutoPauses()
    {
        var r0 = Ring(0, "R0 Piloto", maxFail: 10m);
        var r1 = Ring(1, "R1 Canário");
        var now = DateTime.UtcNow;
        var a1 = new Agent { Id = Guid.NewGuid(), Status = AgentStatus.Online };
        var a2 = new Agent { Id = Guid.NewGuid(), Status = AgentStatus.Online };
        var rollout = new PatchRingRollout
        {
            Id = Guid.NewGuid(),
            GroupKey = "kb:KB5003",
            CurrentRingId = r0.Id,
            Status = PatchRingRolloutStatus.Deploying
        };
        var updates = new List<AgentWindowsUpdate>
        {
            new() { AgentId = a1.Id, GroupKey = "kb:KB5003", IsInstalled = true, Status = PatchUpdateStatus.Installed },
            new() { AgentId = a2.Id, GroupKey = "kb:KB5003", Status = PatchUpdateStatus.Failed, FailureClass = PatchFailureClassifier.Permanent }
        };

        var result = PatchRingHealthEvaluator.Evaluate(rollout, new(updates, new Dictionary<Guid, Agent> { [a1.Id] = a1, [a2.Id] = a2 }, r0, r1, now));

        Assert.That(result.NextStatus, Is.EqualTo(PatchRingRolloutStatus.PausedByHealth));
        Assert.That(result.FailedAgents, Is.EqualTo(1));
    }

    [Test]
    public void Evaluate_HostOfflinePostReboot_AutoPauses()
    {
        var r0 = Ring(0, "R0 Piloto", offlineMin: 30);
        var now = DateTime.UtcNow;
        var a1 = new Agent { Id = Guid.NewGuid(), Status = AgentStatus.Offline, LastSeenAt = now.AddMinutes(-45) };
        var rollout = new PatchRingRollout
        {
            Id = Guid.NewGuid(),
            GroupKey = "kb:KB5004",
            CurrentRingId = r0.Id,
            Status = PatchRingRolloutStatus.Soaking
        };
        var updates = new List<AgentWindowsUpdate>
        {
            new() { AgentId = a1.Id, GroupKey = "kb:KB5004", IsInstalled = true, InstalledAt = now.AddMinutes(-50), Status = PatchUpdateStatus.Installed }
        };

        var result = PatchRingHealthEvaluator.Evaluate(rollout, new(updates, new Dictionary<Guid, Agent> { [a1.Id] = a1 }, r0, null, now));

        Assert.That(result.NextStatus, Is.EqualTo(PatchRingRolloutStatus.PausedByHealth));
        Assert.That(result.OfflinePostRebootAgents, Is.EqualTo(1));
        Assert.That(result.AuditAction, Is.EqualTo("auto_pause_offline_post_reboot"));
    }

    [Test]
    public void Evaluate_KilledRollout_IsNeverOverwritten()
    {
        var r0 = Ring(0, "R0 Piloto");
        var r1 = Ring(1, "R1 Canário");
        var now = DateTime.UtcNow;
        var rollout = new PatchRingRollout
        {
            Id = Guid.NewGuid(),
            GroupKey = "kb:KB5005",
            CurrentRingId = r0.Id,
            Status = PatchRingRolloutStatus.Killed,
            PauseReason = "BSOD reportado"
        };

        var result = PatchRingHealthEvaluator.Evaluate(rollout, new([], new Dictionary<Guid, Agent>(), r0, r1, now));

        Assert.That(result.NextStatus, Is.EqualTo(PatchRingRolloutStatus.Killed));
        Assert.That(result.AuditAction, Is.Null);
    }

    [Test]
    public void SelectDeterministicRingByLabels_PicksLowestRingOrder()
    {
        var pilotLabelId = Guid.NewGuid();
        var prodLabelId = Guid.NewGuid();
        var r0 = Ring(0, "Piloto", labelId: pilotLabelId);
        var r2 = Ring(2, "Produção", labelId: prodLabelId, isDefault: true);

        var labelMap = new Dictionary<Guid, string>
        {
            [pilotLabelId] = "ring:pilot",
            [prodLabelId] = "ring:prod"
        };

        var picked = PatchRingHealthEvaluator.SelectDeterministicRingByLabels(
            ["ring:prod", "ring:pilot"], [r2, r0], labelMap);

        Assert.That(picked, Is.Not.Null);
        Assert.That(picked!.Id, Is.EqualTo(r0.Id));
    }
}
