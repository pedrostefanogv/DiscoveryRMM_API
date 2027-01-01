using System.Text.Json.Serialization;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.RemoteSessions.Queries;
using Discovery.Core.Enums;

namespace Discovery.Core.Cqrs.RemoteSessions.Commands;

public sealed record StartRemoteSessionCommand(
    RemoteSessionKind Kind,
    RemoteTransport Transport,
    QualityProfile Quality,
    RemoteCodec Codec,
    Guid AgentId = default,
    Guid UserId = default,
    Guid TenantId = default,
    Guid SiteId = default,
    int DurationMinutes = 30,
    bool Force = false,
    string? Shell = "powershell",
    int? TermCols = 120,
    int? TermRows = 40,
    string? RootPath = "C:\\",
    int? MonitorIndex = null,
    /// <summary>Restrições da sessão (RemoteSessionRights): viram ACL NATS na credencial do viewer.</summary>
    RemoteSessionRights Rights = RemoteSessionRights.None,
    Guid? TicketId = null,
    string? RunAs = null,
    string? RunAsUsername = null,
    string? RunAsDomain = null,
    string? RunAsPassword = null,
    bool? RunAsElevate = null,
    bool? Auto = null,
    int? ImageQuality = null,
    int? MaxFps = null,
    string? BandwidthMode = null,
    int? BandwidthMaxKbps = null,
    int? ViewportWidth = null,
    int? ViewportHeight = null,
    double? ViewportDpr = null,
    string? ScaleMode = null
) : ICommand<Result<RemoteSessionResponseDto>>;

public sealed record StopRemoteSessionCommand(
    Guid AgentId,
    Guid SessionId,
    Guid UserId
) : ICommand<Result<VoidResult>>;

public sealed record RenewRemoteSessionCommand(
    Guid AgentId,
    Guid SessionId,
    Guid UserId
) : ICommand<Result<RemoteSessionResponseDto>>;

public sealed record AckFrameCommand(
    Guid AgentId,
    Guid SessionId,
    long FrameSeq,
    double RttMs,
    double? JitterMs,
    double? EstimatedBandwidthKbps
) : ICommand<Result<VoidResult>>;

public sealed record StartRecordingCommand(
    Guid AgentId,
    Guid SessionId,
    Guid UserId
) : ICommand<Result<RecordingResponseDto>>;

public sealed record StopRecordingCommand(
    Guid AgentId,
    Guid SessionId,
    Guid UserId
) : ICommand<Result<RecordingResponseDto>>;

public sealed record ChangeRemoteSessionQualityCommand(
    Guid AgentId = default,
    Guid SessionId = default,
    Guid UserId = default,
    QualityProfile Quality = QualityProfile.High,
    RemoteCodec? Codec = null,
    int? ImageQuality = null,
    int? MaxFps = null,
    bool Auto = false
) : ICommand<Result<RemoteSessionResponseDto>>;


/// <summary>
/// Troca a POLITICA DE TETO DE BANDA de uma sessao de tela ativa.
///
/// Separado da qualidade: a qualidade reduz a COMPRESSAO (escada adaptativa),
/// o teto de banda freia a PRODUCAO de frames quando o link nao escoa. Sem
/// esse segundo controle, baixar a qualidade nao impede a fila de crescer e o
/// frame entregue fica cada vez mais velho.
///</summary>
public sealed record ChangeRemoteSessionBandwidthCommand(
    Guid AgentId = default,
    Guid SessionId = default,
    Guid UserId = default,
    // Modo: "auto" | "hd" | "manual".
    string Mode = "auto",
    // Teto em kbps (modo manual). 0 = sem limite. Null = preserva o corrente.
    int? CeilingKbps = null,
    // Piso do teto automatico (kbps). Null = preserva.
    int? AutoMinKbps = null,
    // Teto maximo do automatico (kbps). Null = preserva.
    int? AutoMaxKbps = null,
    // Passo do ajuste automatico (kbps). Null = preserva.
    int? AutoStepKbps = null,
    // Teto absoluto do servidor (kbps), aplicavel a QUALQUER modo. Null = preserva.
    int? ServerMaxKbps = null
) : ICommand<Result<VoidResult>>;
// ── Terminal Multi-Tab Commands ──

/// <summary>Cria uma nova aba de terminal na sessão (notifica o agent via NATS).</summary>
public sealed record CreateTerminalTabCommand(
    Guid AgentId,
    Guid SessionId,
    Guid UserId,
    string Shell = "powershell",
    int Cols = 120,
    int Rows = 40,
    string? RunAs = null
) : ICommand<Result<TerminalTabResponseDto>>;

/// <summary>Fecha uma aba de terminal na sessão (notifica o agent via NATS).</summary>
public sealed record CloseTerminalTabCommand(
    Guid AgentId,
    Guid SessionId,
    Guid UserId,
    Guid TabId
) : ICommand<Result<VoidResult>>;

// ── DTOs ──

public sealed record RemoteSessionResponseDto(
    Guid SessionId,
    [property: JsonPropertyName("natsSubject")] string NatsSubject,
    Guid AgentId,
    string Kind,
    string Transport,
    string QualityProfile,
    string Codec,
    string Status,
    DateTime ExpiresAtUtc,
    DateTime StartedAtUtc,
    string? NatsWssUrl = null,
    // Contrato de liveness: o viewer usa para cadência de ping e para saber o
    // teto absoluto; no /renew, SessionActive=false + EndReason sinalizam que a
    // sessão acabou (o viewer mostra o placeholder em vez de reconectar).
    DateTime? MaxExpiresAtUtc = null,
    LivenessDto? Liveness = null,
    bool? SessionActive = null,
    string? EndReason = null,
    bool? ConsentRequired = null,
    string? ConsentStatus = null,
    DateTime? ConsentDeadlineAtUtc = null,
    string? ConsentMessage = null,
    string? ConsentPolicySource = null,
    // Ação padrão da política (approve|deny) e operador — o console mostra ao
    // solicitante o que acontece se o usuário não responder.
    string? ConsentTimeoutAction = null,
    string? ConsentOperator = null,
    // Janela adicional (s) em que o console deve continuar aguardando depois do
    // deadline: é a mesma em que a API ainda aceita a decisão tardia do agente.
    int? ConsentDecisionGraceSeconds = null,
    // Credenciais do viewer embutidas no start (aditivo, 2026-10-27): evita um
    // RTT HTTP extra (start + /nats-credentials) no caminho crítico do terminal.
    // Ausente quando a sessão exige consentimento pendente (screen).
    SessionCredentialsDto? ViewerCredentials = null,
    // Configuração WebRTC efetiva da sessão (iceServers com credencial TURN
    // efêmera compartilhada com o agente, relayOnly e fallbackToNats). Presente
    // apenas quando o WebRTC foi autorizado para este kind/transporte.
    [property: JsonPropertyName("webrtc")] RemoteSessionWebRtcDto? WebRtc = null
);

public sealed record RemoteSessionIceServerDto(
    string[] Urls,
    string? Username = null,
    string? Credential = null
);

public sealed record RemoteSessionWebRtcDto(
    bool Enabled,
    IReadOnlyList<RemoteSessionIceServerDto> IceServers,
    bool RelayOnly,
    bool FallbackToNats,
    string VideoCodecMode = "auto",
    bool HardwareEncodeEnabled = true,
    bool OpenH264FallbackEnabled = true,
    bool NatsHardwareVideoEnabled = true,
    int PlayoutDelayMaxMs = 0
);

/// <summary>Estado do consentimento de uma sessão de desktop.</summary>
public sealed record RemoteSessionConsentStatusDto(
    Guid SessionId,
    string Status,
    bool Required,
    string ConsentStatus,
    DateTime? DeadlineUtc,
    DateTime? DecidedAtUtc,
    string? Outcome,
    string? Reason,
    bool? Auto,
    string? PolicySource,
    string? PromptBackend,
    int? DecisionGraceSeconds = null
);

public sealed record LivenessDto(
    int PingIntervalSeconds,
    int MissedPingsBeforeClose,
    int InitialGraceSeconds
);

public sealed record TerminalTabResponseDto(
    Guid TabId,
    string Shell,
    string NatsSubject,
    int Cols,
    int Rows
);

public sealed record RecordingResponseDto(
    Guid RecordingId,
    Guid SessionId,
    string Status,
    DateTime StartedAtUtc,
    string? StorageUrl = null
);
