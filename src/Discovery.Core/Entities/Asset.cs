namespace Discovery.Core.Entities;

public static class AssetQrPublicModes
{
    public const string AuthenticatedOnly = "AuthenticatedOnly";
    public const string PublicMinimalTicket = "PublicMinimalTicket";

    public static string ResolveEffective(string? clientOverride, string? serverDefault)
    {
        if (string.Equals(clientOverride, PublicMinimalTicket, StringComparison.OrdinalIgnoreCase))
            return PublicMinimalTicket;
        if (string.Equals(clientOverride, AuthenticatedOnly, StringComparison.OrdinalIgnoreCase))
            return AuthenticatedOnly;
        return string.Equals(serverDefault, PublicMinimalTicket, StringComparison.OrdinalIgnoreCase)
            ? PublicMinimalTicket
            : AuthenticatedOnly;
    }
}

public class Asset
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public string AssetTag { get; set; } = string.Empty;
    public string QrToken { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = "Other";
    public string Status { get; set; } = "Active";
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public string? AssignedToName { get; set; }
    public Guid? AssignedClientUserId { get; set; }
    public DateOnly? PurchaseDate { get; set; }
    public decimal? PurchaseCost { get; set; }
    public DateOnly? WarrantyExpiresAt { get; set; }
    public DateOnly? ExpiresAt { get; set; }
    public string AlertDaysJson { get; set; } = "[60,30,15,7]";
    public bool AutoTicketOnExpiry { get; set; } = true;
    public Guid? AgentId { get; set; }
    public Guid? NetworkDeviceId { get; set; }
    public string? Notes { get; set; }
    public string? MetadataJson { get; set; }
    public DateTime? DeletedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class AssetExpirationAlert
{
    public Guid Id { get; set; }
    public Guid AssetId { get; set; }
    /// <summary>"expiry" | "warranty".</summary>
    public string AlertKind { get; set; } = "expiry";
    public int MilestoneDays { get; set; }
    public DateOnly TargetDate { get; set; }
    public Guid? TicketId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class AssetTicketLink
{
    public Guid Id { get; set; }
    public Guid AssetId { get; set; }
    public Guid TicketId { get; set; }
    public Guid? LinkedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
