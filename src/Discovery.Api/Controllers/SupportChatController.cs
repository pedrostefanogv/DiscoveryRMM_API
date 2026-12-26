using Discovery.Api.Filters;
using Discovery.Core.Cqrs.Configurations.Queries;
using Discovery.Core.Cqrs.Tickets.Chat.Commands;
using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Cqrs.Tickets.Chat.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Mediator;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

/// <summary>
/// Chat de suporte AVULSO (sem chamado) — lado do atendente no console web,
/// aberto direto pela lista/detalhe do agent.
///
/// O fluxo vinculado a chamado continua no <see cref="TicketChatController"/>.
/// Os dois compartilham a mesma sessão/mensagens/anexos e o mesmo stream NATS:
/// o que muda é a porta de entrada e a ausência de chamado (ticket_id nulo).
///
/// Acesso: quando a sessão está vinculada a um chamado (a máquina já estava em
/// chat pelo ticket), a regra de acesso do chamado continua valendo.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/support-chat")]
public class SupportChatController(
    IMediator mediator,
    ITicketChatRepository chatRepository,
    ITicketChatAccessGuard chatAccessGuard,
    IAgentRepository agentRepository,
    ISiteRepository siteRepository,
    ITicketAccessGuard accessGuard,
    IScopeContext scopeContext,
    ITicketChatPresenceService presenceService,
    IAttachmentService attachmentService,
    IAttachmentRepository attachmentRepository,
    ITicketChatEnvelopePublisher? envelopePublisher = null,
    IChatUserNameResolver? userNameResolver = null,
    ITicketChatParticipantRepository? participantRepository = null) : ControllerBase
{
    /// <summary>Anexos de conversa vinculada a CHAMADO (compatível com o histórico já gravado).</summary>
    private const string TicketChatEntityType = "TicketChat";

    /// <summary>Anexos de conversa AVULSA (sem chamado), ligados à SESSÃO.</summary>
    private const string AdHocChatEntityType = "SupportChat";

    private string CurrentUserName => User?.Identity?.Name
        ?? (HttpContext.Items["Username"] as string)
        ?? "suporte";

    private Guid? CurrentUserId => HttpContext.Items["UserId"] as Guid?;

    // ── Sessão ────────────────────────────────────────────────────────────

    /// <summary>
    /// Sessão da máquina (a mais recente, com QUALQUER status) — HasSession=false
    /// quando a máquina nunca teve sessão OU quando a sessão mais recente não é
    /// visível para o atendente autenticado.
    ///
    /// BUG CORRIGIDO (privacy): a consulta devolvia a última sessão da máquina
    /// com QUALQUER status, de QUALQUER atendente. Ao abrir o chat de um agent o
    /// console exibia a conversa anterior (de outro operador/turno, sobre outro
    /// usuário final) e ainda carregava as mensagens dela. Agora a conversa
    /// AVULSA só é devolvida para quem a iniciou; o vínculo por chamado continua
    /// seguindo a regra de acesso do chamado.
    ///
    /// BUG CORRIGIDO (estado): consultava só Pending/Active e devolvia
    /// HasSession=false assim que a sessão virava Declined. O console ficava com
    /// o último snapshot "Pending" na tela — o atendente via "Aguardando
    /// confirmação" para sempre depois do "Agora não" do usuário. O painel
    /// precisa receber o DESFECHO (Declined/Expired/Ended) para sair da espera;
    /// para o mesmo atendente o desfecho continua sendo devolvido.
    /// </summary>
    [HttpGet("agents/{agentId:guid}/sessions/current")]
    [RequirePermission(ResourceType.SupportChat, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCurrentForAgent(Guid agentId, CancellationToken ct)
    {
        var session = await chatRepository.GetLatestForAgentAsync(agentId, ct);
        if (session is null)
            return Ok(new TicketChatStateDto(false, null));

        // Fail-closed: nada de sessão avulsa alheia (nem o DTO, nem as mensagens).
        if (!await CanAccessSessionAsync(session, ActionType.View, ct))
            return Ok(new TicketChatStateDto(false, null));

        var state = await mediator.Send(new GetTicketChatSessionQuery(session.Id), ct);
        return state.ToActionResult();
    }

    /// <summary>Abre a conversa com a máquina (ou devolve a sessão atual da máquina).</summary>
    [HttpPost("agents/{agentId:guid}/sessions")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> StartForAgent(Guid agentId, CancellationToken ct)
    {
        // Escopo: o atendente só abre conversa com máquina permitida no ACL.
        var (clientId, siteId) = await ResolveAgentScopeAsync(agentId, ct);
        if (!await CanAccessAgentScopeAsync(clientId, siteId, ct))
            return NotFound();

        var result = await mediator.Send(
            new StartAgentSupportChatSessionCommand(agentId, CurrentUserId, CurrentUserName), ct);

        if (result.IsFailure)
        {
            var error = result.Errors[0];
            if (string.Equals(error.Code, "Conflict", StringComparison.Ordinal))
                return Conflict(new { code = error.Message, error = DescribeConflict(error.Message) });
        }

        return result.ToActionResult();
    }

    // ── Mensagens ─────────────────────────────────────────────────────────

    /// <summary>Snapshot incremental das mensagens da sessão.</summary>
    [HttpGet("sessions/{sessionId:guid}/messages")]
    [RequirePermission(ResourceType.SupportChat, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetMessages(
        Guid sessionId,
        [FromQuery] long afterSequence = 0,
        [FromQuery] int limit = 200,
        CancellationToken ct = default,
        [FromQuery] long? beforeSequence = null)
    {
        if (await ResolveSessionAsync(sessionId, ActionType.View, ct) is null)
            return NotFound();

        var result = await mediator.Send(new GetTicketChatMessagesQuery(sessionId, afterSequence, limit, beforeSequence), ct);
        return result.ToActionResult();
    }

    /// <summary>Envia uma mensagem do atendente.</summary>
    [HttpPost("sessions/{sessionId:guid}/messages")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SendMessage(
        Guid sessionId,
        [FromBody] SendTicketChatMessageRequest request,
        CancellationToken ct = default)
    {
        if (await ResolveSessionAsync(sessionId, ActionType.Edit, ct) is null)
            return NotFound();

        var result = await mediator.Send(new SendTicketChatMessageCommand(
            sessionId,
            CurrentUserId,
            CurrentUserName,
            "support",
            request?.Body ?? string.Empty,
            request?.AttachmentIds,
            request?.ClientMessageId), ct);

        if (result.IsFailure && string.Equals(result.Errors[0].Code, "Conflict", StringComparison.Ordinal))
            return Conflict(new { code = result.Errors[0].Message, error = "A conversa não está ativa." });

        return result.ToActionResult();
    }

    /// <summary>Encerra a sessão pelo suporte.</summary>
    [HttpPost("sessions/{sessionId:guid}/end")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> EndSession(Guid sessionId, CancellationToken ct)
    {
        if (await ResolveSessionAsync(sessionId, ActionType.Edit, ct) is null)
            return NotFound();

        var result = await mediator.Send(new EndTicketChatSessionCommand(sessionId, "support", "support_closed", CurrentUserId), ct);
        return result.ToActionResult();
    }

    /// <summary>Sinal efêmero de "digitando..." para o agent.</summary>
    [HttpPost("sessions/{sessionId:guid}/typing")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> SendTyping(Guid sessionId, [FromBody] TicketChatTypingRequest request, CancellationToken ct = default)
    {
        var session = await ResolveSessionAsync(sessionId, ActionType.Edit, ct);
        if (session is null)
            return NotFound();

        if (RequireActiveSession(session) is { } inactive)
            return inactive;

        if (envelopePublisher is not null)
        {
            var displayName = userNameResolver is not null
                ? await userNameResolver.ResolveAsync(CurrentUserId, CurrentUserName, ct)
                : CurrentUserName;
            await envelopePublisher.PublishTypingAsync(session, "support", displayName, request?.IsTyping ?? true, ct);
        }
        return NoContent();
    }

    /// <summary>Solicita uma ação assistida (ex.: captura de tela) ao usuário final.</summary>
    [HttpPost("sessions/{sessionId:guid}/assisted-action")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> RequestAssistedAction(Guid sessionId, [FromBody] TicketChatAssistedActionRequest request, CancellationToken ct = default)
    {
        if (await ResolveSessionAsync(sessionId, ActionType.Edit, ct) is null)
            return NotFound();

        var result = await mediator.Send(new RequestTicketChatAssistedActionCommand(
            sessionId,
            request?.ActionType ?? string.Empty,
            CurrentUserId,
            CurrentUserName), ct);

        if (result.IsFailure && string.Equals(result.Errors[0].Code, "Conflict", StringComparison.Ordinal))
            return Conflict(new { code = result.Errors[0].Message, error = DescribeConflict(result.Errors[0].Message) });

        return result.ToActionResult();
    }

    /// <summary>Transfere a conversa ativa/pendente para outro técnico.</summary>
    [HttpPost("sessions/{sessionId:guid}/transfer")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> TransferSession(Guid sessionId, [FromBody] TransferTicketChatRequest request, CancellationToken ct = default)
    {
        if (await ResolveOwnedSessionAsync(sessionId, ActionType.Edit, ct) is null)
            return NotFound();

        var result = await mediator.Send(new TransferTicketChatSessionCommand(
            sessionId,
            request?.TargetUserId ?? Guid.Empty,
            CurrentUserId,
            CurrentUserName), ct);

        if (result.IsFailure && string.Equals(result.Errors[0].Code, "Conflict", StringComparison.Ordinal))
            return Conflict(new { code = result.Errors[0].Message, error = DescribeConflict(result.Errors[0].Message) });

        return result.ToActionResult();
    }

    /// <summary>Converte a conversa avulsa em um novo chamado ou vincula a um chamado existente.</summary>
    [HttpPost("sessions/{sessionId:guid}/link-ticket")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> LinkToTicket(Guid sessionId, [FromBody] LinkSupportChatToTicketRequest request, CancellationToken ct = default)
    {
        if (await ResolveOwnedSessionAsync(sessionId, ActionType.Edit, ct) is null)
            return NotFound();

        if (request?.ExistingTicketId is { } existingTicketId && existingTicketId != Guid.Empty
            && !await accessGuard.CanAccessTicketAsync(existingTicketId, ActionType.Edit, ct))
        {
            return NotFound();
        }

        var result = await mediator.Send(new LinkSupportChatToTicketCommand(
            sessionId,
            request?.ExistingTicketId,
            request?.Title,
            request?.Description,
            request?.Priority ?? TicketPriority.Medium,
            request?.DepartmentId,
            CurrentUserId,
            CurrentUserName), ct);

        if (result.IsFailure && string.Equals(result.Errors[0].Code, "Conflict", StringComparison.Ordinal))
            return Conflict(new { code = result.Errors[0].Message, error = DescribeConflict(result.Errors[0].Message) });

        return result.ToActionResult();
    }

    /// <summary>Reenvia o convite de uma sessão pendente.</summary>
    [HttpPost("sessions/{sessionId:guid}/invite/retry")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> RetryInvite(Guid sessionId, CancellationToken ct)
    {
        if (await ResolveOwnedSessionAsync(sessionId, ActionType.Edit, ct) is null)
            return NotFound();

        var result = await mediator.Send(new RetryTicketChatInviteCommand(sessionId), ct);
        if (result.IsFailure)
        {
            var error = result.Errors[0];
            if (string.Equals(error.Code, "Conflict", StringComparison.Ordinal))
                return Conflict(new { code = error.Message, error = DescribeConflict(error.Message) });
            if (string.Equals(error.Code, "TooManyRequests", StringComparison.Ordinal))
                return StatusCode(StatusCodes.Status429TooManyRequests, new { code = error.Message, error = "Aguarde alguns segundos antes de reenviar o convite." });
        }

        return result.ToActionResult();
    }

    // ── Presença (janela do chat aberta) ──────────────────────────────────

    /// <summary>Heartbeat: o atendente está com a janela desta conversa aberta e em foco.</summary>
    [HttpPost("sessions/{sessionId:guid}/presence")]
    [RequirePermission(ResourceType.SupportChat, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> TouchPresence(Guid sessionId, [FromQuery] string? clientId, CancellationToken ct)
    {
        if (CurrentUserId is not { } userId)
            return Unauthorized();

        if (await ResolveSessionAsync(sessionId, ActionType.View, ct) is null)
            return NotFound();

        await presenceService.TouchSessionAsync(userId, sessionId, clientId, ct);
        return NoContent();
    }

    /// <summary>Limpa a presença (janela fechada, aba oculta ou ao desmontar a tela).</summary>
    [HttpDelete("sessions/{sessionId:guid}/presence")]
    [RequirePermission(ResourceType.SupportChat, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ClearPresence(Guid sessionId, [FromQuery] string? clientId, CancellationToken ct)
    {
        if (CurrentUserId is { } userId)
            await presenceService.ClearSessionAsync(userId, sessionId, clientId, ct);

        return NoContent();
    }

    // ── Anexos ────────────────────────────────────────────────────────────

    /// <summary>Prepara o upload direto no object storage para um anexo do chat.</summary>
    [HttpPost("sessions/{sessionId:guid}/attachments/presigned-upload")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> PrepareAttachmentUpload(
        Guid sessionId,
        [FromBody] PresignedUploadRequestDto req,
        CancellationToken ct)
    {
        var session = await ResolveSessionAsync(sessionId, ActionType.Edit, ct);
        if (session is null)
            return NotFound();

        if (RequireActiveSession(session) is { } inactive)
            return inactive;

        var settingsResult = await mediator.Send(new GetTicketAttachmentSettingsQuery(), ct);
        if (settingsResult.IsFailure || settingsResult.Value is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos estão desabilitados nas configurações do servidor." });

        if (req is null || string.IsNullOrWhiteSpace(req.FileName) || string.IsNullOrWhiteSpace(req.ContentType))
            return BadRequest(new { error = "Nome e tipo do arquivo são obrigatórios." });

        if (!settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido: {req.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo inválido. Máximo permitido: {settings.MaxFileSizeBytes} bytes." });

        var scope = ResolveAttachmentScope(session);
        var result = await attachmentService.PreparePresignedUploadAsync(
            scope.EntityType, scope.EntityId, scope.ClientId, req.FileName, req.ContentType, req.SizeBytes,
            settings.PresignedUploadUrlTtlMinutes, ct);

        return Ok(result);
    }

    /// <summary>Finaliza o upload pré-assinado e persiste o anexo do chat.</summary>
    [HttpPost("sessions/{sessionId:guid}/attachments/complete-upload")]
    [RequirePermission(ResourceType.SupportChat, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CompleteAttachmentUpload(
        Guid sessionId,
        [FromBody] CompleteUploadRequestDto req,
        CancellationToken ct)
    {
        var session = await ResolveSessionAsync(sessionId, ActionType.Edit, ct);
        if (session is null)
            return NotFound();

        if (RequireActiveSession(session) is { } inactive)
            return inactive;

        var settingsResult = await mediator.Send(new GetTicketAttachmentSettingsQuery(), ct);
        if (settingsResult.IsFailure || settingsResult.Value is null)
            return BadRequest(new { error = "Não foi possível ler a configuração de anexos." });
        var settings = settingsResult.Value;

        if (!settings.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Anexos estão desabilitados nas configurações do servidor." });

        if (req is null || !settings.IsContentTypeAllowed(req.ContentType))
            return BadRequest(new { error = $"Tipo de arquivo não permitido: {req?.ContentType}." });

        if (req.SizeBytes <= 0 || req.SizeBytes > settings.MaxFileSizeBytes)
            return BadRequest(new { error = $"Tamanho de arquivo inválido. Máximo permitido: {settings.MaxFileSizeBytes} bytes." });

        try
        {
            var scope = ResolveAttachmentScope(session);
            var attachment = await attachmentService.CompletePresignedUploadAsync(
                req.AttachmentId, scope.EntityType, scope.EntityId, scope.ClientId,
                req.FileName, req.ContentType, req.SizeBytes, req.ObjectKey,
                CurrentUserName, ct);

            if (attachment.SizeBytes > settings.MaxFileSizeBytes)
            {
                await attachmentService.DeleteAttachmentAsync(attachment.Id, ct);
                return StatusCode(StatusCodes.Status413RequestEntityTooLarge, new { error = $"Arquivo excede o tamanho máximo permitido ({settings.MaxFileSizeBytes} bytes)." });
            }

            return Ok(attachment);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Baixa um anexo do chat (streaming same-origin).</summary>
    [HttpGet("sessions/{sessionId:guid}/attachments/{attachmentId:guid}")]
    [RequirePermission(ResourceType.SupportChat, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> DownloadAttachment(Guid sessionId, Guid attachmentId, CancellationToken ct)
    {
        var session = await ResolveSessionAsync(sessionId, ActionType.View, ct);
        if (session is null)
            return NotFound();

        var scope = ResolveAttachmentScope(session);
        var attachment = await attachmentRepository.GetByIdAsync(attachmentId, ct);
        if (attachment is null || attachment.IsDeleted)
            return NotFound();

        var matchesScope =
            (string.Equals(attachment.EntityType, scope.EntityType, StringComparison.OrdinalIgnoreCase) && attachment.EntityId == scope.EntityId)
            || (string.Equals(attachment.EntityType, AdHocChatEntityType, StringComparison.OrdinalIgnoreCase) && attachment.EntityId == session.Id);
        if (!matchesScope)
        {
            return NotFound();
        }

        if (session.TicketId is not null
            && string.Equals(attachment.EntityType, TicketChatEntityType, StringComparison.OrdinalIgnoreCase))
        {
            if (participantRepository is null
                || await participantRepository.GetSessionIdForAttachmentAsync(attachmentId, ct) != session.Id)
            {
                return NotFound();
            }
        }

        try
        {
            var stream = await attachmentService.DownloadAttachmentAsync(attachmentId, ct);
            var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
                ? "application/octet-stream"
                : attachment.ContentType;
            return File(stream, contentType, attachment.FileName);
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Não foi possível baixar o arquivo." });
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    /// <summary>
    /// Devolve a sessão validando o acesso do usuário. Sessão vinculada a
    /// chamado exige acesso ao chamado (mesma regra do console de chamados);
    /// sessão avulsa exige apenas a permissão de chamados já aplicada pela rota.
    /// </summary>
    private async Task<TicketChatSession?> ResolveSessionAsync(Guid sessionId, ActionType action, CancellationToken ct)
    {
        var session = await chatRepository.GetByIdAsync(sessionId, ct);
        if (session is null)
            return null;

        return await CanAccessSessionAsync(session, action, ct) ? session : null;
    }

    /// <summary>Operações de gestão (transferir/reenviar convite) exigem o Owner ativo.</summary>
    private async Task<TicketChatSession?> ResolveOwnedSessionAsync(Guid sessionId, ActionType action, CancellationToken ct)
    {
        var session = await ResolveSessionAsync(sessionId, action, ct);
        if (session is null) return null;
        return await chatAccessGuard.IsActiveOwnerAsync(session.Id, CurrentUserId, ct) ? session : null;
    }

    /// <summary>
    /// Acesso à sessão: vinculada a chamado usa a regra do chamado; avulsa usa o
    /// escopo do cliente dono da máquina (mesma regra das listagens de agentes)
    /// E o atendente precisa ser quem iniciou a conversa.
    ///
    /// A checagem de dono é o que fecha o IDOR das rotas por sessionId
    /// (messages/end/retry/presence/anexos): sem ela qualquer atendente com ACL
    /// do cliente lia a conversa avulsa de outro atendente só sabendo o id.
    /// </summary>
    private async Task<bool> CanAccessSessionAsync(TicketChatSession session, ActionType action, CancellationToken ct)
    {
        // A membership ativa é a autoridade para leitura/escrita da conversa.
        // Em sessão vinculada a chamado, a ACL do chamado continua sendo exigida
        // em adição; o convite não contorna a política do chamado.
        if (!await chatAccessGuard.HasActiveMembershipAsync(session.Id, CurrentUserId, ct))
            return false;

        return session.TicketId is not { } ticketId
            || await accessGuard.CanAccessTicketAsync(ticketId, action, ct);
    }

    private async Task<(Guid ClientId, Guid SiteId)> ResolveAgentScopeAsync(Guid agentId, CancellationToken ct)
    {
        var agent = await agentRepository.GetByIdAsync(agentId);
        if (agent is null)
            return (Guid.Empty, Guid.Empty);

        var site = await siteRepository.GetByIdAsync(agent.SiteId);
        return (site?.ClientId ?? Guid.Empty, agent.SiteId);
    }

    /// <summary>
    /// Acesso à MÁQUINA: mesma regra do <see cref="ITicketAccessGuard"/> para
    /// chamados — global passa direto; os demais precisam do cliente OU do site
    /// no ACL (usuário com escopo apenas por site, senão, seria bloqueado).
    /// </summary>
    private async Task<bool> CanAccessAgentScopeAsync(Guid clientId, Guid siteId, CancellationToken ct)
    {
        if (clientId == Guid.Empty && siteId == Guid.Empty)
            return false;

        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.View);
        if (access.HasGlobalAccess)
            return true;

        return (clientId != Guid.Empty && access.AllowedClientIds.Contains(clientId))
            || (siteId != Guid.Empty && access.AllowedSiteIds.Contains(siteId));
    }

    /// <summary>Escopo de armazenamento do anexo, igual ao do lado agent-auth.</summary>
    private static (string EntityType, Guid EntityId, Guid ClientId) ResolveAttachmentScope(TicketChatSession session)
        => session.TicketId is { } ticketId
            ? (TicketChatEntityType, ticketId, session.ClientId)
            : (AdHocChatEntityType, session.Id, session.ClientId);

    /// <summary>
    /// Anexo só entra em conversa ATIVA: evita arquivos órfãos no storage para
    /// uma sessão que já terminou (a UI já bloqueia, isto é defesa no servidor).
    /// </summary>
    private IActionResult? RequireActiveSession(TicketChatSession session)
        => session.Status == TicketChatSessionStatus.Active
            ? null
            : Conflict(new { code = "session_not_active", error = "A conversa não está ativa." });

    private static string DescribeConflict(string code) => code switch
    {
        "ticket_has_no_agent" => "O chamado não está vinculado a uma máquina.",
        "agent_offline" => "A máquina está offline; não é possível abrir o chat agora.",
        "agent_busy" => "A máquina já está em outro chat de suporte.",
        "session_not_pending" => "Esta conversa não está mais aguardando confirmação.",
        "invite_expired" => "O convite expirou. Inicie uma nova conversa.",
        "invite_cooldown" => "Aguarde alguns segundos antes de reenviar o convite.",
        "session_not_active" => "A conversa não está ativa.",
        "already_linked" => "Esta conversa já está vinculada a um chamado.",
        _ => "Não foi possível concluir a operação."
    };
}

public record LinkSupportChatToTicketRequest(
    Guid? ExistingTicketId = null,
    string? Title = null,
    string? Description = null,
    TicketPriority Priority = TicketPriority.Medium,
    Guid? DepartmentId = null);
