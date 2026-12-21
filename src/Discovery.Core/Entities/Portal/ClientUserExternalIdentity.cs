namespace Discovery.Core.Entities.Portal;

public class ClientUserExternalIdentity
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid ClientUserId { get; set; }
    public Guid ProviderId { get; set; }
    public string Issuer { get; set; } = string.Empty;
    public string ExternalSubject { get; set; } = string.Empty;
    public string? ExternalEmail { get; set; }
    public string? RawClaimsSnapshotJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastAuthenticatedAt { get; set; }
}
