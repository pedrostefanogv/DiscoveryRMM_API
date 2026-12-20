using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

public class SupportCallParticipant
{
    public Guid Id { get; set; }
    public Guid CallId { get; set; }
    public Guid? UserId { get; set; }
    public Guid? AgentId { get; set; }
    public SupportCallParticipantRole Role { get; set; }
    public SupportCallParticipantStatus Status { get; set; } = SupportCallParticipantStatus.Invited;
    public Guid? InvitedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? AcceptedAt { get; set; }
    public DateTime? JoinedAt { get; set; }
    public DateTime? LeftAt { get; set; }
    public DateTime? DeclinedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LeaseExpiresAt { get; set; }
    public int Generation { get; set; }

    public SupportCall? Call { get; set; }
    public bool IsActive => Status == SupportCallParticipantStatus.Active;
}
