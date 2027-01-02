using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

public static class PatchRingRolloutStatus
{
    public const string Pending = "Pending";
    public const string Deploying = "Deploying";
    public const string Soaking = "Soaking";
    public const string AwaitingManualGate = "AwaitingManualGate";
    public const string Promoted = "Promoted";
    public const string PausedByHealth = "PausedByHealth";
    public const string PausedByOperator = "PausedByOperator";
    public const string Killed = "Killed";
}

public class PatchRingRollout
{
    public Guid Id { get; set; }
    public PatchApprovalScopeType ScopeType { get; set; } = PatchApprovalScopeType.Global;
    public Guid? ClientId { get; set; }
    public Guid? SiteId { get; set; }

    public string GroupKey { get; set; } = string.Empty;
    /// <summary>"os" | "winget".</summary>
    public string Source { get; set; } = "os";

    public Guid? CurrentRingId { get; set; }
    public string Status { get; set; } = PatchRingRolloutStatus.Pending;

    public DateTime? SoakStartedAt { get; set; }
    public DateTime? SoakEndsAt { get; set; }

    public int EligibleAgents { get; set; }
    public int SucceededAgents { get; set; }
    public int FailedAgents { get; set; }
    public int OfflinePostRebootAgents { get; set; }

    public string? PauseReason { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class PatchRingRolloutAudit
{
    public Guid Id { get; set; }
    public Guid RolloutId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    public Guid? FromRingId { get; set; }
    public Guid? ToRingId { get; set; }
    public string? Reason { get; set; }
    public Guid? ActorUserId { get; set; }
    public string? ActorName { get; set; }
    public string? RemoteIp { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
