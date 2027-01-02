using System.Text.Json.Serialization;
using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

public class Agent
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public string Hostname { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public AgentStatus Status { get; set; } = AgentStatus.Offline;
    public string? OperatingSystem { get; set; }
    public string? OsVersion { get; set; }
    public string? AgentVersion { get; set; }
    public string? CommitHash { get; set; }
    public string? LastIpAddress { get; set; }
    public string? MacAddress { get; set; }
    /// <summary>
    /// Último usuário logado no Windows reportado pelo agent (sessão de console).
    /// Valor ao vivo chega pelo heartbeat; aqui fica o "último conhecido" para
    /// listagem/busca mesmo com o agent offline.
    /// </summary>
    public string? LoggedUser { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public bool ZeroTouchPending { get; set; }

    // ── Fingerprint de hardware (Recuperação de Dispositivos) ─────────────
    /// <summary>Hash SHA-256 (hex) da chave pública da TPM Endorsement Key (EK).</summary>
    public string? TpmEkHash { get; set; }
    /// <summary>UUID SMBIOS da máquina (normalizado, apenas hex + hífens).</summary>
    public string? SmbiosUuid { get; set; }
    /// <summary>Hash combinado (TPM EK + SMBIOS UUID) usado para busca de recuperação.</summary>
    public string? FingerprintHash { get; set; }

    // ── Policy-sync de automação (verificação na aba "Políticas") ─────────
    /// <summary>
    /// Fingerprint da policy de automação entregue ao agent no último sync. A
    /// aba "Políticas" compara com o fingerprint atual para dizer se o agent
    /// está atualizado.
    /// </summary>
    public string? LastPolicyFingerprint { get; set; }
    /// <summary>Quando a policy vigente (LastPolicyFingerprint) foi entregue/confirmada.</summary>
    public DateTime? LastPolicySyncAt { get; set; }

    // ── Sync de sensores (aba "Sensores") ─────────────────────────────────
    /// <summary>
    /// Fingerprint da configuração de sensores entregue ao agent no último
    /// sensor-sync. Mesmo papel de LastPolicyFingerprint, mas em endpoint próprio
    /// (não compartilha a chave da automação).
    /// </summary>
    public string? LastSensorFingerprint { get; set; }
    /// <summary>Quando a configuração de sensores vigente foi entregue.</summary>
    public DateTime? LastSensorSyncAt { get; set; }

    // ── Reinício pendente (Windows Update, CBS, renomeação, arquivos em uso) ──
    /// <summary>Há reinício pendente reportado pela sonda do agente.</summary>
    public bool PendingReboot { get; set; }
    /// <summary>Motivos (JSON array): windows_update, cbs, file_rename, computer_rename, servicing.</summary>
    public string? PendingRebootReasons { get; set; }
    /// <summary>Instante (UTC) da última sonda que reportou o estado.</summary>
    public DateTime? PendingRebootCheckedAt { get; set; }

    public bool MaintenanceEnabled { get; set; }
    public string? MaintenanceReason { get; set; }
    public DateTime? MaintenanceChangedAt { get; set; }
    public Guid? MaintenanceChangedByUserId { get; set; }
    public DateTime? MaintenanceUntilUtc { get; set; }

    // ── Certificado mTLS (P2P entre agentes) ──────────────────────────────
    public string? MtlsCertSerial { get; set; }
    public DateTime? MtlsCertExpiresAtUtc { get; set; }

    // ── Sessão gráfica (Linux Desktop: X11 / Wayland) ─────────────────────
    /// <summary>Indica se o agente possui sessão gráfica ativa reportada no heartbeat.</summary>
    public bool HasGraphicalSession { get; set; }
    /// <summary>Servidor gráfico normalizado: "x11", "wayland" ou null.</summary>
    public string? DisplayServer { get; set; }

    // ── Override manual do tipo de máquina (null = automático) ────────────
    /// <summary>Sobrescreve o tipo detectado ("server" | "desktop" | "notebook" | "tablet").</summary>
    public string? MachineTypeOverride { get; set; }
    public DateTime? MachineTypeOverrideAt { get; set; }
    public Guid? MachineTypeOverrideByUserId { get; set; }

    // ── Patch em Anéis (Onda 1) ───────────────────────────────────────────
    public Guid? PatchRingId { get; set; }
    public bool PatchRingManualOverride { get; set; }

    /// <summary>
    /// Status de conectividade real (Online/Offline). O modo de manutenção é
    /// ortogonal (ver <see cref="MaintenanceEnabled"/>), permitindo que o operador
    /// continue vendo se a máquina está online e realizando ações manuais.
    /// </summary>
    [JsonIgnore]
    public AgentStatus EffectiveStatus => Status;
}
