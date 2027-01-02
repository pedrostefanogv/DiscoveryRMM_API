using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

public class PatchRing
{
    public Guid Id { get; set; }
    public PatchApprovalScopeType ScopeType { get; set; } = PatchApprovalScopeType.Global;
    public Guid? ClientId { get; set; }
    public Guid? SiteId { get; set; }

    public string Name { get; set; } = string.Empty;
    public int RingOrder { get; set; }
    public bool IsDefault { get; set; }

    public int DeferralDays { get; set; }
    public int SoakHours { get; set; } = 48;
    public decimal MaxFailureRatePercent { get; set; } = 5.0m;
    public int PostRebootOfflineMinutes { get; set; } = 30;
    public bool AutoPauseOnBreach { get; set; } = true;
    public bool RequireManualPromotion { get; set; }

    public string? MaintenanceWindowOverrideJson { get; set; }
    public PatchRebootPolicy? RebootPolicyOverride { get; set; }
    public Guid? AutoAssignLabelId { get; set; }

    public bool IsActive { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
