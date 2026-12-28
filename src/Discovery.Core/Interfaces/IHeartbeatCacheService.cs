using Discovery.Core.DTOs;
using Discovery.Core.Enums;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Cache de heartbeat em Redis — fonte de verdade para status Online.
///
/// Estratégia:
/// - Redis é a fonte de verdade: chave existe = Online, chave expirou = Offline
/// - DB só é escrito quando há transição de status (Online↔Offline)
/// - TTL da chave = heartbeat_interval + grace_period (padrão 180s)
/// </summary>
public interface IHeartbeatCacheService
{
    /// <summary>
    /// Registra heartbeat no Redis. Só escreve no DB na transição Offline→Online.
    /// Retorna true se houve transição Offline→Online (chave não existia antes).
    /// </summary>
    Task<bool> SetHeartbeatAsync(AgentHeartbeat heartbeat, AgentStatus status, CancellationToken ct = default);

    /// <summary>Lê o estado atual do cache. Se não existir, o agente está offline.</summary>
    Task<HeartbeatCacheEntry?> GetHeartbeatAsync(Guid agentId, CancellationToken ct = default);

    /// <summary>
    /// Retorna todos os agentes com heartbeat ativo no Redis.
    ///
    /// <para>
    /// ATENÇÃO: a implementação varre as chaves por prefixo (SCAN). O conjunto
    /// <c>heartbeat:online:agents</c> NÃO é usado como índice e pode estar vazio, e
    /// uma varredura pode não devolver tudo o que está vivo. Para um conjunto
    /// CONHECIDO de ids, prefira <see cref="GetHeartbeatsAsync"/>, que lê a chave
    /// individual de cada um.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<HeartbeatCacheEntry>> GetActiveHeartbeatsAsync(CancellationToken ct = default);

    /// <summary>
    /// Lê o heartbeat dos ids informados em UMA rodada de leituras concorrentes
    /// (uma chave por agente, sem SCAN e sem depender do conjunto de online).
    ///
    /// <para>
    /// É a primitiva certa para páginas/listas com ids já conhecidos: a chave
    /// individual <c>heartbeat:agent:{id:N}</c> é a fonte de verdade de "online
    /// agora" e traz o <see cref="HeartbeatCacheEntry.LastHeartbeatAt"/> fresco de
    /// cada batida. Ids sem chave simplesmente não entram no dicionário.
    /// </para>
    ///
    /// <para>
    /// Implementação padrão para não quebrar fakes de teste existentes.
    /// </para>
    /// </summary>
    async Task<IReadOnlyDictionary<Guid, HeartbeatCacheEntry>> GetHeartbeatsAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken ct = default)
    {
        var ids = agentIds.Distinct().ToArray();
        if (ids.Length == 0)
            return new Dictionary<Guid, HeartbeatCacheEntry>();

        var reads = await Task.WhenAll(ids.Select(async id =>
            new { AgentId = id, Entry = await GetHeartbeatAsync(id, ct) }));

        return reads
            .Where(read => read.Entry is not null)
            .ToDictionary(read => read.AgentId, read => read.Entry!);
    }

    /// <summary>Remove heartbeat do cache. Persiste Offline no DB se houve transição Online→Offline.</summary>
    Task RemoveHeartbeatAsync(Guid agentId, CancellationToken ct = default);

    /// <summary>Verifica se o agente está online pelo Redis (chave existe e não expirou).</summary>
    Task<bool> IsOnlineAsync(Guid agentId, CancellationToken ct = default);

    /// <summary>
    /// Detecta agentes cujo heartbeat expirou (estavam online mas não têm chave Redis).
    /// Compara a lista de agentIds contra o Redis.
    /// </summary>
    Task<IReadOnlyList<Guid>> DetectExpiredAsync(IReadOnlyList<Guid> knownOnlineAgentIds, CancellationToken ct = default);

    /// <summary>
    /// Registra o transporte ativo do agent (nats/nats_ws) para roteamento.
    /// </summary>
    Task SetTransportAsync(Guid agentId, string transport, CancellationToken ct = default);

    /// <summary>
    /// Retorna o transporte ativo do agent (nats/nats_ws/null).
    /// </summary>
    Task<string?> GetTransportAsync(Guid agentId, CancellationToken ct = default);
}

/// <summary>
/// Entrada de heartbeat no cache Redis com métricas opcionais de saúde do agent.
/// </summary>
public class HeartbeatCacheEntry
{
    public Guid AgentId { get; init; }
    public AgentStatus Status { get; init; }
    public string? IpAddress { get; init; }
    public string? Hostname { get; init; }
    public string? AgentVersion { get; init; }
    public DateTime LastHeartbeatAt { get; init; }

    // Métricas de saúde (opcionais)
    public double? CpuPercent { get; init; }
    public double? CpuTemperatureCelsius { get; init; }
    public double? MemoryPercent { get; init; }
    public double? MemoryTotalGb { get; init; }
    public double? MemoryUsedGb { get; init; }
    public double? DiskPercent { get; init; }
    public double? DiskTotalGb { get; init; }
    public double? DiskUsedGb { get; init; }
    public double? DiskReadPercent { get; init; }
    public double? DiskWritePercent { get; init; }
    public double? DiskResponseMs { get; init; }
    public int? P2pPeers { get; init; }
    public long? UptimeSeconds { get; init; }
    public int? ProcessCount { get; init; }

    // ── NOVOS para descoberta P2P ──
    public string? PeerId { get; init; }
    public IReadOnlyList<string>? Addrs { get; init; }
    public int? Port { get; init; }

    // ── NOVOS: separação serviço × UI — UI companion conectada ao serviço via IPC ──
    public bool? UiOnline { get; init; }

    // Usuário da sessão interativa (console) do Windows reportado no heartbeat.
    public string? LoggedUser { get; init; }

    // Início da sessão interativa atual (UTC), quando reportado.
    public DateTime? LoggedUserSince { get; init; }

    /// <summary>Quantas UIs companion estão conectadas ao serviço (agregado).</summary>
    public int? UiOnlineCount { get; init; }

    // ── Energia (bateria × tomada), ao vivo pelo heartbeat ──
    // Null = não reportado. Entradas antigas no Redis desserializam com null
    // (o JSON é aditivo), então não há backfill nem quebra de compatibilidade.

    /// <summary>Presença de bateria; null = não reportado.</summary>
    public bool? HasBattery { get; init; }

    /// <summary>Carga atual em % (0-100); null = não reportada.</summary>
    public int? BatteryPercent { get; init; }

    /// <summary>Na tomada agora; null = não reportado.</summary>
    public bool? BatteryOnAc { get; init; }

    /// <summary>Carregando agora; null = não reportado.</summary>
    public bool? BatteryCharging { get; init; }

    // ── Linux / POSIX load average & swap (opcionais) ──
    public double? Load1m { get; init; }
    public double? Load5m { get; init; }
    public double? Load15m { get; init; }
    public double? SwapUsedPercent { get; init; }

    // ── Sessão gráfica (Linux Desktop: X11 / Wayland) ──
    public bool? HasGraphicalSession { get; init; }
    public string? DisplayServer { get; init; }
}
