using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Serialization;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace Discovery.Infrastructure.Messaging;

/// <summary>
/// Implementação NATS para comunicação em tempo real com agents.
/// Subjects:
///   tenant.{clientId}.site.{siteId}.agent.{agentId}.command   → Servidor → Agent (enviar comando)
///   tenant.{clientId}.site.{siteId}.agents.command            → Servidor → Agents do site (fan-out)
///   tenant.{clientId}.agents.command                          → Servidor → Agents do cliente (fan-out)
///   tenant.global.agents.command                              → Servidor → Agents globais (fan-out)
///   tenant.{clientId}.site.{siteId}.agent.{agentId}.heartbeat → Agent → Servidor (heartbeat)
///   tenant.{clientId}.site.{siteId}.agent.{agentId}.result    → Agent → Servidor (resultado de comando)
///   tenant.{clientId}.site.{siteId}.agent.{agentId}.hardware  → Agent → Servidor (hw report)
///   tenant.{clientId}.dashboard.events e tenant.{clientId}.site.{siteId}.dashboard.events → Servidor → Dashboard
///   tenant.{clientId}.site.{siteId}.p2p.discovery → Servidor → Agents (snapshot de descoberta P2P)
/// </summary>
public class NatsAgentMessaging : IAgentMessaging, IAsyncDisposable
{
    private readonly NatsConnection? _connection;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DashboardEventContractNormalizer _contractNormalizer;
    private readonly ILogger<NatsAgentMessaging> _logger;
    private readonly IOptionsMonitor<NatsGlobalPongOptions> _globalPongOptions;
    private readonly INatsTenantStreamProvisioner? _streamProvisioner;
    private readonly Func<string, string, NatsHeaders?, CancellationToken, ValueTask>? _publishOverride;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // LenientGuidJsonConverter: aceita "" / "   " onde o contrato espera
        // Guid/Guid? — o agent antigo publica "ticketId":"" e "agentId":"" nas
        // conversas avulsas (sem chamado) e o envelope inteiro era descartado com
        // JsonException ("Path: $.ticketId"). Ver o conversor para o detalhe.
        Converters = { new JsonStringEnumConverter(), new LenientGuidJsonConverter() }
    };
    // Cache local de autorizacao de agent (TTL 30s) para reduzir DB/Redis hit por heartbeat.
    private readonly ConcurrentDictionary<Guid, (bool Authorized, DateTime ExpiresAt)> _authCache = new();
    private static readonly TimeSpan AuthCacheTtl = TimeSpan.FromSeconds(30);

    public NatsAgentMessaging(
        NatsConnection connection,
        IServiceScopeFactory scopeFactory,
        DashboardEventContractNormalizer contractNormalizer,
        IOptionsMonitor<NatsGlobalPongOptions> globalPongOptions,
        ILogger<NatsAgentMessaging> logger,
        INatsTenantStreamProvisioner? streamProvisioner = null)
        : this(connection, scopeFactory, contractNormalizer, globalPongOptions, logger, streamProvisioner, publishOverride: null)
    {
    }

    internal NatsAgentMessaging(
        NatsConnection? connection,
        IServiceScopeFactory scopeFactory,
        DashboardEventContractNormalizer contractNormalizer,
        IOptionsMonitor<NatsGlobalPongOptions> globalPongOptions,
        ILogger<NatsAgentMessaging> logger,
        INatsTenantStreamProvisioner? streamProvisioner,
        Func<string, string, NatsHeaders?, CancellationToken, ValueTask>? publishOverride)
    {
        _connection = connection;
        _scopeFactory = scopeFactory;
        _contractNormalizer = contractNormalizer;
        _globalPongOptions = globalPongOptions;
        _logger = logger;
        _streamProvisioner = streamProvisioner;
        _publishOverride = publishOverride;
    }

    private ValueTask PublishRawAsync(
        string subject,
        string payload,
        NatsHeaders? headers = null,
        CancellationToken cancellationToken = default)
    {
        if (_publishOverride is not null)
            return _publishOverride(subject, payload, headers, cancellationToken);

        if (_connection is null)
            throw new InvalidOperationException("NatsConnection is not initialized.");

        return _connection.PublishAsync(subject, payload, headers: headers, cancellationToken: cancellationToken);
    }

    public async Task PublishBrandingUpdatedAsync(string brandingJson, CancellationToken cancellationToken = default)
    {
        if (_connection is null && _publishOverride is null)
            return;

        await PublishRawAsync(
            NatsSubjectBuilder.BrandingUpdatedSubject(),
            brandingJson,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Atualiza o report de execução (update/uninstall de software e automação)
    /// com o resultado do agent dentro de um escopo curto já aberto.
    /// </summary>
    private async Task UpdateAutomationAuditAsync(IServiceProvider scopedServices, CommandResultMessage result)
    {
        try
        {
            var reportRepo = scopedServices.GetService<IAutomationExecutionReportRepository>();
            if (reportRepo is not null)
            {
                await reportRepo.UpdateResultFromCommandAsync(
                    result.CommandId,
                    result.NormalizedExitCode == 0,
                    result.NormalizedExitCode,
                    result.ErrorMessage,
                    result.Output,
                    DateTime.UtcNow);

                var report = await reportRepo.GetByCommandIdAsync(result.CommandId);
                if (report?.ScriptId is not null)
                {
                    await Discovery.Infrastructure.Services.ScriptExecutionLogHelper.TryLogAgentExecutionAsync(
                        report.AgentId,
                        report.ScriptId,
                        result.CommandId,
                        report.Id,
                        result.NormalizedExitCode == 0,
                        result.NormalizedExitCode,
                        result.Output,
                        result.ErrorMessage,
                        scopedServices.GetService<IAutomationScriptService>(),
                        scopedServices.GetService<ILoggingService>(),
                        scopedServices.GetService<IAgentRepository>(),
                        scopedServices.GetService<ISiteRepository>());
                }
            }

            // Gerenciador de patches: fecha o inventário (Installed/Failed) e o
            // snapshot do agente com base no resultado JSON do comando. Opcional
            // para não derrubar o processamento de resultados se não registrado.
            var patchResultService = scopedServices.GetService<IPatchExecutionResultService>();
            if (patchResultService is not null)
            {
                await patchResultService.HandleCommandResultAsync(
                    result.CommandId,
                    result.NormalizedExitCode,
                    result.Output,
                    result.ErrorMessage,
                    DateTime.UtcNow);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao atualizar auditoria do comando {CommandId}", result.CommandId);
        }
    }

    /// <summary>
    /// Decide se o agente deve ser anunciado como peer P2P do tenant.
    ///
    /// Só na transição Offline→Online e com PeerId conhecido. Agente na LIXEIRA é
    /// excluído: está sendo desinstalado e anunciá-lo como peer só gera ruído e
    /// entradas de P2P para uma máquina que vai desaparecer. O heartbeat continua
    /// aceito — é ele que mantém o agente alcançável para o DecommissionAgent.
    /// </summary>
    internal static bool ShouldPublishPeerOnline(bool wasTransition, string? peerId, bool isTrashed)
        => wasTransition && !string.IsNullOrWhiteSpace(peerId) && !isTrashed;

    /// <summary>
    /// O agente está na lixeira? Consulta tolerante: em falha devolve false (não
    /// suprime o anúncio P2P) — um agente ATIVO deixar de anunciar-se por
    /// indisponibilidade do banco seria pior que um agente em desinstalação
    /// anunciar-se por alguns instantes.
    /// </summary>
    private async Task<bool> IsTrashedAgentAsync(Guid agentId)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var agentRepo = scope.ServiceProvider.GetRequiredService<IAgentRepository>();
            var agent = await agentRepo.GetByIdForDecommissionAsync(agentId);
            return agent?.DeletedAt is not null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Falha ao verificar lixeira do agente {AgentId} ao anunciar P2P.", agentId);
            return false;
        }
    }

    private async Task<bool> IsAgentAuthorizedAsync(Guid agentId)
    {
        // Cache local (TTL 30s) para evitar DB/Redis hit por heartbeat em alta carga.
        var now = DateTime.UtcNow;
        if (_authCache.TryGetValue(agentId, out var cached) && now < cached.ExpiresAt)
            return cached.Authorized;

        var authorized = await ComputeAgentAuthorizedAsync(agentId);

        _authCache[agentId] = (authorized, now.Add(AuthCacheTtl));

        // Limpeza periodica do cache (remove entradas expiradas a cada ~100 acessos).
        if (_authCache.Count > 10_000)
        {
            foreach (var kv in _authCache.Where(kv => now >= kv.Value.ExpiresAt).ToList())
                _authCache.TryRemove(kv.Key, out _);
        }

        return authorized;
    }

    /// <summary>
    /// Decide se mensagens NATS de um agente são aceitas.
    ///
    /// Regra: existe ao menos um token ativo. Um token só é revogado no PURGE
    /// (exclusão definitiva), não na lixeira — ver DeleteAgentCommandHandler.
    ///
    /// Exceção deliberada: um agente na LIXEIRA que ainda tem token válido é
    /// aceito, porque ele continua instalado e precisa concluir o
    /// descomissionamento. Sem isto, o agente excluído cai para Offline no
    /// painel (heartbeat rejeitado) e a reentrega do DecommissionAgent não o
    /// encontra mais — o PC permanecia instalado para sempre.
    /// </summary>
    private async Task<bool> ComputeAgentAuthorizedAsync(Guid agentId)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var agentAuthService = scope.ServiceProvider.GetRequiredService<IAgentAuthService>();
        var tokens = await agentAuthService.GetTokensByAgentIdAsync(agentId);
        if (tokens.Any(t => t.IsValid))
            return true;

        // Token inválido/ausente: aceita apenas se o agente está na lixeira e
        // ainda pode estar na máquina (aguardando o uninstall). Qualquer outro
        // caso continua sendo rejeitado como possível spoofing.
        try
        {
            var agentRepo = scope.ServiceProvider.GetRequiredService<IAgentRepository>();
            var agent = await agentRepo.GetByIdForDecommissionAsync(agentId);
            if (agent is not null && agent.DeletedAt is not null)
            {
                _logger.LogDebug(
                    "NATS: mensagem aceita de agente na lixeira aguardando descomissionamento — AgentId={AgentId}",
                    agentId);
                return true;
            }
        }
        catch (Exception ex)
        {
            // Fail-closed: em dúvida sobre a identidade, não aceita a mensagem.
            _logger.LogDebug(ex, "Falha ao consultar agente {AgentId} para autorização de NATS", agentId);
        }

        return false;
    }

    public bool IsConnected => _connection?.ConnectionState == NatsConnectionState.Open;

    public async Task SendCommandAsync(Guid agentId, Guid commandId, string commandType, string payload)
    {
        var subject = await BuildAgentSubjectAsync(agentId, "command");
        var message = JsonSerializer.Serialize(new
        {
            CommandId = commandId,
            CommandType = commandType,
            Payload = payload
        }, JsonOptions);

        await PublishRawAsync(subject, message);
        _logger.LogDebug("Command {CommandId} sent to agent {AgentId} via NATS", commandId, agentId);
    }

    public async Task PublishSiteFanoutCommandAsync(Guid clientId, Guid siteId, CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (_streamProvisioner is not null)
            await _streamProvisioner.EnsureTenantFanoutStreamAsync(clientId, cancellationToken);

        var subject = NatsSubjectBuilder.SiteAgentsCommandSubject(clientId, siteId);
        var normalized = envelope with
        {
            TargetScope = "site",
            TargetClientId = clientId,
            TargetSiteId = siteId
        };

        await PublishFanoutCommandAsync(subject, normalized, cancellationToken);
    }

    public async Task PublishClientFanoutCommandAsync(Guid clientId, CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (_streamProvisioner is not null)
            await _streamProvisioner.EnsureTenantFanoutStreamAsync(clientId, cancellationToken);

        var subject = NatsSubjectBuilder.ClientAgentsCommandSubject(clientId);
        var normalized = envelope with
        {
            TargetScope = "client",
            TargetClientId = clientId,
            TargetSiteId = null
        };

        await PublishFanoutCommandAsync(subject, normalized, cancellationToken);
    }

    public async Task PublishGlobalFanoutCommandAsync(CommandDispatchEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (_streamProvisioner is not null)
            await _streamProvisioner.EnsureGlobalFanoutStreamAsync(cancellationToken);

        var subject = NatsSubjectBuilder.GlobalAgentsCommandSubject();
        var normalized = envelope with
        {
            TargetScope = "global",
            TargetClientId = null,
            TargetSiteId = null
        };

        await PublishFanoutCommandAsync(subject, normalized, cancellationToken);
    }

    public async Task PublishDashboardEventAsync(DashboardEventMessage message, CancellationToken cancellationToken = default)
    {
        // Cancelamento é respeitado antes da operação; após início do publish, ignora para
        // evitar estado inconsistente (mensagem pode já ter sido parcialmente enviada).
        if (cancellationToken.IsCancellationRequested)
            return;

        var payload = JsonSerializer.Serialize(message, JsonOptions);

        // Aplica validacao/normalizacao de contrato antes de cada publish.
        var source = $"nats:{NatsSubjectBuilder.DashboardSubject(message.ClientId, message.SiteId)}";
        if (_contractNormalizer.TryNormalize(payload, source, out var normalized))
        {
            // Se a normalizacao foi bem-sucedida, usa o payload normalizado.
            var normalizedPayload = JsonSerializer.Serialize(new
            {
                eventType = normalized!.EventType,
                data = normalized.Data,
                timestampUtc = normalized.TimestampUtc.ToString("O"),
                clientId = normalized.ClientId,
                siteId = normalized.SiteId,
            }, JsonOptions);
            var subject = NatsSubjectBuilder.DashboardSubject(normalized.ClientId, normalized.SiteId);
            await PublishRawAsync(subject, normalizedPayload);
        }
        else
        {
            // Normalizacao falhou — publica o payload original (comportamento degracioso).
            // Violacoes ja foram logadas pelo normalizador.
            var subject = NatsSubjectBuilder.DashboardSubject(message.ClientId, message.SiteId);
            await PublishRawAsync(subject, payload);
        }
    }

    public async Task PublishPortalUserEventAsync(
        Guid clientId,
        Guid clientUserId,
        string channel,
        string eventType,
        object data,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || clientId == Guid.Empty || clientUserId == Guid.Empty)
            return;

        var subject = string.Equals(channel, "supportchat", StringComparison.OrdinalIgnoreCase)
            ? NatsSubjectBuilder.PortalUserChatEventSubject(clientId, clientUserId)
            : NatsSubjectBuilder.PortalUserTicketEventSubject(clientId, clientUserId);

        var payload = JsonSerializer.Serialize(new
        {
            eventType,
            data,
            timestampUtc = DateTime.UtcNow.ToString("O"),
            clientId,
            clientUserId
        }, JsonOptions);

        await PublishRawAsync(subject, payload);
    }

    public async Task PublishSyncPingAsync(Guid agentId, SyncInvalidationPingMessage ping, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        var subject = await BuildAgentSubjectAsync(agentId, "sync.ping");
        await PublishSyncPingToSubjectAsync(subject, agentId, ping, cancellationToken);
    }

    public async Task PublishSyncPingAsync(Guid agentId, SyncInvalidationPingMessage ping, Guid overrideClientId, Guid overrideSiteId, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        var subject = NatsSubjectBuilder.AgentSubject(overrideClientId, overrideSiteId, agentId, "sync.ping");
        await PublishSyncPingToSubjectAsync(subject, agentId, ping, cancellationToken);
    }

    private async Task PublishSyncPingToSubjectAsync(string subject, Guid agentId, SyncInvalidationPingMessage ping, CancellationToken cancellationToken)
    {
        var message = JsonSerializer.Serialize(ping, JsonOptions);
        await PublishRawAsync(subject, message, cancellationToken: cancellationToken);
        _logger.LogDebug("Sync ping published to agent {AgentId} for resource {Resource} (revision {Revision}) on subject {Subject}",
            agentId,
            ping.Resource,
            ping.Revision,
            subject);
    }

    /// <inheritdoc />
    public async Task PublishRemoteDebugControlAsync(Guid clientId, Guid siteId, Guid agentId, string payload, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        var subject = NatsSubjectBuilder.RemoteDebugControlSubject(clientId, siteId, agentId);
        await PublishRawAsync(subject, payload, cancellationToken: cancellationToken);
        _logger.LogInformation(
            "Remote debug control published to agent {AgentId} on subject {Subject}",
            agentId, subject);
    }

    /// <inheritdoc />
    public async Task PublishSupportChatServerAsync(
        Guid clientId,
        Guid siteId,
        Guid agentId,
        Discovery.Core.DTOs.TicketChatEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        if (_streamProvisioner is not null)
            await _streamProvisioner.EnsureTenantSupportChatStreamAsync(clientId, cancellationToken);

        var subject = NatsSubjectBuilder.SupportChatServerSubject(clientId, siteId, agentId);
        var payload = JsonSerializer.Serialize(envelope, JsonOptions);

        // Nats-Msg-Id alimenta o DuplicateWindow do JetStream: uma reentrega do
        // mesmo envelope (retry do chamador, reconexão do publish) não duplica
        // a mensagem no stream nem no consumer durável do agent.
        var messageId = envelope.ClientMessageId != Guid.Empty
            ? $"{envelope.SessionId:N}:{envelope.ClientMessageId:N}"
            : $"{envelope.SessionId:N}:{envelope.EventType}:{envelope.TimestampUtc:O}";

        var headers = new NatsHeaders
        {
            ["Nats-Msg-Id"] = messageId,
        };

        await PublishRawAsync(subject, payload, headers: headers, cancellationToken: cancellationToken);
        _logger.LogDebug(
            "Support chat envelope {EventType} published to agent {AgentId} on {Subject} (session={SessionId})",
            envelope.EventType, agentId, subject, envelope.SessionId);
    }

    /// <inheritdoc />
    public async Task SendCommandToSubjectAsync(Guid clientId, Guid siteId, Guid agentId, Guid commandId, string commandType, string payload)
    {
        var subject = NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, "command");
        var message = JsonSerializer.Serialize(new
        {
            CommandId = commandId,
            CommandType = commandType,
            Payload = payload
        }, JsonOptions);

        await PublishRawAsync(subject, message);
        _logger.LogInformation(
            "Command {CommandId} ({CommandType}) sent to agent {AgentId} on explicit subject {Subject}",
            commandId, commandType, agentId, subject);
    }

    public async Task SubscribeToAgentMessagesAsync(CancellationToken cancellationToken)
    {
        if (_connection is null)
            throw new InvalidOperationException("NatsConnection is not initialized.");

        _logger.LogInformation("NATS subscription tasks starting...");

        // Subscrever heartbeats: tenant.*.site.*.agent.*.heartbeat
        var heartbeatTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in _connection.SubscribeAsync<string>("tenant.*.site.*.agent.*.heartbeat", cancellationToken: cancellationToken))
                {
                    try
                    {
                        await HandleHeartbeatMessageAsync(msg.Subject, msg.Data, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error processing heartbeat from {Subject}", msg.Subject);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Heartbeat subscription cancelled.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fatal error in heartbeat subscription");
            }
        }, cancellationToken);

        // Subscrever resultados: tenant.*.site.*.agent.*.result
        var resultTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in _connection.SubscribeAsync<string>("tenant.*.site.*.agent.*.result", cancellationToken: cancellationToken))
                {
                    try
                    {
                        await HandleResultMessageAsync(msg.Subject, msg.Data, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error processing command result from {Subject}", msg.Subject);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Command result subscription cancelled.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fatal error in result subscription");
            }
        }, cancellationToken);

        // Subscrever reports de hardware: tenant.*.site.*.agent.*.hardware
        var hardwareTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in _connection.SubscribeAsync<string>("tenant.*.site.*.agent.*.hardware", cancellationToken: cancellationToken))
                {
                    try
                    {
                        await HandleHardwareMessageAsync(msg.Subject, msg.Data, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error processing hardware report from {Subject}", msg.Subject);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Hardware subscription cancelled.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fatal error in hardware subscription");
            }
        }, cancellationToken);

        // Publicador periodico de pong global (independente do fluxo de heartbeat de agents).
        var globalPongTask = Task.Run(async () =>
        {
            try
            {
                _logger.LogInformation("Global pong periodic publisher started.");

                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await PublishServerPongAsync(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Global pong periodic publish failed; retrying on next interval.");
                    }

                    var interval = ResolveGlobalPongInterval();
                    await Task.Delay(interval, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Global pong periodic publisher cancelled.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fatal error in global pong periodic publisher");
            }
        }, cancellationToken);

        // Envelopes do chat de suporte: tenant.*.site.*.agent.*.supportchat.agent
        var supportChatTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in _connection.SubscribeAsync<string>(
                    NatsSubjectBuilder.SupportChatStreamAgentSubject,
                    cancellationToken: cancellationToken))
                {
                    try
                    {
                        await HandleSupportChatMessageAsync(msg.Subject, msg.Data, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error processing support chat envelope from {Subject}", msg.Subject);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Support chat subscription cancelled.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fatal error in support chat subscription");
            }
        }, cancellationToken);

        _logger.LogInformation("NATS agent message subscriptions started successfully");

        // Mantém o método ativo enquanto as subscriptions estiverem vivas.
        await Task.WhenAll(heartbeatTask, resultTask, hardwareTask, globalPongTask, supportChatTask);
    }

    /// <summary>
    /// Payload do evento de dashboard "AgentHeartbeat" — o caminho de TEMPO REAL
    /// do painel (a lista e o detalhe assinam esse evento).
    ///
    /// ATENÇÃO: esta projeção é uma WHITELIST de campos. Campo novo no
    /// <see cref="AgentHeartbeat"/> que não seja adicionado aqui continua indo
    /// para o Redis/HTTP (polling), mas NÃO chega ao tempo real — e como o
    /// refetch das queries de agente é de 5 minutos, a UI fica presa no valor
    /// antigo até o próximo poll. Foi exatamente o que aconteceu com a bateria:
    /// o notebook era desplugado e o painel seguia mostrando "Na tomada".
    ///
    /// O teste AgentHeartbeatEventPayloadTests percorre por REFLEXÃO as
    /// propriedades de AgentHeartbeat e falha se alguma ficar de fora — exceto
    /// as listadas como responsabilidade de outro evento (PeerId/Addrs/Port, que
    /// viajam no peer.online).
    /// </summary>
    internal static object BuildHeartbeatEventPayload(
        AgentHeartbeat heartbeat,
        Guid agentId,
        Guid clientId,
        Guid siteId) => new
    {
        AgentId = agentId,
        Status = "Online",
        ClientId = clientId,
        SiteId = siteId,
        heartbeat.IpAddress,
        heartbeat.Hostname,
        heartbeat.AgentVersion,
        heartbeat.TimestampUtc,
        heartbeat.CpuPercent,
        heartbeat.CpuTemperatureCelsius,
        heartbeat.MemoryPercent,
        heartbeat.MemoryTotalGb,
        heartbeat.MemoryUsedGb,
        heartbeat.DiskPercent,
        heartbeat.DiskTotalGb,
        heartbeat.DiskUsedGb,
        heartbeat.DiskReadPercent,
        heartbeat.DiskWritePercent,
        heartbeat.DiskResponseMs,
        heartbeat.P2pPeers,
        heartbeat.UptimeSeconds,
        heartbeat.ProcessCount,
        heartbeat.UiOnline,
        heartbeat.LoggedUser,
        heartbeat.LoggedUserSince,
        heartbeat.UiOnlineCount,
        // Energia (bateria × tomada): alimenta o chip da listagem e o painel do
        // detalhe em tempo real (Na tomada / Na bateria).
        heartbeat.HasBattery,
        heartbeat.BatteryPercent,
        heartbeat.BatteryOnAc,
        heartbeat.BatteryCharging,
        // Linux / POSIX load average & swap
        heartbeat.Load1m,
        heartbeat.Load5m,
        heartbeat.Load15m,
        heartbeat.SwapUsedPercent,
        // Sessão gráfica (Linux Desktop: X11 / Wayland)
        heartbeat.HasGraphicalSession,
        heartbeat.DisplayServer
    };

    internal async Task HandleHeartbeatMessageAsync(string subject, string? data, CancellationToken cancellationToken)
    {
        if (!NatsSubjectBuilder.TryParseAgentSubject(subject, out var subjectClientId, out var subjectSiteId, out var subjectAgentId))
        {
            _logger.LogWarning("[CONTRACT_VIOLATION] component=Server field=subject reason=InvalidAgentSubject subject={Subject}", subject);
            return;
        }

        if (!await IsAgentAuthorizedAsync(subjectAgentId))
        {
            _logger.LogWarning("NATS: heartbeat rejeitado de agent sem token válido (possível spoofing) — AgentId={AgentId}, Subject={Subject}", subjectAgentId, subject);
            return;
        }

        var heartbeat = JsonSerializer.Deserialize<AgentHeartbeat>(data ?? "", JsonOptions);
        if (heartbeat is null)
        {
            _logger.LogWarning("NATS: heartbeat inválido (deserialização falhou) de {Subject}", subject);
            return;
        }

        if ((heartbeat.AgentId != Guid.Empty && heartbeat.AgentId != subjectAgentId)
            || (heartbeat.ClientId.HasValue && heartbeat.ClientId.Value != Guid.Empty && heartbeat.ClientId.Value != subjectClientId)
            || (heartbeat.SiteId.HasValue && heartbeat.SiteId.Value != Guid.Empty && heartbeat.SiteId.Value != subjectSiteId))
        {
            _logger.LogWarning(
                "[CONTRACT_VIOLATION] component=Server field=AgentHeartbeat reason=SubjectPayloadIdentityMismatch " +
                "subjectClientId={SubjectClientId} payloadClientId={PayloadClientId} " +
                "subjectSiteId={SubjectSiteId} payloadSiteId={PayloadSiteId} " +
                "subjectAgentId={SubjectAgentId} payloadAgentId={PayloadAgentId} subject={Subject}",
                subjectClientId, heartbeat.ClientId,
                subjectSiteId, heartbeat.SiteId,
                subjectAgentId, heartbeat.AgentId,
                subject);
        }

        // Identidade autoritativa vem sempre do msg.Subject (nunca do payload JSON).
        var normalizedDisplayServer = heartbeat.HasGraphicalSession == true
            ? HeartbeatCacheService.NormalizeDisplayServer(heartbeat.DisplayServer)
            : null;
        heartbeat = heartbeat with
        {
            AgentId = subjectAgentId,
            ClientId = subjectClientId,
            SiteId = subjectSiteId,
            DisplayServer = normalizedDisplayServer,
        };

        // Cache no Redis com métricas (write-behind evita escrita direta no PostgreSQL)
        bool wasTransition;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var heartbeatCache = scope.ServiceProvider.GetRequiredService<IHeartbeatCacheService>();
            wasTransition = await heartbeatCache.SetHeartbeatAsync(heartbeat, AgentStatus.Online, cancellationToken);
        }

        _logger.LogDebug("Heartbeat processed from agent {AgentId} (IP: {IpAddress}, CPU:{Cpu}%, Mem:{Mem}%, Disk:{Disk}%, P2P:{P2p})",
            subjectAgentId, heartbeat.IpAddress,
            heartbeat.CpuPercent, heartbeat.MemoryPercent,
            heartbeat.DiskPercent, heartbeat.P2pPeers);

        // Curto-circuita ANTES de chamar IsTrashedAgentAsync: só consulta o banco quando há
        // transição Offline→Online e PeerId preenchido.
        if (wasTransition && !string.IsNullOrWhiteSpace(heartbeat.PeerId))
        {
            var isTrashed = await IsTrashedAgentAsync(subjectAgentId);
            if (ShouldPublishPeerOnline(wasTransition, heartbeat.PeerId, isTrashed))
            {
                try
                {
                    var sequence = (int)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % int.MaxValue);

                    var onlineEvent = new P2pPeerOnlineEvent
                    {
                        EventType = "peer.online",
                        ClientId = subjectClientId,
                        SiteId = subjectSiteId,
                        AgentId = subjectAgentId,
                        PeerId = heartbeat.PeerId!,
                        Addrs = heartbeat.Addrs ?? Array.Empty<string>(),
                        Port = heartbeat.Port ?? 0,
                        GeneratedAtUtc = DateTime.UtcNow,
                        Sequence = sequence,
                    };

                    var eventJson = JsonSerializer.Serialize(onlineEvent, JsonOptions);
                    var p2pSubject = NatsSubjectBuilder.P2pClientEventsSubject(subjectClientId);
                    await PublishRawAsync(p2pSubject, eventJson, cancellationToken: cancellationToken);
                    _logger.LogInformation("Published peer.online for agent {AgentId} (PeerId: {PeerId}, Sequence: {Sequence})", subjectAgentId, heartbeat.PeerId, sequence);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to publish peer.online for agent {AgentId}", subjectAgentId);
                }
            }
        }

        var eventPayload = BuildHeartbeatEventPayload(
            heartbeat, subjectAgentId, subjectClientId, subjectSiteId);

        var dashboardMessage = DashboardEventMessage.Create(
            "AgentHeartbeat", eventPayload,
            subjectClientId, subjectSiteId);

        if (!IsValidHeartbeatPayload(heartbeat))
            _logger.LogWarning("[CONTRACT_VIOLATION] component=Server field=AgentHeartbeat reason=InvalidPayload agentId={AgentId} subject={Subject}", subjectAgentId, subject);

        await PublishDashboardEventAsync(dashboardMessage, CancellationToken.None);
    }

    internal async Task HandleResultMessageAsync(string subject, string? data, CancellationToken cancellationToken)
    {
        if (!NatsSubjectBuilder.TryParseAgentSubject(subject, out var subjectClientId, out var subjectSiteId, out var subjectAgentId))
        {
            _logger.LogWarning("[CONTRACT_VIOLATION] component=Server field=subject reason=InvalidAgentSubject subject={Subject}", subject);
            return;
        }

        if (!await IsAgentAuthorizedAsync(subjectAgentId))
        {
            _logger.LogWarning("NATS: command result rejeitado de agent sem token válido (possível spoofing) — AgentId={AgentId}, Subject={Subject}", subjectAgentId, subject);
            return;
        }

        var rawJson = data ?? "";
        var rawResult = JsonSerializer.Deserialize<CommandResultMessage>(rawJson, JsonOptions);
        if (rawResult is null)
        {
            _logger.LogWarning("[CONTRACT_VIOLATION] component=Server field=CommandResult reason=DeserializationFailed agentId={AgentId} subject={Subject}", subjectAgentId, subject);
            return;
        }

        // Windows GetExitCodeProcess retorna uint32 (ex.: 0xC0000005 = 3221225477),
        // que ultrapassa Int32.MaxValue em JSON. Normaliza para int32 com sinal
        // (padrão HRESULT/NTSTATUS) para compatibilidade com a coluna integer.
        var normalizedExitCode = rawResult.ExitCode switch
        {
            > int.MaxValue and <= uint.MaxValue => unchecked((int)(uint)rawResult.ExitCode),
            > uint.MaxValue => unchecked((int)uint.MaxValue),
            < int.MinValue => int.MinValue,
            _ => (int)rawResult.ExitCode
        };
        var result = rawResult with { NormalizedExitCode = normalizedExitCode };

        WarnOnOptionalJsonIdentityMismatch(rawJson, "CommandResult", subject, subjectClientId, subjectSiteId, subjectAgentId);

        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var commandRepo = scope.ServiceProvider.GetRequiredService<ICommandRepository>();

            CommandType? commandType = null;
            try
            {
                var command = await commandRepo.GetByIdAsync(result.CommandId);
                commandType = command?.CommandType;
            }
            catch (Exception lookupEx)
            {
                _logger.LogDebug(
                    lookupEx,
                    "Nao foi possivel resolver o CommandType do comando {CommandId}; classificando sem o tipo.",
                    result.CommandId);
            }

            var classification = PowerCommandResultClassifier.Classify(result.NormalizedExitCode, result.Output, commandType);
            var status = classification.Status;

            if (classification.StatusCode is not null && PowerCommandResultClassifier.IsNonExecution(status))
            {
                _logger.LogWarning(
                    "Comando {CommandId} não executado no agente: status={StatusCode} nextRunAt={NextRunAt} exitCode={ExitCode} DispatchId={DispatchId}",
                    result.CommandId,
                    classification.StatusCode ?? "desconhecido",
                    classification.NextRunAt ?? "-",
                    result.NormalizedExitCode,
                    result.DispatchId);
            }

            await commandRepo.UpdateStatusAsync(result.CommandId, status, result.Output, result.NormalizedExitCode, result.ErrorMessage);
            await UpdateAutomationAuditAsync(scope.ServiceProvider, result);
        }

        var resultData = new
        {
            CommandId = result.CommandId,
            ExitCode = result.NormalizedExitCode,
            result.Output,
            result.ErrorMessage,
            DispatchId = result.DispatchId,
        };
        var dashboardMessage = DashboardEventMessage.Create(
            "CommandCompleted",
            resultData,
            subjectClientId,
            subjectSiteId);
        await PublishDashboardEventAsync(dashboardMessage, cancellationToken);
        _logger.LogDebug("Command result processed: {CommandId} - Exit Code: {ExitCode} (DispatchId: {DispatchId})", result.CommandId, result.NormalizedExitCode, result.DispatchId);
    }

    internal async Task HandleHardwareMessageAsync(string subject, string? data, CancellationToken cancellationToken)
    {
        if (!NatsSubjectBuilder.TryParseAgentSubject(subject, out var subjectClientId, out var subjectSiteId, out var subjectAgentId))
        {
            _logger.LogWarning("[CONTRACT_VIOLATION] component=Server field=subject reason=InvalidAgentSubject subject={Subject}", subject);
            return;
        }

        if (!await IsAgentAuthorizedAsync(subjectAgentId))
        {
            _logger.LogWarning("NATS: hardware report rejeitado de agent sem token válido (possível spoofing) — AgentId={AgentId}, Subject={Subject}", subjectAgentId, subject);
            return;
        }

        _logger.LogDebug("Hardware report received from agent {AgentId}", subjectAgentId);

        AgentHardwareInfo? hardwareInfo = null;
        try
        {
            var hwData = data ?? "";
            if (!string.IsNullOrWhiteSpace(hwData))
            {
                using var doc = JsonDocument.Parse(hwData);
                var root = doc.RootElement;

                WarnOnOptionalRootIdentityMismatch(root, "HardwareReport", subject, subjectClientId, subjectSiteId, subjectAgentId);

                hardwareInfo = new AgentHardwareInfo
                {
                    AgentId = subjectAgentId,
                    InventoryCollectedAt = DateTime.UtcNow,
                };

                if (root.TryGetProperty("osVersion", out var osv)) _ = osv.GetString();

                if (root.TryGetProperty("hardware", out var hw) && hw.ValueKind == JsonValueKind.Object)
                {
                    if (hw.TryGetProperty("manufacturer", out var mfr)) hardwareInfo.Manufacturer = mfr.GetString();
                    if (hw.TryGetProperty("model", out var mdl)) hardwareInfo.Model = mdl.GetString();
                    if (hw.TryGetProperty("serialNumber", out var sn)) hardwareInfo.SerialNumber = sn.GetString();
                    if (hw.TryGetProperty("motherboardManufacturer", out var mb)) hardwareInfo.MotherboardManufacturer = mb.GetString();
                    if (hw.TryGetProperty("motherboardModel", out var mbMdl)) hardwareInfo.MotherboardModel = mbMdl.GetString();
                    if (hw.TryGetProperty("motherboardSerialNumber", out var mbSn)) hardwareInfo.MotherboardSerialNumber = mbSn.GetString();
                    if (hw.TryGetProperty("processor", out var cpu)) hardwareInfo.Processor = cpu.GetString();
                    if (hw.TryGetProperty("processorCores", out var pc) && pc.TryGetInt32(out var pcVal)) hardwareInfo.ProcessorCores = pcVal;
                    if (hw.TryGetProperty("processorThreads", out var pt) && pt.TryGetInt32(out var ptVal)) hardwareInfo.ProcessorThreads = ptVal;
                    if (hw.TryGetProperty("processorArchitecture", out var arch)) hardwareInfo.ProcessorArchitecture = arch.GetString();
                    if (hw.TryGetProperty("processorTdpWatts", out var tdp) && tdp.TryGetInt32(out var tdpVal)) hardwareInfo.ProcessorTdpWatts = tdpVal;
                    if (hw.TryGetProperty("processorSocket", out var sock)) hardwareInfo.ProcessorSocket = sock.GetString();
                    if (hw.TryGetProperty("processorFrequencyGhz", out var freq) && freq.TryGetDecimal(out var freqVal)) hardwareInfo.ProcessorFrequencyGhz = freqVal;
                    if (hw.TryGetProperty("processorReleaseDate", out var prd)) hardwareInfo.ProcessorReleaseDate = prd.GetString();
                    if (hw.TryGetProperty("totalMemoryBytes", out var mem) && mem.TryGetInt64(out var memVal)) hardwareInfo.TotalMemoryBytes = memVal;
                    if (hw.TryGetProperty("gpuModel", out var gpu)) hardwareInfo.GpuModel = gpu.GetString();
                    if (hw.TryGetProperty("gpuMemoryBytes", out var gpuMem) && gpuMem.TryGetInt64(out var gpuMemVal)) hardwareInfo.GpuMemoryBytes = gpuMemVal;
                    if (hw.TryGetProperty("gpuDriverVersion", out var gpuDrv)) hardwareInfo.GpuDriverVersion = gpuDrv.GetString();
                    if (hw.TryGetProperty("totalDisksCount", out var dsk) && dsk.TryGetInt32(out var dskVal)) hardwareInfo.TotalDisksCount = dskVal;
                    if (hw.TryGetProperty("biosVersion", out var biosV)) hardwareInfo.BiosVersion = biosV.GetString();
                    if (hw.TryGetProperty("biosManufacturer", out var biosMfr)) hardwareInfo.BiosManufacturer = biosMfr.GetString();
                    if (hw.TryGetProperty("biosDate", out var biosDt)) hardwareInfo.BiosDate = biosDt.GetString();
                    if (hw.TryGetProperty("biosSerialNumber", out var biosSn)) hardwareInfo.BiosSerialNumber = biosSn.GetString();
                }

                if (root.TryGetProperty("machineScore", out var ms) && ms.TryGetInt32(out var msVal))
                    hardwareInfo.MachineScore = msVal;

                if (root.TryGetProperty("inventoryRaw", out var inv))
                    hardwareInfo.InventoryRaw = inv.GetString();

                await using (var scope = _scopeFactory.CreateAsyncScope())
                {
                    var hardwareRepo = scope.ServiceProvider.GetRequiredService<IAgentHardwareRepository>();
                    await hardwareRepo.UpsertAsync(hardwareInfo);
                }

                _logger.LogDebug("Hardware report persisted for agent {AgentId} (model={Model}, cpu={Cpu})",
                    subjectAgentId, hardwareInfo.Model, hardwareInfo.Processor);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist hardware report for agent {AgentId}", subjectAgentId);
        }

        var hwEventData = new
        {
            AgentId = subjectAgentId,
            Processor = hardwareInfo?.Processor,
            ProcessorCores = hardwareInfo?.ProcessorCores,
            ProcessorThreads = hardwareInfo?.ProcessorThreads,
            ProcessorArchitecture = hardwareInfo?.ProcessorArchitecture,
            TotalMemoryBytes = hardwareInfo?.TotalMemoryBytes,
            MachineScore = hardwareInfo?.MachineScore,
            Model = hardwareInfo?.Model,
            Manufacturer = hardwareInfo?.Manufacturer,
            GpuModel = hardwareInfo?.GpuModel,
            GpuMemoryBytes = hardwareInfo?.GpuMemoryBytes,
            BiosVersion = hardwareInfo?.BiosVersion,
            SerialNumber = hardwareInfo?.SerialNumber,
        };
        var dashboardMessage = DashboardEventMessage.Create(
            "AgentHardwareReported",
            hwEventData,
            subjectClientId,
            subjectSiteId);
        await PublishDashboardEventAsync(dashboardMessage, CancellationToken.None);
    }

    internal async Task HandleSupportChatMessageAsync(string subject, string? data, CancellationToken cancellationToken)
    {
        if (!NatsSubjectBuilder.TryParseAgentSubject(subject, out _, out _, out var subjectAgentId))
        {
            _logger.LogWarning("[CONTRACT_VIOLATION] component=Server field=subject reason=InvalidAgentSubject subject={Subject}", subject);
            return;
        }

        if (!await IsAgentAuthorizedAsync(subjectAgentId))
        {
            _logger.LogWarning("NATS: envelope de chat de suporte rejeitado de agent sem token válido (possível spoofing) — AgentId={AgentId}, Subject={Subject}", subjectAgentId, subject);
            return;
        }

        var envelope = JsonSerializer.Deserialize<TicketChatEnvelope>(data ?? "", JsonOptions);
        if (envelope is null || envelope.SessionId == Guid.Empty)
        {
            _logger.LogWarning("[CONTRACT_VIOLATION] component=Server field=SupportChatEnvelope reason=DeserializationFailed agentId={AgentId} subject={Subject}", subjectAgentId, subject);
            return;
        }

        if (envelope.AgentId != Guid.Empty && envelope.AgentId != subjectAgentId)
        {
            _logger.LogWarning(
                "[CONTRACT_VIOLATION] component=Server field=SupportChatEnvelope reason=SubjectPayloadIdentityMismatch " +
                "subjectAgentId={SubjectAgentId} payloadAgentId={PayloadAgentId} subject={Subject}",
                subjectAgentId, envelope.AgentId, subject);
        }

        // Normalização defensiva do contrato: campos de identidade vazios no
        // payload não podem seguir adiante. O AgentId é SEMPRE o do subject
        // (proteção contra spoofing) e o SessionId já foi validado acima.
        envelope.AgentId = subjectAgentId;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var ingest = scope.ServiceProvider.GetService<ITicketChatIngestService>();
        if (ingest is null)
        {
            // LogError (e não Warning): sem o serviço de ingestão o chat de
            // suporte perde TODAS as mensagens do usuário final em silêncio — o
            // operador não vê nada no console. Um descarte aqui é um incidente,
            // não um detalhe.
            _logger.LogError(
                "NATS: ITicketChatIngestService indisponível; envelope de chat DESCARTADO (session={SessionId}, eventType={EventType}, agent={AgentId}). " +
                "As mensagens do usuário final não serão persistidas até o serviço ser registrado no DI.",
                envelope.SessionId, envelope.EventType, subjectAgentId);
            return;
        }

        await ingest.HandleAgentEnvelopeAsync(envelope, subjectAgentId, cancellationToken);
    }

    private void WarnOnOptionalJsonIdentityMismatch(
        string rawJson,
        string componentField,
        string subject,
        Guid subjectClientId,
        Guid subjectSiteId,
        Guid subjectAgentId)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                WarnOnOptionalRootIdentityMismatch(doc.RootElement, componentField, subject, subjectClientId, subjectSiteId, subjectAgentId);
        }
        catch
        {
            // Ignore malformed JSON here — caller already deserialized or handles errors.
        }
    }

    private void WarnOnOptionalRootIdentityMismatch(
        JsonElement root,
        string componentField,
        string subject,
        Guid subjectClientId,
        Guid subjectSiteId,
        Guid subjectAgentId)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var payloadClientId = TryReadOptionalGuid(root, "clientId");
        var payloadSiteId = TryReadOptionalGuid(root, "siteId");
        var payloadAgentId = TryReadOptionalGuid(root, "agentId");

        if ((payloadAgentId.HasValue && payloadAgentId.Value != Guid.Empty && payloadAgentId.Value != subjectAgentId)
            || (payloadClientId.HasValue && payloadClientId.Value != Guid.Empty && payloadClientId.Value != subjectClientId)
            || (payloadSiteId.HasValue && payloadSiteId.Value != Guid.Empty && payloadSiteId.Value != subjectSiteId))
        {
            _logger.LogWarning(
                "[CONTRACT_VIOLATION] component=Server field={Field} reason=SubjectPayloadIdentityMismatch " +
                "subjectClientId={SubjectClientId} payloadClientId={PayloadClientId} " +
                "subjectSiteId={SubjectSiteId} payloadSiteId={PayloadSiteId} " +
                "subjectAgentId={SubjectAgentId} payloadAgentId={PayloadAgentId} subject={Subject}",
                componentField,
                subjectClientId, payloadClientId,
                subjectSiteId, payloadSiteId,
                subjectAgentId, payloadAgentId,
                subject);
        }
    }

    private static Guid? TryReadOptionalGuid(JsonElement root, string propertyName)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String
                && Guid.TryParse(prop.Value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    /// <summary>
    /// Monta o subject unicast do agente.
    ///
    /// Usa <see cref="IAgentRepository.GetByIdForDecommissionAsync"/> — o lookup
    /// que IGNORA o filtro global de soft delete (HasQueryFilter(DeletedAt ==
    /// null)). Sem isso, todo envio para um agente na LIXEIRA morria aqui com
    /// "Agent not found": o agente acabou de ser excluído no painel e é
    /// exatamente ele que precisa receber o DecommissionAgent para se
    /// desinstalar. O dispatch engolia a exceção (best-effort) e o comando
    /// ficava Pending para sempre; a reentrega também não salvava, porque ela
    /// usa este mesmo método para publicar.
    ///
    /// O Status/DeletedAt do agente é irrelevante para o subject: o endereço é
    /// derivado de clientId/siteId/agentId, que não mudam na lixeira.
    /// </summary>
    private async Task<string> BuildAgentSubjectAsync(Guid agentId, string messageType)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var agentRepo = scope.ServiceProvider.GetRequiredService<IAgentRepository>();
        var siteRepo = scope.ServiceProvider.GetRequiredService<ISiteRepository>();
        return await BuildAgentSubjectAsync(agentRepo, siteRepo, agentId, messageType);
    }

    /// <summary>
    /// Versão com repositórios explícitos: permite ao teste dirigir o caminho real
    /// de resolução do subject contra um repositório de verdade (com o filtro
    /// global de soft delete ativo), provando que o agente na lixeira continua
    /// alcançável. Sem esta costura o teste só exercitaria a função pura e
    /// passaria mesmo com o lookup errado — foi assim que o bug escapou.
    /// </summary>
    internal static async Task<string> BuildAgentSubjectAsync(
        IAgentRepository agentRepo,
        ISiteRepository siteRepo,
        Guid agentId,
        string messageType)
    {
        var agent = await agentRepo.GetByIdForDecommissionAsync(agentId);
        var site = agent is null ? null : await siteRepo.GetByIdAsync(agent.SiteId);

        return ResolveAgentSubject(agent, site, agentId, messageType);
    }

    /// <summary>
    /// Núcleo testável de <see cref="BuildAgentSubjectAsync"/>: recebe os lookups
    /// já resolvidos para que o teste possa provar que um agente na LIXEIRA
    /// (DeletedAt preenchido) produz um subject válido. O filtro global de soft
    /// delete esconderia o agente e o comando de desinstalação nunca sairia.
    /// </summary>
    internal static string ResolveAgentSubject(Agent? agent, Site? site, Guid agentId, string messageType)
    {
        if (agent is null)
            throw new InvalidOperationException($"Agent '{agentId}' not found.");
        if (site is null)
            throw new InvalidOperationException($"Site '{agent.SiteId}' not found for agent.");

        return NatsSubjectBuilder.AgentSubject(site.ClientId, site.Id, agentId, messageType);
    }

    public async ValueTask DisposeAsync()
    {
        // NatsConnection é singleton no DI e não deve ser descartada por este serviço.
        await ValueTask.CompletedTask;
    }

    private async Task PublishFanoutCommandAsync(string subject, CommandDispatchEnvelope envelope, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(envelope, JsonOptions);

        var headers = new NatsHeaders
        {
            ["Nats-Msg-Id"] = envelope.IdempotencyKey,
        };

        await PublishRawAsync(subject, payload, headers: headers, cancellationToken: cancellationToken);
        _logger.LogInformation(
            "Fan-out command dispatch {DispatchId} published to {Subject} (scope={TargetScope})",
            envelope.DispatchId,
            subject,
            envelope.TargetScope);
    }

    private async Task PublishServerPongAsync(CancellationToken cancellationToken)
    {
        var serverOverloaded = ResolveServerOverloadedFlag();

        var pong = new GlobalPongMessage
        {
            ServerTimeUtc = DateTime.UtcNow,
            ServerOverloaded = serverOverloaded,
        };

        var subject = NatsSubjectBuilder.ServerPongSubject();
        var payload = JsonSerializer.Serialize(pong, JsonOptions);
        await PublishRawAsync(subject, payload, cancellationToken: cancellationToken);

        _logger.LogDebug("Global pong published to {Subject} (serverOverloaded={ServerOverloaded})", subject, pong.ServerOverloaded);
    }

    private TimeSpan ResolveGlobalPongInterval()
    {
        var configuredSeconds = _globalPongOptions.CurrentValue.PublishIntervalSeconds;
        if (configuredSeconds <= 0)
        {
            _logger.LogWarning(
                "Invalid Nats:GlobalPong:PublishIntervalSeconds value '{Seconds}'. Falling back to 60 seconds.",
                configuredSeconds);
            configuredSeconds = 60;
        }

        return TimeSpan.FromSeconds(configuredSeconds);
    }

    private bool? ResolveServerOverloadedFlag()
    {
        var options = _globalPongOptions.CurrentValue;
        var mode = options.OverloadMode?.Trim().ToLowerInvariant();

        return mode switch
        {
            "" or "disabled" => null,
            "forced" => options.ForcedValue,
            "auto" => EvaluateAutoOverload(options),
            _ => HandleUnknownOverloadMode(mode),
        };
    }

    private bool EvaluateAutoOverload(NatsGlobalPongOptions options)
    {
        var workerThreshold = Math.Clamp(options.WorkerThreadUsageThresholdPercent, 0, 100);
        var memoryThreshold = Math.Clamp(options.ManagedMemoryUsageThresholdPercent, 0, 100);

        ThreadPool.GetAvailableThreads(out var availableWorkerThreads, out _);
        ThreadPool.GetMaxThreads(out var maxWorkerThreads, out _);

        var workerUsagePercent = maxWorkerThreads > 0
            ? (1d - ((double)availableWorkerThreads / maxWorkerThreads)) * 100d
            : 0d;
        var workerOverloaded = workerUsagePercent >= workerThreshold;

        var memoryUsagePercent = 0d;
        var memoryOverloaded = false;
        try
        {
            var gcInfo = GC.GetGCMemoryInfo();
            var totalAvailableMemoryBytes = gcInfo.TotalAvailableMemoryBytes;
            if (totalAvailableMemoryBytes > 0)
            {
                var managedUsedBytes = GC.GetTotalMemory(forceFullCollection: false);
                memoryUsagePercent = (double)managedUsedBytes / totalAvailableMemoryBytes * 100d;
                memoryOverloaded = memoryUsagePercent >= memoryThreshold;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to evaluate managed memory usage for global pong overload flag.");
        }

        var overloaded = workerOverloaded || memoryOverloaded;

        _logger.LogDebug(
            "Global pong overload auto-evaluation: overloaded={Overloaded}, workerUsage={WorkerUsage:F1}% (threshold={WorkerThreshold:F1}%), memoryUsage={MemoryUsage:F1}% (threshold={MemoryThreshold:F1}%)",
            overloaded,
            workerUsagePercent,
            workerThreshold,
            memoryUsagePercent,
            memoryThreshold);

        return overloaded;
    }

    private bool? HandleUnknownOverloadMode(string? mode)
    {
        _logger.LogWarning(
            "Unknown Nats:GlobalPong:OverloadMode value '{Mode}'. Falling back to disabled mode (serverOverloaded omitted).",
            mode);
        return null;
    }

    /// <summary>
    /// Valida que o payload de heartbeat contem os campos minimos esperados pelo contrato canonico.
    /// </summary>
    private static bool IsValidHeartbeatPayload(AgentHeartbeat heartbeat)
    {
        // Eventos com campos NaN ou negativos indicam bug no agent e sao reportados como violacao.
        if (heartbeat.CpuPercent.HasValue && (double.IsNaN(heartbeat.CpuPercent.Value) || heartbeat.CpuPercent.Value < 0))
            return false;
        if (heartbeat.MemoryPercent.HasValue && (double.IsNaN(heartbeat.MemoryPercent.Value) || heartbeat.MemoryPercent.Value < 0))
            return false;
        if (heartbeat.DiskPercent.HasValue && (double.IsNaN(heartbeat.DiskPercent.Value) || heartbeat.DiskPercent.Value < 0))
            return false;
        return true;
    }

    private record CommandResultMessage(Guid CommandId, long ExitCode, string? Output, string? ErrorMessage, Guid? DispatchId, int NormalizedExitCode = 0);
}
