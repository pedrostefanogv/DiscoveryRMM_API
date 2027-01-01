using System.Text.Json;
using System.Text.Json.Serialization;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.RemoteSessions.Commands;
using Discovery.Core.Cqrs.RemoteSessions.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.ValueObjects;
using Discovery.Core.Interfaces.Identity;
using Discovery.Infrastructure.Services.Remote;
using Discovery.Infrastructure.Services;
using Mediator;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Api.Cqrs.RemoteSessions.CommandHandlers;

public sealed class StartRemoteSessionCommandHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IRemoteSessionManager sessionManager,
    IAgentCommandDispatcher dispatcher,
    SpecialCommandPayloadValidator payloadValidator,
    IConfigurationService configurationService,
    INatsCredentialsService credentialsService,
    IRemoteConsentPolicyResolver consentResolver,
    IUserRepository userRepo,
    IClientRepository clientRepo,
    IOptions<RemoteAccessOptions> options,
    IScopeContext scopeContext,
    IConfigurationResolver configurationResolver,
    ILogger<StartRemoteSessionCommandHandler> logger,
    ITicketRepository? ticketRepo = null,
    IHeartbeatCacheService? heartbeatCache = null
) : IRequestHandler<StartRemoteSessionCommand, Result<RemoteSessionResponseDto>>
{
    public async ValueTask<Result<RemoteSessionResponseDto>> Handle(StartRemoteSessionCommand cmd, CancellationToken ct)
    {
        // S4: Validar feature flag (bootstrap do appsettings: RemoteAccess:Enabled).
        // Continua valendo como kill switch de boot; o gate de RUNTIME logo abaixo
        // le a configuracao do servidor (editavel na UI), que e a fonte de verdade.
        if (!options.Value.Enabled)
            return Result<RemoteSessionResponseDto>.Failure(Error.Forbidden("Remote access is disabled."));

        // CFG-A: kill switch REAL de RemoteAccessEnabled, resolvido com heranca
        // (servidor -> cliente -> site do AGENTE alvo). Antes a chave
        // RemoteAccess:Enabled existia no appsettings e nao era lida em lugar
        // nenhum: desligar o acesso remoto pela UI nao tinha efeito.
        //
        // O gate e na CRIACAO da sessao de proposito: sessoes ja em andamento
        // continuam funcionando e o encerramento nunca e bloqueado (negar o stop
        // deixaria a sessao aberta para sempre).
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is not null)
        {
            var effective = await configurationResolver.GetEffectiveValueAsync<bool>(
                "Site", nameof(ServerConfiguration.RemoteAccessEnabled), agent.SiteId);

            // Sem valor resolvido (configuracao ausente) mantem o comportamento
            // atual: o gate do appsettings acima ja decidiu.
            if (effective is false)
            {
                logger.LogWarning(
                    "Sessão remota negada: RemoteAccessEnabled=false no escopo do site {SiteId}.",
                    agent.SiteId);
                return Result<RemoteSessionResponseDto>.Failure(
                    Error.Forbidden("Remote access is disabled for this scope."));
            }
        }

        // S5: Validar enums
        if (!Enum.IsDefined(cmd.Kind))
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("kind", $"Invalid value: {cmd.Kind}"));
        if (!Enum.IsDefined(cmd.Transport))
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("transport", $"Invalid value: {cmd.Transport}"));
        if (!Enum.IsDefined(cmd.Quality))
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("quality", $"Invalid value: {cmd.Quality}"));
        if (!Enum.IsDefined(cmd.Codec))
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("codec", $"Invalid value: {cmd.Codec}"));

        if (!QualityProfileMapping.IsCodecValidForTransport(cmd.Codec, cmd.Transport))
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("codec",
                $"Codec {cmd.Codec} is not supported with transport {cmd.Transport}. WebRTC and NATS support H264, AV1, WebP, and JPEG; HTTP supports WebP and JPEG."));

        string? normalizedBandwidthMode = null;
        if (!string.IsNullOrWhiteSpace(cmd.BandwidthMode))
        {
            normalizedBandwidthMode = cmd.BandwidthMode.Trim().ToLowerInvariant();
            if (normalizedBandwidthMode is not ("auto" or "hd" or "manual"))
                return Result<RemoteSessionResponseDto>.Failure(Error.Validation("bandwidthMode",
                    "bandwidthMode must be one of: auto, hd, manual."));
        }

        if (cmd.BandwidthMaxKbps is < 0)
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("bandwidthMaxKbps",
                "bandwidthMaxKbps must be a non-negative integer."));

        if (cmd.MaxFps is < 0)
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("maxFps",
                "maxFps must be a non-negative integer."));

        var (runAsOk, normalizedRunAs, runAsError) = NormalizeRunAs(cmd.RunAs, cmd.RunAsUsername, cmd.RunAsPassword);
        if (!runAsOk)
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("runAs", runAsError!));

        if (agent is null) return Result<RemoteSessionResponseDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        if (site is null) return Result<RemoteSessionResponseDto>.Failure(Error.NotFound("Site not found."));

        // Deriva tenantId/siteId do agente se não vieram populados (caso de ScopeSource.Global)
        var tenantId = cmd.TenantId != Guid.Empty ? cmd.TenantId : site.ClientId;
        var siteId = cmd.SiteId != Guid.Empty ? cmd.SiteId : agent.SiteId;

        // ── ESCOPO (client/site) — obrigatório antes de qualquer efeito ──
        // O endpoint declara RequirePermission(Agents, Execute) com escopo Global,
        // que apenas prova que a permissão existe em ALGUM lugar. Sem esta checagem
        // um técnico escopado ao cliente A abria sessão remota em máquina do cliente B
        // (o tenant era DERIVADO do agente, nunca validado contra o chamador).
        scopeContext.SetUserId(cmd.UserId);
        var scopeAccess = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Execute);
        if (scopeAccess is null || !RemoteSessionScopePolicy.Allows(scopeAccess, tenantId, siteId))
        {
            logger.LogWarning(
                "[RemoteSession] StartSession NEGADO por escopo: User={UserId}, Agent={AgentId}, Client={TenantId}, Site={SiteId}",
                cmd.UserId, cmd.AgentId, tenantId, siteId);
            return Result<RemoteSessionResponseDto>.Failure(
                Error.Forbidden("Você não tem acesso a este cliente/site."));
        }

        // Diagnóstico: logar UserId recebido para rastrear sessões órfãs
        logger.LogInformation(
            "[RemoteSession] StartSession diagnóstico: UserId={UserId}, AgentId={AgentId}, TenantId={TenantId}, SiteId={SiteId}, Kind={Kind}, Transport={Transport}, Force={Force}",
            cmd.UserId, cmd.AgentId, tenantId, siteId, cmd.Kind, cmd.Transport, cmd.Force);

        if (cmd.UserId == Guid.Empty)
        {
            logger.LogError("[RemoteSession] StartSession: UserId é Guid.Empty — sessão será criada como órfã! AgentId={AgentId}", cmd.AgentId);
            return Result<RemoteSessionResponseDto>.Failure(Error.Unauthorized("UserId is required to create a session."));
        }

        // ── Sessão gráfica obrigatória para Tela Remota em Linux ──
        var isLinux = AutomationOsGuard.IsLinuxOperatingSystem(agent.OperatingSystem);
        if (isLinux && cmd.Kind is RemoteSessionKind.Screen or RemoteSessionKind.All)
        {
            var hb = heartbeatCache is not null
                ? await heartbeatCache.GetHeartbeatAsync(cmd.AgentId, ct)
                : null;
            var hasGraphicalSession = hb?.HasGraphicalSession ?? agent.HasGraphicalSession;
            if (!hasGraphicalSession)
            {
                logger.LogInformation(
                    "[RemoteSession] StartSession recusado: host Linux headless {AgentId} ({Os}) sem sessão gráfica ativa para Kind={Kind}",
                    cmd.AgentId, agent.OperatingSystem, cmd.Kind);
                return Result<RemoteSessionResponseDto>.Failure(Error.Validation(
                    "kind",
                    "Este host Linux não possui sessão gráfica ativa; use Terminal, Arquivos ou Proxy."));
            }
        }

        // ── Política de consentimento (somente desktop) ──
        // Resolvida no servidor (fonte de verdade); o agente apenas executa.
        var desktopSession = RemoteConsentPolicy.AppliesTo(cmd.Kind);
        var policy = desktopSession
            ? await consentResolver.ResolveAsync(cmd.UserId, tenantId, siteId, ct)
            : new RemoteConsentPolicy { Mode = RemoteConsentMode.Off };

        var consentRequired = desktopSession && policy.Mode == RemoteConsentMode.Prompt;

        if (desktopSession && policy.Mode != RemoteConsentMode.Off
            && !AgentSupportsConsent(agent.AgentVersion, options.Value.Consent.MinimumAgentVersion))
        {
            logger.LogWarning(
                "[RemoteSession] Agente {AgentId} versão {Version} não suporta consentimento (mínima {Minimum}) — start recusado",
                cmd.AgentId, agent.AgentVersion, options.Value.Consent.MinimumAgentVersion);
            return Result<RemoteSessionResponseDto>.Failure(Error.Conflict(
                $"agent_update_required: o agente {agent.AgentVersion ?? "desconhecido"} não suporta autorização de acesso remoto. "
                + $"Atualize para {options.Value.Consent.MinimumAgentVersion} ou superior, ou desligue a política de consentimento."));
        }

        var consentDeadline = consentRequired
            ? DateTime.UtcNow.AddSeconds(policy.TimeoutSeconds)
            : (DateTime?)null;

        var operatorName = await ResolveOperatorNameAsync(cmd.UserId);
        var client = await clientRepo.GetByIdAsync(tenantId);
        var consentMessage = RenderConsentTemplate(
            policy.Message, operatorName, client?.Name, site.Name, agent.Hostname);
        var bannerText = RenderConsentTemplate(
            policy.BannerText, operatorName, client?.Name, site.Name, agent.Hostname);
        var bannerEnabled = desktopSession && policy.Mode != RemoteConsentMode.Off && policy.ShowBanner;

        // Se Force=true, mata sessões ativas do agent (incluindo órfãs com UserId vazio).
        // Além de fechar no banco, envia stop ao agent para evitar sessões órfãs no
        // processo (o agent só fecha sessões do mesmo kind no superseded).
        //
        // PERMISSÃO DEDICADA: preemptar a sessão de OUTRO técnico derruba um
        // atendimento em andamento. Antes bastava Agents:Execute (a mesma permissão
        // de abrir a própria sessão) e o console decidia por regex de mensagem de erro.
        // Agora exige RemoteSession:Execute, semeada em M274.
        if (cmd.Force)
        {
            var forceAccess = await scopeContext.GetAccessAsync(ResourceType.RemoteSession, ActionType.Execute);
            if (forceAccess is null || (!forceAccess.HasGlobalAccess
                && !forceAccess.AllowedClientIds.Contains(tenantId)
                && !(siteId != Guid.Empty && forceAccess.AllowedSiteIds.Contains(siteId))))
            {
                logger.LogWarning(
                    "[RemoteSession] Force negado: User={UserId} sem RemoteSession:Execute no escopo (Client={TenantId}, Site={SiteId})",
                    cmd.UserId, tenantId, siteId);
                return Result<RemoteSessionResponseDto>.Failure(
                    Error.Forbidden("Você não tem permissão para encerrar a sessão de outro técnico."));
            }

            var existingSessions = await sessionManager.GetActiveSessionsForAgentAsync(cmd.AgentId, ct);
            foreach (var existing in existingSessions)
            {
                logger.LogWarning(
                    "[RemoteSession] Force=true: encerrando sessão existente {SessionId} (UserId={SessionUserId}, Status={Status}) para agent {AgentId}",
                    existing.Id, existing.UserId, existing.Status, cmd.AgentId);
                await sessionManager.CloseSessionAsync(existing.Id, "overridden-by-new-session", cmd.UserId, ct);
                await NotifyAgentStopAsync(cmd.AgentId, existing.Id, ct);
            }
        }

        // Subject canônico conforme contrato de comunicação v4.5.0:
        // tenant.{clientId}.site.{siteId}.agent.{agentId}.remote.session.{sessionId}
        // Gerado ANTES do insert: o create já grava o subject real (antes havia
        // um UPDATE de subject depois do create, no caminho crítico).
        var sessionId = Guid.NewGuid();
        var natsSubject = $"tenant.{tenantId:N}.site.{siteId:N}.agent.{cmd.AgentId:N}.remote.session.{sessionId:N}";

        Guid? linkedTicketId = null;
        if (cmd.TicketId.HasValue && cmd.TicketId.Value != Guid.Empty)
        {
            if (ticketRepo is not null)
            {
                var ticket = await ticketRepo.GetByIdAsync(cmd.TicketId.Value);
                if (ticket is null || ticket.ClientId != tenantId)
                    return Result<RemoteSessionResponseDto>.Failure(Error.Validation("TicketId", "Chamado inválido ou fora do escopo do agent."));
            }
            linkedTicketId = cmd.TicketId.Value;
        }

        RemoteSession session;
        try
        {
            session = await sessionManager.CreateSessionAsync(
                cmd.AgentId, cmd.UserId, tenantId, siteId,
                cmd.Kind, cmd.Transport, cmd.Quality, cmd.Codec, natsSubject, cmd.Force, ct,
                consentRequired, consentDeadline, policy.TopSource(), sessionId, cmd.Rights, linkedTicketId);
        }
        catch (InvalidOperationException ex)
        {
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("Session", ex.Message));
        }

        logger.LogInformation(
            "[RemoteSession] Subject NATS canônico gerado: {Subject} para SessionId={SessionId}",
            natsSubject, session.Id);

        var (defaultFps, _, defaultJpegQ, _) = QualityProfileMapping.GetParameters(cmd.Quality);
        var effectiveAuto = cmd.Auto ?? true;
        var effectiveImageQuality = cmd.ImageQuality.HasValue
            ? Math.Clamp(cmd.ImageQuality.Value, 10, 90)
            : defaultJpegQ;
        var effectiveMaxFps = cmd.MaxFps.HasValue
            ? (cmd.MaxFps.Value == 0 ? 0 : Math.Clamp(cmd.MaxFps.Value, 1, 60))
            : defaultFps;

        // Teto absoluto da sessao (startedAt + duracao maxima). Vai no payload de
        // start e na resposta para o viewer limitar as renovacoes.
        var maxExpiresAt = SessionLivenessPolicy.ResolveMaxExpiresAt(session.StartedAt, options.Value.MaxSessionDurationMinutes);
        var livenessDto = new LivenessDto(
            options.Value.Liveness.PingIntervalSeconds,
            options.Value.Liveness.MissedPingsBeforeClose,
            options.Value.Liveness.InitialGraceSeconds);

        // Allowlist de proxy herdável, resolvida no escopo do AGENTE alvo
        // (servidor → cliente → site). Só é calculada para sessões de proxy/all;
        // para os demais kinds o custo é evitado.
        var proxyPolicy = cmd.Kind is RemoteSessionKind.Proxy or RemoteSessionKind.All
            ? await ResolveProxyPolicyAsync(agent, ct)
            : RemoteProxyPolicy.BlockAll();

        // Política de WebRTC herdável (servidor → cliente → site do agente alvo),
        // resolvida NO MESMO ESCOPO do gate acima. O bloco "webrtc" só vai no
        // payload quando: (1) o blob está habilitado, (2) o kill switch está
        // ligado, (3) o kind desta sessão está na lista, e (4) o transporte
        // efetivo pedido é webrtc. Fora disso o agent nem vê o bloco e segue no
        // NATS — que é o comportamento anterior, sem surpresa.
        var webRtcPolicy = await ResolveWebRtcPolicyAsync(agent, ct);

        // Condição ÚNICA que decide se o bloco "webrtc" entra no payload. Exige
        // as quatro coisas: política efetiva (blob + kill switch), o TRANSPORTE
        // pedido ser webrtc, e o KIND desta sessão estar na lista.
        //
        // O kind é checado porque a política pode habilitar só tela/arquivos: sem
        // isto, uma sessão de terminal receberia o bloco e o agent abriria um peer
        // connection para um caso em que o WebRTC não traz ganho algum.
        var webRtcEnabledForThisSession = webRtcPolicy.IsEffective
            && cmd.Transport == RemoteTransport.Webrtc
            && webRtcPolicy.EffectiveKinds.Contains(cmd.Kind.ToString().ToLowerInvariant());

        // Gera os iceServers UMA única vez quando o WebRTC está autorizado:
        // agente e viewer precisam receber exatamente a mesma credencial TURN
        // efêmera para a sessão.
        var webRtcIceServers = webRtcEnabledForThisSession
            ? BuildWebRtcIceServers(webRtcPolicy, session.Id)
            : null;
        var webRtcDto = webRtcEnabledForThisSession
            ? new RemoteSessionWebRtcDto(
                Enabled: true,
                IceServers: webRtcIceServers!,
                RelayOnly: webRtcPolicy.Ice.RelayOnly,
                FallbackToNats: webRtcPolicy.FallbackToNats,
                VideoCodecMode: webRtcPolicy.VideoCodecMode,
                HardwareEncodeEnabled: webRtcPolicy.HardwareEncodeEnabled,
                OpenH264FallbackEnabled: webRtcPolicy.OpenH264FallbackEnabled,
                NatsHardwareVideoEnabled: webRtcPolicy.NatsHardwareVideoEnabled,
                PlayoutDelayMaxMs: webRtcPolicy.PlayoutDelayMaxMs)
            : new RemoteSessionWebRtcDto(
                Enabled: false,
                IceServers: [],
                RelayOnly: false,
                FallbackToNats: true,
                VideoCodecMode: webRtcPolicy.VideoCodecMode,
                HardwareEncodeEnabled: webRtcPolicy.HardwareEncodeEnabled,
                OpenH264FallbackEnabled: webRtcPolicy.OpenH264FallbackEnabled,
                NatsHardwareVideoEnabled: webRtcPolicy.NatsHardwareVideoEnabled,
                PlayoutDelayMaxMs: webRtcPolicy.PlayoutDelayMaxMs);

        var payload = JsonSerializer.Serialize(new
        {
            action = "start",
            sessionId = session.Id,
            kind = cmd.Kind.ToString().ToLowerInvariant(),
            transport = cmd.Transport.ToString().ToLowerInvariant(),
            quality = cmd.Quality.ToString().ToLowerInvariant(),
            codec = cmd.Codec.ToString().ToLowerInvariant(),
            imageQuality = effectiveImageQuality,
            maxFps = effectiveMaxFps,
            durationMinutes = cmd.DurationMinutes,
            expiresAtUtc = session.ExpiresAt,
            // Contrato de liveness: cadencia do ping e teto absoluto. O agent
            // assina o .control e renova/aciona o viewer-timeout com esses dados.
            maxExpiresAtUtc = maxExpiresAt,
            liveness = new
            {
                pingIntervalSeconds = livenessDto.PingIntervalSeconds,
                missedPingsBeforeClose = livenessDto.MissedPingsBeforeClose,
                initialGraceSeconds = livenessDto.InitialGraceSeconds
            },
            natsSubject,
            shell = !string.IsNullOrWhiteSpace(cmd.Shell)
                ? (Discovery.Core.Helpers.AutomationOsGuard.IsLinuxOperatingSystem(agent.OperatingSystem) && string.Equals(cmd.Shell, "powershell", StringComparison.OrdinalIgnoreCase) ? "bash" : cmd.Shell)
                : (Discovery.Core.Helpers.AutomationOsGuard.IsLinuxOperatingSystem(agent.OperatingSystem) ? "bash" : "powershell"),
            termCols = cmd.TermCols ?? 120,
            termRows = cmd.TermRows ?? 40,
            runAs = normalizedRunAs,
            runAsUsername = normalizedRunAs == "custom" ? cmd.RunAsUsername?.Trim() : null,
            runAsDomain = normalizedRunAs == "custom" && !string.IsNullOrWhiteSpace(cmd.RunAsDomain) ? cmd.RunAsDomain.Trim() : null,
            runAsPassword = normalizedRunAs == "custom" ? cmd.RunAsPassword : null,
            runAsElevate = normalizedRunAs == "custom" ? (cmd.RunAsElevate ?? true) : (bool?)null,
            // Raiz do explorador de arquivos (OS-aware: "/" para Linux, "C:\\" para Windows).
            rootPath = ResolveDefaultRootPath(cmd.RootPath, agent.OperatingSystem),
            // Monitor para captura de tela (0 = primário). Opcional; agent usa 0 por padrão.
            monitorIndex = cmd.MonitorIndex ?? 0,
            // Propaga o modo pedido pelo cliente no start (default true quando omitido
            // para compatibilidade), eliminando a condição de corrida entre start
            // (auto=true) e PUT /quality (HD / manual).
            auto = effectiveAuto,
            bandwidth = BuildBandwidthPayload(options.Value.Quality.Bandwidth, normalizedBandwidthMode, cmd.BandwidthMaxKbps),
            // Política de túnel PROXY (kind proxy/all): o agent abre os listeners
            // TCP locais e faz a ponte com os subjects .proxy.req/.proxy.resp/.tunnel.*.
            //
            // A allowlist vem da configuração HERDÁVEL (servidor → cliente → site
            // do agent alvo), resolvida no mesmo escopo do gate de
            // RemoteAccessEnabled acima. Antes ela era lida direto de
            // RemoteAccess:Proxy (appsettings) e nenhuma tela conseguia alterá-la:
            // o default vazio bloqueava TODO destino ("allowlist vazia: acesso
            // bloqueado para <ip>:<porta>"). O appsettings continua como
            // bootstrap/fallback quando a resolução não devolve valor.
            //
            // Modo "open" NÃO vira 0.0.0.0/0: vira enabled=false, que desliga o
            // gate de CIDR/porta no agent mas MANTÉM as proteções SSRF
            // incondicionais (link-local, multicast, 169.254.x.x, IMDS).
            //
            // Defesa em profundidade: o agent revalida tudo (BuildProxyAllowlist).
            proxy = cmd.Kind is RemoteSessionKind.Proxy or RemoteSessionKind.All
                ? BuildProxyPayload(proxyPolicy)
                : null,
            // Política de túnel RDP (kind rdp/all): o agent ponteia a porta 3389
            // local com .tunnel.in/.tunnel.out (frames binários com header de 6B
            // ou controle JSON iniciado por '{').
            rdp = cmd.Kind is RemoteSessionKind.Rdp or RemoteSessionKind.All
                ? new { enabled = true, targetPort = 3389 }
                : null,
            // Bloco de consentimento: só para desktop. O agente novo executa o
            // prompt; o antigo é recusado acima (agent_update_required).
            consent = desktopSession
                ? new
                {
                    required = consentRequired,
                    mode = policy.Mode == RemoteConsentMode.Prompt
                        ? "prompt"
                        : policy.Mode == RemoteConsentMode.NotifyOnly ? "notify" : "off",
                    deadlineUtc = consentDeadline,
                    timeoutSeconds = policy.TimeoutSeconds,
                    timeoutAction = policy.TimeoutAction.ToString().ToLowerInvariant(),
                    title = "Autorização de acesso remoto",
                    message = consentMessage,
                    @operator = operatorName,
                    policySource = policy.TopSource()
                }
                : null,
            banner = bannerEnabled
                ? new
                {
                    enabled = true,
                    text = bannerText,
                    @operator = operatorName,
                    allowDisconnect = true
                }
                : null,
            // Bloco de WebRTC: presente APENAS quando a política herdável está
            // efetiva para este kind E o transporte pedido é webrtc. Ausente, o
            // agent mantém o caminho NATS — a decisão é do SERVIDOR, e o agent
            // revalida (defesa em profundidade: o viewer é não confiável).
            //
            // O TURN recebe credencial por sessão quando o operador configurou
            // usuário/credencial fixos; sem eles o servidor emite credencial
            // efêmera no formato coturn (username = "{expiry}:{sessionId}").
            webrtc = webRtcEnabledForThisSession
                ? BuildWebRtcPayload(webRtcPolicy, webRtcIceServers!)
                : null,
            // Política de mídia de tela: 100% Canvas + Tiles WebP/JPEG por padrão
            // (sem streaming contínuo de vídeo RTP/HVID para manter baixa banda e nitidez).
            video = desktopSession
                ? new
                {
                    codecMode = "tiles",
                    hardwareEncodeEnabled = false,
                    openH264FallbackEnabled = false,
                    natsHardwareVideoEnabled = false,
                    playoutDelayMaxMs = webRtcPolicy.PlayoutDelayMaxMs
                }
                : null,
            // Dimensões do viewport do operador para viewport-aware downscaling em Auto.
            viewport = desktopSession && cmd.ViewportWidth is > 0 && cmd.ViewportHeight is > 0
                ? new
                {
                    width = cmd.ViewportWidth.Value,
                    height = cmd.ViewportHeight.Value,
                    dpr = cmd.ViewportDpr is > 0 ? Math.Min(cmd.ViewportDpr.Value, 1.25) : 1.0,
                    scaleMode = string.Equals(cmd.ScaleMode, "native", StringComparison.OrdinalIgnoreCase) ? "native" : "fit"
                }
                : null
        });

        if (!payloadValidator.TryNormalize(CommandType.RemoteSessionStart, payload, out var normalizedPayload, out var validationError))
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("Payload", validationError ?? "Invalid remote session payload."));

        var command = new AgentCommand
        {
            AgentId = cmd.AgentId,
            CommandType = CommandType.RemoteSessionStart,
            Payload = normalizedPayload
        };
        await dispatcher.DispatchAsync(command, ct);

        var serverConfig = await configurationService.GetServerConfigAsync();
        // Normaliza garantindo barra final no path: navegadores NAO seguem
        // redirect (nginx 308 "/nats" -> "/nats/") no handshake de WebSocket,
        // e o viewer do browser e o unico cliente que usa o path da URL.
        // Configurado no painel OU derivado do host externo (wss://<host>/nats/):
        // garante natsWsUrl em instalações novas, onde o campo da URL WSS vem
        // vazio mas o host externo é preenchido pelo instalador.
        var natsWsUrl = Services.NatsWebSocketUrlNormalizer.Resolve(
            serverConfig.NatsWebSocketExternalUrl,
            serverConfig.NatsServerHostExternal,
            serverConfig.NatsUseWssExternal);

        // Credenciais do viewer JÁ na resposta (sessões sem consentimento
        // pendente): a UI conecta o NATS sem um segundo POST /nats-credentials.
        // O JWT é o mesmo que aquele endpoint emitiria (mesmo escopo/TTL); não
        // emitimos para screen com consentimento pendente, que precisa esperar
        // a autorização do usuário local.
        SessionCredentialsDto? viewerCredentials = null;
        if (!consentRequired)
        {
            try
            {
                // Restrições da sessão (view-only, sem terminal/arquivos, sem
                // proxy/rdp...) já vêm persistidas em session.Rights e viram ACL do
                // NATS nesta credencial. O KIND recorta os subjects de túnel:
                // .proxy.req/.proxy.resp só em sessões proxy/all; .tunnel.in/.tunnel.out
                // só em sessões rdp/all.
                var (pubSubjects, subSubjects) = RemoteSessionViewerPermissions.Build(natsSubject, session.Rights, cmd.Kind);
                var (jwt, nkeySeed, expiresAt) = await credentialsService.IssueSessionCredentialsAsync(
                    pubSubjects,
                    subSubjects,
                    RemoteSessionViewerPermissions.TtlMinutes(session.ExpiresAt),
                    $"session:{session.Id:N}",
                    ct);
                viewerCredentials = new SessionCredentialsDto(jwt, nkeySeed, expiresAt, natsWsUrl);
                // Marca atividade inicial > StartedAt para que o sweeper de
                // sessões órfãs não mate sessões ativas em T+120s quando o
                // viewer usa as credenciais embutidas sem chamar /nats-credentials.
                await sessionManager.TouchActivityAsync(session.Id, ct);
            }
            catch (Exception ex)
            {
                // Falha ao embutir credenciais NÃO pode derrubar o start: a
                // sessão já existe e o comando já foi despachado ao agent. O
                // viewer cai no fallback POST /nats-credentials.
                logger.LogWarning(ex,
                    "Remote session {SessionId}: falha ao embutir viewerCredentials no start — o viewer usará /nats-credentials",
                    session.Id);
            }
        }

        logger.LogInformation("Remote session {SessionId} started for agent {AgentId}", session.Id, cmd.AgentId);

        return Result<RemoteSessionResponseDto>.Success(new RemoteSessionResponseDto(
            session.Id,
            natsSubject,
            session.AgentId,
            session.Kind.ToString(),
            session.Transport.ToString(),
            session.QualityProfile.ToString(),
            session.Codec.ToString(),
            session.Status,
            session.ExpiresAt,
            session.StartedAt,
            natsWsUrl,
            MaxExpiresAtUtc: maxExpiresAt,
            Liveness: livenessDto,
            SessionActive: true,
            ConsentRequired: consentRequired,
            ConsentStatus: consentRequired ? "pending" : "not_required",
            ConsentDeadlineAtUtc: consentDeadline,
            ConsentMessage: consentRequired ? consentMessage : null,
            ConsentPolicySource: desktopSession && policy.Mode != RemoteConsentMode.Off
                ? policy.TopSource()
                : null,
            ConsentTimeoutAction: consentRequired
                ? policy.TimeoutAction.ToString().ToLowerInvariant()
                : null,
            ConsentOperator: consentRequired ? operatorName : null,
            ConsentDecisionGraceSeconds: consentRequired
                ? Math.Max(0, options.Value.Consent.LateDecisionGraceSeconds)
                : null,
            ViewerCredentials: viewerCredentials,
            WebRtc: webRtcDto));
    }

    internal static (bool Ok, string? Normalized, string? Error) NormalizeRunAs(
        string? raw,
        string? username = null,
        string? password = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (true, null, null);

        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed is not ("user" or "admin" or "system" or "inherit" or "custom"))
            return (false, null, "runAs inválido. Valores aceitos: user, admin, system, custom.");

        if (trimmed == "custom")
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
                return (false, null, "Usuário e senha são obrigatórios para executar como outro usuário.");
        }

        return (true, trimmed, null);
    }

    private static bool AgentSupportsConsent(string? agentVersion, string minimumVersion)
    {
        var raw = agentVersion?.Trim() ?? string.Empty;
        // Builds locais/dev (sem carimbo de versão da release) não podem ser
        // confundidos com agente antigo: 0.0.0/0.0.0-dev vêm do Wails dev build
        // do MESMO código. O que bloqueia é uma versão de release anterior.
        if (raw is "0.0.0" or "0.0.0-dev" || raw.Contains("-dev", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!SemanticVersion.TryParse(raw, out var current)
            || !SemanticVersion.TryParse(minimumVersion, out var required))
            return false;
        return current.CompareTo(required) >= 0;
    }

    private async Task<string> ResolveOperatorNameAsync(Guid userId)
    {
        var user = await userRepo.GetByIdAsync(userId);
        if (user is null) return "O suporte";
        return string.IsNullOrWhiteSpace(user.FullName) ? user.Login : user.FullName;
    }

    private static string RenderConsentTemplate(
        string template,
        string operatorName,
        string? clientName,
        string siteName,
        string agentName)
    {
        var text = string.IsNullOrWhiteSpace(template) ? "{operator} solicita acesso remoto." : template;
        return text
            .Replace("{operator}", operatorName, StringComparison.OrdinalIgnoreCase)
            .Replace("{client}", clientName ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{site}", siteName, StringComparison.OrdinalIgnoreCase)
            .Replace("{agent}", agentName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Envia um comando stop ao agent para encerrar a sessão remota no processo
    /// (o agent só fecha sessões do mesmo kind no superseded). Best-effort:
    /// falhas de transporte não impedem o fluxo principal.
    /// </summary>
    private async Task NotifyAgentStopAsync(Guid agentId, Guid sessionId, CancellationToken ct)
    {
        try
        {
            var stopPayload = JsonSerializer.Serialize(new
            {
                action = "stop",
                sessionId,
            });
            var stopCommand = new AgentCommand
            {
                AgentId = agentId,
                CommandType = CommandType.RemoteSessionStop,
                Payload = stopPayload,
            };
            await dispatcher.DispatchAsync(stopCommand, ct);
            logger.LogInformation(
                "[RemoteSession] Stop enviado ao agent para sessão superseded {SessionId} (agent {AgentId})",
                sessionId, agentId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "[RemoteSession] Falha ao notificar agent do stop da sessão {SessionId} (agent {AgentId})",
                sessionId, agentId);
        }
    }

    /// <summary>
    /// Resolve a allowlist de proxy no escopo do AGENTE alvo (servidor → cliente
    /// → site). Fail-closed: qualquer falha de leitura devolve bloqueio total em
    /// vez de liberar acesso — uma exceção aqui não pode virar "proxy aberto".
    ///
    /// Cai no appsettings (RemoteAccess:Proxy) apenas quando a configuração
    /// herdável não devolve valor algum, preservando o comportamento de
    /// instalações que ainda não passaram pela UI.
    /// </summary>
    private async Task<RemoteProxyPolicy> ResolveProxyPolicyAsync(Agent agent, CancellationToken ct)
    {
        try
        {
            var json = await configurationResolver.GetEffectiveValueAsync<string>(
                "Site", nameof(ServerConfiguration.RemoteProxyPolicyJson), agent.SiteId);

            // "Não configurado" NÃO é o mesmo que "configurado como vazio".
            //
            // A coluna do servidor é NOT NULL DEFAULT '{}', então ela NUNCA volta
            // null: um "{}" chegando aqui significa que ninguém definiu política
            // em nenhum escopo (o default da migration), e não que o operador
            // escolheu bloquear explicitamente. Tratar os dois casos igual tornaria
            // o fallback abaixo código morto e — pior — BLOQUEARIA toda instalação
            // que hoje só tem allowlist no appsettings e nunca abriu a tela.
            //
            // Bloqueio intencional continua expresso por uma entrada ausente com
            // modo allowlist, ou por uma política salva pela UI (que sempre
            // serializa ao menos o campo "mode").
            if (!RemoteProxyPolicy.IsUnconfigured(json))
                return RemoteProxyPolicy.Parse(json);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "[RemoteSession] Falha ao resolver RemoteProxyPolicyJson do site {SiteId}; aplicando bloqueio total.",
                agent.SiteId);
            return RemoteProxyPolicy.BlockAll();
        }

        // Bootstrap: appsettings (comportamento anterior à UI). Só chega aqui
        // quando nenhum escopo definiu política.
        return new RemoteProxyPolicy
        {
            Mode = RemoteProxyPolicy.ModeAllowlist,
            Entries = [.. (options.Value.Proxy.DefaultAllowlist ?? []).Select(cidr => new RemoteProxyEntry { Cidr = cidr })],
            AllowedPorts = options.Value.Proxy.AllowedPorts ?? [],
            MaxResponseBytes = options.Value.Proxy.MaxResponseBytes,
            AllowLoopback = options.Value.Proxy.AllowLoopback
        };
    }

    /// <summary>
    /// Monta o bloco "proxy" do payload de start.
    ///
    /// As CHAVES são exatamente as que o agent já lê em ParseProxyPolicy
    /// (session_tunnel_policy.go), então nenhum agente precisa ser atualizado.
    ///
    /// Modo "open" ⇒ enabled=false. Isto desliga o gate de CIDR/porta no agent
    /// mas PRESERVA as proteções SSRF incondicionais (link-local, multicast,
    /// 169.254.x.x, IMDS): "liberado geral" nunca alcança essas faixas.
    /// </summary>
    private static object BuildProxyPayload(RemoteProxyPolicy policy)
    {
        var open = policy.IsOpen;

        return new
        {
            enabled = !open,
            defaultAllowlist = open ? [] : policy.EffectiveAllowlist,
            // União das portas por entrada + globais: o agent só tem um conjunto
            // de portas por sessão, então é isto que de fato restringe.
            allowedPorts = open ? [] : policy.EffectiveAllowedPorts,
            maxResponseBytes = policy.MaxResponseBytes > 0
                ? policy.MaxResponseBytes
                : DefaultProxyMaxResponseBytes,
            allowLoopback = policy.AllowLoopback,
            // Equipamentos de rede (Proxmox, iDRAC, switches) servem HTTPS com
            // certificado autoassinado: sem esta chave o proxy morre com
            // "x509: certificate signed by unknown authority". O agent já lia
            // "insecureSkipVerify" (session_tunnel_policy.go) — o servidor é que
            // nunca enviava.
            insecureSkipVerify = policy.InsecureSkipVerify
        };
    }

    /// <summary>Espelha RemoteAccessProxyOptions.MaxResponseBytes (10 MiB).</summary>
    private const long DefaultProxyMaxResponseBytes = 10 * 1024 * 1024;

    /// <summary>
    /// Resolve a política de WebRTC no escopo do AGENTE alvo (servidor → cliente
    /// → site). Fail-closed DUPLO: qualquer falha de leitura — e também o kill
    /// switch desligado — devolve WebRTC DESLIGADO, nunca ligado. O default é o
    /// caminho NATS já validado em produção.
    ///
    /// Cai no appsettings (RemoteAccess:WebRtc) apenas quando a configuração
    /// herdável não devolve valor algum, preservando instalações que ainda não
    /// passaram pela UI.
    /// </summary>
    private async Task<RemoteAccessWebRtcPolicy> ResolveWebRtcPolicyAsync(Agent agent, CancellationToken ct)
    {
        bool? enabledFlag = null;
        try
        {
            var json = await configurationResolver.GetEffectiveValueAsync<string>(
                "Site", nameof(ServerConfiguration.RemoteAccessWebRtcPolicyJson), agent.SiteId);

            // Kill switch SEPARADO do blob: desligar num site não apaga a
            // configuração de STUN/TURN que ele já tinha, e o efetivo exige os
            // dois ligados.
            enabledFlag = await configurationResolver.GetEffectiveValueAsync<bool>(
                "Site", nameof(ServerConfiguration.RemoteAccessWebRtcEnabled), agent.SiteId);

            // Presente mas com kill switch explicitamente desligado ⇒ desligado,
            // independentemente do que o blob diz.
            if (enabledFlag is false && !RemoteAccessWebRtcPolicy.IsUnconfigured(json))
            {
                var disabled = RemoteAccessWebRtcPolicy.Parse(json);
                return new RemoteAccessWebRtcPolicy
                {
                    Enabled = false,
                    Kinds = disabled.Kinds,
                    Ice = disabled.Ice,
                    FallbackToNats = disabled.FallbackToNats
                };
            }

            // "Não configurado" NÃO é o mesmo que "configurado como vazio": a
            // coluna do servidor é NOT NULL DEFAULT '{}' e nunca volta null.
            if (!RemoteAccessWebRtcPolicy.IsUnconfigured(json))
                return RemoteAccessWebRtcPolicy.Parse(json);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "[RemoteSession] Falha ao resolver RemoteAccessWebRtcPolicyJson do site {SiteId}; mantendo WebRTC desligado.",
                agent.SiteId);
            return RemoteAccessWebRtcPolicy.Disabled();
        }

        // Bootstrap: appsettings / env vars (RemoteAccess__WebRtc__*, gravado pelo
        // deploy.sh) quando o banco ainda está "{}" e o kill switch não foi
        // explicitamente desligado.
        var bootstrap = options.Value.WebRtc;
        if (enabledFlag is not false && bootstrap.Enabled)
        {
            var defaultIce = new WebRtcIceOptions();
            var stunUrls = bootstrap.StunUrls.Length > 0
                ? [.. bootstrap.StunUrls]
                : defaultIce.StunUrls;
            return new RemoteAccessWebRtcPolicy
            {
                Enabled = true,
                Kinds = [.. new RemoteAccessWebRtcPolicy().EffectiveKinds],
                FallbackToNats = true,
                Ice = new WebRtcIceOptions
                {
                    StunUrls = stunUrls,
                    TurnUrls = [.. bootstrap.TurnUrls],
                    TurnUsername = bootstrap.TurnUsername ?? string.Empty,
                    TurnCredential = bootstrap.TurnCredential ?? string.Empty,
                    TurnCredentialTtlMinutes = bootstrap.TurnCredentialTtlMinutes > 0 ? bootstrap.TurnCredentialTtlMinutes : 60,
                    FailedTimeoutSeconds = bootstrap.IceTimeoutSeconds > 0 ? bootstrap.IceTimeoutSeconds : 15
                }
            };
        }

        return RemoteAccessWebRtcPolicy.Disabled();
    }

    internal static string ResolveDefaultRootPath(string? requestedRootPath, string? operatingSystem)
    {
        var isLinux = Discovery.Core.Helpers.AutomationOsGuard.IsLinuxOperatingSystem(operatingSystem);
        var trimmed = requestedRootPath?.Trim();
        if (isLinux)
        {
            if (string.IsNullOrWhiteSpace(trimmed) ||
                (trimmed.Length >= 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0])))
            {
                return "/";
            }
            return trimmed;
        }
        return string.IsNullOrWhiteSpace(trimmed) ? "C:\\" : trimmed;
    }

    internal static object? BuildBandwidthPayload(
        RemoteAccessBandwidthOptions? bandwidth,
        string? requestedMode = null,
        int? requestedMaxKbps = null)
    {
        if (bandwidth is null) return null;

        var serverMax = bandwidth.ServerMaxKbps;
        static int ClampServer(int value, int max) => max > 0 && value > max ? max : value;

        var hasRequestedMode = !string.IsNullOrWhiteSpace(requestedMode);
        var effectiveMode = hasRequestedMode
            ? requestedMode!.Trim().ToLowerInvariant()
            : (bandwidth.DefaultMode ?? "auto").Trim().ToLowerInvariant();

        var autoMin = ClampServer(bandwidth.AutoMinKbps, serverMax);
        var autoMax = ClampServer(bandwidth.AutoMaxKbps, serverMax);
        var autoStep = ClampServer(bandwidth.AutoStepKbps, serverMax);

        var userAutoCapKbps = 0;
        if (effectiveMode == "auto" && requestedMaxKbps is > 0)
        {
            var cappedRequested = ClampServer(requestedMaxKbps.Value, serverMax);
            autoMax = autoMax > 0 ? Math.Min(autoMax, cappedRequested) : cappedRequested;
            if (autoMin > autoMax) autoMin = autoMax;
            userAutoCapKbps = autoMax;
        }
        else if (autoMax < autoMin)
        {
            autoMax = autoMin;
        }

        int ceilingKbps = effectiveMode switch
        {
            "hd" => 0,
            "manual" => requestedMaxKbps.HasValue
                ? ClampServer(requestedMaxKbps.Value, serverMax)
                : ClampServer(bandwidth.ManualDefaultKbps, serverMax),
            _ => Math.Clamp(ClampServer(bandwidth.AutoStartKbps, serverMax), autoMin, autoMax)
        };

        return new
        {
            mode = hasRequestedMode ? effectiveMode : bandwidth.DefaultMode,
            ceilingKbps,
            autoMinKbps = autoMin,
            autoMaxKbps = autoMax,
            autoStepKbps = autoStep,
            serverMaxKbps = serverMax,
            userAutoCapKbps
        };
    }

    /// <summary>
    /// Monta o bloco "webrtc" do payload de start.
    ///
    /// As CHAVES são as que o agent lê em ParseWebRtcPolicy, e as URLs saem no
    /// mesmo formato do wire que o navegador consome em
    /// <c>new RTCPeerConnection({ iceServers })</c> — sempre array, que é a forma
    /// aceita pelos dois lados (o agente também tolera string).
    ///
    /// A credencial TURN sai por sessão quando o operador não fixou usuário e
    /// credencial: assim cada sessão recebe uma credencial distinta e expirável,
    /// em vez de uma senha de longa duração compartilhada por toda a frota.
    /// </summary>
    private IReadOnlyList<RemoteSessionIceServerDto> BuildWebRtcIceServers(RemoteAccessWebRtcPolicy policy, Guid sessionId)
    {
        var needsEphemeral = policy.Ice.TurnUrls.Any(u => !string.IsNullOrWhiteSpace(u))
            && (string.IsNullOrWhiteSpace(policy.Ice.TurnUsername) || string.IsNullOrWhiteSpace(policy.Ice.TurnCredential));
        if (needsEphemeral && string.IsNullOrWhiteSpace(options.Value.Nats.JwtSigningKey))
            logger.LogWarning("[RemoteSession] TURN sem segredo de servidor e sem credencial fixa; relay não receberá credencial.");
        return new WebRtcIceServerBuilder()
            .Build(policy, sessionId, options.Value.Nats.JwtSigningKey)
            .Select(s => new RemoteSessionIceServerDto(s.Urls.ToArray(), s.Username, s.Credential))
            .ToList();
    }

    private static object BuildWebRtcPayload(RemoteAccessWebRtcPolicy policy, IReadOnlyList<RemoteSessionIceServerDto> iceServers)
    {
        var wireServers = iceServers.Select(s =>
            s.Username is not null
                ? (object)new { urls = s.Urls, username = s.Username, credential = s.Credential ?? string.Empty }
                : new { urls = s.Urls }).ToList();

        return new
        {
            enabled = true,
            kinds = policy.EffectiveKinds.ToArray(),
            iceServers = wireServers,
            relayOnly = policy.Ice.RelayOnly,
            fallbackToNats = policy.FallbackToNats,
            disconnectedTimeoutSeconds = policy.Ice.DisconnectedTimeoutSeconds,
            failedTimeoutSeconds = policy.Ice.FailedTimeoutSeconds,
            keepAliveIntervalSeconds = policy.Ice.KeepAliveIntervalSeconds,
            videoCodecMode = policy.VideoCodecMode,
            hardwareEncodeEnabled = policy.HardwareEncodeEnabled,
            openH264FallbackEnabled = policy.OpenH264FallbackEnabled,
            natsHardwareVideoEnabled = policy.NatsHardwareVideoEnabled,
            playoutDelayMaxMs = policy.PlayoutDelayMaxMs,
            h264Enabled = policy.H264Enabled
        };
    }

}

public sealed class StopRemoteSessionCommandHandler(
    IAgentRepository agentRepo,
    IRemoteSessionManager sessionManager,
    IAgentCommandDispatcher dispatcher,
    SpecialCommandPayloadValidator payloadValidator,
    ILogger<StopRemoteSessionCommandHandler> logger
) : IRequestHandler<StopRemoteSessionCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(StopRemoteSessionCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null) return Result<VoidResult>.Failure(Error.NotFound("Agent not found."));

        var session = await sessionManager.GetForUserAsync(cmd.SessionId, cmd.UserId, allowPending: true, ct);
        if (session is null) return Result<VoidResult>.Failure(Error.NotFound("Remote session not found or not active."));

        if (session.AgentId != cmd.AgentId)
            return Result<VoidResult>.Failure(Error.Validation("AgentId", "Session does not belong to this agent."));

        // Cancelar enquanto aguarda consentimento: encerra a espera no servidor e
        // envia stop ao agente para fechar o prompt.
        if (session.Status == RemoteSessionStatus.PendingConsent)
        {
            await sessionManager.ApplyConsentDecisionAsync(
                session.Id, accepted: false, outcome: "stopped-by-server",
                reason: "stopped_by_operator", promptBackend: null, ct);
        }
        else
        {
            await sessionManager.CloseSessionAsync(session.Id, "stopped-by-operator", cmd.UserId, ct);
        }

        var payload = JsonSerializer.Serialize(new
        {
            action = "stop",
            sessionId = cmd.SessionId
        });

        if (!payloadValidator.TryNormalize(CommandType.RemoteSessionStop, payload, out var normalizedPayload, out var validationError))
            return Result<VoidResult>.Failure(Error.Validation("Payload", validationError ?? "Invalid remote session payload."));

        var command = new AgentCommand
        {
            AgentId = cmd.AgentId,
            CommandType = CommandType.RemoteSessionStop,
            Payload = normalizedPayload
        };
        await dispatcher.DispatchAsync(command, ct);

        logger.LogInformation("Remote session {SessionId} stopped by user {UserId}", cmd.SessionId, cmd.UserId);

        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class RenewRemoteSessionCommandHandler(
    IRemoteSessionManager sessionManager,
    IOptions<RemoteAccessOptions> options,
    IConfigurationService? configurationService = null,
    INatsCredentialsService? credentialsService = null
) : IRequestHandler<RenewRemoteSessionCommand, Result<RemoteSessionResponseDto>>
{
    public async ValueTask<Result<RemoteSessionResponseDto>> Handle(RenewRemoteSessionCommand cmd, CancellationToken ct)
    {
        try
        {
            var session = await sessionManager.RenewSessionAsync(cmd.SessionId, cmd.UserId, ct);

            // Sessao ja encerrada (closed/expired) NAO e erro: devolvemos o
            // estado para o viewer exibir o placeholder em vez de insistir.
            var isActive = string.Equals(session.Status, "active", StringComparison.OrdinalIgnoreCase);
            var maxExpiresAt = SessionLivenessPolicy.ResolveMaxExpiresAt(session.StartedAt, options.Value.MaxSessionDurationMinutes);

            SessionCredentialsDto? refreshedCredentials = null;
            if (isActive && credentialsService is not null && !string.IsNullOrWhiteSpace(session.NatsSubject))
            {
                try
                {
                    string? natsWsUrl = null;
                    if (configurationService is not null)
                    {
                        var serverConfig = await configurationService.GetServerConfigAsync();
                        natsWsUrl = Services.NatsWebSocketUrlNormalizer.Resolve(
                            serverConfig.NatsWebSocketExternalUrl,
                            serverConfig.NatsServerHostExternal,
                            serverConfig.NatsUseWssExternal);
                    }
                    var (pubSubjects, subSubjects) = RemoteSessionViewerPermissions.Build(session.NatsSubject, session.Rights, session.Kind);
                    var (jwt, nkeySeed, expiresAt) = await credentialsService.IssueSessionCredentialsAsync(
                        pubSubjects,
                        subSubjects,
                        RemoteSessionViewerPermissions.TtlMinutes(session.ExpiresAt),
                        $"session:{session.Id:N}",
                        ct);
                    refreshedCredentials = new SessionCredentialsDto(jwt, nkeySeed, expiresAt, natsWsUrl);
                }
                catch
                {
                    // Falha ao renovar credencial não invalida a renovação da sessão.
                }
            }

            return Result<RemoteSessionResponseDto>.Success(new RemoteSessionResponseDto(
                session.Id,
                session.NatsSubject ?? string.Empty,
                session.AgentId,
                session.Kind.ToString(),
                session.Transport.ToString(),
                session.QualityProfile.ToString(),
                session.Codec.ToString(),
                session.Status,
                session.ExpiresAt,
                session.StartedAt,
                MaxExpiresAtUtc: maxExpiresAt,
                Liveness: new LivenessDto(
                    options.Value.Liveness.PingIntervalSeconds,
                    options.Value.Liveness.MissedPingsBeforeClose,
                    options.Value.Liveness.InitialGraceSeconds),
                SessionActive: isActive,
                EndReason: isActive ? null : session.Status,
                ViewerCredentials: refreshedCredentials));
        }
        catch (InvalidOperationException ex)
        {
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("Session", ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return Result<RemoteSessionResponseDto>.Failure(Error.Forbidden(ex.Message));
        }
    }
}

public sealed class AckFrameCommandHandler(
    SessionMetricsStore metricsStore,
    ILogger<AckFrameCommandHandler> logger
) : IRequestHandler<AckFrameCommand, Result<VoidResult>>
{
    public ValueTask<Result<VoidResult>> Handle(AckFrameCommand cmd, CancellationToken ct)
    {
        // Registra telemetria no store local (somente observabilidade; a adaptação
        // de qualidade é conduzida pelo QualityManager no agente e não dispara
        // comandos concorrentes da API).
        metricsStore.RecordFrame(cmd.SessionId, cmd.FrameSeq, cmd.RttMs, cmd.JitterMs, cmd.EstimatedBandwidthKbps);

        logger.LogDebug("Frame ack: session {SessionId}, seq {Seq}, rtt {RttMs}ms, bw {Bw}kbps",
            cmd.SessionId, cmd.FrameSeq, cmd.RttMs, cmd.EstimatedBandwidthKbps);
        return ValueTask.FromResult(Result<VoidResult>.Success(VoidResult.Value));
    }
}

public sealed class StartRecordingCommandHandler(
    IRemoteSessionManager sessionManager,
    IRemoteRecordingService recordingService,
    IAgentCommandDispatcher dispatcher,
    SpecialCommandPayloadValidator payloadValidator,
    ILogger<StartRecordingCommandHandler> logger
) : IRequestHandler<StartRecordingCommand, Result<RecordingResponseDto>>
{
    public async ValueTask<Result<RecordingResponseDto>> Handle(StartRecordingCommand cmd, CancellationToken ct)
    {
        var session = await sessionManager.GetActiveForUserAsync(cmd.SessionId, cmd.UserId, ct);
        if (session is null)
            return Result<RecordingResponseDto>.Failure(Error.NotFound("Remote session not found or not active."));

        if (session.AgentId != cmd.AgentId)
            return Result<RecordingResponseDto>.Failure(Error.Validation("AgentId", "Session does not belong to this agent."));

        try
        {
            var recording = await recordingService.StartRecordingAsync(cmd.SessionId, cmd.UserId, ct);

            var payload = JsonSerializer.Serialize(new { action = "recording_start", sessionId = cmd.SessionId });
            if (payloadValidator.TryNormalize(CommandType.RecordingStart, payload, out var normalizedPayload, out _))
            {
                var command = new AgentCommand
                {
                    AgentId = cmd.AgentId,
                    CommandType = CommandType.RecordingStart,
                    Payload = normalizedPayload
                };
                await dispatcher.DispatchAsync(command, ct);
            }

            logger.LogInformation("Recording {RecordingId} started for session {SessionId}",
                recording.Id, cmd.SessionId);

            return Result<RecordingResponseDto>.Success(new RecordingResponseDto(
                recording.Id, cmd.SessionId, recording.Status, recording.StartedAt));
        }
        catch (InvalidOperationException ex)
        {
            return Result<RecordingResponseDto>.Failure(Error.Validation("Recording", ex.Message));
        }
    }
}

public sealed class StopRecordingCommandHandler(
    IRemoteSessionManager sessionManager,
    IRemoteRecordingService recordingService,
    IAgentCommandDispatcher dispatcher,
    SpecialCommandPayloadValidator payloadValidator,
    ILogger<StopRecordingCommandHandler> logger
) : IRequestHandler<StopRecordingCommand, Result<RecordingResponseDto>>
{
    public async ValueTask<Result<RecordingResponseDto>> Handle(StopRecordingCommand cmd, CancellationToken ct)
    {
        var session = await sessionManager.GetActiveForUserAsync(cmd.SessionId, cmd.UserId, ct);
        if (session is null)
            return Result<RecordingResponseDto>.Failure(Error.NotFound("Remote session not found or not active."));

        if (session.AgentId != cmd.AgentId)
            return Result<RecordingResponseDto>.Failure(Error.Validation("AgentId", "Session does not belong to this agent."));

        try
        {
            var recording = await recordingService.StopRecordingAsync(cmd.SessionId, cmd.UserId, ct);

            var payload = JsonSerializer.Serialize(new { action = "recording_stop", sessionId = cmd.SessionId });
            if (payloadValidator.TryNormalize(CommandType.RecordingStop, payload, out var normalizedPayload, out _))
            {
                var command = new AgentCommand
                {
                    AgentId = cmd.AgentId,
                    CommandType = CommandType.RecordingStop,
                    Payload = normalizedPayload
                };
                await dispatcher.DispatchAsync(command, ct);
            }

            logger.LogInformation("Recording stopped for session {SessionId}", cmd.SessionId);

            return Result<RecordingResponseDto>.Success(new RecordingResponseDto(
                recording.Id, cmd.SessionId, recording.Status, recording.StartedAt, recording.StorageUrl));
        }
        catch (InvalidOperationException ex)
        {
            return Result<RecordingResponseDto>.Failure(Error.NotFound(ex.Message));
        }
    }
}

public sealed class ChangeRemoteSessionQualityCommandHandler(
    IRemoteSessionManager sessionManager,
    RemoteSessionDispatcher dispatcher,
    SessionMetricsStore metricsStore,
    ILogger<ChangeRemoteSessionQualityCommandHandler> logger
) : IRequestHandler<ChangeRemoteSessionQualityCommand, Result<RemoteSessionResponseDto>>
{
    public async ValueTask<Result<RemoteSessionResponseDto>> Handle(ChangeRemoteSessionQualityCommand cmd, CancellationToken ct)
    {
        var session = await sessionManager.GetActiveForUserAsync(cmd.SessionId, cmd.UserId, ct);
        if (session is null)
            return Result<RemoteSessionResponseDto>.Failure(Error.NotFound("Remote session not found or not active."));

        if (session.AgentId != cmd.AgentId)
            return Result<RemoteSessionResponseDto>.Failure(Error.Validation("AgentId", "Session does not belong to this agent."));

        // Valida compatibilidade codec x transporte
        var effectiveCodec = cmd.Codec ?? session.Codec;
        if (!QualityProfileMapping.IsCodecValidForTransport(effectiveCodec, session.Transport))
        {
            return Result<RemoteSessionResponseDto>.Failure(
                Error.Validation("Codec", $"Codec {effectiveCodec} is not supported with transport {session.Transport}. WebRTC and NATS support H264, AV1, WebP, and JPEG; HTTP supports WebP and JPEG."));
        }

        // Gerencia modo Auto no metrics store
        if (cmd.Auto)
        {
            metricsStore.EnableAutoMode(cmd.SessionId);
            logger.LogInformation("Auto quality mode ENABLED for session {SessionId}", cmd.SessionId);
        }
        else
        {
            metricsStore.DisableAutoMode(cmd.SessionId);
        }

        // Obtém parâmetros do perfil como fallback caso ImageQuality/MaxFps não sejam especificados
        var (defaultFps, scale, jpegQ, webpQ) = QualityProfileMapping.GetParameters(cmd.Quality);

        // Em modo Auto: usa a qualidade do perfil do codec efetivo (webpQ para WebP,
        // jpegQ para JPEG) — sem overrides manuais. Em Manual: prioriza valores explícitos.
        int? effectiveImageQuality;
        if (cmd.Auto)
        {
            effectiveImageQuality = effectiveCodec == RemoteCodec.WebP ? webpQ : jpegQ;
        }
        else
        {
            effectiveImageQuality = cmd.ImageQuality ?? (effectiveCodec == RemoteCodec.WebP ? webpQ : jpegQ);
        }
        var effectiveMaxFps = cmd.Auto ? defaultFps : (cmd.MaxFps ?? defaultFps);

        // Atualiza no banco (apenas QualityProfile + Codec — ImageQuality/MaxFps são runtime only)
        session = await sessionManager.UpdateQualityAsync(cmd.SessionId, cmd.Quality, effectiveCodec, ct);

        // Dispara comando quality para o agent com imageQuality e maxFps separados
        await dispatcher.DispatchQualityChangeAsync(
            cmd.AgentId, cmd.SessionId, cmd.Quality, effectiveCodec, effectiveImageQuality, effectiveMaxFps, cmd.Auto, ct);

        logger.LogInformation(
            "Quality changed to {Quality}/{Codec} imageQ={ImageQuality}% maxFps={MaxFps} (scale:{Scale}%) auto={Auto} for session {SessionId}",
            cmd.Quality, effectiveCodec, effectiveImageQuality, effectiveMaxFps, scale, cmd.Auto, cmd.SessionId);

        return Result<RemoteSessionResponseDto>.Success(new RemoteSessionResponseDto(
            session.Id, session.NatsSubject ?? "", session.AgentId,
            session.Kind.ToString(), session.Transport.ToString(),
            session.QualityProfile.ToString(), session.Codec.ToString(),
            session.Status, session.ExpiresAt, session.StartedAt));
    }
}

// ── Politica de teto de banda ──

/// <summary>
/// Aplica a politica de TETO DE BANDA a uma sessao de tela ativa.
///
/// Publica a acao 'bandwidth' no canal de comando do agent. O agent valida de
/// novo (defesa em profundidade) e aplica no gate de captura. Campos nulos sao
/// OMITIDOS do JSON: o agent preserva o valor corrente do que nao vier, o que
/// permite ao viewer trocar so o modo sem reenviar a politica inteira.
///
/// O contrato "null/ausente = preserva" e literal no wire (ver
/// <see cref="PayloadJsonOptions"/>). Antes o serializador emitia
/// `"autoMinKbps":null` e o contrato dependia de como cada implementacao do
/// agent interpretava null — funcionava por acidente.
///
/// Semantica de teto (quem manda o que):
///   - O SERVIDOR e a fonte da verdade da POLITICA: AutoMin/AutoMax/AutoStep/
///     ServerMax saem de <see cref="RemoteAccessBandwidthOptions"/>; o cliente
///     que os mandar e CLAMPADO contra a config do servidor (nunca pode
///     AFROUXAR a politica — ex.: autoMax=999999 para furar o teto do servidor).
///   - O CLIENTE so precisa trocar o MODO. Para os campos que ele nao mandar,
///     enviamos o valor do servidor explicitamente, e nao confiamos no
///     "preserva o corrente" do agent: o gate do agent e POR SESSAO e o valor
///     corrente pode ter sido alterado por um comando anterior desta mesma
///     sessao. Isso vale inclusive para o PARAMETRO DE ENTRADA do modo
///     (AutoStartKbps / ManualDefaultKbps) — ver `ceilingForPayload` abaixo.
///   - ServerMaxKbps=0 significa "sem restricao"; nesse caso qualquer valor do
///     cliente e aceito (nao ha teto a respeitar).
/// </summary>
public sealed class ChangeRemoteSessionBandwidthCommandHandler(
    IRemoteSessionManager sessionManager,
    IAgentCommandDispatcher dispatcher,
    IOptions<RemoteAccessOptions> options,
    ILogger<ChangeRemoteSessionBandwidthCommandHandler> logger
) : IRequestHandler<ChangeRemoteSessionBandwidthCommand, Result<VoidResult>>
{
    /// <summary>
    /// Opcoes de serializacao do payload de banda. As instancias sao imutaveis
    /// depois de usadas, entao uma unica instancia e cacheada em `static readonly`
    /// em vez de alocada por request.
    ///
    /// <see cref="JsonIgnoreCondition.WhenWritingNull"/> e o ponto central: os
    /// campos nulos do comando NAO aparecem no JSON. E isso que torna explicito
    /// no wire o contrato "ausente = preserva" em vez de depender de como o Go
    /// interpreta `null` (`toFloat(nil, -1)` -> preserva por acidente).
    /// </summary>
    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async ValueTask<Result<VoidResult>> Handle(ChangeRemoteSessionBandwidthCommand cmd, CancellationToken ct)
    {
        var session = await sessionManager.GetActiveForUserAsync(cmd.SessionId, cmd.UserId, ct);
        if (session is null)
            return Result<VoidResult>.Failure(Error.NotFound("Remote session not found or not active."));

        var normalized = (cmd.Mode ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is not ("auto" or "hd" or "manual"))
            return Result<VoidResult>.Failure(Error.Validation("mode", "mode must be one of: auto, hd, manual."));

        // O teto de banda so faz sentido para o stream de TELA. Em
        // terminal/arquivos aceitamos mas nao publicamos (o viewer pode enviar
        // antes de a tela subir; recusar viraria erro espurio na UI).
        if (session.Kind is not (RemoteSessionKind.Screen or RemoteSessionKind.All))
            return Result<VoidResult>.Success(VoidResult.Value);

        if (cmd.CeilingKbps is < 0 || cmd.AutoMinKbps is < 0 || cmd.AutoMaxKbps is < 0
            || cmd.AutoStepKbps is < 0 || cmd.ServerMaxKbps is < 0)
            return Result<VoidResult>.Failure(Error.Validation("ceilingKbps", "kbps values must be non-negative."));

        // autoMax < autoMin so e avaliado quando AMBOS vieram do cliente. Se um
        // dos dois estiver ausente, o valor do servidor entra na conta antes
        // (e o servidor ja garante AutoMax >= AutoMin na propria configuracao).
        if (cmd.AutoMinKbps is { } lo && cmd.AutoMaxKbps is { } hi && hi < lo)
            return Result<VoidResult>.Failure(Error.Validation("autoMaxKbps", "autoMaxKbps must be >= autoMinKbps."));

        // Politica efetiva do servidor. NAO usamos "cmd.X ?? server.X" direto:
        // primeiro CLAMPAMOS o que o cliente mandou contra o teto do servidor e
        // so depois caímos para o default do servidor.
        var serverBw = options.Value.Quality.Bandwidth;
        var serverMax = serverBw.ServerMaxKbps;

        // DECISAO DE SEMANTICA (item 2d): CLAMPAR + logar, nao rejeitar.
        // Justificativa: a UI oferece presets (ex.: "max" = 20 Mbps) e o operador
        // pode escolher um preset ACIMA do ServerMaxKbps configurado depois. Se
        // rejeitassemos, a UI quebraria por uma config de servidor que ela nao
        // conhece — o operador veria "nao foi possivel aplicar o limite" sem
        // entender o motivo. Clampar mantem a operacao funcionando E mantem o
        // backend autoritativo: o valor que vai no wire ja e o valor efetivo,
        // entao o agente nao reduz silenciosamente nada (o applyServerCap do Go
        // passa a ser defesa em profundidade, nao a unica barreira).
        // TODOS os campos efetivos passam por ClampToServerMax, inclusive os
        // DEFAULTS do servidor. Motivo: a config do servidor pode ser
        // incoerente entre si (ex.: ManualDefaultKbps=8000 com
        // ServerMaxKbps=4000, ou AutoStartKbps acima do ServerMaxKbps). Se o
        // default entrasse depois do clamp, o ServerMaxKbps deixaria de ser o
        // teto ABSOLUTO que a doc promete. O campo do cliente vence o default
        // quando presente; o clamp vem DEPOIS nos dois casos.
        var ceiling = ClampToServerMax(cmd.CeilingKbps, serverMax, "ceilingKbps");
        var autoMin = ClampToServerMax(cmd.AutoMinKbps ?? serverBw.AutoMinKbps, serverMax, "autoMinKbps")!.Value;
        var serverAutoMax = ClampToServerMax(serverBw.AutoMaxKbps, serverMax, "autoMaxKbps")!.Value;
        int autoMax;
        var userAutoCapKbps = 0;

        if (normalized == "auto" && cmd.AutoMaxKbps is > 0)
        {
            var cappedRequested = ClampToServerMax(cmd.AutoMaxKbps.Value, serverMax, "autoMaxKbps")!.Value;
            autoMax = serverAutoMax > 0 ? Math.Min(serverAutoMax, cappedRequested) : cappedRequested;
            if (autoMin > autoMax) autoMin = autoMax;
            userAutoCapKbps = autoMax;
        }
        else
        {
            autoMax = serverAutoMax;
            // Ordena o range ANTES de clampar o ponto de partida do auto: se a
            // config tiver AutoMin > AutoMax (config errada), um clamp com as
            // bordas invertidas daria Math.Clamp(min > max) -> ArgumentException.
            if (autoMax < autoMin) autoMax = autoMin;
        }
        var autoStep = ClampToServerMax(cmd.AutoStepKbps ?? serverBw.AutoStepKbps, serverMax, "autoStepKbps")!.Value;

        // O pc do cliente manda no serverMax? Nao: serverMaxKbps e o teto ABSOLUTO
        // do servidor; deixar o cliente altera-lo (inclusive para 0 = sem
        // restricao) seria escalada de privilegio por um campo de payload.
        // Portanto IGNORAMOS cmd.ServerMaxKbps para efeito de politica — o valor
        // publicado e SEMPRE o do servidor. A validacao de nao-negativo acima
        // continua valendo para nao aceitar lixo.
        var serverMaxForPayload = serverMax;

        // Deriva o teto EFETIVO publicado para o gate do agent (ver
        // bandwidth_gate.go / session_screen.go):
        //
        //   - hd:     SEMPRE ceilingKbps = 0. Em HD o teto PRECISA ir a zero:
        //             se fosse nulo, o gate preservaria o teto do modo anterior
        //             e voltar de manual para HD continuaria freando a captura.
        //             (O ServerMaxKbps continua sendo o teto absoluto.)
        //
        //   - manual: teto FIXO. Se o cliente nao escolheu um preset, usamos o
        //             ManualDefaultKbps do SERVIDOR em vez de 0: "manual sem
        //             preset" deve significar o preset default da config, nao
        //             "sem limite" — senao ManualDefaultKbps e config morta.
        //
        //   - auto:   ponto de PARTIDA da escada automatica, clampeado pelo
        //             agente em [AutoMin,AutoMax]. Se o cliente nao manda nada,
        //             usamos AutoStartKbps do servidor (clampeado abaixo).
        //
        //             POR QUE NAO DEIXAR NULO (regressao encontrada em revisao):
        //             nulo => o Go recebe -1 => ConfigureBandwidth converte para 0
        //             => SetMode(auto, 0) com o teto corrente <= 0 cai no PISO
        //             AutoMin (1000 kbps), NAO no AutoStartKbps (8000).
        //             O toggle HD -> Auto deixava a sessao com 1 Mbps e o gate
        //             pausava a captura (engasgo logo apos voltar para Auto).
        //             Enviando o inicio explicito, a sessao que ENTRA em auto e a
        //             que TROCA para auto durante a sessao partem do mesmo valor,
        //             e AutoStartKbps deixa de ser config morta.
        //
        // autoMin/autoMax/autoStep FORA do modo auto nao sao enviados: em hd/manual
        // o gate nao os consulta e envia-los sugeriria uma politica que nao existe.
        // Os defaults do servidor (ManualDefaultKbps / AutoStartKbps) tambem
        // passam pelo cap: ServerMaxKbps e o teto ABSOLUTO de qualquer modo.
        var manualDefault = ClampToServerMax(serverBw.ManualDefaultKbps, serverMax, "manualDefaultKbps")!.Value;
        var autoStart = ClampToServerMax(serverBw.AutoStartKbps, serverMax, "autoStartKbps")!.Value;

        int? ceilingForPayload = normalized switch
        {
            "hd" => 0,
            "manual" => ceiling ?? manualDefault,
            _ => ceiling ?? Math.Clamp(autoStart, autoMin, autoMax)
        };

        var payload = JsonSerializer.Serialize(new
        {
            // action/sessionId/mode SEMPRE presentes: o agent roteia pelo action e
            // responde "payload sem action"/"payload sem mode" se faltarem.
            action = "bandwidth",
            sessionId = cmd.SessionId,
            mode = normalized,
            ceilingKbps = ceilingForPayload,
            autoMinKbps = normalized == "auto" ? autoMin : (int?)null,
            autoMaxKbps = normalized == "auto" ? autoMax : (int?)null,
            autoStepKbps = normalized == "auto" ? autoStep : (int?)null,
            // serverMaxKbps e publicado em QUALQUER modo: e o teto absoluto do
            // servidor (applyServerCap), inclusive em hd.
            serverMaxKbps = serverMaxForPayload,
            // Teto opcional escolhido pelo usuario dentro do modo Auto (0 = sem teto do usuario).
            userAutoCapKbps
        }, PayloadJsonOptions);

        var command = new AgentCommand
        {
            AgentId = cmd.AgentId,
            // NAO trocar para outro CommandType sem necessidade: o agent roteia o
            // comando de runtime pelo campo `action` do payload
            // (manager.go: HandleCommand faz switch em payload["action"]), nao pelo
            // CommandType. O wire value do CommandType so decide COMO o comando e
            // entregue. Este e o mesmo padrao ja usado por 'quality' e 'term.*'.
            CommandType = CommandType.RemoteSessionStart,
            Payload = payload
        };
        await dispatcher.DispatchAsync(command, ct);

        logger.LogInformation(
            "Remote session {SessionId} bandwidth policy -> mode={Mode} ceiling={Ceiling} kbps (serverMax={ServerMax})",
            cmd.SessionId, normalized, ceilingForPayload, serverMaxForPayload);

        return Result<VoidResult>.Success(VoidResult.Value);
    }

    /// <summary>
    /// Aplica o teto absoluto do servidor a um valor vindo do cliente.
    ///
    /// Regras:
    ///   - campo ausente (null)  -> null (deixa o caller cair para o default do servidor);
    ///   - serverMax &lt;= 0      -> sem restricao de servidor, valor passa intacto;
    ///   - valor &gt; serverMax   -> CLAMPA em serverMax e LOGA (ver decisao acima);
    ///   - valor 0               -> preservado (0 = "sem teto" em manual; e um
    ///                              valor legitimo, nao um "nao informado").
    /// </summary>
    private int? ClampToServerMax(int? clientValue, int serverMax, string field)
    {
        if (clientValue is not { } value)
            return null;

        if (serverMax > 0 && value > serverMax)
        {
            logger.LogWarning(
                "Bandwidth policy: {Field}={Requested} kbps excede ServerMaxKbps={ServerMax}; clampeado. " +
                "O cliente nao afrouxa a politica do servidor.",
                field, value, serverMax);
            return serverMax;
        }

        return value;
    }
}

// ── Terminal Multi-Tab Handlers ──

public sealed class CreateTerminalTabCommandHandler(
    IRemoteSessionManager sessionManager,
    IAgentCommandDispatcher dispatcher,
    ILogger<CreateTerminalTabCommandHandler> logger
) : IRequestHandler<CreateTerminalTabCommand, Result<TerminalTabResponseDto>>
{
    public async ValueTask<Result<TerminalTabResponseDto>> Handle(CreateTerminalTabCommand cmd, CancellationToken ct)
    {
        var session = await sessionManager.GetActiveForUserAsync(cmd.SessionId, cmd.UserId, ct);
        if (session is null)
            return Result<TerminalTabResponseDto>.Failure(Error.NotFound("Remote session not found or not active."));

        if (session.AgentId != cmd.AgentId)
            return Result<TerminalTabResponseDto>.Failure(Error.Validation("AgentId", "Session does not belong to this agent."));

        var tabId = Guid.NewGuid();
        var shell = cmd.Shell ?? "powershell";
        var (runAsOk, normalizedRunAs, runAsError) = StartRemoteSessionCommandHandler.NormalizeRunAs(cmd.RunAs);
        if (!runAsOk)
            return Result<TerminalTabResponseDto>.Failure(Error.Validation("runAs", runAsError!));

        // Publica comando term.create no NATS para o agent
        var payload = JsonSerializer.Serialize(new
        {
            action = "term.create",
            tabId,
            shell,
            cols = cmd.Cols > 0 ? cmd.Cols : 120,
            rows = cmd.Rows > 0 ? cmd.Rows : 40,
            runAs = normalizedRunAs
        });

        var command = new AgentCommand
        {
            AgentId = cmd.AgentId,
            CommandType = CommandType.RemoteSessionStart,
            Payload = payload
        };
        await dispatcher.DispatchAsync(command, ct);

        logger.LogInformation("Terminal tab created: {TabId} shell={Shell} for session {SessionId}", tabId, shell, cmd.SessionId);

        // Subject para o viewer subscrever
        var natsSubject = session.NatsSubject ?? "";

        return Result<TerminalTabResponseDto>.Success(new TerminalTabResponseDto(
            tabId, shell, natsSubject, cmd.Cols, cmd.Rows));
    }
}

public sealed class CloseTerminalTabCommandHandler(
    IRemoteSessionManager sessionManager,
    IAgentCommandDispatcher dispatcher,
    ILogger<CloseTerminalTabCommandHandler> logger
) : IRequestHandler<CloseTerminalTabCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(CloseTerminalTabCommand cmd, CancellationToken ct)
    {
        var session = await sessionManager.GetActiveForUserAsync(cmd.SessionId, cmd.UserId, ct);
        if (session is null)
            return Result<VoidResult>.Failure(Error.NotFound("Remote session not found or not active."));

        var payload = JsonSerializer.Serialize(new
        {
            action = "term.close",
            tabId = cmd.TabId
        });

        var command = new AgentCommand
        {
            AgentId = cmd.AgentId,
            CommandType = CommandType.RemoteSessionStart,
            Payload = payload
        };
        await dispatcher.DispatchAsync(command, ct);

        logger.LogInformation("Terminal tab closed: {TabId} for session {SessionId}", cmd.TabId, cmd.SessionId);

        return Result<VoidResult>.Success(VoidResult.Value);
    }
}
