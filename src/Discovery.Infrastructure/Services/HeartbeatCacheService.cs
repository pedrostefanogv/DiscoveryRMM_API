using System.Collections.Concurrent;
using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Cache de heartbeat em Redis — fonte de verdade para status Online.
///
/// Estratégia:
/// - Redis é a fonte de verdade: chave existe = Online, chave expirou = Offline
/// - DB só é escrito quando há transição de status (Online↔Offline)
/// - TTL da chave = heartbeat_interval + grace_period (padrão 180s)
/// - HeartbeatExpiryBackgroundService detecta expirações e escreve Offline no DB
///
/// Chave Redis: heartbeat:agent:{agentId:N} → JSON {agentId, ip, lastHeartbeatAt} (TTL 180s)
/// Conjunto Redis: heartbeat:online:agents → Set de agentIds online (para scan eficiente)
/// </summary>
public class HeartbeatCacheService : IHeartbeatCacheService
{
    private readonly IRedisService _redis;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HeartbeatCacheService> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string KeyPrefix = "heartbeat:agent:";
    private const string TransportPrefix = "transport:agent:";
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan SiteTtlCacheDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DbTouchInterval = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<Guid, (int TtlSeconds, DateTime CachedAtUtc)> _siteTtlCache = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _lastDbTouchUtc = new();
    private readonly ConcurrentDictionary<Guid, (bool HasGraphical, string? DisplayServer)> _lastGraphicalSession = new();

    public static string? NormalizeDisplayServer(string? displayServer)
    {
        if (string.IsNullOrWhiteSpace(displayServer))
            return null;

        return displayServer.Trim().ToLowerInvariant() switch
        {
            "x11" => "x11",
            "wayland" => "wayland",
            _ => null
        };
    }

    public HeartbeatCacheService(
        IRedisService redis,
        IServiceScopeFactory scopeFactory,
        ILogger<HeartbeatCacheService> logger)
    {
        _redis = redis;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    private async Task<int> ResolveTtlSecondsAsync(Guid? siteId)
    {
        var defaultTtl = (int)DefaultTtl.TotalSeconds;
        if (!siteId.HasValue || siteId.Value == Guid.Empty)
            return defaultTtl;

        var now = DateTime.UtcNow;
        if (_siteTtlCache.TryGetValue(siteId.Value, out var cached) && now - cached.CachedAtUtc < SiteTtlCacheDuration)
            return cached.TtlSeconds;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var resolver = scope.ServiceProvider.GetService<IConfigurationResolver>();
            if (resolver is null)
                return defaultTtl;

            var resolved = await resolver.ResolveForSiteAsync(siteId.Value);
            var ttl = Math.Max(defaultTtl, Math.Max(60, resolved.AgentOnlineGraceSeconds) + 60);
            _siteTtlCache[siteId.Value] = (ttl, now);
            return ttl;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Falha ao resolver TTL de heartbeat para site {SiteId} — usando padrão {DefaultTtl}s", siteId.Value, defaultTtl);
            return defaultTtl;
        }
    }

    /// <summary>
    /// Cria um scope com dispose correto para acessar serviços scoped.
    /// </summary>
    private async Task<T> UseScopedAsync<T>(Func<IAgentRepository, Task<T>> action)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IAgentRepository>();
        return await action(repo);
    }

    private async Task UseScopedAsync(Func<IAgentRepository, Task> action)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IAgentRepository>();
        await action(repo);
    }

    /// <summary>
    /// Registra o transporte ativo do agent (nats/nats_ws) para roteamento.
    /// </summary>
    public async Task SetTransportAsync(Guid agentId, string transport, CancellationToken ct = default)
    {
        if (!_redis.IsConnected) return;
        try
        {
            await _redis.SetAsync($"{TransportPrefix}{agentId:N}", transport, 300);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao registrar transporte {Transport} para agent {AgentId}", transport, agentId);
        }
    }

    /// <summary>
    /// Retorna o transporte ativo do agent (nats/nats_ws).
    /// </summary>
    public async Task<string?> GetTransportAsync(Guid agentId, CancellationToken ct = default)
    {
        if (!_redis.IsConnected) return null;
        try
        {
            return await _redis.GetAsync($"{TransportPrefix}{agentId:N}");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Registra heartbeat no Redis com métricas opcionais. Só escreve no DB se o agente passou de Offline → Online.
    /// Retorna true se houve transição Offline → Online.
    /// </summary>
    public async Task<bool> SetHeartbeatAsync(AgentHeartbeat heartbeat, AgentStatus status, CancellationToken ct = default)
    {
        var agentId = heartbeat.AgentId;
        var hasGraphical = heartbeat.HasGraphicalSession;
        var normalizedDisplayServer = hasGraphical.HasValue
            ? (hasGraphical.Value ? NormalizeDisplayServer(heartbeat.DisplayServer) : null)
            : null;

        if (!_redis.IsConnected)
        {
            // Fallback: escreve direto no DB quando Redis indisponível
            try
            {
                await UseScopedAsync(async repo =>
                {
                    await repo.UpdateStatusAsync(agentId, status, heartbeat.IpAddress);
                    if (hasGraphical.HasValue)
                    {
                        await repo.UpdateGraphicalSessionAsync(agentId, hasGraphical.Value, normalizedDisplayServer, ct);
                        _lastGraphicalSession[agentId] = (hasGraphical.Value, normalizedDisplayServer);
                    }
                });
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Heartbeat DB fallback failed for {AgentId}", agentId); }
            return false;
        }

        try
        {
            var entry = new HeartbeatCacheEntry
            {
                AgentId = agentId,
                Status = status,
                IpAddress = heartbeat.IpAddress,
                Hostname = heartbeat.Hostname,
                AgentVersion = heartbeat.AgentVersion,
                LastHeartbeatAt = DateTime.UtcNow,
                CpuPercent = heartbeat.CpuPercent,
                CpuTemperatureCelsius = heartbeat.CpuTemperatureCelsius,
                MemoryPercent = heartbeat.MemoryPercent,
                MemoryTotalGb = heartbeat.MemoryTotalGb,
                MemoryUsedGb = heartbeat.MemoryUsedGb,
                DiskPercent = heartbeat.DiskPercent,
                DiskTotalGb = heartbeat.DiskTotalGb,
                DiskUsedGb = heartbeat.DiskUsedGb,
                DiskReadPercent = heartbeat.DiskReadPercent,
                DiskWritePercent = heartbeat.DiskWritePercent,
                DiskResponseMs = heartbeat.DiskResponseMs,
                P2pPeers = heartbeat.P2pPeers,
                UptimeSeconds = heartbeat.UptimeSeconds,
                ProcessCount = heartbeat.ProcessCount,
                // ── Dados de descoberta P2P ──
                PeerId = heartbeat.PeerId,
                Addrs = heartbeat.Addrs,
                Port = heartbeat.Port,
                // ── Separção serviço × UI ──
                UiOnline = heartbeat.UiOnline,
                // ── Usuário logado (sessão interativa) ──
                LoggedUser = heartbeat.LoggedUser,
                LoggedUserSince = heartbeat.LoggedUserSince,
                UiOnlineCount = heartbeat.UiOnlineCount,
                // ── Energia (bateria × tomada) ──
                HasBattery = heartbeat.HasBattery,
                BatteryPercent = heartbeat.BatteryPercent,
                BatteryOnAc = heartbeat.BatteryOnAc,
                BatteryCharging = heartbeat.BatteryCharging,
                // ── Linux / POSIX load average & swap ──
                Load1m = heartbeat.Load1m,
                Load5m = heartbeat.Load5m,
                Load15m = heartbeat.Load15m,
                SwapUsedPercent = heartbeat.SwapUsedPercent,
                // ── Sessão gráfica (Linux Desktop: X11 / Wayland) ──
                HasGraphicalSession = hasGraphical,
                DisplayServer = normalizedDisplayServer
            };

            var json = JsonSerializer.Serialize(entry, JsonOptions);
            var key = $"{KeyPrefix}{agentId:N}";
            var ttlSeconds = await ResolveTtlSecondsAsync(heartbeat.SiteId);

            // Atomico: tenta SET NX primeiro. Se ja existir, apenas atualiza TTL.
            // Isso elimina a race condition TOCTOU do padrao GET→SET anterior.
            var acquired = await _redis.SetIfNotExistsAsync(key, json, ttlSeconds);
            var graphicalChanged = hasGraphical.HasValue && (
                !_lastGraphicalSession.TryGetValue(agentId, out var prevGraphical) ||
                prevGraphical.HasGraphical != hasGraphical.Value ||
                !string.Equals(prevGraphical.DisplayServer, normalizedDisplayServer, StringComparison.Ordinal));

            if (acquired)
            {
                // Chave NAO existia → transicao Offline→Online.
                _logger.LogDebug("Agent {AgentId} transitioned Offline → Online — persisting to DB", agentId);
                _lastDbTouchUtc[agentId] = DateTime.UtcNow;
                try
                {
                    await UseScopedAsync(async repo =>
                    {
                        await repo.UpdateStatusAsync(agentId, AgentStatus.Online, heartbeat.IpAddress);
                        if (hasGraphical.HasValue)
                        {
                            await repo.UpdateGraphicalSessionAsync(agentId, hasGraphical.Value, normalizedDisplayServer, ct);
                            _lastGraphicalSession[agentId] = (hasGraphical.Value, normalizedDisplayServer);
                        }
                    });
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to persist Online status for {AgentId}", agentId); }
                return true;
            }

            // Chave ja existe → agente ja estava online, apenas renova TTL e atualiza dados.
            await _redis.SetAsync(key, json, ttlSeconds);

            var nowUtc = DateTime.UtcNow;
            var shouldTouchDb = !_lastDbTouchUtc.TryGetValue(agentId, out var lastTouch) || nowUtc - lastTouch >= DbTouchInterval;
            if (shouldTouchDb || graphicalChanged)
            {
                if (shouldTouchDb)
                    _lastDbTouchUtc[agentId] = nowUtc;
                try
                {
                    await UseScopedAsync(async repo =>
                    {
                        if (shouldTouchDb)
                            await repo.UpdateStatusAsync(agentId, AgentStatus.Online, heartbeat.IpAddress);
                        if (hasGraphical.HasValue && graphicalChanged)
                        {
                            await repo.UpdateGraphicalSessionAsync(agentId, hasGraphical.Value, normalizedDisplayServer, ct);
                            _lastGraphicalSession[agentId] = (hasGraphical.Value, normalizedDisplayServer);
                        }
                    });
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed periodic DB LastSeenAt/graphical session refresh for {AgentId}", agentId); }
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao cachear heartbeat {AgentId} no Redis", agentId);
        }

        return false;
    }

    /// <summary>Verifica se o agente está online pelo Redis.</summary>
    public async Task<bool> IsOnlineAsync(Guid agentId, CancellationToken ct = default)
    {
        if (!_redis.IsConnected) return false;

        try
        {
            var json = await _redis.GetAsync($"{KeyPrefix}{agentId:N}");
            return !string.IsNullOrWhiteSpace(json);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Lê o estado atual do cache.</summary>
    public async Task<HeartbeatCacheEntry?> GetHeartbeatAsync(Guid agentId, CancellationToken ct = default)
    {
        if (!_redis.IsConnected) return null;

        try
        {
            var json = await _redis.GetAsync($"{KeyPrefix}{agentId:N}");
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<HeartbeatCacheEntry>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao ler heartbeat {AgentId} do Redis", agentId);
            return null;
        }
    }

    /// <summary>
    /// Lê o heartbeat dos ids informados lendo a CHAVE INDIVIDUAL de cada agente
    /// (heartbeat:agent:{id:N}), em paralelo e uma única vez por chamada.
    ///
    /// <para>
    /// POR QUE não usar GetActiveHeartbeatsAsync aqui: aquela varredura depende de
    /// SCAN por prefixo e do conjunto heartbeat:online:agents, que em produção está
    /// vazio. Para uma página de ids já conhecidos, a chave individual é a fonte de
    /// verdade confiável — e traz o LastHeartbeatAt fresco de cada batida.
    /// </para>
    ///
    /// <para>
    /// Falha por id (Redis caiu no meio) é silenciosa: o id apenas não entra no
    /// dicionário e quem chama degrada para o estado persistido.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, HeartbeatCacheEntry>> GetHeartbeatsAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken ct = default)
    {
        if (!_redis.IsConnected)
            return new Dictionary<Guid, HeartbeatCacheEntry>();

        var ids = agentIds.Distinct().ToArray();
        if (ids.Length == 0)
            return new Dictionary<Guid, HeartbeatCacheEntry>();

        var keyById = ids.ToDictionary(id => id, id => $"{KeyPrefix}{id:N}");
        var rawByKey = await _redis.GetManyAsync(keyById.Values.ToArray());

        var result = new Dictionary<Guid, HeartbeatCacheEntry>(ids.Length);
        foreach (var (id, key) in keyById)
        {
            if (!rawByKey.TryGetValue(key, out var json) || string.IsNullOrWhiteSpace(json))
                continue;

            try
            {
                var entry = JsonSerializer.Deserialize<HeartbeatCacheEntry>(json, JsonOptions);
                if (entry is not null)
                    result[id] = entry;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Erro ao desserializar heartbeat {AgentId} do Redis", id);
            }
        }

        return result;
    }

    /// <summary>Retorna todos os agentes com heartbeat ativo no Redis.</summary>
    public async Task<IReadOnlyList<HeartbeatCacheEntry>> GetActiveHeartbeatsAsync(CancellationToken ct = default)
    {
        if (!_redis.IsConnected) return Array.Empty<HeartbeatCacheEntry>();

        var results = new List<HeartbeatCacheEntry>();
        try
        {
            var keys = await _redis.GetKeysByPrefixAsync(KeyPrefix, maxResults: 100000);
            foreach (var key in keys)
            {
                // Respeita o cancelamento: a varredura pode envolver centenas/milhares
                // de GETs e consumidores com orçamento curto (ex.: busca universal)
                // precisam poder abortá-la e seguir com resultados parciais.
                ct.ThrowIfCancellationRequested();

                var json = await _redis.GetAsync(key);
                if (string.IsNullOrWhiteSpace(json)) continue;

                var entry = JsonSerializer.Deserialize<HeartbeatCacheEntry>(json, JsonOptions);
                if (entry is not null) results.Add(entry);
            }
        }
        catch (OperationCanceledException)
        {
            // Orçamento esgotado — devolve o que já foi lido.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao listar heartbeats ativos do Redis");
        }
        return results;
    }

    /// <summary>
    /// Remove heartbeat do Redis. Se o agente estava Online, persiste Offline no DB (transição Online→Offline).
    /// </summary>
    public async Task RemoveHeartbeatAsync(Guid agentId, CancellationToken ct = default)
    {
        _lastDbTouchUtc.TryRemove(agentId, out _);
        _lastGraphicalSession.TryRemove(agentId, out _);

        if (!_redis.IsConnected)
        {
            try { await UseScopedAsync(repo => repo.UpdateStatusAsync(agentId, AgentStatus.Offline, null)); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to persist Offline status for {AgentId}", agentId); }
            return;
        }

        try
        {
            var key = $"{KeyPrefix}{agentId:N}";
            var existed = !string.IsNullOrWhiteSpace(await _redis.GetAsync(key));
            await _redis.DeleteAsync(key);

            if (existed)
            {
                // Transição Online → Offline: persiste no DB
                _logger.LogDebug("Agent {AgentId} transitioned Online → Offline — persisting to DB", agentId);
                try { await UseScopedAsync(repo => repo.UpdateStatusAsync(agentId, AgentStatus.Offline, null)); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to persist Offline status for {AgentId}", agentId); }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao remover heartbeat {AgentId} do Redis", agentId);
        }
    }

    /// <summary>
    /// Detecta agentes que expiraram (estavam online no DB mas não têm chave Redis).
    /// Compara agentes que o DB acredita estarem Online contra o Redis.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> DetectExpiredAsync(IReadOnlyList<Guid> knownOnlineAgentIds, CancellationToken ct = default)
    {
        if (!_redis.IsConnected || knownOnlineAgentIds.Count == 0) return Array.Empty<Guid>();

        var distinctIds = knownOnlineAgentIds.Distinct().ToArray();
        var keyById = distinctIds.ToDictionary(id => id, id => $"{KeyPrefix}{id:N}");
        var rawByKey = await _redis.GetManyAsync(keyById.Values.ToArray());
        if (rawByKey.Count == 0)
            return Array.Empty<Guid>();

        var expired = new List<Guid>();
        foreach (var (agentId, key) in keyById)
        {
            if (rawByKey.TryGetValue(key, out var json) && string.IsNullOrWhiteSpace(json))
                expired.Add(agentId);
        }
        return expired;
    }

    // Obsoletos — mantidos para compatibilidade com IHeartbeatCacheService
    public Task MarkForSyncAsync(Guid agentId, CancellationToken ct = default) => Task.CompletedTask;
    public Task<IReadOnlyList<Guid>> DrainSyncQueueAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());
}
