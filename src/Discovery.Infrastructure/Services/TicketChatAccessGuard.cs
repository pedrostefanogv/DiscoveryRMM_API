using Discovery.Core.Interfaces;

namespace Discovery.Infrastructure.Services;

public sealed class TicketChatAccessGuard(ITicketChatParticipantRepository participants) : ITicketChatAccessGuard
{
    public async Task<bool> HasActiveMembershipAsync(Guid sessionId, Guid? userId, CancellationToken cancellationToken = default)
    {
        if (userId is null || userId == Guid.Empty) return false;
        var participant = await participants.GetAsync(sessionId, userId.Value, cancellationToken);
        return participant is { Status: Discovery.Core.Enums.TicketChatParticipantStatus.Active };
    }

    public async Task<bool> IsActiveOwnerAsync(Guid sessionId, Guid? userId, CancellationToken cancellationToken = default)
    {
        if (userId is null || userId == Guid.Empty) return false;
        var participant = await participants.GetAsync(sessionId, userId.Value, cancellationToken);
        return participant is { Status: Discovery.Core.Enums.TicketChatParticipantStatus.Active, Role: Discovery.Core.Enums.TicketChatParticipantRole.Owner };
    }
}
