using Discovery.Core.Configuration;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NATS.NKeys;

namespace Discovery.Infrastructure.Services;

public sealed class SupportCallService(
    ISupportCallRepository calls,
    ITicketChatRepository chats,
    ITicketChatParticipantRepository participants,
    ITicketChatAccessGuard chatAccess,
    ISupportCallsPolicyGate policyGate,
    IWebRtcIceServerBuilder iceBuilder,
    IAgentRepository agents,
    ISiteRepository sites,
    IChatUserNameResolver nameResolver,
    INatsCredentialsService natsCredentials,
    INotificationService notifications,
    ILogger<SupportCallService> logger,
    IOptions<RemoteAccessOptions> remoteAccessOptions,
    IOptions<SupportCallMediaOptions> options) : ISupportCallService
{
    private readonly SupportCallMediaOptions _options = options.Value;
    private readonly RemoteAccessOptions _remoteAccess = remoteAccessOptions.Value;

    public async Task<Result<SupportCallDto>> StartAsync(Guid sessionId, Guid? requesterUserId, CancellationToken ct = default)
    {
        if (requesterUserId is null) return Fail<SupportCallDto>("unauthenticated");
        var session = await chats.GetByIdAsync(sessionId, ct);
        if (session is null) return Fail<SupportCallDto>("session_not_found", notFound: true);
        if (session.Status != TicketChatSessionStatus.Active) return Fail<SupportCallDto>("session_not_active");
        if (session.AgentId is null || session.AgentId == Guid.Empty) return Fail<SupportCallDto>("session_has_no_agent");
        if (!await chatAccess.IsActiveOwnerAsync(session.Id, requesterUserId, ct)) return Fail<SupportCallDto>("not_owner", forbidden: true);

        var existing = await calls.GetOpenForSessionAsync(session.Id, ct);
        if (existing is not null) return Result<SupportCallDto>.Success(await MapAsync(existing, ct));

        if (await GateAsync(session, ct) is { } gateError) return Result<SupportCallDto>.Failure(gateError);

        var now = DateTime.UtcNow;
        var call = new SupportCall
        {
            Id = Guid.NewGuid(), ChatSessionId = session.Id, TicketId = session.TicketId, AgentId = session.AgentId.Value,
            ClientId = session.ClientId, SiteId = session.SiteId, Status = SupportCallStatus.Ringing,
            InitiatedByUserId = requesterUserId.Value, CreatedAt = now, UpdatedAt = now,
            RingExpiresAt = now.AddSeconds(Math.Max(10, _options.RingTimeoutSeconds)), Version = 1
        };
        call.Participants.Add(new SupportCallParticipant
        {
            Id = Guid.NewGuid(), CallId = call.Id, UserId = requesterUserId, Role = SupportCallParticipantRole.Host,
            Status = SupportCallParticipantStatus.Active, CreatedAt = now, UpdatedAt = now, AcceptedAt = now
        });
        call.Participants.Add(new SupportCallParticipant
        {
            Id = Guid.NewGuid(), CallId = call.Id, AgentId = call.AgentId, Role = SupportCallParticipantRole.EndUser,
            Status = SupportCallParticipantStatus.Invited, CreatedAt = now, UpdatedAt = now
        });
        try { await calls.AddAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            // Índice único parcial (uma chamada aberta por sessão): outra janela
            // venceu a corrida. Devolver 409 é o resultado idempotente seguro.
            logger.LogWarning(ex, "Conflito concorrente ao iniciar chamada na sessão {SessionId}", session.Id);
            return Fail<SupportCallDto>("call_concurrency");
        }
        await TryNotifyAsync(new NotificationPublishRequest(
            EventType: "support_call_ringing", Topic: "support-call", Title: "Chamada de suporte recebida",
            Message: "O suporte quer iniciar uma chamada de voz. Aceite para participar.",
            Payload: new { callId = call.Id, sessionId = session.Id, agentId = call.AgentId },
            RecipientAgentId: call.AgentId), ct);
        return Result<SupportCallDto>.Success(await MapAsync(call, ct));
    }

    public async Task<Result<SupportCallDto>> StartFromAgentAsync(Guid agentId, CancellationToken ct = default)
    {
        var session = await chats.GetCurrentForAgentAsync(agentId, ct);
        if (session is null || session.AgentId != agentId) return Fail<SupportCallDto>("session_not_found", notFound: true);
        if (session.Status != TicketChatSessionStatus.Active) return Fail<SupportCallDto>("session_not_active");

        // Idempotente do ponto de vista da pessoa atendida: uma chamada aberta
        // na sessão é devolvida em vez de criar outra.
        var existing = await calls.GetOpenForSessionAsync(session.Id, ct);
        if (existing is not null) return Result<SupportCallDto>.Success(await MapAsync(existing, ct));
        if (await GateAsync(session, ct) is { } gateError) return Result<SupportCallDto>.Failure(gateError);

        // O Host é o Owner ativo da conversa (não confiar em StartedByUserId, que
        // pode ter sido transferido). O agent iniciador é o EndUser já ativo.
        var owner = (await participants.GetActiveForSessionAsync(session.Id, ct))
            .FirstOrDefault(p => p.Role == TicketChatParticipantRole.Owner && p.UserId != Guid.Empty);
        if (owner is null) return Fail<SupportCallDto>("no_active_owner");
        var ownerUserId = owner.UserId;

        var now = DateTime.UtcNow;
        var hostInviteExpiresAt = now.AddMinutes(Math.Max(1, _options.InviteTtlMinutes));
        var call = new SupportCall
        {
            Id = Guid.NewGuid(), ChatSessionId = session.Id, TicketId = session.TicketId, AgentId = agentId,
            ClientId = session.ClientId, SiteId = session.SiteId, Status = SupportCallStatus.Active,
            InitiatedByUserId = ownerUserId, CreatedAt = now, UpdatedAt = now, RingExpiresAt = hostInviteExpiresAt,
            AcceptedAt = now, StartedAt = now, Version = 1
        };
        call.Participants.Add(new SupportCallParticipant
        {
            Id = Guid.NewGuid(), CallId = call.Id, UserId = ownerUserId, Role = SupportCallParticipantRole.Host,
            Status = SupportCallParticipantStatus.Invited, CreatedAt = now, UpdatedAt = now, ExpiresAt = hostInviteExpiresAt
        });
        call.Participants.Add(new SupportCallParticipant
        {
            Id = Guid.NewGuid(), CallId = call.Id, AgentId = agentId, Role = SupportCallParticipantRole.EndUser,
            Status = SupportCallParticipantStatus.Active, CreatedAt = now, UpdatedAt = now, AcceptedAt = now,
            LeaseExpiresAt = now.AddSeconds(Math.Max(15, _options.JoinLeaseSeconds))
        });
        try { await calls.AddAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao iniciar chamada pelo agent na sessão {SessionId}", session.Id);
            return Fail<SupportCallDto>("call_concurrency");
        }

        await TryNotifyAsync(new NotificationPublishRequest(
            EventType: "support_call_requested", Topic: "support-call", Title: "Pessoa atendida quer iniciar uma chamada",
            Message: "A pessoa atendida quer falar por voz ou vídeo. Entre no chat e aceite o convite para participar da chamada.",
            Payload: new { callId = call.Id, sessionId = session.Id, agentId = agentId, iniciadoPor = "agent" },
            RecipientUserId: ownerUserId), ct);
        return Result<SupportCallDto>.Success(await MapAsync(call, ct));
    }

    public async Task<Result<SupportCallStateDto>> GetCurrentForSessionAsync(Guid sessionId, Guid? requesterUserId, CancellationToken ct = default)
    {
        if (requesterUserId is null) return Fail<SupportCallStateDto>("unauthenticated");
        var session = await chats.GetByIdAsync(sessionId, ct);
        if (session is null) return Fail<SupportCallStateDto>("session_not_found", notFound: true);
        if (!await chatAccess.HasActiveMembershipAsync(sessionId, requesterUserId, ct)) return Fail<SupportCallStateDto>("not_participant", forbidden: true);
        var call = await calls.GetLatestForSessionAsync(sessionId, ct);
        var capabilities = await GetCapabilitiesDtoAsync(session.ClientId, session.SiteId, ct);
        return Result<SupportCallStateDto>.Success(new SupportCallStateDto(call is not null, call is null ? null : await MapAsync(call, ct), capabilities));
    }

    public async Task<Result<SupportCallStateDto>> GetCurrentForAgentAsync(Guid agentId, CancellationToken ct = default)
    {
        var call = await calls.GetCurrentForAgentAsync(agentId, ct);
        Guid? capabilityClientId; Guid? capabilitySiteId;
        if (call is not null)
        {
            // O join/heartbeat usam o escopo PERSISTIDO da chamada. Se o agent
            // mudar de site durante uma chamada, a UI precisa ver o mesmo gate.
            capabilityClientId = call.ClientId;
            capabilitySiteId = call.SiteId;
        }
        else
        {
            var agent = await agents.GetByIdAsync(agentId);
            var site = agent is null ? null : await sites.GetByIdAsync(agent.SiteId);
            capabilityClientId = site?.ClientId;
            capabilitySiteId = agent?.SiteId;
        }
        var capabilities = await GetCapabilitiesDtoAsync(capabilityClientId, capabilitySiteId, ct);
        return Result<SupportCallStateDto>.Success(new SupportCallStateDto(call is not null, call is null ? null : await MapAsync(call, ct), capabilities));
    }

    public async Task<Result<IReadOnlyList<SupportCallDto>>> GetPendingInvitesAsync(Guid userId, CancellationToken ct = default)
    {
        var rows = await calls.GetPendingInvitesForUserAsync(userId, ct);
        var result = new List<SupportCallDto>(rows.Count);
        foreach (var call in rows) result.Add(await MapAsync(call, ct));
        return Result<IReadOnlyList<SupportCallDto>>.Success(result);
    }

    public async Task<Result<SupportCallDto>> InviteGuestAsync(Guid callId, Guid targetUserId, Guid? requesterUserId, CancellationToken ct = default)
    {
        if (requesterUserId is null) return Fail<SupportCallDto>("unauthenticated");
        if (targetUserId == Guid.Empty || targetUserId == requesterUserId) return Fail<SupportCallDto>("target_required");
        var call = await calls.GetByIdAsync(callId, ct);
        if (call is null) return Fail<SupportCallDto>("call_not_found", notFound: true);
        if (!call.IsOpen) return Fail<SupportCallDto>("call_ended");
        var session = await chats.GetByIdAsync(call.ChatSessionId, ct);
        if (session is null || session.Status != TicketChatSessionStatus.Active) return Fail<SupportCallDto>("session_not_active");
        if (!await chatAccess.IsActiveOwnerAsync(session.Id, requesterUserId, ct)) return Fail<SupportCallDto>("not_owner", forbidden: true);
        var host = await calls.GetParticipantByUserAsync(call.Id, requesterUserId.Value, ct);
        if (host is null || host.Role != SupportCallParticipantRole.Host || !host.IsActive) return Fail<SupportCallDto>("not_host", forbidden: true);
        if (await GateAsync(session, ct) is { } inviteGateError) return Result<SupportCallDto>.Failure(inviteGateError);
        if (!await chatAccess.HasActiveMembershipAsync(session.Id, targetUserId, ct)) return Fail<SupportCallDto>("target_not_collaborator", forbidden: true);

        var already = await calls.GetParticipantByUserAsync(call.Id, targetUserId, ct);
        if (already is { Status: SupportCallParticipantStatus.Active or SupportCallParticipantStatus.Invited }) return Fail<SupportCallDto>("already_in_call");
        if (await calls.CountSeatsAsync(call.Id, ct) >= Math.Clamp(_options.MaxParticipants, 2, 8)) return Fail<SupportCallDto>("participant_limit");

        var now = DateTime.UtcNow;
        try
        {
            if (already is not null)
            {
                already.Role = SupportCallParticipantRole.Guest; already.Status = SupportCallParticipantStatus.Invited;
                already.InvitedByUserId = requesterUserId; already.ExpiresAt = now.AddMinutes(Math.Max(1, _options.InviteTtlMinutes));
                already.AcceptedAt = null; already.JoinedAt = null; already.LeftAt = null; already.DeclinedAt = null;
                already.LeaseExpiresAt = null; already.UpdatedAt = now;
                await calls.UpdateParticipantAsync(already, ct);
            }
            else
            {
                await calls.AddParticipantAsync(new SupportCallParticipant
                {
                    Id = Guid.NewGuid(), CallId = call.Id, UserId = targetUserId, Role = SupportCallParticipantRole.Guest,
                    Status = SupportCallParticipantStatus.Invited, InvitedByUserId = requesterUserId,
                    CreatedAt = now, UpdatedAt = now, ExpiresAt = now.AddMinutes(Math.Max(1, _options.InviteTtlMinutes))
                }, ct);
            }
            call.Version++; await calls.UpdateAsync(call, ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao convidar para a chamada {CallId}", call.Id);
            return Fail<SupportCallDto>("concurrent_update");
        }
        await TryNotifyAsync(new NotificationPublishRequest(
            EventType: "support_call_invite", Topic: "support-call", Title: "Convite para chamada de suporte",
            Message: "Você foi convidado para acompanhar uma chamada de suporte.",
            Payload: new { callId = call.Id, sessionId = call.ChatSessionId, agentId = call.AgentId, tab = "chat" },
            RecipientUserId: targetUserId), ct);
        return Result<SupportCallDto>.Success(await MapAsync(call, ct));
    }

    public async Task<Result<SupportCallDto>> AcceptAsync(Guid callId, Guid agentId, CancellationToken ct = default)
    {
        var call = await calls.GetByIdAsync(callId, ct);
        if (call is null || call.AgentId != agentId) return Fail<SupportCallDto>("call_not_found", notFound: true);
        if (call.Status == SupportCallStatus.Active) return Result<SupportCallDto>.Success(await MapAsync(call, ct));
        if (call.Status != SupportCallStatus.Ringing) return Fail<SupportCallDto>("call_not_ringing");

        var now = DateTime.UtcNow;
        if (call.RingExpiresAt <= now)
        {
            ExpireRinging(call, now, "ring_timeout"); await calls.UpdateAsync(call, ct);
            return Fail<SupportCallDto>("ring_expired");
        }
        var session = await chats.GetByIdAsync(call.ChatSessionId, ct);
        if (session is null || session.Status != TicketChatSessionStatus.Active) return Fail<SupportCallDto>("session_not_active");
        if (await GateAsync(session, ct) is { } gateError) return Result<SupportCallDto>.Failure(gateError);
        var endUser = await calls.GetEndUserParticipantAsync(call.Id, agentId, ct);
        if (endUser is null) return Fail<SupportCallDto>("call_not_found", notFound: true);

        call.Status = SupportCallStatus.Active; call.AcceptedAt = now; call.StartedAt = now; call.Version++;
        endUser.Status = SupportCallParticipantStatus.Active; endUser.AcceptedAt = now; endUser.UpdatedAt = now;
        // Simétrico ao start do agent: aceitar mas travar antes do join também
        // precisa de lease para a manutenção encerrar em vez de ficar preso.
        endUser.LeaseExpiresAt = now.AddSeconds(Math.Max(15, _options.JoinLeaseSeconds));
        try { await calls.UpdateAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao aceitar a chamada {CallId}", call.Id);
            return Fail<SupportCallDto>("concurrent_update");
        }
        await TryNotifyAsync(new NotificationPublishRequest(
            EventType: "support_call_accepted", Topic: "support-call", Title: "Chamada de suporte aceita",
            Message: "A pessoa atendida aceitou a chamada.",
            Payload: new { callId = call.Id, sessionId = call.ChatSessionId, agentId = call.AgentId },
            RecipientUserId: call.InitiatedByUserId), ct);
        return Result<SupportCallDto>.Success(await MapAsync(call, ct));
    }

    public async Task<Result<SupportCallDto>> DeclineAsync(Guid callId, Guid agentId, CancellationToken ct = default)
    {
        var call = await calls.GetByIdAsync(callId, ct);
        if (call is null || call.AgentId != agentId) return Fail<SupportCallDto>("call_not_found", notFound: true);
        if (call.Status == SupportCallStatus.Declined) return Result<SupportCallDto>.Success(await MapAsync(call, ct));
        if (call.Status == SupportCallStatus.Active) return Fail<SupportCallDto>("call_already_active");
        if (call.Status != SupportCallStatus.Ringing) return Fail<SupportCallDto>("call_not_ringing");

        var now = DateTime.UtcNow;
        call.Status = SupportCallStatus.Declined; call.EndedAt = now; call.EndReason = "agent_declined"; call.Version++;
        foreach (var p in call.Participants)
        {
            if (p.Role == SupportCallParticipantRole.EndUser)
            {
                p.Status = SupportCallParticipantStatus.Declined;
                p.DeclinedAt = now;
                p.LeaseExpiresAt = null;
                p.UpdatedAt = now;
            }
            else if (p.Status is SupportCallParticipantStatus.Active or SupportCallParticipantStatus.Invited)
            {
                p.Status = SupportCallParticipantStatus.Left;
                p.LeftAt = now;
                p.LeaseExpiresAt = null;
                p.UpdatedAt = now;
            }
        }
        try { await calls.UpdateAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao recusar a chamada {CallId}", call.Id);
            return Fail<SupportCallDto>("concurrent_update");
        }
        await TryNotifyAsync(new NotificationPublishRequest(
            EventType: "support_call_declined", Topic: "support-call", Title: "Chamada de suporte recusada",
            Message: "A pessoa atendida recusou a chamada de suporte.",
            Payload: new { callId = call.Id, sessionId = call.ChatSessionId, agentId = call.AgentId },
            RecipientUserId: call.InitiatedByUserId), ct);
        return Result<SupportCallDto>.Success(await MapAsync(call, ct));
    }

    public async Task<Result<SupportCallDto>> DeclineInviteAsync(Guid callId, Guid? userId, CancellationToken ct = default)
    {
        if (userId is null) return Fail<SupportCallDto>("unauthenticated");
        var call = await calls.GetByIdAsync(callId, ct);
        if (call is null) return Fail<SupportCallDto>("call_not_found", notFound: true);
        var participant = await calls.GetParticipantByUserAsync(call.Id, userId.Value, ct);
        if (participant is null) return Fail<SupportCallDto>("not_guest_invite", forbidden: true);
        if (participant.Role != SupportCallParticipantRole.Guest) return Fail<SupportCallDto>("not_guest_invite");
        if (participant.Status == SupportCallParticipantStatus.Declined)
            return Result<SupportCallDto>.Success(await MapAsync(call, ct)); // idempotente
        if (participant.Status != SupportCallParticipantStatus.Invited) return Fail<SupportCallDto>("invite_not_pending");

        var now = DateTime.UtcNow;
        if (participant.ExpiresAt is { } expires && expires <= now)
        {
            participant.Status = SupportCallParticipantStatus.Expired; participant.UpdatedAt = now;
            await calls.UpdateParticipantAsync(participant, ct);
            return Fail<SupportCallDto>("invite_expired");
        }
        if (!call.IsOpen) return Fail<SupportCallDto>("call_ended");

        // Recusa semântica do convite: NÃO é /leave e não marca LeftAt nem encerra
        // a chamada dos demais participantes.
        participant.Status = SupportCallParticipantStatus.Declined;
        participant.DeclinedAt = now; participant.UpdatedAt = now;
        participant.ExpiresAt = null; participant.LeaseExpiresAt = null;
        call.Version++;
        try { await calls.UpdateAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao recusar convite da chamada {CallId}", call.Id);
            return Fail<SupportCallDto>("concurrent_update");
        }

        var host = call.Participants.FirstOrDefault(p => p.Role == SupportCallParticipantRole.Host && p.IsActive)
            ?? call.Participants.FirstOrDefault(p => p.Role == SupportCallParticipantRole.Host);
        if (host?.UserId is { } hostUserId)
        {
            var guestName = (await nameResolver.ResolveAsync(userId, "apoio", ct)).Trim();
            await TryNotifyAsync(new NotificationPublishRequest(
                EventType: "support_call_declined", Topic: "support-call", Title: "Convite de chamada recusado",
                Message: $"{guestName} recusou o convite para a chamada de suporte.",
                Payload: new { callId = call.Id, sessionId = call.ChatSessionId, agentId = call.AgentId, participantId = participant.Id, scope = "guest_invite" },
                RecipientUserId: hostUserId), ct);
        }

        return Result<SupportCallDto>.Success(await MapAsync(call, ct));
    }

    public async Task<Result<SupportCallJoinDto>> JoinAsync(Guid callId, Guid? userId, Guid? agentId, CancellationToken ct = default)
    {
        if ((userId is null) == (agentId is null)) return Fail<SupportCallJoinDto>("participant_required");
        var call = await calls.GetByIdAsync(callId, ct);
        if (call is null) return Fail<SupportCallJoinDto>("call_not_found", notFound: true);
        if (call.Status == SupportCallStatus.Ringing) return Fail<SupportCallJoinDto>("call_not_active");
        if (!call.IsOpen) return Fail<SupportCallJoinDto>("call_ended");

        var participant = agentId is { } aid
            ? (call.AgentId == aid ? await calls.GetEndUserParticipantAsync(call.Id, aid, ct) : null)
            : await calls.GetParticipantByUserAsync(call.Id, userId!.Value, ct);
        if (participant is null) return Fail<SupportCallJoinDto>("not_participant", forbidden: true);
        if (userId is { } uid && !await chatAccess.HasActiveMembershipAsync(call.ChatSessionId, uid, ct))
            return Fail<SupportCallJoinDto>("not_participant", forbidden: true);
        if (participant.Role == SupportCallParticipantRole.Host && participant.Status == SupportCallParticipantStatus.Invited
            && call.RingExpiresAt <= DateTime.UtcNow)
        {
            Finish(call, null, "host_invite_expired", DateTime.UtcNow);
            await calls.UpdateAsync(call, ct);
            return Fail<SupportCallJoinDto>("host_invite_expired");
        }
        if (participant.Role == SupportCallParticipantRole.Guest && participant.Status == SupportCallParticipantStatus.Invited
            && participant.ExpiresAt is { } exp && exp <= DateTime.UtcNow)
        { participant.Status = SupportCallParticipantStatus.Expired; participant.UpdatedAt = DateTime.UtcNow; await calls.UpdateParticipantAsync(participant, ct); return Fail<SupportCallJoinDto>("invite_expired"); }
        if (participant.Status is SupportCallParticipantStatus.Removed or SupportCallParticipantStatus.Declined or SupportCallParticipantStatus.Expired)
            return Fail<SupportCallJoinDto>("not_participant", forbidden: true);

        var session = await chats.GetByIdAsync(call.ChatSessionId, ct);
        if (session is null || session.Status != TicketChatSessionStatus.Active) return Fail<SupportCallJoinDto>("session_not_active");
        var capabilities = await policyGate.GetCapabilitiesAsync(session.ClientId, session.SiteId, ct);
        if (!capabilities.CallAvailable)
            return Result<SupportCallJoinDto>.Failure(Error.Conflict(capabilities.CallUnavailableReason));

        // Credencial NATS core DESTA chamada e DESTE participante, emitida antes
        // de mudar lease/geração. O token nunca é persistido nem logado.
        var siteId = call.SiteId ?? Guid.Empty;
        var outbound = SupportCallNatsSubjects.ParticipantOutbound(call.ClientId, siteId, call.AgentId, call.Id, participant.Id);
        var inbound = SupportCallNatsSubjects.CallOutboundWildcard(call.ClientId, siteId, call.AgentId, call.Id);
        string jwt; string nkeySeed; DateTime expiresAtUtc; string publicKey;
        try
        {
            (jwt, nkeySeed, expiresAtUtc) = await natsCredentials.IssueSessionCredentialsAsync(
                [outbound], [inbound], Math.Max(1, _options.NatsCredentialTtlMinutes),
                $"supportcall:{call.Id:N}:{participant.Id:N}", ct);
            publicKey = KeyPair.FromSeed(nkeySeed).GetPublicKey();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Falha ao emitir credencial NATS da chamada {CallId}", call.Id);
            return Fail<SupportCallJoinDto>("signaling_unavailable");
        }

        var now = DateTime.UtcNow;
        // Fonte única: a política RemoteAccessWebRtc resolvida para o MESMO
        // escopo da chamada. Sem TURN configurado o ICE sai só com STUN — não
        // existe fallback de mídia para NATS.
        var icePolicy = capabilities.WebRtcPolicy ?? RemoteAccessWebRtcPolicy.Disabled();
        var iceServers = iceBuilder.Build(icePolicy, participant.Id, _remoteAccess.Nats.JwtSigningKey)
            .Select(s => new SupportCallIceServerDto(s.Urls, s.Username, s.Credential)).ToList();

        participant.Generation += 1; participant.Status = SupportCallParticipantStatus.Active;
        participant.AcceptedAt ??= now; participant.JoinedAt ??= now; participant.LeftAt = null; participant.ExpiresAt = null;
        participant.DeclinedAt = null;
        participant.LeaseExpiresAt = now.AddSeconds(Math.Max(15, _options.JoinLeaseSeconds)); participant.UpdatedAt = now;
        call.Version++;
        try { await calls.UpdateAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            // Credencial e ICE foram calculados, mas lease/geração não foram
            // efetivados: o cliente NÃO deve usá-los. 409 permite retomar lendo
            // o estado atual, sem transformar corrida em 500.
            logger.LogWarning(ex, "Conflito concorrente ao entrar na chamada {CallId}", call.Id);
            return Fail<SupportCallJoinDto>("concurrent_update");
        }
        var signal = new SupportCallSignalCredentialsDto(jwt, nkeySeed, publicKey, expiresAtUtc,
            [outbound], [inbound], outbound, inbound);
        return Result<SupportCallJoinDto>.Success(new SupportCallJoinDto(call.Id, participant.Id, participant.Role.ToString(),
            participant.Generation, call.Version, participant.LeaseExpiresAt.Value, iceServers, signal, await MapAsync(call, ct)));
    }

    public async Task<Result<SupportCallDto>> LeaveAsync(Guid callId, Guid? userId, Guid? agentId, CancellationToken ct = default)
    {
        if ((userId is null) == (agentId is null)) return Fail<SupportCallDto>("participant_required");
        var call = await calls.GetByIdAsync(callId, ct);
        if (call is null) return Fail<SupportCallDto>("call_not_found", notFound: true);
        if (agentId is { } aid && aid != call.AgentId) return Fail<SupportCallDto>("call_not_found", notFound: true);
        var participant = agentId is { } endUserAgentId
            ? await calls.GetEndUserParticipantAsync(call.Id, endUserAgentId, ct)
            : await calls.GetParticipantByUserAsync(call.Id, userId!.Value, ct);
        if (participant is null) return Fail<SupportCallDto>("not_participant", forbidden: true);
        if (!call.IsOpen) return Result<SupportCallDto>.Success(await MapAsync(call, ct));
        if (participant.Role == SupportCallParticipantRole.EndUser)
            return await EndInternalAsync(call, null, "enduser_left", ct);

        var now = DateTime.UtcNow;
        participant.Status = SupportCallParticipantStatus.Left; participant.LeftAt = now; participant.LeaseExpiresAt = null; participant.UpdatedAt = now;
        call.Version++;
        try { await calls.UpdateAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao sair da chamada {CallId}", call.Id);
            return Fail<SupportCallDto>("concurrent_update");
        }
        return Result<SupportCallDto>.Success(await MapAsync(call, ct));
    }

    public async Task<Result<SupportCallDto>> EndAsync(Guid callId, Guid? userId, Guid? agentId, CancellationToken ct = default)
    {
        if ((userId is null) == (agentId is null)) return Fail<SupportCallDto>("participant_required");
        var call = await calls.GetByIdAsync(callId, ct);
        if (call is null) return Fail<SupportCallDto>("call_not_found", notFound: true);
        if (agentId is { } aid && aid != call.AgentId) return Fail<SupportCallDto>("call_not_found", notFound: true);
        if (userId is { } uid)
        {
            var owner = await chatAccess.IsActiveOwnerAsync(call.ChatSessionId, uid, ct);
            var host = await calls.GetParticipantByUserAsync(call.Id, uid, ct);
            var isAuthorizedHost = host is { Role: SupportCallParticipantRole.Host }
                && (host.Status == SupportCallParticipantStatus.Active || !call.IsOpen);
            if (!owner && !isAuthorizedHost)
                return Fail<SupportCallDto>("not_allowed", forbidden: true);
        }
        if (!call.IsOpen) return Result<SupportCallDto>.Success(await MapAsync(call, ct));
        return await EndInternalAsync(call, agentId is null ? userId : null, agentId is null ? "hangup" : "enduser_hangup", ct);
    }

    public async Task<Result<SupportCallLeaseDto>> HeartbeatAsync(Guid callId, Guid? userId, Guid? agentId, int generation, CancellationToken ct = default)
    {
        if ((userId is null) == (agentId is null)) return Fail<SupportCallLeaseDto>("participant_required");
        var call = await calls.GetByIdAsync(callId, ct);
        if (call is null) return Fail<SupportCallLeaseDto>("call_not_found", notFound: true);
        // A contenção emergencial vence qualquer override e precisa invalidar o
        // lease na hora, sem esperar o próximo ciclo do job.
        var availability = await policyGate.GetAvailabilityAsync(call.ClientId, call.SiteId, ct);
        if (availability.EmergencyDisabled)
        {
            Finish(call, null, "emergency_disabled", DateTime.UtcNow);
            try { await calls.UpdateAsync(call, ct); } catch (DbUpdateException ex) { logger.LogWarning(ex, "Falha ao encerrar chamada {CallId} em emergência", call.Id); }
            return Fail<SupportCallLeaseDto>("emergency_disabled");
        }
        if (call.Status != SupportCallStatus.Active) return Fail<SupportCallLeaseDto>("call_not_active");
        var participant = agentId is { } aid
            ? (call.AgentId == aid ? await calls.GetEndUserParticipantAsync(call.Id, aid, ct) : null)
            : await calls.GetParticipantByUserAsync(call.Id, userId!.Value, ct);
        if (participant is null) return Fail<SupportCallLeaseDto>("not_participant", forbidden: true);
        if (userId is { } uid && !await chatAccess.HasActiveMembershipAsync(call.ChatSessionId, uid, ct))
            return Fail<SupportCallLeaseDto>("not_participant", forbidden: true);
        if (participant.Status != SupportCallParticipantStatus.Active) return Fail<SupportCallLeaseDto>("not_active");
        if (participant.Generation != generation) return Fail<SupportCallLeaseDto>("stale_generation");
        var now = DateTime.UtcNow;
        if (participant.LeaseExpiresAt is not { } lease || lease <= now) return Fail<SupportCallLeaseDto>("lease_expired");
        participant.LeaseExpiresAt = now.AddSeconds(Math.Max(15, _options.JoinLeaseSeconds));
        participant.UpdatedAt = now;
        try { await calls.UpdateParticipantAsync(participant, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente no heartbeat da chamada {CallId}", call.Id);
            return Fail<SupportCallLeaseDto>("concurrent_update");
        }
        return Result<SupportCallLeaseDto>.Success(new SupportCallLeaseDto(call.Id, participant.Id, participant.Generation, call.Version, participant.LeaseExpiresAt.Value));
    }

    public async Task ReassignHostAsync(Guid sessionId, Guid fromUserId, Guid toUserId, CancellationToken ct = default)
    {
        var call = await calls.GetOpenForSessionAsync(sessionId, ct);
        if (call is null) return;
        var oldHost = await calls.GetParticipantByUserAsync(call.Id, fromUserId, ct);
        var newHost = await calls.GetParticipantByUserAsync(call.Id, toUserId, ct);
        try
        {
            if (newHost is null)
            {
                if (await calls.CountSeatsAsync(call.Id, ct) >= Math.Clamp(_options.MaxParticipants, 2, 8)) return;
                newHost = new SupportCallParticipant
                {
                    Id = Guid.NewGuid(), CallId = call.Id, UserId = toUserId, Role = SupportCallParticipantRole.Host,
                    Status = SupportCallParticipantStatus.Invited, InvitedByUserId = fromUserId,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
                };
                await calls.AddParticipantAsync(newHost, ct);
            }
            else if (newHost.Role != SupportCallParticipantRole.Host)
            {
                newHost.Role = SupportCallParticipantRole.Host; newHost.UpdatedAt = DateTime.UtcNow;
                await calls.UpdateParticipantAsync(newHost, ct);
            }
            if (oldHost is not null && oldHost.UserId != toUserId && oldHost.Role == SupportCallParticipantRole.Host)
            {
                oldHost.Role = SupportCallParticipantRole.Guest; oldHost.UpdatedAt = DateTime.UtcNow;
                await calls.UpdateParticipantAsync(oldHost, ct);
            }
            call.Version++; await calls.UpdateAsync(call, ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao reatribuir anfitrião da chamada {CallId}", call.Id);
        }
    }

    public async Task<int> ExpireStaleAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        var expired = await calls.GetExpiredRingingAsync(nowUtc, 200, ct);
        foreach (var call in expired)
        {
            ExpireRinging(call, nowUtc, "ring_timeout");
            await calls.UpdateAsync(call, ct);
        }
        var affected = expired.Count;
        var expiredHostInvites = await calls.GetExpiredHostInviteCallsAsync(nowUtc, 200, ct);
        foreach (var call in expiredHostInvites)
        {
            if (call.Status != SupportCallStatus.Active) continue;
            if (!call.Participants.Any(p => p.Role == SupportCallParticipantRole.Host && p.Status == SupportCallParticipantStatus.Invited)) continue;
            Finish(call, null, "host_invite_expired", nowUtc);
            await calls.UpdateAsync(call, ct);
            affected++;
        }
        var expiredLeases = await calls.GetExpiredLeaseParticipantsAsync(nowUtc, 200, ct);
        foreach (var callId in expiredLeases.Select(p => p.CallId).Distinct())
        {
            var call = await calls.GetByIdAsync(callId, ct);
            if (call is null || call.Status != SupportCallStatus.Active) continue;
            var expiredIds = expiredLeases.Where(p => p.CallId == callId).Select(p => p.Id).ToHashSet();
            if (call.Participants.Any(p => expiredIds.Contains(p.Id) && p.Role == SupportCallParticipantRole.EndUser && p.Status == SupportCallParticipantStatus.Active))
            {
                Finish(call, null, "lease_expired", nowUtc);
                await calls.UpdateAsync(call, ct);
                affected++; continue;
            }
            var changed = false;
            foreach (var p in call.Participants.Where(p => expiredIds.Contains(p.Id) && p.Status == SupportCallParticipantStatus.Active))
            {
                p.Status = SupportCallParticipantStatus.Left; p.LeftAt = nowUtc; p.LeaseExpiresAt = null;
                p.Generation += 1; p.UpdatedAt = nowUtc; changed = true;
            }
            if (changed) { call.Version++; await calls.UpdateAsync(call, ct); affected++; }
        }
        return affected;
    }

    public async Task<int> EndForSessionAsync(Guid sessionId, string reason, CancellationToken ct = default)
    {
        var call = await calls.GetOpenForSessionAsync(sessionId, ct);
        if (call is null) return 0;
        Finish(call, null, reason, DateTime.UtcNow);
        try { await calls.UpdateAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao encerrar chamada {CallId} pela sessão {SessionId}", call.Id, sessionId);
            return 0;
        }
        return 1;
    }

    public async Task<int> RemoveUserFromCallAsync(Guid sessionId, Guid userId, CancellationToken ct = default)
    {
        var call = await calls.GetOpenForSessionAsync(sessionId, ct);
        if (call is null) return 0;
        var p = await calls.GetParticipantByUserAsync(call.Id, userId, ct);
        if (p is null || p.Role == SupportCallParticipantRole.Host) return 0;
        p.Status = SupportCallParticipantStatus.Removed; p.LeftAt = DateTime.UtcNow; p.LeaseExpiresAt = null; p.UpdatedAt = DateTime.UtcNow;
        call.Version++;
        try { await calls.UpdateAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao remover usuário {UserId} da chamada {CallId}", userId, call.Id);
            return 0;
        }
        await TryNotifyAsync(new NotificationPublishRequest(
            EventType: "support_call_removed", Topic: "support-call", Title: "Você saiu da chamada de suporte",
            Message: "Seu acesso a esta chamada foi removido.",
            Payload: new { callId = call.Id, sessionId = call.ChatSessionId },
            RecipientUserId: userId), ct);
        return 1;
    }

    public async Task<bool> HasOpenCallAsync(Guid sessionId, CancellationToken ct = default)
        => await calls.GetOpenForSessionAsync(sessionId, ct) is not null;

    public async Task<int> EnforceEmergencyDisabledAsync(CancellationToken ct = default)
    {
        var availability = await policyGate.GetAvailabilityAsync(null, null, ct);
        if (!availability.EmergencyDisabled) return 0;

        var active = await calls.GetActiveCallsAsync(500, ct);
        var ended = 0;
        foreach (var call in active)
        {
            Finish(call, null, "emergency_disabled", DateTime.UtcNow);
            try { await calls.UpdateAsync(call, ct); ended++; }
            catch (DbUpdateException ex) { logger.LogWarning(ex, "Falha ao encerrar chamada {CallId} na emergência", call.Id); }
        }
        return ended;
    }

    private async Task<Result<SupportCallDto>> EndInternalAsync(SupportCall call, Guid? endedByUserId, string reason, CancellationToken ct)
    {
        Finish(call, endedByUserId, reason, DateTime.UtcNow);
        try { await calls.UpdateAsync(call, ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao encerrar a chamada {CallId}", call.Id);
            return Fail<SupportCallDto>("concurrent_update");
        }
        return Result<SupportCallDto>.Success(await MapAsync(call, ct));
    }

    private void Finish(SupportCall call, Guid? endedByUserId, string reason, DateTime now)
    {
        call.Status = SupportCallStatus.Ended; call.EndedAt = now; call.EndReason = reason; call.EndedByUserId = endedByUserId;
        foreach (var p in call.Participants)
        {
            if (p.Status == SupportCallParticipantStatus.Invited) p.Status = SupportCallParticipantStatus.Expired;
            else if (p.Status is SupportCallParticipantStatus.Active or SupportCallParticipantStatus.Left) { p.Status = SupportCallParticipantStatus.Left; p.LeftAt ??= now; }
            p.LeaseExpiresAt = null; p.UpdatedAt = now;
        }
        call.Version++; call.UpdatedAt = now;
    }

    private void ExpireRinging(SupportCall call, DateTime now, string reason)
    {
        call.Status = SupportCallStatus.Missed; call.EndedAt = now; call.EndReason = reason; call.Version++;
        foreach (var p in call.Participants)
        {
            if (p.Role == SupportCallParticipantRole.EndUser) { p.Status = SupportCallParticipantStatus.Expired; p.UpdatedAt = now; }
            else if (p.Status is SupportCallParticipantStatus.Active or SupportCallParticipantStatus.Invited) { p.Status = SupportCallParticipantStatus.Left; p.LeftAt ??= now; p.UpdatedAt = now; }
            p.LeaseExpiresAt = null;
        }
        call.UpdatedAt = now;
    }

    private async Task<Error?> GateAsync(TicketChatSession session, CancellationToken ct)
    {
        // WebRTC efetivo + política de chamadas. Quedas de conexão WebRTC não
        // caem para NATS; o gate só decide se a chamada pode começar/entrar.
        var capabilities = await policyGate.GetCapabilitiesAsync(session.ClientId, session.SiteId, ct);
        return capabilities.CallAvailable ? null : Error.Conflict(capabilities.CallUnavailableReason);
    }

    private async Task<SupportCallCapabilitiesDto> GetCapabilitiesDtoAsync(Guid? clientId, Guid? siteId, CancellationToken ct)
    {
        var c = await policyGate.GetCapabilitiesAsync(clientId, siteId, ct);
        return new SupportCallCapabilitiesDto(c.WebRtcEnabled, c.CallsEnabled, c.EmergencyDisabled,
            c.CallAvailable, c.CallUnavailableReason, c.WebRtcSource, c.CallsSource);
    }

    private async Task<SupportCallDto> MapAsync(SupportCall call, CancellationToken ct)
    {
        var participants = await calls.GetParticipantsAsync(call.Id, ct);
        var roster = new List<SupportCallParticipantDto>(participants.Count);
        foreach (var p in participants)
        {
            var name = p.Role == SupportCallParticipantRole.EndUser
                ? "Pessoa atendida"
                : await nameResolver.ResolveAsync(p.UserId, "Suporte", ct);
            roster.Add(new SupportCallParticipantDto(p.Id, p.UserId, p.AgentId, name, p.Role.ToString(), p.Status.ToString()));
        }
        return new SupportCallDto(call.Id, call.ChatSessionId, call.TicketId, call.AgentId, call.Status.ToString(), call.Version,
            call.InitiatedByUserId, call.CreatedAt, call.RingExpiresAt, call.AcceptedAt, call.StartedAt, call.EndedAt,
            call.EndReason, roster);
    }

    private static Result<T> Fail<T>(string code, bool notFound = false, bool forbidden = false) where T : notnull
        => Result<T>.Failure(notFound ? Error.NotFound(code) : forbidden ? Error.Forbidden(code) : Error.Conflict(code));

    private async Task TryNotifyAsync(NotificationPublishRequest request, CancellationToken ct)
    {
        try { await notifications.PublishAsync(request, cancellationToken: ct); }
        catch (Exception ex) { logger.LogWarning(ex, "Falha ao publicar notificação {EventType} da chamada", request.EventType); }
    }
}
