using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

/// <summary>Uma chamada de voz/vídeo 1:1 ou pequena malha, pertencente a uma sessão de chat.</summary>
public class SupportCall
{
    public Guid Id { get; set; }
    public Guid ChatSessionId { get; set; }
    public Guid? TicketId { get; set; }
    public Guid AgentId { get; set; }
    public Guid ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public SupportCallStatus Status { get; set; } = SupportCallStatus.Ringing;
    public Guid InitiatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime RingExpiresAt { get; set; }
    public DateTime? AcceptedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public Guid? EndedByUserId { get; set; }
    public string? EndReason { get; set; }
    public int Version { get; set; } = 1;

    public TicketChatSession? ChatSession { get; set; }
    public ICollection<SupportCallParticipant> Participants { get; set; } = new List<SupportCallParticipant>();
    public bool IsOpen => Status is SupportCallStatus.Ringing or SupportCallStatus.Active;
}
