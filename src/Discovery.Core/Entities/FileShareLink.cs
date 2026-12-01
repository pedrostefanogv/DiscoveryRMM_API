using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

/// <summary>
/// Link temporário de download (1 ou N arquivos, ou pasta dinâmica) para compartilhamento externo
/// com data de validade, limite de downloads e contra-senha opcional.
/// </summary>
public class FileShareLink
{
    public Guid Id { get; set; }
    public string ShortCode { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Message { get; set; }

    public Guid? ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public string? FolderPath { get; set; }
    public FileScope? FolderScope { get; set; }

    public bool RequirePasscode { get; set; }
    public FileLinkPasscodeMode PasscodeMode { get; set; } = FileLinkPasscodeMode.StaticPasscode;
    public string? PasscodeHash { get; set; }
    public string? RecipientEmail { get; set; }
    public bool NotifyRecipientOnCreate { get; set; }
    public string? OtpCodeHash { get; set; }
    public DateTime? OtpExpiresAtUtc { get; set; }
    public DateTime? OtpLastSentAtUtc { get; set; }
    public int FailedPasscodeAttempts { get; set; }
    public DateTime? LockedUntilUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }
    public int? MaxDownloads { get; set; }
    public int DownloadCount { get; set; }

    /// <summary>Revogacao e TERMINAL (link excluido).</summary>
    public bool IsRevoked { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevokedBy { get; set; }

    /// <summary>
    /// Desativacao TEMPORARIA e reversivel (diferente de IsRevoked, que e terminal).
    /// Um link desativado nao pode ser acessado publicamente, mas pode ser reativado.
    /// </summary>
    public bool IsDisabled { get; set; }
    public DateTime? DisabledAtUtc { get; set; }
    public string? DisabledBy { get; set; }

    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<FileShareLinkItem> Items { get; set; } = new List<FileShareLinkItem>();
}

public class FileShareLinkItem
{
    public Guid ShareLinkId { get; set; }
    public Guid ManagedFileId { get; set; }

    public FileShareLink? ShareLink { get; set; }
    public ManagedFile? ManagedFile { get; set; }
}
