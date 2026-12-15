namespace Discovery.Core.Entities;

/// <summary>
/// Campanha persistida de pré-carga P2P (pre-staging) para acompanhar rollouts
/// ao longo de vários dias, re-enviar pendentes e converter em política de
/// automação quando o limiar de prontidão for atingido.
/// </summary>
public class P2pPreloadCampaign
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string PackageId { get; set; } = string.Empty;
    public string InstallationType { get; set; } = "winget";
    public string? Version { get; set; }
    public string? ActionType { get; set; }
    public bool ForceCache { get; set; }
    public bool PinArtifact { get; set; }
    public bool RespectMaintenanceWindow { get; set; }
    public int ReadinessThresholdPercent { get; set; } = 80;
    public string ScopeType { get; set; } = "global";
    public Guid? ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public string? AgentIdsJson { get; set; }
    public string? IncludeTagsJson { get; set; }
    public string? ExcludeTagsJson { get; set; }
    public int TotalTargeted { get; set; }
    public int DispatchedCount { get; set; }
    public int QueuedCount { get; set; }
    /// <summary>"active" | "ready" | "converted" | "cancelled"</summary>
    public string Status { get; set; } = "active";
    public Guid? LinkedTaskId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? LastDispatchedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
