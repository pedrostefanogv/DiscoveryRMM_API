using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Tickets.Chat.Commands;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Cqrs.Tickets.Chat.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Cqrs.Tickets.Chat;

/// <summary>Fluxo de convite e remoção de colaboradores internos do chat.</summary>
public sealed class InviteTicketChatParticipantCommandHandler(
    ITicketChatRepository chatRepository,
    ITicketChatParticipantRepository participants,
    IChatUserNameResolver userNameResolver,
    INotificationService notificationService,
    ILogger<InviteTicketChatParticipantCommandHandler> logger,
    ISupportChatCandidateDirectory? candidateDirectory = null)
    : IRequestHandler<InviteTicketChatParticipantCommand, Result<TicketChatParticipantDto>>
{
    private static readonly TimeSpan InviteTtl = TimeSpan.FromMinutes(30);

    public async ValueTask<Result<TicketChatParticipantDto>> Handle(InviteTicketChatParticipantCommand cmd, CancellationToken ct)
    {
        if (cmd.TargetUserId == Guid.Empty)
            return Result<TicketChatParticipantDto>.Failure(Error.Validation("userId", "Usuário a convidar é obrigatório."));
        if (cmd.RequestedByUserId is null || cmd.RequestedByUserId == cmd.TargetUserId)
            return Result<TicketChatParticipantDto>.Failure(Error.Validation("userId", "O convite precisa ser para outro usuário."));

        var session = await chatRepository.GetByIdAsync(cmd.SessionId, ct);
        if (session is null)
            return Result<TicketChatParticipantDto>.Failure(Error.NotFound("Sessão de chat não encontrada."));
        if (session.Status is not (TicketChatSessionStatus.Pending or TicketChatSessionStatus.Active))
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("session_not_active"));

        var requester = await participants.GetAsync(session.Id, cmd.RequestedByUserId.Value, ct);
        if (requester is null || !requester.IsActive || !requester.IsOwner)
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("not_owner"));

        if (candidateDirectory is not null
            && !await candidateDirectory.IsEligibleAsync(cmd.TargetUserId, session.ClientId, session.SiteId, ct))
            return Result<TicketChatParticipantDto>.Failure(Error.Forbidden("target_not_eligible"));

        var now = DateTime.UtcNow;
        var existing = await participants.GetAsync(session.Id, cmd.TargetUserId, ct);
        var isNew = existing is null;
        if (existing is not null)
        {
            if (existing.IsActive)
                return Result<TicketChatParticipantDto>.Failure(Error.Conflict("already_participant"));
            if (existing.Status == TicketChatParticipantStatus.Invited && existing.ExpiresAt is { } expiry && expiry > now)
                return Result<TicketChatParticipantDto>.Success(await MapAsync(existing, session, ct));
        }

        // Teto inicial do apoio interno. O limite não inclui o Owner e evita que
        // um convite repetido crie uma audiência sem controle.
        if (await participants.CountActiveCollaboratorsAsync(session.Id, ct) >= 5
            && existing?.Status != TicketChatParticipantStatus.Active)
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("participant_limit"));

        var invitedByName = await userNameResolver.ResolveAsync(cmd.RequestedByUserId, cmd.RequestedByName ?? string.Empty, ct);
        existing ??= new TicketChatParticipant
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            UserId = cmd.TargetUserId,
            CreatedAt = now
        };
        existing.Role = TicketChatParticipantRole.Collaborator;
        existing.Status = TicketChatParticipantStatus.Invited;
        existing.InvitedByUserId = cmd.RequestedByUserId;
        existing.InvitedByName = Trim(invitedByName, 255);
        existing.AcceptedAt = null;
        existing.DeclinedAt = null;
        existing.RemovedAt = null;
        existing.ExpiresAt = now.Add(InviteTtl);
        existing.UpdatedAt = now;

        if (existing.CreatedAt == default) existing.CreatedAt = now;
        try
        {
            if (isNew) await participants.AddAsync(existing, ct); else await participants.UpdateAsync(existing, ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Conflito concorrente ao convidar usuário {TargetUserId} para a sessão {SessionId}", cmd.TargetUserId, session.Id);
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("concurrent_update"));
        }

        try
        {
            await notificationService.PublishAsync(new NotificationPublishRequest(
                EventType: "ticket_chat_collaboration_invite", Topic: "ticket-chat",
                Title: "Convite para acompanhar um chat de suporte",
                Message: $"{invitedByName} convidou você para acompanhar uma conversa de suporte.",
                Severity: NotificationSeverity.Informational,
                Payload: new { sessionId = session.Id, participantId = existing.Id, ticketId = session.TicketId, agentId = session.AgentId, tab = "chat" },
                RecipientUserId: cmd.TargetUserId), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao notificar convite de colaboração {ParticipantId}", existing.Id);
        }

        return Result<TicketChatParticipantDto>.Success(await MapAsync(existing, session, ct));
    }

    private async Task<TicketChatParticipantDto> MapAsync(TicketChatParticipant p, TicketChatSession s, CancellationToken ct)
        => TicketChatParticipantMapper.Map(p, s, await userNameResolver.ResolveAsync(p.UserId, string.Empty, ct));

    private static string? Trim(string? value, int max)
    {
        value = (value ?? string.Empty).Trim();
        return value.Length == 0 ? null : value.Length <= max ? value : value[..max];
    }
}

public sealed class AcceptTicketChatParticipantInviteCommandHandler(
    ITicketChatRepository chatRepository,
    ITicketChatParticipantRepository participants,
    ITicketChatEnvelopePublisher envelopePublisher,
    IChatUserNameResolver userNameResolver,
    INotificationService notificationService,
    ILogger<AcceptTicketChatParticipantInviteCommandHandler> logger,
    ISupportChatCandidateDirectory? candidateDirectory = null)
    : IRequestHandler<AcceptTicketChatParticipantInviteCommand, Result<TicketChatParticipantDto>>
{
    public async ValueTask<Result<TicketChatParticipantDto>> Handle(AcceptTicketChatParticipantInviteCommand cmd, CancellationToken ct)
    {
        var participant = await participants.GetByIdAsync(cmd.ParticipantId, ct);
        if (participant is null || participant.UserId != cmd.UserId || participant.Status != TicketChatParticipantStatus.Invited)
            return Result<TicketChatParticipantDto>.Failure(Error.NotFound("Convite não encontrado."));

        var now = DateTime.UtcNow;
        if (participant.ExpiresAt is { } expiry && expiry <= now)
        {
            participant.Status = TicketChatParticipantStatus.Expired;
            participant.UpdatedAt = now;
            await participants.UpdateAsync(participant, ct);
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("invite_expired"));
        }

        var session = await chatRepository.GetByIdAsync(participant.SessionId, ct);
        if (session is null || session.Status is not (TicketChatSessionStatus.Pending or TicketChatSessionStatus.Active))
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("session_not_active"));

        if (candidateDirectory is not null
            && !await candidateDirectory.IsEligibleAsync(cmd.UserId, session.ClientId, session.SiteId, ct))
            return Result<TicketChatParticipantDto>.Failure(Error.Forbidden("target_not_eligible"));

        if (participant.Role == TicketChatParticipantRole.Collaborator
            && await participants.CountActiveCollaboratorsAsync(session.Id, ct) >= 5)
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("participant_limit"));

        participant.Status = TicketChatParticipantStatus.Active;
        participant.AcceptedAt = now;
        participant.ExpiresAt = null;
        participant.UpdatedAt = now;
        await participants.UpdateAsync(participant, ct);

        var name = (await userNameResolver.ResolveAsync(cmd.UserId, "apoio", ct)).Trim();
        var systemMessage = new TicketChatMessage
        {
            Id = Guid.NewGuid(), SessionId = session.Id, ClientMessageId = Guid.NewGuid(),
            AuthorKind = TicketChatAuthorKind.System,
            Body = $"{name} entrou como apoio do suporte nesta conversa.", CreatedAt = now
        };
        var (saved, _) = await chatRepository.AppendMessageAsync(session.Id, systemMessage, [], ct);
        await envelopePublisher.PublishMessageToAgentAsync(session, saved, ct);
        await envelopePublisher.PublishActivitySignalAsync(session, saved, ct);
        await envelopePublisher.PublishSessionStatusSignalAsync(session, ct);

        if (participant.InvitedByUserId is { } inviterId)
        {
            try
            {
                await notificationService.PublishAsync(new NotificationPublishRequest(
                    EventType: "ticket_chat_collaborator_joined", Topic: "ticket-chat",
                    Title: "Seu convite foi aceito", Message: $"{name} entrou como apoio na conversa de suporte.",
                    Payload: new { sessionId = session.Id, participantId = participant.Id, ticketId = session.TicketId, agentId = session.AgentId },
                    RecipientUserId: inviterId), ct);
            }
            catch (Exception ex) { logger.LogWarning(ex, "Falha ao notificar aceite de colaborador {ParticipantId}", participant.Id); }
        }

        return Result<TicketChatParticipantDto>.Success(TicketChatParticipantMapper.Map(participant, session, name));
    }
}

public sealed class DeclineTicketChatParticipantInviteCommandHandler(
    ITicketChatParticipantRepository participants)
    : IRequestHandler<DeclineTicketChatParticipantInviteCommand, Result<TicketChatParticipantDto>>
{
    public async ValueTask<Result<TicketChatParticipantDto>> Handle(DeclineTicketChatParticipantInviteCommand cmd, CancellationToken ct)
    {
        var participant = await participants.GetByIdAsync(cmd.ParticipantId, ct);
        if (participant is null || participant.UserId != cmd.UserId || participant.Status != TicketChatParticipantStatus.Invited)
            return Result<TicketChatParticipantDto>.Failure(Error.NotFound("Convite não encontrado."));

        participant.Status = TicketChatParticipantStatus.Declined;
        participant.DeclinedAt = DateTime.UtcNow;
        participant.UpdatedAt = DateTime.UtcNow;
        await participants.UpdateAsync(participant, ct);
        return Result<TicketChatParticipantDto>.Success(TicketChatParticipantMapper.Map(participant, null, null));
    }
}

public sealed class RemoveTicketChatParticipantCommandHandler(
    ITicketChatRepository chatRepository,
    ITicketChatParticipantRepository participants,
    ITicketChatEnvelopePublisher envelopePublisher,
    IChatUserNameResolver userNameResolver,
    INotificationService notificationService,
    ILogger<RemoveTicketChatParticipantCommandHandler> logger,
    ISupportCallService? supportCallService = null)
    : IRequestHandler<RemoveTicketChatParticipantCommand, Result<TicketChatParticipantDto>>
{
    public async ValueTask<Result<TicketChatParticipantDto>> Handle(RemoveTicketChatParticipantCommand cmd, CancellationToken ct)
    {
        var session = await chatRepository.GetByIdAsync(cmd.SessionId, ct);
        if (session is null)
            return Result<TicketChatParticipantDto>.Failure(Error.NotFound("Sessão de chat não encontrada."));
        if (cmd.RequestedByUserId is null)
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("not_owner"));

        var requester = await participants.GetAsync(session.Id, cmd.RequestedByUserId.Value, ct);
        if (requester is null || !requester.IsActive || !requester.IsOwner)
            return Result<TicketChatParticipantDto>.Failure(Error.Conflict("not_owner"));

        var target = await participants.GetAsync(session.Id, cmd.TargetUserId, ct);
        if (target is null || target.Role == TicketChatParticipantRole.Owner
            || target.Status is not (TicketChatParticipantStatus.Invited or TicketChatParticipantStatus.Active))
            return Result<TicketChatParticipantDto>.Failure(Error.NotFound("Colaborador ativo não encontrado."));

        var now = DateTime.UtcNow;
        target.Status = target.Status == TicketChatParticipantStatus.Invited
            ? TicketChatParticipantStatus.Expired : TicketChatParticipantStatus.Removed;
        target.RemovedAt = now;
        target.UpdatedAt = now;
        await participants.UpdateAsync(target, ct);
        if (supportCallService is not null)
            await supportCallService.RemoveUserFromCallAsync(session.Id, target.UserId, ct);

        var requesterName = (await userNameResolver.ResolveAsync(cmd.RequestedByUserId, cmd.RequestedByName ?? "suporte", ct)).Trim();
        var targetName = (await userNameResolver.ResolveAsync(cmd.TargetUserId, "apoio", ct)).Trim();
        var systemMessage = new TicketChatMessage
        {
            Id = Guid.NewGuid(), SessionId = session.Id, ClientMessageId = Guid.NewGuid(),
            AuthorKind = TicketChatAuthorKind.System,
            Body = $"{targetName} saiu do apoio do suporte nesta conversa.", CreatedAt = now
        };
        var (saved, _) = await chatRepository.AppendMessageAsync(session.Id, systemMessage, [], ct);
        await envelopePublisher.PublishMessageToAgentAsync(session, saved, ct);
        await envelopePublisher.PublishActivitySignalAsync(session, saved, ct);
        await envelopePublisher.PublishSessionStatusSignalAsync(session, ct);

        try
        {
            await notificationService.PublishAsync(new NotificationPublishRequest(
                EventType: "ticket_chat_collaborator_removed", Topic: "ticket-chat",
                Title: "Você foi removido do chat de suporte",
                Message: $"{requesterName} removeu seu acesso à conversa.",
                Payload: new { sessionId = session.Id, participantId = target.Id },
                RecipientUserId: target.UserId), ct);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Falha ao notificar remoção de colaborador {ParticipantId}", target.Id); }

        return Result<TicketChatParticipantDto>.Success(TicketChatParticipantMapper.Map(target, session, targetName));
    }
}

public sealed class GetTicketChatParticipantsQueryHandler(
    ITicketChatParticipantRepository participants,
    IChatUserNameResolver userNameResolver,
    ITicketChatRepository chatRepository)
    : IRequestHandler<GetTicketChatParticipantsQuery, Result<IReadOnlyList<TicketChatParticipantDto>>>
{
    public async ValueTask<Result<IReadOnlyList<TicketChatParticipantDto>>> Handle(GetTicketChatParticipantsQuery query, CancellationToken ct)
    {
        var session = await chatRepository.GetByIdAsync(query.SessionId, ct);
        if (session is null) return Result<IReadOnlyList<TicketChatParticipantDto>>.Failure(Error.NotFound("Sessão de chat não encontrada."));
        var rows = await participants.GetForSessionAsync(session.Id, ct);
        var list = new List<TicketChatParticipantDto>(rows.Count);
        foreach (var p in rows)
        {
            var name = await userNameResolver.ResolveAsync(p.UserId, string.Empty, ct);
            list.Add(TicketChatParticipantMapper.Map(p, session, name));
        }
        return Result<IReadOnlyList<TicketChatParticipantDto>>.Success(list);
    }
}

public sealed class GetPendingTicketChatInvitesQueryHandler(
    ITicketChatParticipantRepository participants,
    ITicketChatRepository chatRepository,
    IChatUserNameResolver userNameResolver)
    : IRequestHandler<GetPendingTicketChatInvitesQuery, Result<IReadOnlyList<TicketChatParticipantDto>>>
{
    public async ValueTask<Result<IReadOnlyList<TicketChatParticipantDto>>> Handle(GetPendingTicketChatInvitesQuery query, CancellationToken ct)
    {
        var rows = await participants.GetPendingForUserAsync(query.UserId, ct);
        var list = new List<TicketChatParticipantDto>(rows.Count);
        foreach (var p in rows)
        {
            var session = await chatRepository.GetByIdAsync(p.SessionId, ct);
            if (session is null) continue;
            var name = await userNameResolver.ResolveAsync(p.UserId, string.Empty, ct);
            list.Add(TicketChatParticipantMapper.Map(p, session, name));
        }
        return Result<IReadOnlyList<TicketChatParticipantDto>>.Success(list);
    }
}

internal static class TicketChatParticipantMapper
{
    public static TicketChatParticipantDto Map(TicketChatParticipant p, TicketChatSession? session, string? displayName)
        => new(p.Id, p.SessionId, session?.TicketId, session?.AgentId, p.UserId,
            string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(),
            p.Role.ToString(), p.Status.ToString(), p.InvitedByUserId, p.InvitedByName,
            p.CreatedAt, p.AcceptedAt, p.ExpiresAt);
}
