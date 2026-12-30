using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Configurable post-completion delivery pipeline for scheduled reports:
/// - email: attachment, secure_link (FileShareLink), or both, with oversized attachment fallback
/// - webhook: JSON POST signed with X-Discovery-Signature: sha256=&lt;hmac&gt;
/// - audit: every attempt persisted in report_deliveries
/// </summary>
public sealed class ReportDeliveryService(
    DiscoveryDbContext db,
    IServerConfigurationRepository serverConfigurationRepository,
    IObjectStorageProviderFactory storageProviderFactory,
    IEmailSender emailSender,
    IEmailSettingsResolver emailSettingsResolver,
    IHttpClientFactory httpClientFactory,
    IOptions<ReportingOptions> options,
    IConfiguration configuration,
    ILogger<ReportDeliveryService> logger) : IReportDeliveryService
{
    public const string SignatureHeaderName = "X-Discovery-Signature";
    private const int WebhookTimeoutSeconds = 15;
    private const string ShareLinkAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    public static readonly string[] ValidDeliveryModes = ["storage", "email", "webhook"];
    public static readonly string[] ValidEmailDeliveryModes = ["default", "attachment", "secure_link", "both"];
    public static readonly string[] ValidResolvedEmailModes = ["attachment", "secure_link", "both"];

    /// <summary>
    /// Resolves the effective email delivery mode combining the schedule override
    /// with ReportingOptions.DefaultEmailDeliveryMode.
    /// </summary>
    public static string ResolveEmailDeliveryMode(string? scheduleEmailDeliveryMode, string? defaultEmailDeliveryMode)
    {
        var normalizedSchedule = scheduleEmailDeliveryMode?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalizedSchedule) && normalizedSchedule != "default")
        {
            if (ValidResolvedEmailModes.Contains(normalizedSchedule, StringComparer.Ordinal))
                return normalizedSchedule;
        }

        var normalizedDefault = defaultEmailDeliveryMode?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalizedDefault) && ValidResolvedEmailModes.Contains(normalizedDefault, StringComparer.Ordinal))
            return normalizedDefault;

        return "secure_link";
    }

    /// <summary>
    /// Applies the MaxEmailAttachmentMb limit and FallbackToLinkIfOversized policy.
    /// </summary>
    public static EmailAttachmentDecision EvaluateAttachmentPolicy(
        string resolvedMode,
        long? fileSizeBytes,
        int maxEmailAttachmentMb,
        bool fallbackToLinkIfOversized)
    {
        var normalized = ResolveEmailDeliveryMode(resolvedMode, "secure_link");
        var wantsAttachment = normalized is "attachment" or "both";

        if (!wantsAttachment || !fileSizeBytes.HasValue || maxEmailAttachmentMb <= 0)
            return new EmailAttachmentDecision(normalized, FellBackToLink: false, BlockedOversized: false);

        var maxBytes = maxEmailAttachmentMb * 1024L * 1024L;
        if (fileSizeBytes.Value <= maxBytes)
            return new EmailAttachmentDecision(normalized, FellBackToLink: false, BlockedOversized: false);

        if (fallbackToLinkIfOversized)
            return new EmailAttachmentDecision("secure_link", FellBackToLink: true, BlockedOversized: false);

        return new EmailAttachmentDecision(normalized, FellBackToLink: false, BlockedOversized: true);
    }

    /// <summary>
    /// Computes the HMAC-SHA256 webhook signature header value: "sha256=&lt;lowercase hex&gt;".
    /// </summary>
    public static string ComputeWebhookSignature(string payloadJson, string secret)
    {
        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
        var hash = HMACSHA256.HashData(keyBytes, payloadBytes);
        return "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool IsValidEmailAddress(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return false;

        var trimmed = email.Trim();
        if (trimmed.Contains(' ', StringComparison.Ordinal))
            return false;

        return MailAddress.TryCreate(trimmed, out var parsed)
            && string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidWebhookUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        // Bloqueia enderecos loopback e link-local/metadata (protecao basica contra SSRF).
        var host = uri.DnsSafeHost;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return false;

        if (System.Net.IPAddress.TryParse(host, out var ip))
        {
            if (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any))
                return false;

            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254)
                    return false;
            }
            else if (ip.IsIPv6LinkLocal)
            {
                return false;
            }
        }

        return true;
    }

    public async Task DeliverScheduledReportAsync(
        ReportExecution execution,
        ReportTemplate template,
        CancellationToken cancellationToken = default)
    {
        if (!execution.ScheduleId.HasValue)
            return;

        var schedule = await db.ReportSchedules
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == execution.ScheduleId.Value, cancellationToken);

        if (schedule is null)
        {
            logger.LogWarning("ReportSchedule {ScheduleId} not found for execution {ExecutionId}; skipping delivery.",
                execution.ScheduleId.Value, execution.Id);
            return;
        }

        var deliveryMode = (schedule.DeliveryMode ?? "storage").Trim().ToLowerInvariant();
        if (deliveryMode == "storage")
            return;

        var server = await serverConfigurationRepository.GetOrCreateDefaultAsync();
        var effectiveOptions = ReportingOptionsMerger.Merge(server.ReportingSettingsJson, options.Value);

        if (deliveryMode == "email")
        {
            await DeliverByEmailAsync(execution, template, schedule, effectiveOptions, cancellationToken);
        }
        else if (deliveryMode == "webhook")
        {
            await DeliverByWebhookAsync(execution, template, schedule, effectiveOptions, cancellationToken);
        }
        else
        {
            logger.LogWarning("Unknown DeliveryMode '{DeliveryMode}' on schedule {ScheduleId}; skipping delivery.",
                schedule.DeliveryMode, schedule.Id);
        }
    }

    private async Task DeliverByEmailAsync(
        ReportExecution execution,
        ReportTemplate template,
        ReportSchedule schedule,
        ReportingOptions effectiveOptions,
        CancellationToken cancellationToken)
    {
        var recipients = SplitRecipients(schedule.Recipients);
        if (recipients.Count == 0)
        {
            await SaveDeliveryAuditAsync(new ReportDelivery
            {
                Id = IdGenerator.NewId(),
                ExecutionId = execution.Id,
                ScheduleId = schedule.Id,
                Channel = "email",
                Recipient = string.Empty,
                DeliveryMode = ResolveEmailDeliveryMode(schedule.EmailDeliveryMode, effectiveOptions.DefaultEmailDeliveryMode),
                Status = "skipped",
                ErrorMessage = "Nenhum destinatario configurado no agendamento.",
                Attempts = 1,
                CreatedAt = DateTime.UtcNow
            }, cancellationToken);
            return;
        }

        var resolvedMode = ResolveEmailDeliveryMode(schedule.EmailDeliveryMode, effectiveOptions.DefaultEmailDeliveryMode);
        var decision = EvaluateAttachmentPolicy(
            resolvedMode,
            execution.StorageSizeBytes,
            effectiveOptions.MaxEmailAttachmentMb,
            effectiveOptions.FallbackToLinkIfOversized);

        if (decision.BlockedOversized)
        {
            var reason = $"Arquivo ({execution.StorageSizeBytes} bytes) excede o limite de {effectiveOptions.MaxEmailAttachmentMb} MB e FallbackToLinkIfOversized esta desabilitado.";
            foreach (var recipient in recipients)
            {
                await SaveDeliveryAuditAsync(new ReportDelivery
                {
                    Id = IdGenerator.NewId(),
                    ExecutionId = execution.Id,
                    ScheduleId = schedule.Id,
                    Channel = "email",
                    Recipient = recipient,
                    DeliveryMode = decision.EffectiveMode,
                    Status = "failed",
                    ErrorMessage = reason,
                    Attempts = 1,
                    CreatedAt = DateTime.UtcNow
                }, cancellationToken);
            }
            return;
        }

        var needsAttachment = decision.EffectiveMode is "attachment" or "both";
        var needsShareLink = decision.EffectiveMode is "secure_link" or "both";

        EmailAttachment? attachment = null;
        if (needsAttachment && !string.IsNullOrWhiteSpace(execution.StorageObjectKey))
        {
            var fileName = ResolveFileName(execution);
            var storage = await storageProviderFactory.CreateObjectStorageServiceAsync(cancellationToken);
            await using var stream = await storage.DownloadAsync(execution.StorageObjectKey, cancellationToken);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancellationToken);
            attachment = new EmailAttachment(
                fileName,
                string.IsNullOrWhiteSpace(execution.StorageContentType) ? "application/octet-stream" : execution.StorageContentType,
                ms.ToArray());
        }

        FileShareLink? shareLink = null;
        string? shareUrl = null;
        if (needsShareLink && !string.IsNullOrWhiteSpace(execution.StorageObjectKey))
        {
            shareLink = await CreateShareLinkForExecutionAsync(execution, template, effectiveOptions, cancellationToken);
            shareUrl = BuildShareLinkUrl(shareLink.ShortCode);
        }

        var emailSettings = execution.ClientId.HasValue
            ? await emailSettingsResolver.ResolveForClientAsync(execution.ClientId.Value, cancellationToken)
            : await emailSettingsResolver.ResolveServerAsync(cancellationToken);

        var subject = $"Relatorio concluido: {template.Name}";
        var (htmlBody, textBody) = BuildEmailBodies(template, execution, shareUrl, shareLink?.ExpiresAtUtc, attachment?.FileName, decision.FellBackToLink, effectiveOptions.MaxEmailAttachmentMb);

        foreach (var recipient in recipients)
        {
            var now = DateTime.UtcNow;
            var message = new EmailMessage(
                To: recipient,
                Subject: subject,
                HtmlBody: htmlBody,
                TextBody: textBody,
                Attachments: attachment is null ? null : [attachment]);

            EmailSendResult sendResult;
            try
            {
                sendResult = await emailSender.SendAsync(message, emailSettings, cancellationToken);
            }
            catch (Exception ex)
            {
                sendResult = new EmailSendResult(false, null, null, ex.Message, Retryable: true);
            }

            await SaveDeliveryAuditAsync(new ReportDelivery
            {
                Id = IdGenerator.NewId(),
                ExecutionId = execution.Id,
                ScheduleId = schedule.Id,
                Channel = "email",
                Recipient = recipient,
                DeliveryMode = decision.EffectiveMode,
                Status = sendResult.Sent ? "sent" : "failed",
                FileShareLinkId = shareLink?.Id,
                ErrorMessage = sendResult.Sent ? null : Truncate(sendResult.Error, 2000),
                Attempts = 1,
                CreatedAt = now,
                SentAt = sendResult.Sent ? DateTime.UtcNow : null
            }, cancellationToken);
        }
    }

    private async Task DeliverByWebhookAsync(
        ReportExecution execution,
        ReportTemplate template,
        ReportSchedule schedule,
        ReportingOptions effectiveOptions,
        CancellationToken cancellationToken)
    {
        var webhookUrl = schedule.WebhookUrl?.Trim();
        var now = DateTime.UtcNow;

        if (!IsValidWebhookUrl(webhookUrl))
        {
            await SaveDeliveryAuditAsync(new ReportDelivery
            {
                Id = IdGenerator.NewId(),
                ExecutionId = execution.Id,
                ScheduleId = schedule.Id,
                Channel = "webhook",
                Recipient = Truncate(webhookUrl ?? string.Empty, 512) ?? string.Empty,
                DeliveryMode = "webhook",
                Status = "failed",
                ErrorMessage = "URL de webhook ausente ou invalida.",
                Attempts = 1,
                CreatedAt = now
            }, cancellationToken);
            return;
        }

        var payload = new
        {
            eventType = "report.completed",
            executionId = execution.Id,
            scheduleId = schedule.Id,
            templateId = template.Id,
            templateName = template.Name,
            clientId = execution.ClientId,
            format = execution.Format.ToString(),
            rowCount = execution.RowCount,
            sizeBytes = execution.StorageSizeBytes,
            checksum = execution.StorageChecksum,
            finishedAtUtc = execution.FinishedAt ?? now,
            downloadPath = execution.ClientId.HasValue
                ? $"/api/v1/reports/executions/{execution.Id}/download?clientId={execution.ClientId}"
                : $"/api/v1/reports/executions/{execution.Id}/download"
        };

        var payloadJson = JsonSerializer.Serialize(payload);
        var secret = ResolveWebhookSecret();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(WebhookTimeoutSeconds));

        using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrEmpty(secret))
        {
            request.Headers.Add(SignatureHeaderName, ComputeWebhookSignature(payloadJson, secret));
        }

        string status;
        string? errorMessage = null;
        DateTime? sentAt = null;

        try
        {
            var client = httpClientFactory.CreateClient("ReportWebhook");
            using var response = await client.SendAsync(request, cts.Token);
            if (response.IsSuccessStatusCode)
            {
                status = "sent";
                sentAt = DateTime.UtcNow;
            }
            else
            {
                status = "failed";
                errorMessage = $"Webhook retornou HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).";
            }
        }
        catch (Exception ex)
        {
            status = "failed";
            errorMessage = Truncate(ex.Message, 2000);
            logger.LogWarning(ex, "Webhook delivery failed for report execution {ExecutionId} to {WebhookUrl}.",
                execution.Id, webhookUrl);
        }

        await SaveDeliveryAuditAsync(new ReportDelivery
        {
            Id = IdGenerator.NewId(),
            ExecutionId = execution.Id,
            ScheduleId = schedule.Id,
            Channel = "webhook",
            Recipient = Truncate(webhookUrl!, 512) ?? string.Empty,
            DeliveryMode = "webhook",
            Status = status,
            ErrorMessage = errorMessage,
            Attempts = 1,
            CreatedAt = now,
            SentAt = sentAt
        }, cancellationToken);
    }

    private async Task<FileShareLink> CreateShareLinkForExecutionAsync(
        ReportExecution execution,
        ReportTemplate template,
        ReportingOptions effectiveOptions,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var fileName = ResolveFileName(execution);
        var ttlHours = Math.Clamp(effectiveOptions.ShareLinkTtlHours, 1, 8760);

        var managedFile = new ManagedFile
        {
            Id = IdGenerator.NewId(),
            Name = $"{template.Name} ({execution.FinishedAt ?? now:yyyy-MM-dd HH:mm})",
            FileName = fileName,
            Description = $"Relatorio gerado automaticamente (execucao {execution.Id}).",
            Category = "report",
            FolderPath = "/reports",
            Scope = execution.ClientId.HasValue ? FileScope.Client : FileScope.Global,
            ClientId = execution.ClientId,
            Visibility = FileVisibility.Private,
            Source = FileSource.AdminUpload,
            StorageObjectKey = execution.StorageObjectKey!,
            StorageBucket = execution.StorageBucket ?? string.Empty,
            ContentType = string.IsNullOrWhiteSpace(execution.StorageContentType) ? "application/octet-stream" : execution.StorageContentType,
            SizeBytes = execution.StorageSizeBytes ?? 0,
            Sha256 = execution.StorageChecksum,
            IsActive = true,
            ExpiresAtUtc = now.AddHours(ttlHours),
            CreatedBy = "ReportDeliveryService",
            CreatedAt = now,
            UpdatedAt = now
        };

        var shareLink = new FileShareLink
        {
            Id = IdGenerator.NewId(),
            ShortCode = GenerateShortCode(),
            Title = $"Relatorio: {template.Name}",
            Message = $"Link seguro para download do relatorio '{template.Name}'.",
            ClientId = execution.ClientId,
            RequirePasscode = false,
            PasscodeMode = FileLinkPasscodeMode.StaticPasscode,
            ExpiresAtUtc = now.AddHours(ttlHours),
            MaxDownloads = effectiveOptions.ShareLinkMaxDownloads > 0 ? effectiveOptions.ShareLinkMaxDownloads : null,
            CreatedBy = "ReportDeliveryService",
            CreatedAt = now
        };

        shareLink.Items.Add(new FileShareLinkItem
        {
            ShareLinkId = shareLink.Id,
            ManagedFileId = managedFile.Id
        });

        db.ManagedFiles.Add(managedFile);
        db.FileShareLinks.Add(shareLink);
        await db.SaveChangesAsync(cancellationToken);

        return shareLink;
    }

    private string BuildShareLinkUrl(string shortCode)
    {
        var route = $"/download/share/{shortCode}";
        var baseUrl = configuration["Reporting:PublicBaseUrl"]
            ?? configuration["App:PublicBaseUrl"]
            ?? configuration["PublicBaseUrl"]
            ?? configuration["Frontend:Url"];

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            logger.LogWarning("App:PublicBaseUrl / PublicBaseUrl / Frontend:Url is not configured; report share link email will contain a relative path ({Route}).", route);
            return route;
        }

        return $"{baseUrl.TrimEnd('/')}{route}";
    }

    private string? ResolveWebhookSecret()
    {
        var configured = configuration["Reporting:WebhookSecret"]
            ?? configuration["Webhook:Secret"];
        return string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
    }

    private async Task SaveDeliveryAuditAsync(ReportDelivery delivery, CancellationToken cancellationToken)
    {
        db.ReportDeliveries.Add(delivery);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static (string HtmlBody, string TextBody) BuildEmailBodies(
        ReportTemplate template,
        ReportExecution execution,
        string? shareUrl,
        DateTime? shareExpiresAtUtc,
        string? attachmentFileName,
        bool fellBackToLink,
        int maxAttachmentMb)
    {
        var safeName = System.Net.WebUtility.HtmlEncode(template.Name);
        var html = new StringBuilder();
        var text = new StringBuilder();

        html.Append($"<p>Ola,</p><p>O relatorio agendado <strong>{safeName}</strong> foi gerado com sucesso.</p>");
        text.AppendLine("Ola,");
        text.AppendLine($"O relatorio agendado '{template.Name}' foi gerado com sucesso.");

        if (fellBackToLink)
        {
            html.Append($"<p style=\"font-size:12px;color:#59636e;\">O arquivo excedeu o limite de anexo ({maxAttachmentMb} MB) e foi disponibilizado via link seguro.</p>");
            text.AppendLine($"Nota: o arquivo excedeu o limite de anexo ({maxAttachmentMb} MB) e foi disponibilizado via link seguro.");
        }

        if (!string.IsNullOrWhiteSpace(shareUrl))
        {
            var safeUrl = System.Net.WebUtility.HtmlEncode(shareUrl);
            html.Append($"<p><a href=\"{safeUrl}\" style=\"display:inline-block;padding:10px 18px;background:#0f4c81;color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;\">Baixar relatorio</a></p>");
            html.Append($"<p style=\"font-size:12px;color:#59636e;\">Ou copie o link: {safeUrl}</p>");
            text.AppendLine($"Link seguro: {shareUrl}");
            if (shareExpiresAtUtc.HasValue)
            {
                html.Append($"<p style=\"font-size:12px;color:#59636e;\"><strong>Valido ate:</strong> {shareExpiresAtUtc.Value:yyyy-MM-dd HH:mm} UTC</p>");
                text.AppendLine($"Valido ate: {shareExpiresAtUtc.Value:yyyy-MM-dd HH:mm} UTC");
            }
        }

        if (!string.IsNullOrWhiteSpace(attachmentFileName))
        {
            var safeFile = System.Net.WebUtility.HtmlEncode(attachmentFileName);
            html.Append($"<p style=\"font-size:12px;color:#59636e;\">Arquivo em anexo: <strong>{safeFile}</strong></p>");
            text.AppendLine($"Arquivo em anexo: {attachmentFileName}");
        }

        html.Append($"<p style=\"font-size:11px;color:#6e7781;\">Execucao: {execution.Id} | Registros: {execution.RowCount ?? 0}</p>");
        text.AppendLine($"Execucao: {execution.Id} | Registros: {execution.RowCount ?? 0}");

        return (html.ToString(), text.ToString());
    }

    private static IReadOnlyList<string> SplitRecipients(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ResolveFileName(ReportExecution execution)
    {
        if (!string.IsNullOrWhiteSpace(execution.StorageObjectKey))
        {
            var last = execution.StorageObjectKey.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(last))
                return last;
        }

        return $"report-{execution.Id:N}.bin";
    }

    private static string GenerateShortCode(int length = 12)
    {
        Span<byte> bytes = stackalloc byte[length];
        RandomNumberGenerator.Fill(bytes);
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
            chars[i] = ShareLinkAlphabet[bytes[i] % ShareLinkAlphabet.Length];
        return new string(chars);
    }

    private static string? Truncate(string? value, int maxLength)
        => value is null || value.Length <= maxLength ? value : value[..maxLength];
}

public sealed record EmailAttachmentDecision(string EffectiveMode, bool FellBackToLink, bool BlockedOversized);
