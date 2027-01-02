using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

public class PatchPackagePin
{
    public Guid Id { get; set; }
    public PatchApprovalScopeType ScopeType { get; set; } = PatchApprovalScopeType.Global;
    public Guid? ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public Guid? AgentId { get; set; }

    public string PackageId { get; set; } = string.Empty;
    /// <summary>Null = bloquear qualquer atualização automática.</summary>
    public string? PinnedVersion { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
