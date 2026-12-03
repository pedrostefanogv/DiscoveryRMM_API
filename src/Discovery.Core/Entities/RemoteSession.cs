using Discovery.Core.Enums;
using System.ComponentModel.DataAnnotations.Schema;

namespace Discovery.Core.Entities;

/// <summary>
/// Sessão de acesso remoto nativo a um agent (screen, terminal, files, proxy).
/// </summary>
public class RemoteSession
{
    public Guid Id { get; set; }
    public Guid AgentId { get; set; }
    public Guid UserId { get; set; }
    public Guid TenantId { get; set; }
    public Guid SiteId { get; set; }
    public Guid? TicketId { get; set; }

    /// <summary>Tipo de sessão remota.</summary>
    public RemoteSessionKind Kind { get; set; } = RemoteSessionKind.Screen;

    /// <summary>
    /// Transporte em uso. O default é <see cref="RemoteTransport.Nats"/> — o
    /// WebRTC foi removido do agente (ver <see cref="RemoteTransport.Webrtc"/>,
    /// obsoleto). Usa-se o literal 1 porque referenciar o membro obsoleto
    /// geraria aviso CS0618 num inicializador.
    /// </summary>
    public RemoteTransport Transport { get; set; } = (RemoteTransport)1; // = RemoteTransport.Nats

    /// <summary>Perfil de qualidade do stream (preset inicial).</summary>
    public QualityProfile QualityProfile { get; set; } = QualityProfile.High;

    /// <summary>Qualidade da imagem (compressão JPEG/WebP). 10-90, de 10 em 10. Runtime — não persistido.</summary>
    [NotMapped]
    public int ImageQuality { get; set; } = 80;

    /// <summary>Taxa máxima de quadros por segundo. Runtime — não persistido.</summary>
    [NotMapped]
    public int MaxFps { get; set; } = 15;

    /// <summary>Codec de compressão preferencial.</summary>
    public RemoteCodec Codec { get; set; } = RemoteCodec.Jpeg;

    /// <summary>Status atual da sessão.</summary>
    public string Status { get; set; } = "pending";

    /// <summary>Subject NATS base para stream bidirecional.</summary>
    public string? NatsSubject { get; set; }

    /// <summary>Session ID do WebRTC (Pion peer connection).</summary>
    public string? WebrtcSessionId { get; set; }

    /// <summary>
    /// Restrições aplicadas a ESTA sessão (view-only, sem terminal, sem arquivos...).
    /// Persistido porque a credencial do viewer é pedida em momentos diferentes
    /// (start, renovação, reconexão) e a política tem de ser a mesma.
    /// Default <see cref="RemoteSessionRights.None"/> preserva o comportamento
    /// anterior (controle total) em sessões e bancos já existentes.
    /// </summary>
    public RemoteSessionRights Rights { get; set; } = RemoteSessionRights.None;

    /// <summary>Se gravação está habilitada nesta sessão.</summary>
    public bool RecordingEnabled { get; set; }

    /// <summary>ID da gravação associada, se existir.</summary>
    public Guid? RecordingId { get; set; }

    public DateTime StartedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? ClosedAt { get; set; }

    /// <summary>Ultimo renovamento confirmado (viewer vivo). Observabilidade/auditoria.</summary>
    public DateTime? LastActivityAt { get; set; }

    /// <summary>Duração total em segundos (preenchido ao encerrar).</summary>
    public int? DurationSeconds { get; set; }

    // ── Consentimento do usuário do computador acessado (somente desktop) ──

    /// <summary>Esta sessão exigiu autorização do usuário local?</summary>
    public bool ConsentRequired { get; set; }

    /// <summary>Prazo para a decisão (start + timeout da política).</summary>
    public DateTime? ConsentDeadlineAt { get; set; }

    /// <summary>Quando o agente reportou a decisão (manual ou automática).</summary>
    public DateTime? ConsentDecidedAt { get; set; }

    /// <summary>
    /// Resultado: granted, denied, timeout-granted, timeout-denied,
    /// no-user-denied, prompt-unavailable, stopped-by-server.
    /// </summary>
    public string? ConsentOutcome { get; set; }

    /// <summary>Origem da política aplicada (Server/Client/Site/UserGroup/User).</summary>
    public string? ConsentPolicySource { get; set; }

    /// <summary>Total de frames enviados.</summary>
    public long FramesSent { get; set; }

    /// <summary>Total de bytes enviados.</summary>
    public long BytesSent { get; set; }

    /// <summary>Nota livre sobre o que foi feito na sessão.</summary>
    public string? Note { get; set; }

    public Agent Agent { get; set; } = null!;
    public RemoteSessionRecording? Recording { get; set; }
    public ICollection<RemoteSessionAudit> Audits { get; set; } = [];
}
