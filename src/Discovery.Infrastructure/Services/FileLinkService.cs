using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

public sealed class FileLinkService(
    DiscoveryDbContext db,
    IObjectStorageProviderFactory storageFactory,
    IConfiguration configuration,
    ILogger<FileLinkService> logger,
    INotificationService? notificationService = null,
    IEmailSender? emailSender = null,
    IEmailSettingsResolver? emailSettingsResolver = null,
    IEmailTemplateRenderer? emailTemplateRenderer = null,
    IConfigurationResolver? configurationResolver = null) : IFileLinkService
{
    private const int MaxFailedPasscodeAttempts = 10;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PasscodeSessionTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan OtpTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OtpResendCooldown = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DownloadUrlTtl = TimeSpan.FromMinutes(15);
    private const long MultipartThresholdBytes = 10L * 1024 * 1024;
    private const long PartSizeBytes = 10L * 1024 * 1024;
    private const int UploadUrlTtlMinutes = 60;

    // ── Admin: Share Links ───────────────────────────────────────────────────

    public async Task<IReadOnlyList<FileShareLinkDto>> ListShareLinksAsync(
        Guid? clientId = null,
        Guid? siteId = null,
        CancellationToken ct = default)
    {
        var query = db.FileShareLinks
            .AsNoTracking()
            .Include(l => l.Items)
            .ThenInclude(i => i.ManagedFile)
            .AsQueryable();

        if (clientId.HasValue)
            query = query.Where(l => l.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(l => l.SiteId == siteId.Value);

        var rows = await query.OrderByDescending(l => l.CreatedAt).Take(200).ToListAsync(ct);
        var now = DateTime.UtcNow;

        var result = new List<FileShareLinkDto>(rows.Count);
        foreach (var l in rows)
        {
            var files = !string.IsNullOrWhiteSpace(l.FolderPath)
                ? await ResolveDynamicFolderFilesAsync(l, ct)
                : l.Items
                    .Where(i => i.ManagedFile is not null && i.ManagedFile.DeletedAt == null && i.ManagedFile.IsActive)
                    .Select(i => ManagedFileService.ToSummary(i.ManagedFile!))
                    .ToArray();

            result.Add(new FileShareLinkDto(
                Id: l.Id,
                ShortCode: l.ShortCode,
                Title: l.Title,
                Message: l.Message,
                ClientId: l.ClientId,
                ClientName: null,
                SiteId: l.SiteId,
                SiteName: null,
                RequirePasscode: l.RequirePasscode,
                ExpiresAtUtc: l.ExpiresAtUtc,
                MaxDownloads: l.MaxDownloads,
                DownloadCount: l.DownloadCount,
                IsRevoked: l.IsRevoked,
                IsExpired: l.ExpiresAtUtc <= now,
                Files: files,
                CreatedBy: l.CreatedBy,
                CreatedAt: l.CreatedAt,
                FolderPath: l.FolderPath,
                IsDisabled: l.IsDisabled,
                RecipientEmail: l.RecipientEmail,
                PasscodeMode: l.PasscodeMode));
        }

        return result;
    }

    public async Task<FileShareLinkDto> CreateShareLinkAsync(
        CreateShareLinkRequest request,
        string? actor,
        CancellationToken ct = default,
        string? publicBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(request.Title))
            throw new InvalidOperationException("Título do link é obrigatório.");
        if (request.ExpiresAtUtc.ToUniversalTime() <= DateTime.UtcNow)
            throw new InvalidOperationException("A data de validade deve ser futura.");

        var recipientEmail = NormalizeAndValidateRecipientEmail(request.RecipientEmail);
        if (request.NotifyByEmail && string.IsNullOrWhiteSpace(recipientEmail))
            throw new InvalidOperationException("Informe o e-mail do destinatário para enviar a notificação.");

        var passcodeMode = request.RequirePasscode ? request.PasscodeMode : FileLinkPasscodeMode.StaticPasscode;
        if (request.RequirePasscode)
        {
            if (passcodeMode == FileLinkPasscodeMode.EmailOtp)
            {
                if (string.IsNullOrWhiteSpace(recipientEmail))
                    throw new InvalidOperationException("Informe o e-mail do destinatário para usar código temporário (OTP) por e-mail.");
            }
            else if (string.IsNullOrWhiteSpace(request.Passcode))
            {
                throw new InvalidOperationException("Informe a contra-senha quando a proteção por senha estiver habilitada.");
            }
        }

        string? normalizedFolder = null;
        FileScope? folderScope = null;
        List<ManagedFile> staticFiles = [];

        if (!string.IsNullOrWhiteSpace(request.FolderPath))
        {
            normalizedFolder = FileValidationHelper.NormalizeFolderPath(request.FolderPath);
            if (normalizedFolder == "/")
                throw new InvalidOperationException("Não é permitido compartilhar a pasta raiz. Selecione uma pasta específica ou arquivos específicos.");

            folderScope = request.FolderScope ?? (request.SiteId.HasValue
                ? FileScope.Site
                : request.ClientId.HasValue ? FileScope.Client : FileScope.Global);
        }
        else
        {
            if (request.FileIds is null || request.FileIds.Count == 0)
                throw new InvalidOperationException("Selecione ao menos um arquivo ou uma pasta específica.");

            var fileIds = request.FileIds.Distinct().ToArray();
            staticFiles = await db.ManagedFiles
                .Where(f => fileIds.Contains(f.Id) && f.DeletedAt == null && f.IsActive)
                .ToListAsync(ct);

            if (staticFiles.Count != fileIds.Length)
                throw new InvalidOperationException("Um ou mais arquivos selecionados não existem ou estão inativos.");
        }

        var link = new FileShareLink
        {
            Id = IdGenerator.NewId(),
            ShortCode = GenerateShortCode(),
            Title = request.Title.Trim(),
            Message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim(),
            ClientId = request.ClientId,
            SiteId = request.SiteId,
            FolderPath = normalizedFolder,
            FolderScope = folderScope,
            RequirePasscode = request.RequirePasscode,
            PasscodeMode = passcodeMode,
            PasscodeHash = request.RequirePasscode && passcodeMode == FileLinkPasscodeMode.StaticPasscode
                ? HashPasscode(request.Passcode!.Trim())
                : null,
            RecipientEmail = recipientEmail,
            NotifyRecipientOnCreate = request.NotifyByEmail,
            ExpiresAtUtc = request.ExpiresAtUtc.ToUniversalTime(),
            MaxDownloads = request.MaxDownloads is > 0 ? request.MaxDownloads : null,
            CreatedBy = actor,
            CreatedAt = DateTime.UtcNow
        };

        foreach (var file in staticFiles)
        {
            link.Items.Add(new FileShareLinkItem
            {
                ShareLinkId = link.Id,
                ManagedFileId = file.Id
            });
        }

        db.FileShareLinks.Add(link);
        await db.SaveChangesAsync(ct);

        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = "share_link_created",
            ShareLinkId = link.Id,
            DetailsJson = JsonSerializer.Serialize(new { title = link.Title, files = staticFiles.Count, folderPath = link.FolderPath, actor = link.CreatedBy }),
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);

        var summaryFiles = normalizedFolder is not null
            ? await ResolveDynamicFolderFilesAsync(link, ct)
            : staticFiles.Select(ManagedFileService.ToSummary).ToArray();

        bool? emailSent = null;
        string? emailMsg = null;
        if (request.NotifyByEmail && !string.IsNullOrWhiteSpace(recipientEmail))
        {
            (emailSent, emailMsg) = await SendLinkCreatedEmailAsync(
                isUpload: false,
                shortCode: link.ShortCode,
                title: link.Title,
                description: link.Message,
                recipientEmail: recipientEmail,
                requirePasscode: link.RequirePasscode,
                passcodeMode: link.PasscodeMode,
                expiresAtUtc: link.ExpiresAtUtc,
                clientId: link.ClientId,
                siteId: link.SiteId,
                shareLinkId: link.Id,
                uploadLinkId: null,
                publicBaseUrl: publicBaseUrl,
                ct: ct);
        }

        return new FileShareLinkDto(
            link.Id, link.ShortCode, link.Title, link.Message, link.ClientId, null, link.SiteId, null,
            link.RequirePasscode, link.ExpiresAtUtc, link.MaxDownloads, link.DownloadCount,
            link.IsRevoked, IsExpired: false,
            summaryFiles,
            link.CreatedBy, link.CreatedAt, link.FolderPath, link.IsDisabled,
            link.RecipientEmail, link.PasscodeMode, emailSent, emailMsg);
    }

    public async Task RevokeShareLinkAsync(Guid id, string? actor, CancellationToken ct = default)
    {
        var link = await db.FileShareLinks.FirstOrDefaultAsync(l => l.Id == id, ct)
            ?? throw new FileNotFoundException("Link de download não encontrado.");

        link.IsRevoked = true;
        link.RevokedAtUtc = DateTime.UtcNow;
        link.RevokedBy = actor;
        await db.SaveChangesAsync(ct);

        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = "share_link_revoked",
            ShareLinkId = link.Id,
            DetailsJson = JsonSerializer.Serialize(new { title = link.Title, actor }),
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<FileShareLinkDto> UpdateShareLinkAsync(
        Guid id,
        UpdateShareLinkRequest request,
        string? actor,
        CancellationToken ct = default)
    {
        var link = await db.FileShareLinks.FirstOrDefaultAsync(l => l.Id == id, ct)
            ?? throw new FileNotFoundException("Link de download não encontrado.");

        // Null = nao alterar. ShortCode/CreatedAt/CreatedBy/DownloadCount sao
        // identidade e historico: deliberadamente fora do DTO de edicao.
        if (request.Title is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Title))
                throw new InvalidOperationException("Título do link é obrigatório.");
            link.Title = request.Title.Trim();
        }

        if (request.Message is not null)
            link.Message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim();

        if (request.ExpiresAtUtc.HasValue)
        {
            if (request.ExpiresAtUtc.Value.ToUniversalTime() <= DateTime.UtcNow)
                throw new InvalidOperationException("A data de validade deve ser futura.");
            link.ExpiresAtUtc = request.ExpiresAtUtc.Value.ToUniversalTime();
        }

        if (request.MaxDownloads.HasValue)
            link.MaxDownloads = request.MaxDownloads.Value > 0 ? request.MaxDownloads.Value : null;

        if (request.RecipientEmail is not null)
        {
            link.RecipientEmail = NormalizeAndValidateRecipientEmail(request.RecipientEmail);
            link.OtpCodeHash = null;
            link.OtpExpiresAtUtc = null;
        }

        if (request.PasscodeMode.HasValue)
            link.PasscodeMode = request.PasscodeMode.Value;

        if (request.RequirePasscode.HasValue)
        {
            link.RequirePasscode = request.RequirePasscode.Value;
            if (!link.RequirePasscode)
            {
                // Desligar a exigencia invalida o hash antigo (e a tentativa em curso).
                link.PasscodeHash = null;
                link.OtpCodeHash = null;
                link.OtpExpiresAtUtc = null;
                link.FailedPasscodeAttempts = 0;
                link.LockedUntilUtc = null;
            }
        }

        // Passcode so e regravado quando informado — evita apagar o hash sem querer.
        if (!string.IsNullOrWhiteSpace(request.Passcode))
        {
            link.PasscodeHash = HashPasscode(request.Passcode);
            link.FailedPasscodeAttempts = 0;
            link.LockedUntilUtc = null;
        }

        if (link.RequirePasscode)
        {
            if (link.PasscodeMode == FileLinkPasscodeMode.EmailOtp)
            {
                if (string.IsNullOrWhiteSpace(link.RecipientEmail))
                    throw new InvalidOperationException("Informe o e-mail do destinatário para usar código temporário (OTP) por e-mail.");
            }
            else if (string.IsNullOrWhiteSpace(link.PasscodeHash))
            {
                throw new InvalidOperationException("Informe a contra-senha quando a proteção por senha estiver habilitada.");
            }
        }

        await db.SaveChangesAsync(ct);

        await LogLinkEventAsync("share_link_updated", shareLinkId: link.Id, uploadLinkId: null, actor,
            new { title = link.Title, expiresAtUtc = link.ExpiresAtUtc, maxDownloads = link.MaxDownloads, requirePasscode = link.RequirePasscode }, ct);

        return await MapShareLinkDtoAsync(link, ct);
    }

    public async Task<FileShareLinkDto> SetShareLinkDisabledAsync(
        Guid id,
        bool disabled,
        string? actor,
        CancellationToken ct = default)
    {
        var link = await db.FileShareLinks.FirstOrDefaultAsync(l => l.Id == id, ct)
            ?? throw new FileNotFoundException("Link de download não encontrado.");

        if (link.IsRevoked)
            throw new InvalidOperationException("Este link foi revogado e não pode ser desativado ou reativado.");

        link.IsDisabled = disabled;
        link.DisabledAtUtc = disabled ? DateTime.UtcNow : null;
        link.DisabledBy = disabled ? actor : null;
        await db.SaveChangesAsync(ct);

        await LogLinkEventAsync(disabled ? "share_link_disabled" : "share_link_enabled",
            shareLinkId: link.Id, uploadLinkId: null, actor, new { title = link.Title }, ct);

        return await MapShareLinkDtoAsync(link, ct);
    }

    /// <summary>Auditoria de operacoes de link (nunca registra passcode/hash/token).</summary>
    private async Task LogLinkEventAsync(
        string eventType,
        Guid? shareLinkId,
        Guid? uploadLinkId,
        string? actor,
        object? details,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>();
        if (actor is not null) payload["actor"] = actor;
        if (details is not null)
        {
            foreach (var prop in details.GetType().GetProperties())
                payload[prop.Name] = prop.GetValue(details);
        }

        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = eventType,
            ShareLinkId = shareLinkId,
            UploadLinkId = uploadLinkId,
            DetailsJson = payload.Count > 0 ? JsonSerializer.Serialize(payload) : null,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    private async Task<FileShareLinkDto> MapShareLinkDtoAsync(FileShareLink link, CancellationToken ct)
    {
        var files = string.IsNullOrWhiteSpace(link.FolderPath)
            ? await db.FileShareLinkItems.AsNoTracking()
                .Where(i => i.ShareLinkId == link.Id && i.ManagedFile != null && i.ManagedFile.DeletedAt == null)
                .Select(i => ManagedFileService.ToSummary(i.ManagedFile!))
                .ToListAsync(ct)
            : [];

        return new FileShareLinkDto(
            link.Id, link.ShortCode, link.Title, link.Message, link.ClientId, null, link.SiteId, null,
            link.RequirePasscode, link.ExpiresAtUtc, link.MaxDownloads, link.DownloadCount,
            link.IsRevoked, IsExpired: link.ExpiresAtUtc <= DateTime.UtcNow,
            files, link.CreatedBy, link.CreatedAt, link.FolderPath, link.IsDisabled,
            link.RecipientEmail, link.PasscodeMode);
    }

    public async Task<(Guid? ClientId, Guid? SiteId)?> GetShareLinkScopeAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.FileShareLinks.AsNoTracking()
            .Where(l => l.Id == id)
            .Select(l => new { l.ClientId, l.SiteId })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : (row.ClientId, row.SiteId);
    }

    // ── Admin: Upload Links (File Drop) ──────────────────────────────────────

    public async Task<IReadOnlyList<FileUploadLinkDto>> ListUploadLinksAsync(
        Guid? clientId = null,
        Guid? siteId = null,
        Guid? ticketId = null,
        CancellationToken ct = default)
    {
        var query = db.FileUploadLinks.AsNoTracking().AsQueryable();
        if (clientId.HasValue)
            query = query.Where(l => l.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(l => l.SiteId == siteId.Value);
        if (ticketId.HasValue)
            query = query.Where(l => l.TicketId == ticketId.Value);

        var rows = await query.OrderByDescending(l => l.CreatedAt).Take(200).ToListAsync(ct);
        var now = DateTime.UtcNow;

        return rows.Select(l => new FileUploadLinkDto(
            l.Id, l.ShortCode, l.Title, l.Description, l.ClientId, null, l.SiteId, null,
            l.TargetFolderPath, l.RequirePasscode, l.ExpiresAtUtc, l.AllowMultiple,
            l.MaxFiles, l.UploadedFilesCount, l.MaxFileSizeBytes, l.MaxTotalSizeBytes,
            l.UploadedTotalBytes,
            ParseArray(l.AllowedExtensionsJson),
            ParseArray(l.AllowedMimeTypesJson),
            l.FileRetentionDays, l.NotifyOnUpload,
            l.IsRevoked, IsExpired: l.ExpiresAtUtc <= now,
            l.CreatedBy, l.CreatedAt, l.TicketId, l.IsDisabled,
            l.RecipientEmail, l.PasscodeMode)).ToArray();
    }

    public async Task<FileUploadLinkDto> CreateUploadLinkAsync(
        CreateUploadLinkRequest request,
        string? actor,
        CancellationToken ct = default,
        string? publicBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(request.Title))
            throw new InvalidOperationException("Título do link de upload é obrigatório.");
        if (request.ExpiresAtUtc.ToUniversalTime() <= DateTime.UtcNow)
            throw new InvalidOperationException("A data de validade deve ser futura.");

        var recipientEmail = NormalizeAndValidateRecipientEmail(request.RecipientEmail);
        if (request.NotifyByEmail && string.IsNullOrWhiteSpace(recipientEmail))
            throw new InvalidOperationException("Informe o e-mail do destinatário para enviar a notificação.");

        var passcodeMode = request.RequirePasscode ? request.PasscodeMode : FileLinkPasscodeMode.StaticPasscode;
        if (request.RequirePasscode)
        {
            if (passcodeMode == FileLinkPasscodeMode.EmailOtp)
            {
                if (string.IsNullOrWhiteSpace(recipientEmail))
                    throw new InvalidOperationException("Informe o e-mail do destinatário para usar código temporário (OTP) por e-mail.");
            }
            else if (string.IsNullOrWhiteSpace(request.Passcode))
            {
                throw new InvalidOperationException("Informe a contra-senha quando a proteção por senha estiver habilitada.");
            }
        }
        if (request.MaxFileSizeBytes <= 0 || request.MaxTotalSizeBytes <= 0)
            throw new InvalidOperationException("Os limites de tamanho devem ser maiores que zero.");

        var maxFiles = request.AllowMultiple ? Math.Clamp(request.MaxFiles, 1, 100) : 1;
        var maxTotal = Math.Max(request.MaxTotalSizeBytes, request.MaxFileSizeBytes);
        var extensions = FileValidationHelper.NormalizeExtensions(request.AllowedExtensions);
        var mimes = FileValidationHelper.NormalizeMimeTypes(request.AllowedMimeTypes);
        var targetFolderPath = FileValidationHelper.NormalizeFolderPath(
            string.IsNullOrWhiteSpace(request.TargetFolderPath) ? "/recebidos" : request.TargetFolderPath);

        if (targetFolderPath != "/")
        {
            var publicFolders = await db.ManagedFileFolders.AsNoTracking()
                .Where(f => (f.Visibility == FileVisibility.Public || f.Visibility == FileVisibility.PublicWebOnly)
                            && (f.Scope == FileScope.Global
                                || (request.ClientId.HasValue && f.ClientId == request.ClientId)
                                || (request.SiteId.HasValue && f.SiteId == request.SiteId)))
                .Select(f => f.Path)
                .ToListAsync(ct);

            var isPublicTarget = publicFolders.Any(pub =>
            {
                var normPub = FileValidationHelper.NormalizeFolderPath(pub);
                return string.Equals(targetFolderPath, normPub, StringComparison.OrdinalIgnoreCase)
                       || targetFolderPath.StartsWith(normPub + "/", StringComparison.OrdinalIgnoreCase);
            });

            if (isPublicTarget)
                throw new InvalidOperationException("Não é permitido direcionar links de upload (File Drop) para pastas públicas. Escolha uma pasta privada (ex.: /recebidos).");
        }

        var link = new FileUploadLink
        {
            Id = IdGenerator.NewId(),
            ShortCode = GenerateShortCode(),
            Title = request.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            ClientId = request.ClientId,
            SiteId = request.SiteId,
            TicketId = request.TicketId,
            TargetFolderPath = targetFolderPath,
            RequirePasscode = request.RequirePasscode,
            PasscodeMode = passcodeMode,
            PasscodeHash = request.RequirePasscode && passcodeMode == FileLinkPasscodeMode.StaticPasscode
                ? HashPasscode(request.Passcode!.Trim())
                : null,
            RecipientEmail = recipientEmail,
            NotifyRecipientOnCreate = request.NotifyByEmail,
            ExpiresAtUtc = request.ExpiresAtUtc.ToUniversalTime(),
            AllowMultiple = request.AllowMultiple,
            MaxFiles = maxFiles,
            MaxFileSizeBytes = request.MaxFileSizeBytes,
            MaxTotalSizeBytes = maxTotal,
            AllowedExtensionsJson = JsonSerializer.Serialize(extensions),
            AllowedMimeTypesJson = JsonSerializer.Serialize(mimes),
            FileRetentionDays = request.FileRetentionDays is > 0 ? request.FileRetentionDays : null,
            NotifyOnUpload = request.NotifyOnUpload,
            CreatedBy = actor,
            CreatedAt = DateTime.UtcNow
        };

        db.FileUploadLinks.Add(link);
        await db.SaveChangesAsync(ct);

        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = "upload_link_created",
            UploadLinkId = link.Id,
            DetailsJson = JsonSerializer.Serialize(new { title = link.Title, targetFolderPath = link.TargetFolderPath, maxFiles = link.MaxFiles, actor = link.CreatedBy }),
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);

        bool? emailSent = null;
        string? emailMsg = null;
        if (request.NotifyByEmail && !string.IsNullOrWhiteSpace(recipientEmail))
        {
            (emailSent, emailMsg) = await SendLinkCreatedEmailAsync(
                isUpload: true,
                shortCode: link.ShortCode,
                title: link.Title,
                description: link.Description,
                recipientEmail: recipientEmail,
                requirePasscode: link.RequirePasscode,
                passcodeMode: link.PasscodeMode,
                expiresAtUtc: link.ExpiresAtUtc,
                clientId: link.ClientId,
                siteId: link.SiteId,
                shareLinkId: null,
                uploadLinkId: link.Id,
                publicBaseUrl: publicBaseUrl,
                ct: ct);
        }

        return new FileUploadLinkDto(
            link.Id, link.ShortCode, link.Title, link.Description, link.ClientId, null, link.SiteId, null,
            link.TargetFolderPath, link.RequirePasscode, link.ExpiresAtUtc, link.AllowMultiple,
            link.MaxFiles, link.UploadedFilesCount, link.MaxFileSizeBytes, link.MaxTotalSizeBytes,
            link.UploadedTotalBytes, extensions, mimes, link.FileRetentionDays, link.NotifyOnUpload,
            link.IsRevoked, IsExpired: false, link.CreatedBy, link.CreatedAt, link.TicketId, link.IsDisabled,
            link.RecipientEmail, link.PasscodeMode, emailSent, emailMsg);
    }

    public async Task RevokeUploadLinkAsync(Guid id, string? actor, CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.FirstOrDefaultAsync(l => l.Id == id, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        link.IsRevoked = true;
        link.RevokedAtUtc = DateTime.UtcNow;
        link.RevokedBy = actor;
        await db.SaveChangesAsync(ct);

        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = "upload_link_revoked",
            UploadLinkId = link.Id,
            DetailsJson = JsonSerializer.Serialize(new { title = link.Title, actor }),
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<FileUploadLinkDto> UpdateUploadLinkAsync(
        Guid id,
        UpdateUploadLinkRequest request,
        string? actor,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.FirstOrDefaultAsync(l => l.Id == id, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        // Null = nao alterar. ShortCode/CreatedAt/CreatedBy e os CONTADORES
        // (UploadedFilesCount/UploadedTotalBytes) nao sao editaveis: os contadores
        // sao derivados dos arquivos vivos.
        if (request.Title is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Title))
                throw new InvalidOperationException("Título do link de upload é obrigatório.");
            link.Title = request.Title.Trim();
        }

        if (request.Description is not null)
            link.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();

        if (request.ExpiresAtUtc.HasValue)
        {
            if (request.ExpiresAtUtc.Value.ToUniversalTime() <= DateTime.UtcNow)
                throw new InvalidOperationException("A data de validade deve ser futura.");
            link.ExpiresAtUtc = request.ExpiresAtUtc.Value.ToUniversalTime();
        }

        if (request.AllowMultiple.HasValue)
            link.AllowMultiple = request.AllowMultiple.Value;

        if (request.MaxFiles.HasValue)
            link.MaxFiles = link.AllowMultiple ? Math.Clamp(request.MaxFiles.Value, 1, 100) : 1;

        if (request.MaxFileSizeBytes.HasValue)
        {
            if (request.MaxFileSizeBytes.Value <= 0)
                throw new InvalidOperationException("Os limites de tamanho devem ser maiores que zero.");
            link.MaxFileSizeBytes = request.MaxFileSizeBytes.Value;
        }

        if (request.MaxTotalSizeBytes.HasValue)
        {
            if (request.MaxTotalSizeBytes.Value <= 0)
                throw new InvalidOperationException("Os limites de tamanho devem ser maiores que zero.");
            link.MaxTotalSizeBytes = request.MaxTotalSizeBytes.Value;
        }

        // Mesma normalizacao usada na criacao (helper existente).
        if (request.AllowedExtensions is not null)
            link.AllowedExtensionsJson = JsonSerializer.Serialize(FileValidationHelper.NormalizeExtensions(request.AllowedExtensions));

        if (request.AllowedMimeTypes is not null)
        {
            var mimes = request.AllowedMimeTypes
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim().ToLowerInvariant())
                .Distinct()
                .ToArray();
            link.AllowedMimeTypesJson = JsonSerializer.Serialize(mimes);
        }

        if (request.FileRetentionDays.HasValue)
            link.FileRetentionDays = request.FileRetentionDays.Value > 0 ? request.FileRetentionDays.Value : null;

        if (request.NotifyOnUpload.HasValue)
            link.NotifyOnUpload = request.NotifyOnUpload.Value;

        if (request.RecipientEmail is not null)
        {
            link.RecipientEmail = NormalizeAndValidateRecipientEmail(request.RecipientEmail);
            link.OtpCodeHash = null;
            link.OtpExpiresAtUtc = null;
        }

        if (request.PasscodeMode.HasValue)
            link.PasscodeMode = request.PasscodeMode.Value;

        if (request.RequirePasscode.HasValue)
        {
            link.RequirePasscode = request.RequirePasscode.Value;
            if (!link.RequirePasscode)
            {
                link.PasscodeHash = null;
                link.OtpCodeHash = null;
                link.OtpExpiresAtUtc = null;
                link.FailedPasscodeAttempts = 0;
                link.LockedUntilUtc = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Passcode))
        {
            link.PasscodeHash = HashPasscode(request.Passcode);
            link.FailedPasscodeAttempts = 0;
            link.LockedUntilUtc = null;
        }

        if (link.RequirePasscode)
        {
            if (link.PasscodeMode == FileLinkPasscodeMode.EmailOtp)
            {
                if (string.IsNullOrWhiteSpace(link.RecipientEmail))
                    throw new InvalidOperationException("Informe o e-mail do destinatário para usar código temporário (OTP) por e-mail.");
            }
            else if (string.IsNullOrWhiteSpace(link.PasscodeHash))
            {
                throw new InvalidOperationException("Informe a contra-senha quando a proteção por senha estiver habilitada.");
            }
        }

        await db.SaveChangesAsync(ct);

        await LogLinkEventAsync("upload_link_updated", shareLinkId: null, uploadLinkId: link.Id, actor,
            new
            {
                title = link.Title,
                expiresAtUtc = link.ExpiresAtUtc,
                maxFiles = link.MaxFiles,
                allowMultiple = link.AllowMultiple,
                requirePasscode = link.RequirePasscode,
            }, ct);

        return await MapUploadLinkDtoAsync(link, ct);
    }

    public async Task<FileUploadLinkDto> SetUploadLinkDisabledAsync(
        Guid id,
        bool disabled,
        string? actor,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.FirstOrDefaultAsync(l => l.Id == id, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        if (link.IsRevoked)
            throw new InvalidOperationException("Este link foi revogado e não pode ser desativado ou reativado.");

        link.IsDisabled = disabled;
        link.DisabledAtUtc = disabled ? DateTime.UtcNow : null;
        link.DisabledBy = disabled ? actor : null;
        await db.SaveChangesAsync(ct);

        await LogLinkEventAsync(disabled ? "upload_link_disabled" : "upload_link_enabled",
            shareLinkId: null, uploadLinkId: link.Id, actor, new { title = link.Title }, ct);

        return await MapUploadLinkDtoAsync(link, ct);
    }

    public async Task<SendUploadLinkEmailResponse> SendUploadLinkEmailAsync(
        Guid id,
        string? recipientEmailOverride,
        string? actor,
        string? publicBaseUrl = null,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.FirstOrDefaultAsync(l => l.Id == id, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        if (link.IsRevoked)
            throw new InvalidOperationException("Este link foi revogado e não pode ser enviado por e-mail.");
        if (link.IsDisabled)
            throw new InvalidOperationException("Este link está desativado. Reative-o antes de enviar por e-mail.");
        if (link.ExpiresAtUtc <= DateTime.UtcNow)
            throw new InvalidOperationException("Este link está expirado. Atualize a validade antes de enviar por e-mail.");

        var overrideEmail = NormalizeAndValidateRecipientEmail(recipientEmailOverride);
        var targetEmail = !string.IsNullOrWhiteSpace(overrideEmail) ? overrideEmail : link.RecipientEmail;
        if (string.IsNullOrWhiteSpace(targetEmail))
            throw new InvalidOperationException("Informe o e-mail do destinatário para enviar a notificação.");

        if (!string.IsNullOrWhiteSpace(overrideEmail) &&
            !string.Equals(overrideEmail, link.RecipientEmail, StringComparison.OrdinalIgnoreCase))
        {
            link.RecipientEmail = overrideEmail;
            link.OtpCodeHash = null;
            link.OtpExpiresAtUtc = null;
            await db.SaveChangesAsync(ct);
        }

        var (sent, message) = await SendLinkCreatedEmailAsync(
            isUpload: true,
            shortCode: link.ShortCode,
            title: link.Title,
            description: link.Description,
            recipientEmail: targetEmail,
            requirePasscode: link.RequirePasscode,
            passcodeMode: link.PasscodeMode,
            expiresAtUtc: link.ExpiresAtUtc,
            clientId: link.ClientId,
            siteId: link.SiteId,
            shareLinkId: null,
            uploadLinkId: link.Id,
            publicBaseUrl: publicBaseUrl,
            ct: ct);

        return new SendUploadLinkEmailResponse(sent, message, targetEmail);
    }

    private async Task<FileUploadLinkDto> MapUploadLinkDtoAsync(FileUploadLink link, CancellationToken ct)
    {
        return await Task.FromResult(new FileUploadLinkDto(
            link.Id, link.ShortCode, link.Title, link.Description, link.ClientId, null, link.SiteId, null,
            link.TargetFolderPath, link.RequirePasscode, link.ExpiresAtUtc, link.AllowMultiple,
            link.MaxFiles, link.UploadedFilesCount, link.MaxFileSizeBytes, link.MaxTotalSizeBytes,
            link.UploadedTotalBytes, ParseArray(link.AllowedExtensionsJson), ParseArray(link.AllowedMimeTypesJson),
            link.FileRetentionDays, link.NotifyOnUpload, link.IsRevoked,
            IsExpired: link.ExpiresAtUtc <= DateTime.UtcNow, link.CreatedBy, link.CreatedAt, link.TicketId,
            link.IsDisabled, link.RecipientEmail, link.PasscodeMode));
    }

    public async Task<(Guid? ClientId, Guid? SiteId)?> GetUploadLinkScopeAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.FileUploadLinks.AsNoTracking()
            .Where(l => l.Id == id)
            .Select(l => new { l.ClientId, l.SiteId })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : (row.ClientId, row.SiteId);
    }

    // ── Public: Share Links ──────────────────────────────────────────────────

    public async Task<PublicShareInfoDto> GetPublicShareInfoAsync(
        string shortCode,
        string? sessionToken,
        CancellationToken ct = default)
    {
        var link = await db.FileShareLinks
            .AsNoTracking()
            .Include(l => l.Items)
            .ThenInclude(i => i.ManagedFile)
            .FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de compartilhamento não encontrado.");

        var now = DateTime.UtcNow;
        var isExpired = link.ExpiresAtUtc <= now;
        var isLimitReached = link.MaxDownloads.HasValue && link.DownloadCount >= link.MaxDownloads.Value;
        var isLocked = link.LockedUntilUtc.HasValue && link.LockedUntilUtc.Value > now;
        var unlocked = !link.RequirePasscode || ValidateSessionToken(sessionToken, "share", link.ShortCode);

        var files = unlocked && !link.IsRevoked && !link.IsDisabled && !isExpired && !isLimitReached
            ? (!string.IsNullOrWhiteSpace(link.FolderPath)
                ? await ResolveDynamicFolderFilesAsync(link, ct)
                : link.Items
                    .Where(i => i.ManagedFile is not null && i.ManagedFile.DeletedAt == null && i.ManagedFile.IsActive)
                    .Select(i => ManagedFileService.ToSummary(i.ManagedFile!))
                    .ToArray())
            : Array.Empty<ManagedFileSummaryDto>();

        return new PublicShareInfoDto(
            link.ShortCode, link.Title, link.Message, link.RequirePasscode, unlocked,
            isExpired, link.IsRevoked, isLimitReached, isLocked, link.LockedUntilUtc,
            link.ExpiresAtUtc, link.MaxDownloads, link.DownloadCount, files, link.FolderPath, link.IsDisabled,
            link.PasscodeMode, !string.IsNullOrWhiteSpace(link.RecipientEmail));
    }

    public async Task<RequestLinkOtpResponse> RequestShareOtpAsync(
        string shortCode,
        string email,
        string? ip,
        string? userAgent,
        CancellationToken ct = default)
    {
        var link = await db.FileShareLinks.FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de compartilhamento não encontrado.");

        var now = DateTime.UtcNow;
        if (link.IsRevoked || link.IsDisabled || link.ExpiresAtUtc <= now)
            return new RequestLinkOtpResponse(false, 0, 0, null, "Este link expirou, foi revogado ou está desativado.");
        if (link.LockedUntilUtc.HasValue && link.LockedUntilUtc.Value > now)
            return new RequestLinkOtpResponse(false, 0, 0, null, "Muitas tentativas inválidas. Tente novamente mais tarde.");
        if (!link.RequirePasscode || link.PasscodeMode != FileLinkPasscodeMode.EmailOtp)
            return new RequestLinkOtpResponse(false, 0, 0, null, "Este link não utiliza verificação por código via e-mail.");

        var normalizedEmail = NormalizeEmailForOtpCheck(email);
        if (normalizedEmail is null)
            return new RequestLinkOtpResponse(false, 0, 0, null, "Informe um e-mail válido.");

        if (string.IsNullOrWhiteSpace(link.RecipientEmail)
            || !string.Equals(normalizedEmail, link.RecipientEmail, StringComparison.OrdinalIgnoreCase))
        {
            db.FileAccessLogs.Add(new FileAccessLog
            {
                Id = IdGenerator.NewId(),
                EventType = "share_otp_email_mismatch",
                ShareLinkId = link.Id,
                ClientIp = ip,
                UserAgent = userAgent,
                CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
            return new RequestLinkOtpResponse(
                true,
                (int)OtpTtl.TotalSeconds,
                (int)OtpResendCooldown.TotalSeconds,
                "Se o e-mail informado estiver autorizado para este link, enviamos um código de verificação válido por 5 minutos.");
        }

        if (link.OtpLastSentAtUtc.HasValue && now - link.OtpLastSentAtUtc.Value < OtpResendCooldown)
        {
            var remaining = (int)Math.Ceiling((OtpResendCooldown - (now - link.OtpLastSentAtUtc.Value)).TotalSeconds);
            return new RequestLinkOtpResponse(false, 0, remaining, null, $"Aguarde {remaining}s para solicitar um novo código.");
        }

        var code = GenerateOtpCode();
        var (sent, error, transport) = await SendOtpEmailAsync(
            isUpload: false,
            title: link.Title,
            recipientEmail: link.RecipientEmail,
            code: code,
            clientId: link.ClientId,
            siteId: link.SiteId,
            ct: ct);

        if (sent)
        {
            link.OtpCodeHash = HashPasscode(code);
            link.OtpExpiresAtUtc = now.Add(OtpTtl);
            link.OtpLastSentAtUtc = now;
        }

        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = sent ? "share_otp_sent" : "share_otp_send_failed",
            ShareLinkId = link.Id,
            ClientIp = ip,
            UserAgent = userAgent,
            DetailsJson = JsonSerializer.Serialize(new { transport, error }),
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);

        if (!sent)
            return new RequestLinkOtpResponse(false, 0, 0, null, error ?? "Não foi possível enviar o código por e-mail.");

        return new RequestLinkOtpResponse(
            true,
            (int)OtpTtl.TotalSeconds,
            (int)OtpResendCooldown.TotalSeconds,
            "Se o e-mail informado estiver autorizado para este link, enviamos um código de verificação válido por 5 minutos.");
    }

    public async Task<VerifyPasscodeResponse> VerifySharePasscodeAsync(
        string shortCode,
        string passcode,
        string? ip,
        string? userAgent,
        CancellationToken ct = default,
        string? email = null)
    {
        var link = await db.FileShareLinks.FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de compartilhamento não encontrado.");

        var now = DateTime.UtcNow;
        if (link.IsRevoked || link.IsDisabled || link.ExpiresAtUtc <= now)
            return new VerifyPasscodeResponse(false, null, null, "Este link expirou, foi revogado ou está desativado.");

        if (link.LockedUntilUtc.HasValue && link.LockedUntilUtc.Value > now)
            return new VerifyPasscodeResponse(false, null, null, "Muitas tentativas inválidas. Tente novamente mais tarde.");

        if (!link.RequirePasscode)
        {
            var exp = now.Add(PasscodeSessionTtl);
            return new VerifyPasscodeResponse(true, CreateSessionToken("share", link.ShortCode, exp), exp, null);
        }

        string? errorMsg;
        if (link.PasscodeMode == FileLinkPasscodeMode.EmailOtp)
        {
            errorMsg = ValidateEmailOtpAttempt(email, passcode, link.RecipientEmail, link.OtpCodeHash, link.OtpExpiresAtUtc, now);
        }
        else
        {
            errorMsg = VerifyPasscodeHash(passcode, link.PasscodeHash) ? null : "Contra-senha inválida.";
        }

        if (errorMsg is not null)
        {
            link.FailedPasscodeAttempts++;
            if (link.FailedPasscodeAttempts >= MaxFailedPasscodeAttempts)
            {
                link.LockedUntilUtc = now.Add(LockoutDuration);
                link.FailedPasscodeAttempts = 0;
            }
            db.FileAccessLogs.Add(new FileAccessLog
            {
                Id = IdGenerator.NewId(),
                EventType = "share_passcode_fail",
                ShareLinkId = link.Id,
                ClientIp = ip,
                UserAgent = userAgent,
                CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
            return new VerifyPasscodeResponse(false, null, null, errorMsg);
        }

        link.FailedPasscodeAttempts = 0;
        link.LockedUntilUtc = null;
        if (link.PasscodeMode == FileLinkPasscodeMode.EmailOtp)
        {
            link.OtpCodeHash = null;
            link.OtpExpiresAtUtc = null;
        }
        await db.SaveChangesAsync(ct);

        var expiresAt = now.Add(PasscodeSessionTtl);
        return new VerifyPasscodeResponse(true, CreateSessionToken("share", link.ShortCode, expiresAt), expiresAt, null);
    }

    public async Task<PresignedDownloadResponse> DownloadShareFileAsync(
        string shortCode,
        Guid fileId,
        string? sessionToken,
        string? ip,
        string? userAgent,
        CancellationToken ct = default)
    {
        var link = await db.FileShareLinks
            .Include(l => l.Items)
            .ThenInclude(i => i.ManagedFile)
            .FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de compartilhamento não encontrado.");

        var now = DateTime.UtcNow;
        if (link.IsRevoked)
            throw new InvalidOperationException("Este link foi revogado.");
        if (link.IsDisabled)
            throw new InvalidOperationException("Este link está desativado.");
        if (link.ExpiresAtUtc <= now)
            throw new InvalidOperationException("Este link expirou.");
        if (link.MaxDownloads.HasValue && link.DownloadCount >= link.MaxDownloads.Value)
            throw new InvalidOperationException("O limite máximo de downloads deste link foi atingido.");
        if (link.RequirePasscode && !ValidateSessionToken(sessionToken, "share", link.ShortCode))
            throw new UnauthorizedAccessException("Contra-senha necessária ou sessão expirada.");

        ManagedFile? file;
        if (!string.IsNullOrWhiteSpace(link.FolderPath))
        {
            var folderFiles = await ResolveDynamicFolderFilesAsync(link, ct);
            if (!folderFiles.Any(f => f.Id == fileId))
                throw new FileNotFoundException("Arquivo não pertence a esta pasta compartilhada.");

            file = await db.ManagedFiles.FirstOrDefaultAsync(f => f.Id == fileId && f.DeletedAt == null && f.IsActive, ct);
        }
        else
        {
            var item = link.Items.FirstOrDefault(i => i.ManagedFileId == fileId)
                ?? throw new FileNotFoundException("Arquivo não pertence a este link.");
            file = item.ManagedFile;
        }

        if (file is null || file.DeletedAt != null || !file.IsActive)
            throw new FileNotFoundException("Arquivo indisponível.");

        var storage = await storageFactory.CreateObjectStorageServiceAsync(ct);
        var url = await storage.GetPresignedDownloadUrlAsync(
            file.StorageObjectKey, DownloadUrlTtl, file.FileName, null, ct);

        link.DownloadCount++;
        file.DownloadCount++;
        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = "share_download",
            ManagedFileId = file.Id,
            ShareLinkId = link.Id,
            ClientIp = ip,
            UserAgent = userAgent,
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);

        return new PresignedDownloadResponse(url, file.FileName, file.SizeBytes, file.Sha256, (int)DownloadUrlTtl.TotalSeconds);
    }

    // ── Public: Upload Links (File Drop) ─────────────────────────────────────

    private async Task<IReadOnlyList<ManagedFileSummaryDto>> ResolveDynamicFolderFilesAsync(
        FileShareLink link,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(link.FolderPath))
            return Array.Empty<ManagedFileSummaryDto>();

        var now = DateTime.UtcNow;
        var normFolder = FileValidationHelper.NormalizeFolderPath(link.FolderPath);
        var folderPrefix = normFolder + "/";

        var query = db.ManagedFiles.AsNoTracking()
            .Where(f => f.DeletedAt == null
                        && f.IsActive
                        && (f.ExpiresAtUtc == null || f.ExpiresAtUtc > now));

        if (link.FolderScope.HasValue)
        {
            query = query.Where(f => f.Scope == link.FolderScope.Value);
            if (link.FolderScope.Value == FileScope.Client)
                query = query.Where(f => f.ClientId == link.ClientId);
            else if (link.FolderScope.Value == FileScope.Site)
                query = query.Where(f => f.SiteId == link.SiteId);
        }

        var candidates = await query.OrderBy(f => f.Name).ToListAsync(ct);
        return candidates
            .Where(f =>
            {
                var fp = FileValidationHelper.NormalizeFolderPath(f.FolderPath);
                return string.Equals(fp, normFolder, StringComparison.OrdinalIgnoreCase)
                       || fp.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase);
            })
            .Select(ManagedFileService.ToSummary)
            .ToArray();
    }

    public async Task<PublicUploadInfoDto> GetPublicUploadInfoAsync(
        string shortCode,
        string? sessionToken,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        var now = DateTime.UtcNow;
        var isExpired = link.ExpiresAtUtc <= now;
        var remainingFiles = Math.Max(0, link.MaxFiles - link.UploadedFilesCount);
        var remainingBytes = Math.Max(0L, link.MaxTotalSizeBytes - link.UploadedTotalBytes);
        var isQuotaReached = remainingFiles <= 0 || remainingBytes <= 0;
        var isLocked = link.LockedUntilUtc.HasValue && link.LockedUntilUtc.Value > now;
        var unlocked = !link.RequirePasscode || ValidateSessionToken(sessionToken, "upload", link.ShortCode);

        return new PublicUploadInfoDto(
            link.ShortCode, link.Title, link.Description, link.RequirePasscode, unlocked,
            isExpired, link.IsRevoked, isQuotaReached, isLocked, link.LockedUntilUtc,
            link.ExpiresAtUtc, link.AllowMultiple, link.MaxFiles, link.UploadedFilesCount,
            remainingFiles, link.MaxFileSizeBytes, link.MaxTotalSizeBytes,
            link.UploadedTotalBytes, remainingBytes,
            ParseArray(link.AllowedExtensionsJson),
            ParseArray(link.AllowedMimeTypesJson),
            link.IsDisabled,
            link.PasscodeMode,
            !string.IsNullOrWhiteSpace(link.RecipientEmail));
    }

    public async Task<RequestLinkOtpResponse> RequestUploadOtpAsync(
        string shortCode,
        string email,
        string? ip,
        string? userAgent,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        var now = DateTime.UtcNow;
        if (link.IsRevoked || link.IsDisabled || link.ExpiresAtUtc <= now)
            return new RequestLinkOtpResponse(false, 0, 0, null, "Este link expirou, foi revogado ou está desativado.");
        if (link.LockedUntilUtc.HasValue && link.LockedUntilUtc.Value > now)
            return new RequestLinkOtpResponse(false, 0, 0, null, "Muitas tentativas inválidas. Tente novamente mais tarde.");
        if (!link.RequirePasscode || link.PasscodeMode != FileLinkPasscodeMode.EmailOtp)
            return new RequestLinkOtpResponse(false, 0, 0, null, "Este link não utiliza verificação por código via e-mail.");

        var normalizedEmail = NormalizeEmailForOtpCheck(email);
        if (normalizedEmail is null)
            return new RequestLinkOtpResponse(false, 0, 0, null, "Informe um e-mail válido.");

        if (string.IsNullOrWhiteSpace(link.RecipientEmail)
            || !string.Equals(normalizedEmail, link.RecipientEmail, StringComparison.OrdinalIgnoreCase))
        {
            db.FileAccessLogs.Add(new FileAccessLog
            {
                Id = IdGenerator.NewId(),
                EventType = "upload_otp_email_mismatch",
                UploadLinkId = link.Id,
                ClientIp = ip,
                UserAgent = userAgent,
                CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
            return new RequestLinkOtpResponse(
                true,
                (int)OtpTtl.TotalSeconds,
                (int)OtpResendCooldown.TotalSeconds,
                "Se o e-mail informado estiver autorizado para este link, enviamos um código de verificação válido por 5 minutos.");
        }

        if (link.OtpLastSentAtUtc.HasValue && now - link.OtpLastSentAtUtc.Value < OtpResendCooldown)
        {
            var remaining = (int)Math.Ceiling((OtpResendCooldown - (now - link.OtpLastSentAtUtc.Value)).TotalSeconds);
            return new RequestLinkOtpResponse(false, 0, remaining, null, $"Aguarde {remaining}s para solicitar um novo código.");
        }

        var code = GenerateOtpCode();
        var (sent, error, transport) = await SendOtpEmailAsync(
            isUpload: true,
            title: link.Title,
            recipientEmail: link.RecipientEmail,
            code: code,
            clientId: link.ClientId,
            siteId: link.SiteId,
            ct: ct);

        if (sent)
        {
            link.OtpCodeHash = HashPasscode(code);
            link.OtpExpiresAtUtc = now.Add(OtpTtl);
            link.OtpLastSentAtUtc = now;
        }

        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = sent ? "upload_otp_sent" : "upload_otp_send_failed",
            UploadLinkId = link.Id,
            ClientIp = ip,
            UserAgent = userAgent,
            DetailsJson = JsonSerializer.Serialize(new { transport, error }),
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);

        if (!sent)
            return new RequestLinkOtpResponse(false, 0, 0, null, error ?? "Não foi possível enviar o código por e-mail.");

        return new RequestLinkOtpResponse(
            true,
            (int)OtpTtl.TotalSeconds,
            (int)OtpResendCooldown.TotalSeconds,
            "Se o e-mail informado estiver autorizado para este link, enviamos um código de verificação válido por 5 minutos.");
    }

    public async Task<VerifyPasscodeResponse> VerifyUploadPasscodeAsync(
        string shortCode,
        string passcode,
        string? ip,
        string? userAgent,
        CancellationToken ct = default,
        string? email = null)
    {
        var link = await db.FileUploadLinks.FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        var now = DateTime.UtcNow;
        if (link.IsRevoked || link.IsDisabled || link.ExpiresAtUtc <= now)
            return new VerifyPasscodeResponse(false, null, null, "Este link expirou, foi revogado ou está desativado.");

        if (link.LockedUntilUtc.HasValue && link.LockedUntilUtc.Value > now)
            return new VerifyPasscodeResponse(false, null, null, "Muitas tentativas inválidas. Tente novamente mais tarde.");

        if (!link.RequirePasscode)
        {
            var exp = now.Add(PasscodeSessionTtl);
            return new VerifyPasscodeResponse(true, CreateSessionToken("upload", link.ShortCode, exp), exp, null);
        }

        string? errorMsg;
        if (link.PasscodeMode == FileLinkPasscodeMode.EmailOtp)
        {
            errorMsg = ValidateEmailOtpAttempt(email, passcode, link.RecipientEmail, link.OtpCodeHash, link.OtpExpiresAtUtc, now);
        }
        else
        {
            errorMsg = VerifyPasscodeHash(passcode, link.PasscodeHash) ? null : "Contra-senha inválida.";
        }

        if (errorMsg is not null)
        {
            link.FailedPasscodeAttempts++;
            if (link.FailedPasscodeAttempts >= MaxFailedPasscodeAttempts)
            {
                link.LockedUntilUtc = now.Add(LockoutDuration);
                link.FailedPasscodeAttempts = 0;
            }
            db.FileAccessLogs.Add(new FileAccessLog
            {
                Id = IdGenerator.NewId(),
                EventType = "upload_passcode_fail",
                UploadLinkId = link.Id,
                ClientIp = ip,
                UserAgent = userAgent,
                CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
            return new VerifyPasscodeResponse(false, null, null, errorMsg);
        }

        link.FailedPasscodeAttempts = 0;
        link.LockedUntilUtc = null;
        if (link.PasscodeMode == FileLinkPasscodeMode.EmailOtp)
        {
            link.OtpCodeHash = null;
            link.OtpExpiresAtUtc = null;
        }
        await db.SaveChangesAsync(ct);

        var expiresAt = now.Add(PasscodeSessionTtl);
        return new VerifyPasscodeResponse(true, CreateSessionToken("upload", link.ShortCode, expiresAt), expiresAt, null);
    }

    public async Task<InitiatePublicUploadResponse> InitiatePublicUploadAsync(
        string shortCode,
        InitiatePublicUploadRequest request,
        string? sessionToken,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        ValidateUploadLinkAccess(link, sessionToken);

        if (request.SizeBytes <= 0)
            throw new InvalidOperationException("O tamanho do arquivo deve ser maior que zero.");
        if (link.UploadedFilesCount >= link.MaxFiles)
            throw new InvalidOperationException("A quantidade máxima de arquivos para este link foi atingida.");
        if (request.SizeBytes > link.MaxFileSizeBytes)
            throw new InvalidOperationException($"Arquivo excede o limite máximo permitido por arquivo ({link.MaxFileSizeBytes} bytes).");
        if (link.UploadedTotalBytes + request.SizeBytes > link.MaxTotalSizeBytes)
            throw new InvalidOperationException("O envio excede a cota total restante deste link.");

        var safeName = FileValidationHelper.SanitizeFileName(request.FileName);
        var contentType = string.IsNullOrWhiteSpace(request.ContentType)
            ? "application/octet-stream"
            : request.ContentType.Trim();

        var allowedExts = ParseArray(link.AllowedExtensionsJson);
        var allowedMimes = ParseArray(link.AllowedMimeTypesJson);
        var (allowed, reason) = FileValidationHelper.ValidateFileType(safeName, contentType, allowedExts, allowedMimes);
        if (!allowed)
            throw new InvalidOperationException(reason!);

        var fileId = IdGenerator.NewId();
        var objectKey = $"client-uploads/{link.Id:N}/{fileId:N}/{safeName}";
        var storage = await storageFactory.CreateObjectStorageServiceAsync(ct);

        if (request.SizeBytes <= MultipartThresholdBytes)
        {
            var uploadUrl = await storage.GetPresignedUploadUrlAsync(
                objectKey, UploadUrlTtlMinutes, contentType, request.SizeBytes, ct);

            return new InitiatePublicUploadResponse(
                fileId, objectKey, "single", uploadUrl, null, PartSizeBytes, UploadUrlTtlMinutes);
        }

        var uploadId = await storage.CreateMultipartUploadAsync(objectKey, contentType, ct);
        return new InitiatePublicUploadResponse(
            fileId, objectKey, "multipart", null, uploadId, PartSizeBytes, UploadUrlTtlMinutes);
    }

    public async Task<MultipartUploadPartUrlDto> GetPublicUploadPartUrlAsync(
        string shortCode,
        string objectKey,
        string uploadId,
        int partNumber,
        string? sessionToken,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        ValidateUploadLinkAccess(link, sessionToken);
        var expectedRoot = $"client-uploads/{link.Id:N}/";
        if (string.IsNullOrWhiteSpace(objectKey) || !objectKey.StartsWith(expectedRoot, StringComparison.Ordinal))
            throw new InvalidOperationException("ObjectKey inválido para este link.");
        if (partNumber is < 1 or > 10_000)
            throw new InvalidOperationException($"Número de parte inválido: {partNumber}.");

        var storage = await storageFactory.CreateObjectStorageServiceAsync(ct);
        var url = await storage.GetPresignedUploadPartUrlAsync(
            objectKey, uploadId, partNumber, UploadUrlTtlMinutes, ct);

        return new MultipartUploadPartUrlDto(partNumber, url, UploadUrlTtlMinutes * 60);
    }

    public async Task<ManagedFileSummaryDto> CompletePublicUploadAsync(
        string shortCode,
        CompletePublicUploadRequest request,
        string? sessionToken,
        string? ip,
        string? userAgent,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        ValidateUploadLinkAccess(link, sessionToken);

        var safeName = FileValidationHelper.SanitizeFileName(request.FileName);
        var expectedPrefix = $"client-uploads/{link.Id:N}/{request.FileId:N}/";
        if (string.IsNullOrWhiteSpace(request.ObjectKey)
            || !request.ObjectKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ObjectKey não pertence a este link de upload.");
        }

        var storage = await storageFactory.CreateObjectStorageServiceAsync(ct);
        if (!string.IsNullOrWhiteSpace(request.UploadId))
        {
            if (request.Parts is null || request.Parts.Count == 0)
                throw new InvalidOperationException("Partes do upload multipart são obrigatórias.");

            var orderedParts = request.Parts
                .OrderBy(p => p.PartNumber)
                .Select(p => new MultipartUploadPart(p.PartNumber, p.ETag, p.SizeBytes))
                .ToArray();

            try
            {
                await storage.CompleteMultipartUploadAsync(request.ObjectKey, request.UploadId, orderedParts, ct);
            }
            catch (Exception ex)
            {
                if (!await storage.ExistsAsync(request.ObjectKey, ct))
                    throw;
                logger.LogWarning(ex, "Complete multipart público reapresentado para {ObjectKey}.", request.ObjectKey);
            }
        }

        var metadata = await storage.GetMetadataAsync(request.ObjectKey, ct)
            ?? throw new InvalidOperationException("Arquivo ainda não encontrado no object storage.");

        // Segurança: valida o tamanho REAL no S3 após o upload. Se violar os limites,
        // apaga imediatamente do bucket e registra tentativa rejeitada.
        var actualSize = metadata.SizeBytes;
        if (actualSize <= 0
            || actualSize > link.MaxFileSizeBytes
            || link.UploadedFilesCount >= link.MaxFiles
            || link.UploadedTotalBytes + actualSize > link.MaxTotalSizeBytes)
        {
            try { await storage.DeleteAsync(request.ObjectKey, ct); }
            catch (Exception ex) { logger.LogWarning(ex, "Falha ao remover upload excedente {ObjectKey}.", request.ObjectKey); }

            db.FileAccessLogs.Add(new FileAccessLog
            {
                Id = IdGenerator.NewId(),
                EventType = "upload_rejected",
                UploadLinkId = link.Id,
                ClientIp = ip,
                UserAgent = userAgent,
                DetailsJson = JsonSerializer.Serialize(new { fileName = safeName, actualSize, maxFileSize = link.MaxFileSizeBytes }),
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);

            throw new InvalidOperationException("Tamanho real do arquivo ou cota do link excedida. O arquivo foi descartado.");
        }

        var now = DateTime.UtcNow;
        var scope = link.SiteId.HasValue ? FileScope.Site
            : link.ClientId.HasValue ? FileScope.Client
            : FileScope.Global;

        var entity = new ManagedFile
        {
            Id = request.FileId,
            Name = safeName,
            FileName = safeName,
            Description = $"Enviado via link: {link.Title}",
            Category = "Recebidos",
            FolderPath = link.TargetFolderPath,
            TagsJson = "[\"client-upload\"]",
            Scope = scope,
            ClientId = link.ClientId,
            SiteId = link.SiteId,
            Visibility = FileVisibility.Private,
            Source = FileSource.ClientUploadLink,
            SourceUploadLinkId = link.Id,
            StorageObjectKey = request.ObjectKey,
            StorageBucket = metadata.Bucket,
            ContentType = string.IsNullOrWhiteSpace(request.ContentType) ? metadata.ContentType : request.ContentType.Trim(),
            SizeBytes = actualSize,
            Sha256 = NormalizeSha256(request.Sha256),
            IsActive = true,
            ExpiresAtUtc = link.FileRetentionDays.HasValue ? now.AddDays(link.FileRetentionDays.Value) : null,
            CreatedBy = $"upload-link:{link.ShortCode}",
            CreatedAt = now,
            UpdatedAt = now
        };

        link.UploadedFilesCount++;
        link.UploadedTotalBytes += actualSize;

        db.ManagedFiles.Add(entity);
        if (link.TicketId.HasValue)
        {
            db.Attachments.Add(new Attachment
            {
                Id = IdGenerator.NewId(),
                EntityType = "Ticket",
                EntityId = link.TicketId.Value,
                ClientId = link.ClientId,
                FileName = safeName,
                Description = $"Enviado via link externo: {link.Title}",
                StorageObjectKey = request.ObjectKey,
                StorageBucket = metadata.Bucket,
                ContentType = entity.ContentType,
                SizeBytes = actualSize,
                StorageChecksum = entity.Sha256 ?? metadata.Checksum,
                StorageProviderType = (int)metadata.StorageProvider,
                UploadedBy = $"upload-link:{link.ShortCode}",
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = IdGenerator.NewId(),
            EventType = "upload_completed",
            ManagedFileId = entity.Id,
            UploadLinkId = link.Id,
            ClientIp = ip,
            UserAgent = userAgent,
            DetailsJson = JsonSerializer.Serialize(new { fileName = safeName, sizeBytes = actualSize }),
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);

        if (link.NotifyOnUpload && notificationService is not null)
            await NotifyUploadCompletedAsync(link, entity, ip, ct);

        return ManagedFileService.ToSummary(entity);
    }

    public async Task AbortPublicUploadAsync(
        string shortCode,
        string objectKey,
        string uploadId,
        string? sessionToken,
        CancellationToken ct = default)
    {
        var link = await db.FileUploadLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.ShortCode == shortCode, ct)
            ?? throw new FileNotFoundException("Link de upload não encontrado.");

        ValidateUploadLinkAccess(link, sessionToken);
        var expectedRoot = $"client-uploads/{link.Id:N}/";
        if (string.IsNullOrWhiteSpace(objectKey) || !objectKey.StartsWith(expectedRoot, StringComparison.Ordinal))
            throw new InvalidOperationException("ObjectKey inválido para este link.");

        var storage = await storageFactory.CreateObjectStorageServiceAsync(ct);
        await storage.AbortMultipartUploadAsync(objectKey, uploadId, ct);
    }

    // ── Helpers internos ─────────────────────────────────────────────────────

    private void ValidateUploadLinkAccess(FileUploadLink link, string? sessionToken)
    {
        var now = DateTime.UtcNow;
        if (link.IsRevoked)
            throw new InvalidOperationException("Este link de upload foi revogado.");
        if (link.IsDisabled)
            throw new InvalidOperationException("Este link de upload está desativado.");
        if (link.ExpiresAtUtc <= now)
            throw new InvalidOperationException("Este link de upload expirou.");
        if (link.RequirePasscode && !ValidateSessionToken(sessionToken, "upload", link.ShortCode))
            throw new UnauthorizedAccessException("Contra-senha necessária ou sessão expirada.");
    }

    private static string GenerateShortCode()
    {
        Span<byte> bytes = stackalloc byte[12];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static string HashPasscode(string passcode)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passcode),
            salt,
            100_000,
            HashAlgorithmName.SHA256,
            32);
        return $"v1:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    private static bool VerifyPasscodeHash(string passcode, string? stored)
    {
        if (string.IsNullOrWhiteSpace(passcode) || string.IsNullOrWhiteSpace(stored))
            return false;

        var parts = stored.Split(':');
        if (parts.Length != 3 || parts[0] != "v1")
            return false;

        try
        {
            var salt = Convert.FromBase64String(parts[1]);
            var expected = Convert.FromBase64String(parts[2]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(passcode.Trim()),
                salt,
                100_000,
                HashAlgorithmName.SHA256,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    private string CreateSessionToken(string kind, string shortCode, DateTime expiresAtUtc)
    {
        var expUnix = new DateTimeOffset(expiresAtUtc).ToUnixTimeSeconds();
        var payload = $"{kind}|{shortCode}|{expUnix}";
        var sig = SignPayload(payload);
        var raw = $"{payload}|{sig}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private bool ValidateSessionToken(string? token, string expectedKind, string expectedShortCode)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        try
        {
            var padded = token.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            var parts = decoded.Split('|');
            if (parts.Length != 4)
                return false;

            if (!string.Equals(parts[0], expectedKind, StringComparison.Ordinal)
                || !string.Equals(parts[1], expectedShortCode, StringComparison.Ordinal))
            {
                return false;
            }

            if (!long.TryParse(parts[2], out var expUnix))
                return false;
            if (DateTimeOffset.FromUnixTimeSeconds(expUnix) <= DateTimeOffset.UtcNow)
                return false;

            var payload = $"{parts[0]}|{parts[1]}|{parts[2]}";
            var expectedSig = SignPayload(payload);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(parts[3]),
                Encoding.UTF8.GetBytes(expectedSig));
        }
        catch
        {
            return false;
        }
    }

    private string SignPayload(string payload)
    {
        var secret = configuration["Jwt:Secret"]
            ?? configuration["Jwt:Key"]
            ?? configuration["Security:ShareSessionSecret"]
            ?? "discovery-file-share-session-fallback-key";
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes("file-share-session:" + secret));
        var mac = HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(mac);
    }

    private static string[] ParseArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch { return []; }
    }

    private static string? NormalizeSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var clean = value.Trim().ToLowerInvariant();
        return clean.Length == 64 && clean.All(Uri.IsHexDigit) ? clean : null;
    }

    private async Task NotifyUploadCompletedAsync(
        FileUploadLink link,
        ManagedFile file,
        string? ip,
        CancellationToken ct)
    {
        try
        {
            var recipientUserIds = new HashSet<Guid>();

            if (!string.IsNullOrWhiteSpace(link.CreatedBy))
            {
                var actorLower = link.CreatedBy.Trim().ToLowerInvariant();
                var creatorId = await db.Users
                    .AsNoTracking()
                    .Where(u => u.IsActive && (u.Login.ToLower() == actorLower || u.Email.ToLower() == actorLower))
                    .Select(u => (Guid?)u.Id)
                    .FirstOrDefaultAsync(ct);
                if (creatorId.HasValue)
                    recipientUserIds.Add(creatorId.Value);
            }

            string? ticketTitle = null;
            if (link.TicketId.HasValue)
            {
                var ticket = await db.Tickets
                    .AsNoTracking()
                    .Where(t => t.Id == link.TicketId.Value)
                    .Select(t => new { t.AssignedToUserId, t.Title })
                    .FirstOrDefaultAsync(ct);
                if (ticket is not null)
                {
                    ticketTitle = ticket.Title;
                    if (ticket.AssignedToUserId.HasValue)
                        recipientUserIds.Add(ticket.AssignedToUserId.Value);
                }
            }

            const string eventType = "file.upload.completed";
            var topic = link.TicketId.HasValue ? "tickets" : "files";
            var title = link.TicketId.HasValue
                ? $"Arquivo recebido no chamado: {file.FileName}"
                : $"Arquivo recebido via link: {link.Title}";

            var sizeLabel = FormatBytes(file.SizeBytes);
            var messageParts = new List<string>
            {
                $"O arquivo \"{file.FileName}\" ({sizeLabel}) foi enviado através do link \"{link.Title}\"."
            };
            if (!string.IsNullOrWhiteSpace(ticketTitle))
                messageParts.Add($"Chamado: {ticketTitle}.");
            if (!string.IsNullOrWhiteSpace(ip))
                messageParts.Add($"IP de origem: {ip}.");
            var message = string.Join(" ", messageParts);

            var payload = new
            {
                fileId = file.Id,
                fileName = file.FileName,
                sizeBytes = file.SizeBytes,
                uploadLinkId = link.Id,
                shortCode = link.ShortCode,
                linkTitle = link.Title,
                clientId = link.ClientId,
                siteId = link.SiteId,
                ticketId = link.TicketId,
                tab = link.TicketId.HasValue ? "attachments" : (string?)null
            };

            if (recipientUserIds.Count > 0)
            {
                foreach (var userId in recipientUserIds)
                {
                    await notificationService!.PublishAsync(
                        new NotificationPublishRequest(
                            EventType: eventType,
                            Topic: topic,
                            Title: title,
                            Message: message,
                            Severity: NotificationSeverity.Informational,
                            Payload: payload,
                            RecipientUserId: userId,
                            CreatedBy: $"upload-link:{link.ShortCode}"),
                        ct);
                }
            }
            else
            {
                await notificationService!.PublishAsync(
                    new NotificationPublishRequest(
                        EventType: eventType,
                        Topic: topic,
                        Title: title,
                        Message: message,
                        Severity: NotificationSeverity.Informational,
                        Payload: payload,
                        RecipientUserId: null,
                        RecipientKey: link.CreatedBy,
                        CreatedBy: $"upload-link:{link.ShortCode}"),
                    ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao enviar notificação de upload concluído para o link {UploadLinkId}.", link.Id);
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F2} GB";
    }

    private static string? NormalizeAndValidateRecipientEmail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (!EmailSettingsCatalog.IsValidAddress(trimmed))
            throw new InvalidOperationException("E-mail do destinatário inválido.");

        return trimmed.ToLowerInvariant();
    }

    private static string? NormalizeEmailForOtpCheck(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        return EmailSettingsCatalog.IsValidAddress(trimmed) ? trimmed.ToLowerInvariant() : null;
    }

    private static string GenerateOtpCode()
        => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string? ValidateEmailOtpAttempt(
        string? email,
        string passcode,
        string? recipientEmail,
        string? otpCodeHash,
        DateTime? otpExpiresAtUtc,
        DateTime now)
    {
        if (string.IsNullOrWhiteSpace(email))
            return "Informe o e-mail vinculado ao link.";
        if (string.IsNullOrWhiteSpace(recipientEmail)
            || !string.Equals(email.Trim(), recipientEmail, StringComparison.OrdinalIgnoreCase))
        {
            return "E-mail ou código inválido.";
        }
        if (string.IsNullOrWhiteSpace(otpCodeHash) || !otpExpiresAtUtc.HasValue || otpExpiresAtUtc.Value <= now)
            return "Código expirado ou não solicitado. Solicite um novo código.";
        if (string.IsNullOrWhiteSpace(passcode) || !VerifyPasscodeHash(passcode, otpCodeHash))
            return "Código de verificação inválido.";

        return null;
    }

    private async Task<EmailSettings> ResolveEmailSettingsForScopeAsync(
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct)
    {
        if (emailSettingsResolver is null)
            return EmailSettings.Default;
        if (siteId.HasValue)
            return await emailSettingsResolver.ResolveForSiteAsync(siteId.Value, ct);
        if (clientId.HasValue)
            return await emailSettingsResolver.ResolveForClientAsync(clientId.Value, ct);
        return await emailSettingsResolver.ResolveServerAsync(ct);
    }

    private async Task<(bool Sent, string Message)> SendLinkCreatedEmailAsync(
        bool isUpload,
        string shortCode,
        string title,
        string? description,
        string recipientEmail,
        bool requirePasscode,
        FileLinkPasscodeMode passcodeMode,
        DateTime expiresAtUtc,
        Guid? clientId,
        Guid? siteId,
        Guid? shareLinkId,
        Guid? uploadLinkId,
        string? publicBaseUrl,
        CancellationToken ct)
    {
        if (emailSender is null || emailSettingsResolver is null)
            return (false, "Serviço de envio de e-mail indisponível nesta instância.");

        try
        {
            var settings = await ResolveEmailSettingsForScopeAsync(clientId, siteId, ct);
            var route = isUpload ? $"/download/upload/{shortCode}" : $"/download/share/{shortCode}";
            var baseClean = string.IsNullOrWhiteSpace(publicBaseUrl) ? string.Empty : publicBaseUrl.TrimEnd('/');
            var linkUrl = string.IsNullOrEmpty(baseClean) ? route : $"{baseClean}{route}";

            var actionLabel = isUpload ? "enviar arquivos" : "baixar os arquivos";
            var subject = isUpload
                ? $"Solicitação de envio de arquivos: {title}"
                : $"Arquivos compartilhados com você: {title}";

            var securityNote = !requirePasscode
                ? "Este link não exige contra-senha."
                : passcodeMode == FileLinkPasscodeMode.EmailOtp
                    ? "Ao acessar o link, informe seu e-mail para receber um código temporário de verificação (validade de 5 minutos)."
                    : "Este link é protegido por contra-senha informada pelo administrador.";

            var htmlTemplate = """
                <p>Olá,</p>
                <p>Foi criado um link seguro para você <strong>{{actionLabel}}</strong>.</p>
                <p><strong>Título:</strong> {{title}}</p>
                <p>{{description}}</p>
                <p><a href="{{linkUrl}}" style="display:inline-block;padding:10px 18px;background:{{brand.primaryColor}};color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;">Acessar link</a></p>
                <p style="font-size:12px;color:#59636e;">Ou copie e cole no navegador: {{linkUrl}}</p>
                <p style="font-size:12px;color:#59636e;"><strong>Válido até:</strong> {{expiresAt}} (UTC)</p>
                <p style="font-size:12px;color:#59636e;">{{securityNote}}</p>
                """;

            var textTemplate = """
                Olá,
                Foi criado um link seguro para você {{actionLabel}}.

                Título: {{title}}
                {{description}}
                Acesse: {{linkUrl}}
                Válido até: {{expiresAt}} (UTC)
                {{securityNote}}
                """;

            var data = new Dictionary<string, object?>
            {
                ["actionLabel"] = actionLabel,
                ["title"] = title,
                ["description"] = description ?? string.Empty,
                ["linkUrl"] = linkUrl,
                ["expiresAt"] = expiresAtUtc.ToString("dd/MM/yyyy HH:mm"),
                ["securityNote"] = securityNote,
            };

            var branding = configurationResolver is not null
                ? await configurationResolver.GetBrandingSettingsAsync()
                : null;

            var (html, text) = emailTemplateRenderer is not null
                ? emailTemplateRenderer.RenderAsync(new EmailTemplate(subject, htmlTemplate, textTemplate), data, branding, ct)
                : (string.Empty, $"{title}\n{linkUrl}\n{securityNote}");

            var result = await emailSender.SendAsync(
                new EmailMessage(
                    To: recipientEmail,
                    Subject: subject,
                    HtmlBody: string.IsNullOrWhiteSpace(html) ? null : html,
                    TextBody: text,
                    FromAddress: settings.FromAddress,
                    FromName: settings.FromName,
                    ReplyTo: settings.ReplyTo),
                settings,
                ct);

            db.FileAccessLogs.Add(new FileAccessLog
            {
                Id = IdGenerator.NewId(),
                EventType = result.Sent
                    ? (isUpload ? "upload_link_email_sent" : "share_link_email_sent")
                    : (isUpload ? "upload_link_email_failed" : "share_link_email_failed"),
                ShareLinkId = shareLinkId,
                UploadLinkId = uploadLinkId,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    recipientEmail,
                    transport = result.Transport,
                    error = result.Error,
                }),
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);

            if (result.Sent)
            {
                var isFileDrop = string.Equals(result.Transport, "file-drop", StringComparison.OrdinalIgnoreCase);
                return (true, isFileDrop
                    ? "E-mail gravado na caixa de saída (modo arquivo/teste)."
                    : $"E-mail enviado para {recipientEmail}.");
            }

            return (false, result.Error ?? "Falha ao enviar notificação por e-mail.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao enviar e-mail de criação de link para {RecipientEmail}.", recipientEmail);
            return (false, "Não foi possível enviar a notificação por e-mail.");
        }
    }

    private async Task<(bool Sent, string? Error, string? Transport)> SendOtpEmailAsync(
        bool isUpload,
        string title,
        string recipientEmail,
        string code,
        Guid? clientId,
        Guid? siteId,
        CancellationToken ct)
    {
        if (emailSender is null || emailSettingsResolver is null)
            return (false, "Serviço de envio de e-mail indisponível nesta instância.", null);

        try
        {
            var settings = await ResolveEmailSettingsForScopeAsync(clientId, siteId, ct);
            var subject = $"Código de verificação: {title}";

            var htmlTemplate = """
                <p>Olá,</p>
                <p>Use o código abaixo para validar seu acesso ao link <strong>{{title}}</strong> ({{kindLabel}}):</p>
                <p style="font-size:28px;font-weight:700;letter-spacing:6px;padding:12px 16px;background:#f6f8fa;border:1px solid #d1d9e0;border-radius:8px;display:inline-block;margin:8px 0;">{{code}}</p>
                <p style="font-size:12px;color:#59636e;">Este código é válido por <strong>5 minutos</strong> e pode ser usado apenas uma vez.</p>
                """;

            var textTemplate = """
                Olá,
                Use o código abaixo para validar seu acesso ao link "{{title}}" ({{kindLabel}}):

                Código: {{code}}

                Este código é válido por 5 minutos e pode ser usado apenas uma vez.
                """;

            var data = new Dictionary<string, object?>
            {
                ["title"] = title,
                ["kindLabel"] = isUpload ? "Envio de arquivos" : "Download de arquivos",
                ["code"] = code,
            };

            var branding = configurationResolver is not null
                ? await configurationResolver.GetBrandingSettingsAsync()
                : null;

            var (html, text) = emailTemplateRenderer is not null
                ? emailTemplateRenderer.RenderAsync(new EmailTemplate(subject, htmlTemplate, textTemplate), data, branding, ct)
                : (string.Empty, $"Código de verificação ({title}): {code} (válido por 5 minutos)");

            var result = await emailSender.SendAsync(
                new EmailMessage(
                    To: recipientEmail,
                    Subject: subject,
                    HtmlBody: string.IsNullOrWhiteSpace(html) ? null : html,
                    TextBody: text,
                    FromAddress: settings.FromAddress,
                    FromName: settings.FromName,
                    ReplyTo: settings.ReplyTo),
                settings,
                ct);

            if (result.Sent && string.Equals(result.Transport, "file-drop", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Código OTP gravado em file-drop (SMTP real não ocorreu) para {RecipientEmail}. Motivo: {Reason}",
                    recipientEmail,
                    result.FallbackReason ?? "envio desabilitado");
            }

            return (result.Sent, result.Error, result.Transport);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao enviar código OTP para {RecipientEmail}.", recipientEmail);
            return (false, "Não foi possível enviar o código por e-mail.", null);
        }
    }
}
