namespace Discovery.Core.DTOs;

/// <summary>
/// Heartbeat padronizado enviado pelo agent via NATS.
/// Todos os campos de métrica são opcionais — o servidor aceita heartbeats parciais.
/// </summary>
public record AgentHeartbeat(
    Guid AgentId,
    Guid? ClientId = null,
    Guid? SiteId = null,
    string? IpAddress = null,
    string? Hostname = null,
    string? AgentVersion = null,
    DateTime? TimestampUtc = null,
    double? CpuPercent = null,
    double? CpuTemperatureCelsius = null,
    double? MemoryPercent = null,
    double? MemoryTotalGb = null,
    double? MemoryUsedGb = null,
    double? DiskPercent = null,
    double? DiskTotalGb = null,
    double? DiskUsedGb = null,
    double? DiskReadPercent = null,
    double? DiskWritePercent = null,
    double? DiskResponseMs = null,
    int? P2pPeers = null,
    long? UptimeSeconds = null,
    int? ProcessCount = null,

    // ── NOVOS: dados de descoberta P2P ──
    string? PeerId = null,
    IReadOnlyList<string>? Addrs = null,
    int? Port = null,

    // ── NOVOS: separação serviço × UI ──
    // Enviado apenas pelo serviço (modo SYSTEM): true quando há UI companion
    // conectada via IPC, false quando não há. Absente em agentes antigos/standalone.
    bool? UiOnline = null,

    // Usuário da sessão interativa (console) do Windows, reportado a cada
    // heartbeat. Vazio ("") em agent novo sem sessão interativa; null em agentes
    // antigos (campo ausente) — a distinção permite mostrar "—" em vez de cair
    // para o último usuário conhecido.
    string? LoggedUser = null,

    // Início da sessão interativa atual (UTC). Null quando desconhecido.
    DateTime? LoggedUserSince = null,

    // Quantas UIs companion estão conectadas ao serviço (agregado). Aditivo:
    // ausente em agentes antigos e no modo standalone. Complementa UiOnline
    // (bool) para o console distinguir 1 UI de 2+ sessões simultâneas.
    int? UiOnlineCount = null,

    // ── Energia (bateria × tomada), ao vivo ──
    // Este é o canal FREQUENTE (≈15 s): o inventário só roda a cada 24 h, então
    // sem estes campos o painel mostraria "na tomada" para um notebook já
    // desplugado. Todos opcionais e nullable: ausente = agente antigo/leitura
    // incerta — NUNCA tratar ausência como false.
    bool? HasBattery = null,
    int? BatteryPercent = null,
    bool? BatteryOnAc = null,
    bool? BatteryCharging = null,

    // ── Linux / POSIX load average & swap (opcionais) ──
    double? Load1m = null,
    double? Load5m = null,
    double? Load15m = null,
    double? SwapUsedPercent = null,

    // ── Sessão gráfica (Linux Desktop: X11 / Wayland) ──
    bool? HasGraphicalSession = null,
    string? DisplayServer = null
);
