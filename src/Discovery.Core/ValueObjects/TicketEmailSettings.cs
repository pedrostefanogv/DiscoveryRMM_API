using System.Text.Json;

namespace Discovery.Core.ValueObjects;

public enum TicketEmailTriggerScope
{
    Never = 0,
    OnlyWithoutAgent = 1,
    SmartAgentFallback = 2,
    Always = 3
}

public enum TicketEmailContentMode
{
    NotificationWithLinkOnly = 0,
    FullUpdateContent = 1,
    AiSummary = 2
}

public enum TicketEmailAiSummaryFallback
{
    NotificationWithLinkOnly = 0,
    FullUpdateContent = 1
}

public enum TicketEmailDeliveryMode
{
    Immediate = 0,
    CoalescedDigest = 1
}

public enum TicketEmailLinkMode
{
    Disabled = 0,
    PortalSso = 1,
    MagicLink = 2
}

public enum TicketEmailInboundSenderPolicy
{
    RequesterAndWatchersOnly = 0,
    SameClientRegisteredUsers = 1
}

public enum TicketEmailAiImportMode
{
    Disabled = 0,
    EnrichOnly = 1,
    CleanAndEnrich = 2
}

/// <summary>
/// Política herdável (Server → Client → Site) de notificações de chamados por
/// e-mail, link seguro de acompanhamento, recebimento por e-mail (IMAP) e
/// análise opcional por IA com proteção contra prompt injection.
/// </summary>
public sealed record TicketEmailSettings
{
    public const string DefaultOutboundSummaryPrompt =
        "Resuma de forma clara, educada e objetiva em português (pt-BR) as atualizações públicas do chamado para o solicitante. " +
        "Destaque o que já foi feito e se alguma ação ou confirmação do usuário é necessária. " +
        "Não exponha detalhes técnicos sensíveis, senhas, tokens, IPs internos ou logs extensos.";

    public const int MaxPromptLength = 2000;

    // Outbound ao solicitante
    public bool NotifyRequesterEnabled { get; init; } = false;
    public TicketEmailTriggerScope TriggerScope { get; init; } = TicketEmailTriggerScope.SmartAgentFallback;
    public int SmartFallbackQuietMinutes { get; init; } = 15;
    public TicketEmailContentMode ContentMode { get; init; } = TicketEmailContentMode.NotificationWithLinkOnly;
    public string? AiOutboundSummaryPrompt { get; init; }
    public bool AiSummaryIncludePrivateLink { get; init; } = true;
    public TicketEmailAiSummaryFallback AiSummaryFallbackMode { get; init; } = TicketEmailAiSummaryFallback.NotificationWithLinkOnly;
    public TicketEmailDeliveryMode DeliveryMode { get; init; } = TicketEmailDeliveryMode.CoalescedDigest;
    public int DigestQuietWindowMinutes { get; init; } = 5;
    public int DigestMaxDelayMinutes { get; init; } = 20;
    public bool BypassDigestOnCreated { get; init; } = true;
    public bool BypassDigestOnClosed { get; init; } = true;
    public bool SuppressDigestIfRequesterInteracted { get; init; } = true;
    public bool NotifyOnCreated { get; init; } = true;
    public bool NotifyOnPublicComment { get; init; } = true;
    public bool NotifyOnStateChanged { get; init; } = true;
    public bool NotifyOnClosed { get; init; } = true;

    // Link de evolução no e-mail
    public TicketEmailLinkMode LinkMode { get; init; } = TicketEmailLinkMode.Disabled;
    public bool MagicLinkRequireOtp { get; init; } = true;
    public int MagicLinkTtlDays { get; init; } = 7;
    public bool MagicLinkAllowComment { get; init; } = true;
    public bool MagicLinkAllowAttachments { get; init; } = false;
    public bool MagicLinkAllowReopen { get; init; } = true;
    public string? PublicBaseUrl { get; init; }

    // Inbound (resposta por e-mail via IMAP)
    public bool InboundReplyEnabled { get; init; } = false;
    public TicketEmailInboundSenderPolicy InboundSenderPolicy { get; init; } = TicketEmailInboundSenderPolicy.RequesterAndWatchersOnly;
    public bool InboundAllowAttachments { get; init; } = false;
    public int InboundMaxAttachmentsPerEmail { get; init; } = 5;
    public bool InboundIgnoreInlineSignatureImages { get; init; } = true;
    public bool InboundReopenOnReplyIfClosed { get; init; } = false;

    // IA na importação
    public TicketEmailAiImportMode AiImportMode { get; init; } = TicketEmailAiImportMode.Disabled;
    public bool AiAddInternalSummaryNote { get; init; } = true;
    public bool AiBlockOnPromptInjection { get; init; } = true;

    public static TicketEmailSettings Default => new();
}

/// <summary>
/// Override parcial para herança Server → Client → Site (null = herda).
/// </summary>
public sealed record TicketEmailSettingsOverride
{
    public bool? NotifyRequesterEnabled { get; init; }
    public TicketEmailTriggerScope? TriggerScope { get; init; }
    public int? SmartFallbackQuietMinutes { get; init; }
    public TicketEmailContentMode? ContentMode { get; init; }
    public string? AiOutboundSummaryPrompt { get; init; }
    public bool? AiSummaryIncludePrivateLink { get; init; }
    public TicketEmailAiSummaryFallback? AiSummaryFallbackMode { get; init; }
    public TicketEmailDeliveryMode? DeliveryMode { get; init; }
    public int? DigestQuietWindowMinutes { get; init; }
    public int? DigestMaxDelayMinutes { get; init; }
    public bool? BypassDigestOnCreated { get; init; }
    public bool? BypassDigestOnClosed { get; init; }
    public bool? SuppressDigestIfRequesterInteracted { get; init; }
    public bool? NotifyOnCreated { get; init; }
    public bool? NotifyOnPublicComment { get; init; }
    public bool? NotifyOnStateChanged { get; init; }
    public bool? NotifyOnClosed { get; init; }

    public TicketEmailLinkMode? LinkMode { get; init; }
    public bool? MagicLinkRequireOtp { get; init; }
    public int? MagicLinkTtlDays { get; init; }
    public bool? MagicLinkAllowComment { get; init; }
    public bool? MagicLinkAllowAttachments { get; init; }
    public bool? MagicLinkAllowReopen { get; init; }
    public string? PublicBaseUrl { get; init; }

    public bool? InboundReplyEnabled { get; init; }
    public TicketEmailInboundSenderPolicy? InboundSenderPolicy { get; init; }
    public bool? InboundAllowAttachments { get; init; }
    public int? InboundMaxAttachmentsPerEmail { get; init; }
    public bool? InboundIgnoreInlineSignatureImages { get; init; }
    public bool? InboundReopenOnReplyIfClosed { get; init; }

    public TicketEmailAiImportMode? AiImportMode { get; init; }
    public bool? AiAddInternalSummaryNote { get; init; }
    public bool? AiBlockOnPromptInjection { get; init; }
}

public static class TicketEmailSettingsMerger
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static TicketEmailSettings Merge(TicketEmailSettings? @base, TicketEmailSettingsOverride? ov)
    {
        var b = @base ?? TicketEmailSettings.Default;
        if (ov is null)
            return Normalize(b);

        return Normalize(new TicketEmailSettings
        {
            NotifyRequesterEnabled = ov.NotifyRequesterEnabled ?? b.NotifyRequesterEnabled,
            TriggerScope = ov.TriggerScope ?? b.TriggerScope,
            SmartFallbackQuietMinutes = ov.SmartFallbackQuietMinutes ?? b.SmartFallbackQuietMinutes,
            ContentMode = ov.ContentMode ?? b.ContentMode,
            AiOutboundSummaryPrompt = ov.AiOutboundSummaryPrompt is null ? b.AiOutboundSummaryPrompt : ov.AiOutboundSummaryPrompt,
            AiSummaryIncludePrivateLink = ov.AiSummaryIncludePrivateLink ?? b.AiSummaryIncludePrivateLink,
            AiSummaryFallbackMode = ov.AiSummaryFallbackMode ?? b.AiSummaryFallbackMode,
            DeliveryMode = ov.DeliveryMode ?? b.DeliveryMode,
            DigestQuietWindowMinutes = ov.DigestQuietWindowMinutes ?? b.DigestQuietWindowMinutes,
            DigestMaxDelayMinutes = ov.DigestMaxDelayMinutes ?? b.DigestMaxDelayMinutes,
            BypassDigestOnCreated = ov.BypassDigestOnCreated ?? b.BypassDigestOnCreated,
            BypassDigestOnClosed = ov.BypassDigestOnClosed ?? b.BypassDigestOnClosed,
            SuppressDigestIfRequesterInteracted = ov.SuppressDigestIfRequesterInteracted ?? b.SuppressDigestIfRequesterInteracted,
            NotifyOnCreated = ov.NotifyOnCreated ?? b.NotifyOnCreated,
            NotifyOnPublicComment = ov.NotifyOnPublicComment ?? b.NotifyOnPublicComment,
            NotifyOnStateChanged = ov.NotifyOnStateChanged ?? b.NotifyOnStateChanged,
            NotifyOnClosed = ov.NotifyOnClosed ?? b.NotifyOnClosed,
            LinkMode = ov.LinkMode ?? b.LinkMode,
            MagicLinkRequireOtp = ov.MagicLinkRequireOtp ?? b.MagicLinkRequireOtp,
            MagicLinkTtlDays = ov.MagicLinkTtlDays ?? b.MagicLinkTtlDays,
            MagicLinkAllowComment = ov.MagicLinkAllowComment ?? b.MagicLinkAllowComment,
            MagicLinkAllowAttachments = ov.MagicLinkAllowAttachments ?? b.MagicLinkAllowAttachments,
            MagicLinkAllowReopen = ov.MagicLinkAllowReopen ?? b.MagicLinkAllowReopen,
            PublicBaseUrl = ov.PublicBaseUrl is null
                ? b.PublicBaseUrl
                : (string.IsNullOrWhiteSpace(ov.PublicBaseUrl) ? null : ov.PublicBaseUrl.Trim().TrimEnd('/')),
            InboundReplyEnabled = ov.InboundReplyEnabled ?? b.InboundReplyEnabled,
            InboundSenderPolicy = ov.InboundSenderPolicy ?? b.InboundSenderPolicy,
            InboundAllowAttachments = ov.InboundAllowAttachments ?? b.InboundAllowAttachments,
            InboundMaxAttachmentsPerEmail = ov.InboundMaxAttachmentsPerEmail ?? b.InboundMaxAttachmentsPerEmail,
            InboundIgnoreInlineSignatureImages = ov.InboundIgnoreInlineSignatureImages ?? b.InboundIgnoreInlineSignatureImages,
            InboundReopenOnReplyIfClosed = ov.InboundReopenOnReplyIfClosed ?? b.InboundReopenOnReplyIfClosed,
            AiImportMode = ov.AiImportMode ?? b.AiImportMode,
            AiAddInternalSummaryNote = ov.AiAddInternalSummaryNote ?? b.AiAddInternalSummaryNote,
            AiBlockOnPromptInjection = ov.AiBlockOnPromptInjection ?? b.AiBlockOnPromptInjection
        });
    }

    public static TicketEmailSettings Normalize(TicketEmailSettings? s)
    {
        var v = s ?? TicketEmailSettings.Default;
        var quiet = Math.Clamp(v.DigestQuietWindowMinutes, 1, 60);
        var maxDelay = Math.Clamp(v.DigestMaxDelayMinutes, quiet, 180);
        var prompt = string.IsNullOrWhiteSpace(v.AiOutboundSummaryPrompt)
            ? null
            : (v.AiOutboundSummaryPrompt.Trim().Length > TicketEmailSettings.MaxPromptLength
                ? v.AiOutboundSummaryPrompt.Trim()[..TicketEmailSettings.MaxPromptLength]
                : v.AiOutboundSummaryPrompt.Trim());

        return v with
        {
            SmartFallbackQuietMinutes = Math.Clamp(v.SmartFallbackQuietMinutes, 1, 240),
            DigestQuietWindowMinutes = quiet,
            DigestMaxDelayMinutes = maxDelay,
            MagicLinkTtlDays = Math.Clamp(v.MagicLinkTtlDays, 1, 90),
            InboundMaxAttachmentsPerEmail = Math.Clamp(v.InboundMaxAttachmentsPerEmail, 0, 20),
            AiOutboundSummaryPrompt = prompt,
            PublicBaseUrl = string.IsNullOrWhiteSpace(v.PublicBaseUrl) ? null : v.PublicBaseUrl.Trim().TrimEnd('/')
        };
    }

    public static TicketEmailSettingsOverride? ParseOverride(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
            return null;
        try { return JsonSerializer.Deserialize<TicketEmailSettingsOverride>(json, JsonOptions); }
        catch { return null; }
    }

    public static TicketEmailSettings ParseServer(string? json)
        => Merge(TicketEmailSettings.Default, ParseOverride(json));

    public static string Serialize(TicketEmailSettings settings)
        => JsonSerializer.Serialize(Normalize(settings), JsonOptions);

    public static string SerializeOverride(TicketEmailSettingsOverride settings)
        => JsonSerializer.Serialize(settings, JsonOptions);
}
