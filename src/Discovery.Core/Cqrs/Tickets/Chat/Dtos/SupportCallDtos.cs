namespace Discovery.Core.Cqrs.Tickets.Chat.Dtos;

public sealed record SupportCallParticipantDto(
    Guid Id,
    Guid? UserId,
    Guid? AgentId,
    string? DisplayName,
    string Role,
    string Status);

public sealed record SupportCallDto(
    Guid Id,
    Guid ChatSessionId,
    Guid? TicketId,
    Guid AgentId,
    string Status,
    int Version,
    Guid InitiatedByUserId,
    DateTime CreatedAt,
    DateTime RingExpiresAt,
    DateTime? AcceptedAt,
    DateTime? StartedAt,
    DateTime? EndedAt,
    string? EndReason,
    IReadOnlyList<SupportCallParticipantDto> Participants);

public sealed record SupportCallCapabilitiesDto(
    bool WebRtcEnabled,
    bool CallsEnabled,
    bool EmergencyDisabled,
    bool CallAvailable,
    string CallUnavailableReason,
    string WebRtcSource,
    string CallsSource);

public sealed record SupportCallStateDto(
    bool HasCall,
    SupportCallDto? Call,
    SupportCallCapabilitiesDto? Capabilities = null);

public sealed record SupportCallIceServerDto(
    IReadOnlyList<string> Urls,
    string? Username,
    string? Credential);

/// <summary>Resposta de entrar/retomar: lease e geração novos, nunca reaproveitados.</summary>
public sealed record SupportCallJoinDto(
    Guid CallId,
    Guid ParticipantId,
    string Role,
    int Generation,
    int CallVersion,
    DateTime LeaseExpiresAt,
    IReadOnlyList<SupportCallIceServerDto> IceServers,
    SupportCallSignalCredentialsDto Signal,
    SupportCallDto Call);

/// <summary>Credencial NATS core de UM participante. A senha/seed é de uso único e não vai para log.</summary>
public sealed record SupportCallSignalCredentialsDto(
    string Jwt,
    string NkeySeed,
    string PublicKey,
    DateTime ExpiresAtUtc,
    IReadOnlyList<string> PublishSubjects,
    IReadOnlyList<string> SubscribeSubjects,
    string OutboundSubject,
    string InboundSubject);

public sealed record SupportCallHeartbeatRequest(int Generation);

public sealed record SupportCallLeaseDto(Guid CallId, Guid ParticipantId, int Generation, int CallVersion, DateTime LeaseExpiresAt);

public sealed record InviteSupportCallGuestRequest(Guid UserId);
