namespace Discovery.Core.Entities.Portal;

public class ClientUser
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid? DefaultSiteId { get; set; }

    /// <summary>"member" | "site_manager" | "client_manager"</summary>
    public string PortalRole { get; set; } = "member";

    public string Email { get; set; } = string.Empty;
    public string NormalizedEmail { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string? DepartmentName { get; set; }
    public string? Phone { get; set; }
    public string? JobTitle { get; set; }
    public string? AdSid { get; set; }
    public string? AdUpn { get; set; }
    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }
}
