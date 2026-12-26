using System.Text.Json;

namespace Discovery.Core.ValueObjects;

/// <summary>
/// Configuração IMAP herdável para leitura de respostas de chamados por e-mail.
/// Segredos (usuário/senha) nunca ficam no JSONB — são persistidos nas colunas
/// cifradas (email_inbound_username_encrypted / email_inbound_password_encrypted).
/// </summary>
public sealed record EmailInboundSettings
{
    public bool Enabled { get; init; } = false;
    /// <summary>Quando true (padrão), reaproveita usuário, senha, Reply-To e deriva o host IMAP da conta SMTP geral configurada.</summary>
    public bool UsePrimaryEmailCredentials { get; init; } = true;
    public string? Host { get; init; }
    public int Port { get; init; } = 993;
    public bool UseSsl { get; init; } = true;
    public string MailboxFolder { get; init; } = "INBOX";
    public string? ProcessedFolder { get; init; }
    public int PollIntervalSeconds { get; init; } = 60;
    public int TimeoutSeconds { get; init; } = 30;
    public string? ReplyToAddress { get; init; }
    public bool UseSubAddressing { get; init; } = false;

    // Em memória apenas (nunca persistido no JSONB)
    public string? Username { get; init; }
    public string? Password { get; init; }

    public static EmailInboundSettings Default => new();
}

public sealed record EmailInboundSettingsOverride
{
    public bool? Enabled { get; init; }
    public bool? UsePrimaryEmailCredentials { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    public bool? UseSsl { get; init; }
    public string? MailboxFolder { get; init; }
    public string? ProcessedFolder { get; init; }
    public int? PollIntervalSeconds { get; init; }
    public int? TimeoutSeconds { get; init; }
    public string? ReplyToAddress { get; init; }
    public bool? UseSubAddressing { get; init; }
}

public static class EmailInboundSettingsMerger
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static EmailInboundSettings Merge(EmailInboundSettings? @base, EmailInboundSettingsOverride? ov)
    {
        var b = @base ?? EmailInboundSettings.Default;
        if (ov is null)
            return Normalize(b);

        return Normalize(new EmailInboundSettings
        {
            Enabled = ov.Enabled ?? b.Enabled,
            UsePrimaryEmailCredentials = ov.UsePrimaryEmailCredentials ?? b.UsePrimaryEmailCredentials,
            Host = ov.Host is null ? b.Host : (string.IsNullOrWhiteSpace(ov.Host) ? null : ov.Host.Trim()),
            Port = ov.Port is > 0 ? ov.Port.Value : b.Port,
            UseSsl = ov.UseSsl ?? b.UseSsl,
            MailboxFolder = string.IsNullOrWhiteSpace(ov.MailboxFolder) ? b.MailboxFolder : ov.MailboxFolder.Trim(),
            ProcessedFolder = ov.ProcessedFolder is null ? b.ProcessedFolder : (string.IsNullOrWhiteSpace(ov.ProcessedFolder) ? null : ov.ProcessedFolder.Trim()),
            PollIntervalSeconds = ov.PollIntervalSeconds ?? b.PollIntervalSeconds,
            TimeoutSeconds = ov.TimeoutSeconds ?? b.TimeoutSeconds,
            ReplyToAddress = ov.ReplyToAddress is null ? b.ReplyToAddress : (string.IsNullOrWhiteSpace(ov.ReplyToAddress) ? null : ov.ReplyToAddress.Trim()),
            UseSubAddressing = ov.UseSubAddressing ?? b.UseSubAddressing,
            Username = b.Username,
            Password = b.Password
        });
    }

    public static EmailInboundSettings Normalize(EmailInboundSettings? s)
    {
        var v = s ?? EmailInboundSettings.Default;
        return v with
        {
            Port = v.Port is > 0 and <= 65535 ? v.Port : 993,
            MailboxFolder = string.IsNullOrWhiteSpace(v.MailboxFolder) ? "INBOX" : v.MailboxFolder.Trim(),
            PollIntervalSeconds = Math.Clamp(v.PollIntervalSeconds, 15, 3600),
            TimeoutSeconds = Math.Clamp(v.TimeoutSeconds, 5, 120)
        };
    }

    public static EmailInboundSettingsOverride? ParseOverride(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
            return null;
        try { return JsonSerializer.Deserialize<EmailInboundSettingsOverride>(json, JsonOptions); }
        catch { return null; }
    }

    public static EmailInboundSettings ParseServer(string? json)
        => Merge(EmailInboundSettings.Default, ParseOverride(json));

    public static string? DeriveImapHostFromSmtp(string? smtpHost)
    {
        if (string.IsNullOrWhiteSpace(smtpHost))
            return null;

        var h = smtpHost.Trim().ToLowerInvariant();
        if (h is "smtp.office365.com" or "smtp-mail.outlook.com" or "smtp.live.com")
            return "outlook.office365.com";
        if (h == "smtp.gmail.com" || h == "smtp-relay.gmail.com")
            return "imap.gmail.com";
        if (h == "smtp.mail.yahoo.com")
            return "imap.mail.yahoo.com";
        if (h == "smtp.zoho.com")
            return "imap.zoho.com";
        if (h == "smtp.zoho.com.br")
            return "imap.zoho.com.br";
        if (h.StartsWith("smtp.", StringComparison.Ordinal))
            return "imap." + h[5..];
        if (h.StartsWith("mail.", StringComparison.Ordinal))
            return h;
        return h;
    }

    public static string ToPersistedJson(EmailInboundSettings settings)
    {
        var normalized = Normalize(settings);
        return JsonSerializer.Serialize(new EmailInboundSettingsOverride
        {
            Enabled = normalized.Enabled,
            UsePrimaryEmailCredentials = normalized.UsePrimaryEmailCredentials,
            Host = normalized.Host,
            Port = normalized.Port,
            UseSsl = normalized.UseSsl,
            MailboxFolder = normalized.MailboxFolder,
            ProcessedFolder = normalized.ProcessedFolder,
            PollIntervalSeconds = normalized.PollIntervalSeconds,
            TimeoutSeconds = normalized.TimeoutSeconds,
            ReplyToAddress = normalized.ReplyToAddress,
            UseSubAddressing = normalized.UseSubAddressing
        }, JsonOptions);
    }

    public static string SerializeOverride(EmailInboundSettingsOverride settings)
        => JsonSerializer.Serialize(settings, JsonOptions);
}
