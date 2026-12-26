using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Discovery.Api.Filters;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.RemoteSessions.Commands;
using Discovery.Core.Cqrs.RemoteSessions.Queries;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Services.Remote.Recording;
using Mediator;
using NATS.Client.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Discovery.Api.Controllers;

/// <summary>
/// Endpoints de sessões de acesso remoto nativo (screen, terminal, files, proxy).
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/remote-sessions")]
public class RemoteSessionsController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly ITerminalRecordingService _terminalRecordings;
    private readonly IScopeContext _scopeContext;
    private readonly IRemoteSessionManager _sessionManager;
    private readonly ILogger<RemoteSessionsController> _logger;
    private readonly RemoteAccessOptions _options;
    private readonly NatsConnection _natsConnection;
    private readonly ITunnelTicketService? _tunnelTickets;
    private readonly IRouterBootstrapService? _routerBootstrap;
    private readonly IConfigurationResolver? _configurationResolver;
    private readonly IAgentRepository? _agentRepository;

    public RemoteSessionsController(
        IMediator mediator,
        ITerminalRecordingService terminalRecordings,
        IScopeContext scopeContext,
        IRemoteSessionManager sessionManager,
        IOptions<RemoteAccessOptions> options,
        NatsConnection natsConnection,
        ILogger<RemoteSessionsController> logger,
        ITunnelTicketService? tunnelTickets = null,
        IRouterBootstrapService? routerBootstrap = null,
        IConfigurationResolver? configurationResolver = null,
        IAgentRepository? agentRepository = null)
    {
        _mediator = mediator;
        _terminalRecordings = terminalRecordings;
        _scopeContext = scopeContext;
        _sessionManager = sessionManager;
        _options = options.Value;
        _natsConnection = natsConnection;
        _logger = logger;
        _tunnelTickets = tunnelTickets;
        _routerBootstrap = routerBootstrap;
        _configurationResolver = configurationResolver;
        _agentRepository = agentRepository;
    }

    /// <summary>
    /// Politica de TETO DE BANDA configurada no servidor (presets e limites).
    ///
    /// A UI usa isto para montar o seletor sem hardcode de valores. Endpoint
    /// leve e sem estado: nao consulta sessao nem banco.
    /// </summary>
    [HttpGet("bandwidth-policy")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.Global)]
    public IActionResult GetBandwidthPolicy()
    {
        var bw = _options.Quality.Bandwidth;
        return Ok(new BandwidthPolicyDto(
            DefaultMode: bw.DefaultMode,
            ManualDefaultKbps: bw.ManualDefaultKbps,
            ManualPresets: bw.ManualPresets
                .Select(p => new BandwidthPresetDto(p.Id, p.Label, p.Kbps))
                .ToList(),
            AutoMinKbps: bw.AutoMinKbps,
            AutoMaxKbps: bw.AutoMaxKbps,
            AutoStepKbps: bw.AutoStepKbps,
            ServerMaxKbps: bw.ServerMaxKbps));
    }

    /// <summary>Inicia uma nova sessão de acesso remoto.</summary>
    [HttpPost("{agentId:guid}")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> StartSession(Guid agentId, [FromBody] StartRemoteSessionCommand cmd, CancellationToken ct = default)
    {
        var rawUserId = HttpContext.Items["UserId"];
        if (rawUserId is not Guid userId || userId == Guid.Empty)
        {
            _logger.LogWarning("[RemoteSession] StartSession: UserId ausente ou vazio no HttpContext. Raw={RawUserId}, IsApiToken={IsApiToken}, Path={Path}",
                rawUserId, HttpContext.Items["IsApiTokenAuth"], HttpContext.Request.Path);
            return Unauthorized(new { error = "User not authenticated." });
        }

        var tenantId = HttpContext.Items["TenantId"] as Guid? ?? Guid.Empty;
        var siteId = HttpContext.Items["SiteId"] as Guid? ?? Guid.Empty;

        var result = await _mediator.Send(cmd with { AgentId = agentId, UserId = userId, TenantId = tenantId, SiteId = siteId }, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code switch
            {
                "NotFound" => NotFound(new { error = errors[0].Message }),
                "Conflict" => Conflict(new { error = errors[0].Message, code = "agent_update_required" }),
                _ => BadRequest(new { error = errors[0].Message })
            });
    }

    /// <summary>Encerra uma sessão remota ativa.</summary>
    [HttpPost("{agentId:guid}/{sessionId:guid}/stop")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute, AllowPending = true)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> StopSession(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(new StopRemoteSessionCommand(agentId, sessionId, userId), ct);
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>Renova o TTL de uma sessão remota.</summary>
    [HttpPost("{agentId:guid}/{sessionId:guid}/renew")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute, AllowClosed = true)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RenewSession(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        // Feature flag: renew cria/renova fluxo de acesso — recusado quando o
        // remote access está desabilitado (stop/close seguem permitidos p/ cleanup).
        if (!_options.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Remote access is disabled." });

        var userId = GetUserId();
        var result = await _mediator.Send(new RenewRemoteSessionCommand(agentId, sessionId, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>Lista sessões ativas para um agent.</summary>
    [HttpGet("{agentId:guid}/active")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetActiveSessions(Guid agentId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(new GetActiveSessionsQuery(agentId, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>
    /// Estado do consentimento (o console aguarda a decisão antes de conectar).
    /// </summary>
    [HttpGet("{agentId:guid}/{sessionId:guid}/consent")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetConsentStatus(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        // Consulta de status aceita QUALQUER estado (inclusive denied/timeout),
        // desde que a sessão pertença ao usuário. O filtro RemoteSessionAuthorize
        // só conhece sessões abertas e esconderia justamente a decisão negativa.
        var session = await _sessionManager.GetRawSessionAsync(sessionId, ct);
        if (session is null || session.AgentId != agentId || session.UserId != userId)
            return NotFound(new { error = "Remote session not found." });

        var status = session.Status == Discovery.Core.Enums.RemoteSessionStatus.PendingConsent
            ? "pending"
            : session.ConsentDecidedAt is null && !session.ConsentRequired
                ? "not_required"
                : session.ConsentOutcome ?? "granted";

        return Ok(new Discovery.Core.Cqrs.RemoteSessions.Commands.RemoteSessionConsentStatusDto(
            session.Id,
            session.Status,
            session.ConsentRequired,
            status,
            session.ConsentDeadlineAt,
            session.ConsentDecidedAt,
            session.ConsentOutcome,
            Reason: null,
            Auto: session.ConsentDecidedAt is not null && session.ConsentOutcome?.StartsWith("timeout", StringComparison.OrdinalIgnoreCase) == true,
            session.ConsentPolicySource,
            PromptBackend: null,
            DecisionGraceSeconds: Math.Max(0, _options.Consent.LateDecisionGraceSeconds)));
    }

    /// <summary>Obtém credenciais NATS (JWT + NKey) para o viewer se conectar ao stream.</summary>
    [HttpPost("{agentId:guid}/{sessionId:guid}/nats-credentials")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSessionCredentials(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        // Feature flag: credenciais NATS habilitam o stream — recusado quando o
        // remote access está desabilitado.
        if (!_options.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Remote access is disabled." });

        var userId = GetUserId();
        var raw = await _sessionManager.GetRawSessionAsync(sessionId, ct);
        if (raw is not null && raw.Status == Discovery.Core.Enums.RemoteSessionStatus.PendingConsent)
            return Conflict(new { error = "Session is waiting for user consent.", reason = "consent_pending" });
        var result = await _mediator.Send(new GetSessionCredentialsQuery(agentId, sessionId, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>Inicia a gravação de uma sessão remota.</summary>
    [HttpPost("{agentId:guid}/{sessionId:guid}/recording/start")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> StartRecording(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(new StartRecordingCommand(agentId, sessionId, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>Para a gravação de uma sessão remota.</summary>
    [HttpPost("{agentId:guid}/{sessionId:guid}/recording/stop")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> StopRecording(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(new StopRecordingCommand(agentId, sessionId, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>Obtém URL de download da gravação de uma sessão.</summary>
    [HttpGet("{agentId:guid}/{sessionId:guid}/recording/download")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.View)]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetRecordingDownload(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(new GetRecordingDownloadQuery(agentId, sessionId, userId), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    // ── Gravação de terminal (NDJSON) ──

    /// <summary>Obtém os metadados da gravação de terminal de uma sessão.</summary>
    [HttpGet("{agentId:guid}/recording/terminal")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetTerminalRecording(
        Guid agentId,
        [FromQuery] Guid sessionId,
        CancellationToken ct = default)
    {
        if (sessionId == Guid.Empty)
            return BadRequest(new { error = "sessionId é obrigatório." });

        if (await AuthorizeTerminalRecordingAsync(agentId, sessionId, ActionType.View, ct) is { } denied)
            return denied;

        var recording = await _terminalRecordings.GetAsync(agentId, sessionId, ct);
        return recording is null
            ? NotFound(new { error = "Terminal recording not found." })
            : Ok(recording);
    }

    /// <summary>Baixa o NDJSON da gravação de terminal (um frame JSON por linha).</summary>
    [HttpGet("{agentId:guid}/recording/terminal/download")]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> DownloadTerminalRecording(
        Guid agentId,
        [FromQuery] Guid sessionId,
        CancellationToken ct = default)
    {
        if (sessionId == Guid.Empty)
            return BadRequest(new { error = "sessionId é obrigatório." });

        if (await AuthorizeTerminalRecordingAsync(agentId, sessionId, ActionType.View, ct) is { } denied)
            return denied;

        var download = await _terminalRecordings.OpenDownloadAsync(agentId, sessionId, ct);
        if (download is null)
            return NotFound(new { error = "Terminal recording not found." });

        // Gravação enviada ao S3: 302 para a URL pré-assinada (TTL curto), sem
        // transmitir o NDJSON pela API. Modo Local continua como stream.
        if (!string.IsNullOrWhiteSpace(download.S3Url))
            return Redirect(download.S3Url);

        return File(download.Content!, "application/x-ndjson", download.FileName);
    }

    /// <summary>Exclui a gravação de terminal (arquivo + metadados).</summary>
    [HttpDelete("{agentId:guid}/recording/terminal")]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteTerminalRecording(
        Guid agentId,
        [FromQuery] Guid sessionId,
        CancellationToken ct = default)
    {
        if (sessionId == Guid.Empty)
            return BadRequest(new { error = "sessionId é obrigatório." });

        if (await AuthorizeTerminalRecordingAsync(agentId, sessionId, ActionType.Execute, ct) is { } denied)
            return denied;

        var deleted = await _terminalRecordings.DeleteAsync(agentId, sessionId, ct);
        return deleted ? NoContent() : NotFound(new { error = "Terminal recording not found." });
    }

    /// <summary>
    /// Autoriza o acesso à gravação de terminal de uma sessão.
    ///
    /// Ordem importa: primeiro confirma que a gravação existe (404 quando não existe,
    /// sem revelar sessões de outros tenants) e só então recorta o tenant — acesso
    /// global OU permissão no cliente/site da sessão, senão 403. A decisão em si fica
    /// em <see cref="TerminalRecordingAccessPolicy"/> para ser testável com fakes.
    /// </summary>
    private async Task<IActionResult?> AuthorizeTerminalRecordingAsync(
        Guid agentId,
        Guid sessionId,
        ActionType action,
        CancellationToken ct)
    {
        var tenant = await _terminalRecordings.GetTenantAsync(agentId, sessionId, ct);
        if (tenant is null)
            return NotFound(new { error = "Terminal recording not found." });

        var access = await _scopeContext.GetAccessAsync(ResourceType.Agents, action);
        if (!TerminalRecordingAccessPolicy.Allows(access, tenant))
        {
            _logger.LogWarning(
                "[RemoteSession] Acesso negado à gravação de terminal {SessionId} (agent {AgentId}, tenant {ClientId}, site {SiteId})",
                sessionId, agentId, tenant.ClientId, tenant.SiteId);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Permissão insuficiente para esta sessão." });
        }

        return null;
    }

    /// <summary>Altera qualidade/codec/FPS de uma sessão ativa. Suporta modo Auto para adaptação dinâmica.</summary>
    [HttpPut("{agentId:guid}/{sessionId:guid}/quality")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> ChangeQuality(Guid agentId, Guid sessionId, [FromBody] ChangeRemoteSessionQualityCommand cmd, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(cmd with { AgentId = agentId, SessionId = sessionId, UserId = userId }, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }


    /// <summary>
    /// Altera a POLITICA DE TETO DE BANDA de uma sessao de tela ativa.
    ///
    /// Modos: auto (o agent ajusta o teto pelo bitrate recebido), hd (sem teto)
    /// e manual (teto fixo por preset). O teto e um controle SEPARADO da
    /// qualidade: ela reduz a compressao, ele freia a producao de frames.
    /// </summary>
    [HttpPut("{agentId:guid}/{sessionId:guid}/bandwidth")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> ChangeBandwidth(Guid agentId, Guid sessionId, [FromBody] ChangeRemoteSessionBandwidthCommand cmd, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(cmd with { AgentId = agentId, SessionId = sessionId, UserId = userId }, ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>Exclui a gravação de uma sessão (LGPD Art. 18).</summary>
    [HttpDelete("{agentId:guid}/{sessionId:guid}/recording")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteRecording(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        // LGPD Art. 18: só o dono da sessão pode excluir a gravação. Sem UserId
        // resolvido a checagem de dono seria pulada (o filtro RemoteSessionAuthorize
        // também não valida userId vazio) — recusar antes de qualquer lookup.
        var userId = GetUserId();
        if (userId == Guid.Empty)
            return Unauthorized(new { error = "User not authenticated." });

        var session = await _sessionManager.GetRawSessionAsync(sessionId, ct);
        if (session is null || session.AgentId != agentId || session.UserId != userId)
            return NotFound(new { error = "Remote session not found." });

        // Autorização scoped (tenant) ANTES de qualquer probe de existência:
        // 404/501 distintos antes do authorize funcionariam como oráculo de
        // existência de gravações fora do tenant do chamador.
        if (await AuthorizeTerminalRecordingAsync(agentId, sessionId, ActionType.Execute, ct) is { } tenantDenied)
            return tenantDenied;

        // Sem gravação de terminal, a única alternativa seria a gravação de tela
        // (IRemoteRecordingService), cuja exclusão ainda não remove arquivo/
        // metadados — responder 501 em vez de um 204 falso (LGPD Art. 18).
        var terminal = await _terminalRecordings.GetAsync(agentId, sessionId, ct);
        if (terminal is null)
        {
            _logger.LogWarning(
                "[RemoteSession] Exclusão de gravação não disponível: sessão {SessionId} sem gravação de terminal e IRemoteRecordingService ainda não implementa delete",
                sessionId);
            return StatusCode(StatusCodes.Status501NotImplemented,
                new { error = "Recording deletion is not implemented for this session yet (no terminal recording to delete)." });
        }

        var deleted = await _terminalRecordings.DeleteAsync(agentId, sessionId, ct);
        return deleted ? NoContent() : NotFound(new { error = "Terminal recording not found." });
    }

    // ── Túnel RDP / Proxy ─────────────────────────────────────────────────

    /// <summary>
    /// Gera o arquivo .rdp para o viewer conectar um cliente RDP local ao túnel:
    /// o "full address" aponta para o LOOPBACK do viewer na porta local do túnel
    /// (o viewer abre o WS /tunnel/ws e a API faz a ponte com o agent via NATS).
    /// </summary>
    [HttpGet("{agentId:guid}/{sessionId:guid}/rdp-file")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.View)]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetRdpFile(Guid agentId, Guid sessionId, [FromQuery] int localPort, CancellationToken ct = default)
    {
        // Porta inválida é erro do chamador (400), não 404 — o sessionId pode ser
        // perfeitamente válido.
        if (localPort is < 1 or > 65535)
            return BadRequest(new { error = "localPort deve estar entre 1 e 65535." });

        var session = await _sessionManager.GetRawSessionAsync(sessionId, ct);
        if (session is null || session.AgentId != agentId)
            return NotFound(new { error = "Remote session not found." });

        var rdpContent = new StringBuilder();
        rdpContent.AppendLine("screen mode id:i:2");
        rdpContent.AppendLine("use multimon:i:1");
        rdpContent.AppendLine($"desktopwidth:i:1280");
        rdpContent.AppendLine($"desktopheight:i:800");
        rdpContent.AppendLine("session bpp:i:32");
        rdpContent.AppendLine("winposstr:s:0,3,0,0,800,600");
        rdpContent.AppendLine("compression:i:1");
        rdpContent.AppendLine("keyboardhook:i:2");
        rdpContent.AppendLine("audiocapturemode:i:0");
        rdpContent.AppendLine("videoplaybackmode:i:1");
        rdpContent.AppendLine("connection type:i:7");
        rdpContent.AppendLine("networkautodetect:i:1");
        rdpContent.AppendLine("bandwidthautodetect:i:1");
        rdpContent.AppendLine("displayconnectionbar:i:1");
        rdpContent.AppendLine("disable wallpaper:i:0");
        rdpContent.AppendLine("allow font smoothing:i:1");
        rdpContent.AppendLine("allow desktop composition:i:1");
        rdpContent.AppendLine("disable full window drag:i:0");
        rdpContent.AppendLine("disable menu anims:i:0");
        rdpContent.AppendLine("disable themes:i:0");
        rdpContent.AppendLine("disable cursor setting:i:0");
        rdpContent.AppendLine("bitmapcachepersistenable:i:1");
        // O túnel roda no viewer: o cliente RDP aponta para o LOOPBACK na porta
        // local aberta pelo túnel WebSocket — o endereço real do agent NUNCA
        // vai no arquivo (o túnel NATS é o transporte).
        rdpContent.AppendLine($"full address:s:127.0.0.1:{localPort}");
        rdpContent.AppendLine("audiomode:i:0");
        rdpContent.AppendLine("redirectprinters:i:0");
        rdpContent.AppendLine("redirectcomports:i:0");
        rdpContent.AppendLine("redirectsmartcards:i:0");
        rdpContent.AppendLine("redirectclipboard:i:1");
        rdpContent.AppendLine("authentication level:i:0");
        rdpContent.AppendLine("prompt for credentials:i:0");
        rdpContent.AppendLine("negotiate security layer:i:1");

        var fileName = $"discovery-rdp-{sessionId:N}.rdp";
        return File(Encoding.UTF8.GetBytes(rdpContent.ToString()), "application/x-rdp", fileName);
    }

    /// <summary>
    /// Emite um ticket opaco de uso único e TTL curto (60s) vinculado a
    /// (userId, agentId, sessionId) para autenticar o handshake WebSocket em
    /// /tunnel/ws sem expor o JWT de sessão na query string.
    /// </summary>
    [HttpPost("{agentId:guid}/{sessionId:guid}/tunnel/ticket")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> IssueTunnelTicket(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Remote access is disabled." });

        var userId = GetUserId();
        if (userId == Guid.Empty)
            return Unauthorized(new { error = "User not authenticated." });

        var session = await _sessionManager.GetRawSessionAsync(sessionId, ct);
        if (session is null || session.AgentId != agentId || session.UserId != userId || string.IsNullOrWhiteSpace(session.NatsSubject))
            return NotFound(new { error = "Remote session not found." });

        if (!string.Equals(session.Status, Discovery.Core.Enums.RemoteSessionStatus.Active, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { error = "Remote session is not active." });

        _scopeContext.SetUserId(userId);
        var access = await _scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Execute);
        if (access is null || !RemoteSessionScopePolicy.Allows(access, session.TenantId, session.SiteId))
            return NotFound(new { error = "Remote session not found." });

        if (_tunnelTickets is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Tunnel ticket service is not configured." });

        await _sessionManager.TouchActivityAsync(session.Id, ct);
        var issued = await _tunnelTickets.IssueAsync(userId, agentId, sessionId, ct);
        return Ok(new TunnelTicketResponseDto(issued.Ticket, issued.ExpiresInSeconds, issued.ExpiresAtUtc));
    }

    // ── Discovery Router Desktop (URI discovery-router:// + .drouter + /router/ws) ──

    internal const byte RouterChannelTunnel = 0x01;
    internal const byte RouterChannelWebRtc = 0x02;
    internal const byte RouterChannelControl = 0x03;

    /// <summary>
    /// Emite um ticket opaco one-time (TTL 60s) para iniciar o aplicativo desktop
    /// Discovery Router via protocol handler (discovery-router://) ou arquivo .drouter.
    /// </summary>
    [HttpPost("{agentId:guid}/{sessionId:guid}/router/bootstrap")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> IssueRouterBootstrap(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Remote access is disabled." });

        var userId = GetUserId();
        if (userId == Guid.Empty)
            return Unauthorized(new { error = "User not authenticated." });

        var session = await _sessionManager.GetRawSessionAsync(sessionId, ct);
        if (session is null || session.AgentId != agentId || session.UserId != userId || string.IsNullOrWhiteSpace(session.NatsSubject))
            return NotFound(new { error = "Remote session not found." });

        if (!string.Equals(session.Status, Discovery.Core.Enums.RemoteSessionStatus.Active, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { error = "Remote session is not active." });

        var kindOk = session.Kind is RemoteSessionKind.Proxy or RemoteSessionKind.All;
        if (!kindOk || session.Rights.HasFlag(RemoteSessionRights.NoProxy))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Proxy access is not permitted for this session." });

        _scopeContext.SetUserId(userId);
        var access = await _scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Execute);
        if (access is null || !RemoteSessionScopePolicy.Allows(access, session.TenantId, session.SiteId))
            return NotFound(new { error = "Remote session not found." });

        if (_routerBootstrap is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Router bootstrap service is not configured." });

        var agentHostname = agentId.ToString("D");
        if (_agentRepository is not null)
        {
            var agent = await _agentRepository.GetByIdAsync(agentId);
            if (!string.IsNullOrWhiteSpace(agent?.Hostname))
                agentHostname = agent.Hostname.Trim();
        }

        await _sessionManager.TouchActivityAsync(session.Id, ct);
        var issued = await _routerBootstrap.IssueAsync(userId, agentId, sessionId, agentHostname, ct);
        return Ok(new RouterBootstrapResponseDto(issued.Ticket, issued.ExpiresInSeconds, issued.ExpiresAtUtc, agentHostname));
    }

    /// <summary>
    /// Troca o ticket opaco do bootstrap por metadados da sessão, ticket efêmero
    /// do WebSocket /router/ws, política de proxy e configuração WebRTC/ICE.
    /// Endpoint público autenticado exclusivamente pelo ticket one-time no body.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("router/exchange")]
    public async Task<IActionResult> ExchangeRouterBootstrap([FromBody] RouterExchangeRequestDto req, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Remote access is disabled." });

        if (_routerBootstrap is null || _tunnelTickets is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Router services are not configured." });

        if (req is null || string.IsNullOrWhiteSpace(req.Ticket))
            return BadRequest(new { error = "Bootstrap ticket is required." });

        var principal = await _routerBootstrap.ConsumeAsync(req.Ticket, ct);
        if (principal is null)
            return Unauthorized(new { error = "Bootstrap ticket is invalid, expired, or already used." });

        var session = await _sessionManager.GetRawSessionAsync(principal.SessionId, ct);
        if (session is null
            || session.AgentId != principal.AgentId
            || session.UserId != principal.UserId
            || string.IsNullOrWhiteSpace(session.NatsSubject))
        {
            return NotFound(new { error = "Remote session not found." });
        }

        if (!string.Equals(session.Status, Discovery.Core.Enums.RemoteSessionStatus.Active, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { error = "Remote session is not active." });

        var kindOk = session.Kind is RemoteSessionKind.Proxy or RemoteSessionKind.All;
        if (!kindOk || session.Rights.HasFlag(RemoteSessionRights.NoProxy))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Proxy access is not permitted for this session." });

        await _sessionManager.TouchActivityAsync(session.Id, ct);
        var wsTicket = await _tunnelTickets.IssueAsync(principal.UserId, principal.AgentId, principal.SessionId, ct);

        var proxyPolicy = await RemoteSessionPolicyHelper.ResolveProxyPolicyAsync(
            session.SiteId, _options, _configurationResolver, _logger);
        var webRtcPolicy = await RemoteSessionPolicyHelper.ResolveWebRtcPolicyAsync(
            session.SiteId, _options, _configurationResolver, _logger);

        var webRtcEligible = webRtcPolicy.IsEffective
            && webRtcPolicy.EffectiveKinds.Contains(session.Kind.ToString(), StringComparer.OrdinalIgnoreCase);
        var iceServers = webRtcEligible
            ? RemoteSessionPolicyHelper.BuildWebRtcIceServers(webRtcPolicy, session.Id, _options, _logger)
            : [];

        var proxyDto = new RouterProxyPolicyDto(
            Mode: proxyPolicy.IsOpen ? RemoteProxyPolicy.ModeOpen : RemoteProxyPolicy.ModeAllowlist,
            Entries: proxyPolicy.Entries
                .Where(e => !string.IsNullOrWhiteSpace(e.Cidr))
                .Select(e => new RouterProxyEntryDto(
                    e.Cidr.Trim(),
                    string.IsNullOrWhiteSpace(e.Note) ? null : e.Note.Trim(),
                    e.Ports ?? []))
                .ToList(),
            AllowedPorts: proxyPolicy.EffectiveAllowedPorts,
            AllowLoopback: proxyPolicy.AllowLoopback);

        var webRtcDto = new RouterWebRtcConfigDto(
            Enabled: webRtcEligible,
            IceServers: iceServers.Select(s => new RouterIceServerDto(s.Urls, s.Username, s.Credential)).ToList(),
            RelayOnly: webRtcPolicy.Ice.RelayOnly,
            FallbackToNats: webRtcPolicy.FallbackToNats,
            DisconnectedTimeoutSeconds: webRtcPolicy.Ice.DisconnectedTimeoutSeconds,
            FailedTimeoutSeconds: webRtcPolicy.Ice.FailedTimeoutSeconds,
            KeepAliveIntervalSeconds: webRtcPolicy.Ice.KeepAliveIntervalSeconds);

        return Ok(new RouterExchangeResponseDto(
            AgentId: principal.AgentId,
            AgentHostname: principal.AgentHostname,
            SessionId: principal.SessionId,
            WsPath: $"/api/v1/remote-sessions/{principal.AgentId:D}/{principal.SessionId:D}/router/ws",
            WsTicket: wsTicket.Ticket,
            WsTicketExpiresInSeconds: wsTicket.ExpiresInSeconds,
            ProxyPolicy: proxyDto,
            WebRtc: webRtcDto));
    }

    /// <summary>
    /// WebSocket multiplexado do Discovery Router: cada frame binário inicia com
    /// 1 byte de canal (0x01=tunnel, 0x02=webrtc, 0x03=control) seguido do payload
    /// bruto para/do NATS. Mantém keepalive de atividade da sessão.
    /// </summary>
    [HttpGet("{agentId:guid}/{sessionId:guid}/router/ws")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> OpenRouterWebSocket(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
            return BadRequest(new { error = "Endpoint exige upgrade para WebSocket." });

        var userId = GetUserId();
        var session = await _sessionManager.GetRawSessionAsync(sessionId, ct);
        if (session is null
            || session.AgentId != agentId
            || (userId != Guid.Empty && session.UserId != userId)
            || string.IsNullOrWhiteSpace(session.NatsSubject))
        {
            return NotFound(new { error = "Remote session not found." });
        }

        var kindOk = session.Kind is RemoteSessionKind.Proxy or RemoteSessionKind.All;
        if (!kindOk || session.Rights.HasFlag(RemoteSessionRights.NoProxy))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Proxy access is not permitted for this session." });

        await _sessionManager.TouchActivityAsync(session.Id, ct);

        var subOpts = new NatsSubOpts
        {
            ChannelOpts = new NatsSubChannelOpts
            {
                Capacity = 4096,
                FullMode = BoundedChannelFullMode.Wait
            }
        };

        var tunnelOutSub = await _natsConnection.SubscribeCoreAsync<byte[]>(
            $"{session.NatsSubject}.{TunnelSubjects.LanProxy.Out}",
            null,
            NatsDefaultSerializer<byte[]>.Default,
            subOpts,
            ct);
        var webrtcOutSub = await _natsConnection.SubscribeCoreAsync<byte[]>(
            $"{session.NatsSubject}.webrtc.out",
            null,
            NatsDefaultSerializer<byte[]>.Default,
            subOpts,
            ct);
        var controlSub = await _natsConnection.SubscribeCoreAsync<byte[]>(
            $"{session.NatsSubject}.control",
            null,
            NatsDefaultSerializer<byte[]>.Default,
            subOpts,
            ct);

        var webSocket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var wsWriteLock = new SemaphoreSlim(1, 1);

        var lastActivityTouchTicks = DateTimeOffset.UtcNow.Ticks;
        void TryTouchActivityThrottled()
        {
            var nowTicks = DateTimeOffset.UtcNow.Ticks;
            var prevTicks = Volatile.Read(ref lastActivityTouchTicks);
            if (nowTicks - prevTicks < TimeSpan.FromSeconds(60).Ticks)
                return;
            if (Interlocked.CompareExchange(ref lastActivityTouchTicks, nowTicks, prevTicks) == prevTicks)
                _ = _sessionManager.TouchActivityAsync(session.Id, CancellationToken.None);
        }

        async Task PumpChannelAsync(INatsSub<byte[]> sub, byte channelByte)
        {
            try
            {
                await foreach (var msg in sub.Msgs.ReadAllAsync(linkedCts.Token))
                {
                    if (webSocket.State != WebSocketState.Open)
                        break;

                    var raw = msg.Data ?? [];
                    var framed = new byte[1 + raw.Length];
                    framed[0] = channelByte;
                    if (raw.Length > 0)
                        Buffer.BlockCopy(raw, 0, framed, 1, raw.Length);

                    await wsWriteLock.WaitAsync(linkedCts.Token);
                    try
                    {
                        if (webSocket.State != WebSocketState.Open)
                            break;
                        await webSocket.SendAsync(framed, WebSocketMessageType.Binary, endOfMessage: true, linkedCts.Token);
                    }
                    finally
                    {
                        wsWriteLock.Release();
                    }

                    TryTouchActivityThrottled();
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally
            {
                try { linkedCts.Cancel(); } catch { }
            }
        }

        var sessionWatchdogTask = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
                while (await timer.WaitForNextTickAsync(linkedCts.Token))
                {
                    var current = await _sessionManager.GetRawSessionAsync(session.Id, linkedCts.Token);
                    var stillActive = current is not null
                        && string.Equals(current.Status, Discovery.Core.Enums.RemoteSessionStatus.Active, StringComparison.OrdinalIgnoreCase);

                    if (!stillActive)
                    {
                        if (webSocket.State == WebSocketState.Open)
                        {
                            var closedJson = Encoding.UTF8.GetBytes("{\"type\":\"session_closed\",\"reason\":\"session_ended\"}");
                            var framed = new byte[1 + closedJson.Length];
                            framed[0] = RouterChannelControl;
                            Buffer.BlockCopy(closedJson, 0, framed, 1, closedJson.Length);

                            await wsWriteLock.WaitAsync(linkedCts.Token);
                            try
                            {
                                if (webSocket.State == WebSocketState.Open)
                                    await webSocket.SendAsync(framed, WebSocketMessageType.Binary, endOfMessage: true, linkedCts.Token);
                            }
                            finally
                            {
                                wsWriteLock.Release();
                            }
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally
            {
                try { linkedCts.Cancel(); } catch { }
            }
        }, linkedCts.Token);

        var pumpTasks = new[]
        {
            Task.Run(() => PumpChannelAsync(tunnelOutSub, RouterChannelTunnel), linkedCts.Token),
            Task.Run(() => PumpChannelAsync(webrtcOutSub, RouterChannelWebRtc), linkedCts.Token),
            Task.Run(() => PumpChannelAsync(controlSub, RouterChannelControl), linkedCts.Token),
            sessionWatchdogTask
        };

        var closedWithError = false;
        try
        {
            closedWithError = await RelayWebSocketToNatsAsync(
                webSocket,
                _options.Nats.MaxPayloadBytes,
                async (frame, token) =>
                {
                    if (frame.Length == 0) return;
                    var channelByte = frame[0];
                    var suffix = channelByte switch
                    {
                        RouterChannelTunnel => TunnelSubjects.LanProxy.In,
                        RouterChannelWebRtc => "webrtc.in",
                        RouterChannelControl => "control",
                        _ => null
                    };
                    if (suffix is null) return;

                    TryTouchActivityThrottled();
                    var payload = frame.Length > 1 ? frame[1..] : Array.Empty<byte>();
                    await _natsConnection.PublishAsync($"{session.NatsSubject}.{suffix}", payload, cancellationToken: token);
                },
                linkedCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            try { linkedCts.Cancel(); } catch { }
            try { await tunnelOutSub.DisposeAsync(); } catch { }
            try { await webrtcOutSub.DisposeAsync(); } catch { }
            try { await controlSub.DisposeAsync(); } catch { }
            if (!closedWithError && webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await wsWriteLock.WaitAsync(CancellationToken.None);
                try
                {
                    if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "router tunnel closed", CancellationToken.None);
                    }
                }
                catch { }
                finally
                {
                    wsWriteLock.Release();
                }
            }
        }

        try
        {
            await Task.WhenAll(pumpTasks).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Pumps encerrados de forma assíncrona.
        }

        return new EmptyResult();
    }

    /// <summary>
    /// Túnel WebSocket do viewer: cada frame recebido do cliente é publicado em
    /// &lt;subject&gt;.&lt;entrada&gt; e cada mensagem de &lt;subject&gt;.&lt;saída&gt;
    /// é retransmitida ao WebSocket. A API é um relay cego (não interpreta bytes).
    ///
    /// Há DOIS pares de subjects, escolhidos pelo <c>kind</c> da sessão:
    /// <list type="bullet">
    /// <item><c>rdp</c>: <c>.rdp.cleanpath.in/.out</c> — WebRDP no navegador via
    /// RDCleanPath (IronRDP WASM). O wire é DER (ASN.1 SEQUENCE <c>0x30</c>) no
    /// handshake e bytes RDP crus no relay.</item>
    /// <item>demais (proxy LAN): <c>.tunnel.in/.out</c> — frames multiplexados
    /// <c>[0x01][op][4B streamId]</c> ou controle JSON <c>0x7B</c>.</item>
    /// </list>
    ///
    /// Os canais são SEPARADOS de propósito: o agent roda sessões distintas por
    /// subject, e misturá-los faria cada parser descartar os bytes do outro.
    /// </summary>
    [HttpGet("{agentId:guid}/{sessionId:guid}/tunnel/ws")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> OpenTunnelWebSocket(Guid agentId, Guid sessionId, CancellationToken ct = default)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
            return BadRequest(new { error = "Endpoint exige upgrade para WebSocket." });

        var userId = GetUserId();
        var session = await _sessionManager.GetRawSessionAsync(sessionId, ct);
        if (session is null
            || session.AgentId != agentId
            || (userId != Guid.Empty && session.UserId != userId)
            || string.IsNullOrWhiteSpace(session.NatsSubject))
            return NotFound(new { error = "Remote session not found." });

        // Sessões RDP falam RDCleanPath (WebRDP no navegador); as demais usam o
        // túnel multiplexado do proxy LAN. Ver o comentário do endpoint.
        var subjects = TunnelSubjects.For(session.Kind);
        var isRdpTunnel = session.Kind == Discovery.Core.Enums.RemoteSessionKind.Rdp;

        await _sessionManager.TouchActivityAsync(session.Id, ct);

        // Assina ANTES de aceitar o upgrade — e com SubscribeCoreAsync, que só
        // retorna quando o SUB foi efetivamente registrado no servidor.
        // Capacity=4096 com Wait evita descarte silencioso de chunks TCP/RDP.
        var subOpts = new NatsSubOpts
        {
            ChannelOpts = new NatsSubChannelOpts
            {
                Capacity = 4096,
                FullMode = BoundedChannelFullMode.Wait
            }
        };
        var consumer = await _natsConnection.SubscribeCoreAsync<byte[]>(
            $"{session.NatsSubject}.{subjects.Out}",
            null,
            NatsDefaultSerializer<byte[]>.Default,
            subOpts,
            ct);

        var webSocket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var wsWriteLock = new SemaphoreSlim(1, 1);

        // Pump NATS -> WebSocket.
        var pumpTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in consumer.Msgs.ReadAllAsync(linkedCts.Token))
                {
                    if (webSocket.State != WebSocketState.Open)
                        break;

                    var data = msg.Data ?? [];
                    var msgType = !isRdpTunnel && data.Length > 0 && data[0] == (byte)'{'
                        ? WebSocketMessageType.Text
                        : WebSocketMessageType.Binary;

                    await wsWriteLock.WaitAsync(linkedCts.Token);
                    try
                    {
                        if (webSocket.State != WebSocketState.Open)
                            break;
                        await webSocket.SendAsync(data, msgType, endOfMessage: true, linkedCts.Token);
                    }
                    finally
                    {
                        wsWriteLock.Release();
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally
            {
                try { linkedCts.Cancel(); } catch { }
            }
        }, linkedCts.Token);

        var closedWithError = false;
        try
        {
            // Pump WebSocket -> NATS com remontagem de frames fragmentados (!EndOfMessage)
            // até o limite configurado em RemoteAccess:Nats:MaxPayloadBytes.
            closedWithError = await RelayWebSocketToNatsAsync(
                webSocket,
                _options.Nats.MaxPayloadBytes,
                (frame, token) => _natsConnection.PublishAsync($"{session.NatsSubject}.{subjects.In}", frame, cancellationToken: token),
                linkedCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            try { linkedCts.Cancel(); } catch { }
            try { await consumer.DisposeAsync(); } catch { }
            if (!closedWithError && webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await wsWriteLock.WaitAsync(CancellationToken.None);
                try
                {
                    if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "tunnel closed", CancellationToken.None);
                    }
                }
                catch { }
                finally
                {
                    wsWriteLock.Release();
                }
            }
        }

        try
        {
            await pumpTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Pump encerrado de forma assíncrona — nada a fazer.
        }

        return new EmptyResult();
    }

    internal static async Task<bool> RelayWebSocketToNatsAsync(
        WebSocket webSocket,
        int maxPayloadBytes,
        Func<byte[], CancellationToken, ValueTask> publishAsync,
        CancellationToken ct)
    {
        var effectiveMax = maxPayloadBytes > 0 ? maxPayloadBytes : 2 * 1024 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using var accumulator = new MemoryStream();
        try
        {
            while (webSocket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                accumulator.SetLength(0);
                WebSocketReceiveResult result;
                WebSocketMessageType? messageType = null;

                do
                {
                    result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return false;

                    messageType ??= result.MessageType;

                    if (result.Count > 0)
                    {
                        if (accumulator.Length + result.Count > effectiveMax)
                        {
                            try
                            {
                                if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                                {
                                    await webSocket.CloseAsync(
                                        WebSocketCloseStatus.MessageTooBig,
                                        $"Tunnel message exceeds max payload size ({effectiveMax} bytes).",
                                        CancellationToken.None);
                                }
                            }
                            catch (OperationCanceledException) { }
                            catch (WebSocketException) { }
                            return true;
                        }

                        if (result.EndOfMessage && accumulator.Length == 0)
                        {
                            var singleFrame = buffer.AsSpan(0, result.Count).ToArray();
                            await publishAsync(singleFrame, ct);
                            break;
                        }

                        accumulator.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage && webSocket.State == WebSocketState.Open && !ct.IsCancellationRequested);

                if (result.EndOfMessage && accumulator.Length > 0)
                {
                    var fullFrame = accumulator.ToArray();
                    await publishAsync(fullFrame, ct);
                }
            }

            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private Guid GetUserId()
    {
        if (HttpContext.Items["UserId"] is Guid uid) return uid;
        if (HttpContext.Items["UserId"] is string uidStr && Guid.TryParse(uidStr, out var parsed)) return parsed;
        return Guid.Empty;
    }

    // ── Terminal Multi-Tab ──

    /// <summary>Cria uma nova aba de terminal na sessão.</summary>
    [HttpPost("{agentId:guid}/{sessionId:guid}/terminal/tabs")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateTerminalTab(Guid agentId, Guid sessionId, [FromBody] CreateTerminalTabRequest req, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(new CreateTerminalTabCommand(agentId, sessionId, userId, req.Shell, req.Cols, req.Rows, req.RunAs), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>Fecha uma aba de terminal.</summary>
    [HttpDelete("{agentId:guid}/{sessionId:guid}/terminal/tabs/{tabId:guid}")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.Execute)]
    [RequirePermission(ResourceType.Agents, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> CloseTerminalTab(Guid agentId, Guid sessionId, Guid tabId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        var result = await _mediator.Send(new CloseTerminalTabCommand(agentId, sessionId, userId, tabId), ct);
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code == "NotFound" ? NotFound(new { error = errors[0].Message }) : BadRequest(new { error = errors[0].Message }));
    }

    /// <summary>Lista shells disponíveis no agent (inclui WSL se instalado).</summary>
    [HttpGet("{agentId:guid}/{sessionId:guid}/terminal/shells")]
    [RemoteSessionAuthorize(RequiredAction = ActionType.View)]
    [RequirePermission(ResourceType.Agents, ActionType.View, ScopeSource.AccessList)]
    public IActionResult GetAvailableShells(Guid agentId, Guid sessionId)
    {
        // Retorna shells padrão; WSL availability vem do agent via NATS term.ready
        return Ok(new
        {
            shells = new[] { "powershell", "cmd" },
            note = "WSL availability is reported by the agent via NATS term.ready event"
        });
    }
}

/// <summary>Request para criar uma nova aba de terminal.</summary>
public record CreateTerminalTabRequest(string Shell = "powershell", int Cols = 120, int Rows = 40, string? RunAs = null);

/// <summary>Resposta de emissão de ticket efêmero de uso único para /tunnel/ws.</summary>
public record TunnelTicketResponseDto(string Ticket, int ExpiresInSeconds, DateTime ExpiresAtUtc);

/// <summary>Resposta de emissão de ticket efêmero para bootstrap do Discovery Router.</summary>
public record RouterBootstrapResponseDto(string Ticket, int ExpiresInSeconds, DateTime ExpiresAtUtc, string AgentHostname);

/// <summary>Request para trocar ticket de bootstrap por configuração da sessão do Router.</summary>
public record RouterExchangeRequestDto(string Ticket);

public record RouterProxyEntryDto(string Cidr, string? Label, int[] Ports);

public record RouterProxyPolicyDto(
    string Mode,
    IReadOnlyList<RouterProxyEntryDto> Entries,
    int[] AllowedPorts,
    bool AllowLoopback);

public record RouterIceServerDto(
    IReadOnlyList<string> Urls,
    string? Username = null,
    string? Credential = null);

public record RouterWebRtcConfigDto(
    bool Enabled,
    IReadOnlyList<RouterIceServerDto> IceServers,
    bool RelayOnly,
    bool FallbackToNats,
    int DisconnectedTimeoutSeconds,
    int FailedTimeoutSeconds,
    int KeepAliveIntervalSeconds);

public record RouterExchangeResponseDto(
    Guid AgentId,
    string AgentHostname,
    Guid SessionId,
    string WsPath,
    string WsTicket,
    int WsTicketExpiresInSeconds,
    RouterProxyPolicyDto ProxyPolicy,
    RouterWebRtcConfigDto WebRtc);
