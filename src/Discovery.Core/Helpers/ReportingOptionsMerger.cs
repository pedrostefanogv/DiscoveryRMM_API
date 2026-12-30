using System.Text.Json;
using Discovery.Core.Configuration;

namespace Discovery.Core.Helpers;

/// <summary>
/// Centraliza o merge entre ReportingOptions vindo de ServerConfiguration.ReportingSettingsJson
/// e os valores fallback do appsettings.json, garantindo que campos omitidos ou invalidos
/// nunca apaguem a configuracao padrao.
/// </summary>
public static class ReportingOptionsMerger
{
    public static ReportingOptions Merge(string? settingsJson, ReportingOptions fallback)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
            return fallback;

        try
        {
            var persisted = JsonSerializer.Deserialize<ReportingOptions>(settingsJson, JsonSerializerOptions.Web);
            if (persisted is null)
                return fallback;

            return new ReportingOptions
            {
                ProcessingTimeoutSeconds = persisted.ProcessingTimeoutSeconds > 0 ? persisted.ProcessingTimeoutSeconds : fallback.ProcessingTimeoutSeconds,
                FileDownloadTimeoutSeconds = persisted.FileDownloadTimeoutSeconds > 0 ? persisted.FileDownloadTimeoutSeconds : fallback.FileDownloadTimeoutSeconds,
                MaxConcurrentExecutions = persisted.MaxConcurrentExecutions > 0 ? persisted.MaxConcurrentExecutions : fallback.MaxConcurrentExecutions,
                DatabaseRetentionDays = persisted.DatabaseRetentionDays > 0 ? persisted.DatabaseRetentionDays : fallback.DatabaseRetentionDays,
                FileRetentionDays = persisted.FileRetentionDays > 0 ? persisted.FileRetentionDays : fallback.FileRetentionDays,
                TemplateHistoryRetentionDays = persisted.TemplateHistoryRetentionDays > 0 ? persisted.TemplateHistoryRetentionDays : fallback.TemplateHistoryRetentionDays,
                AllowedRetentionDays = persisted.AllowedRetentionDays is { Length: > 0 } ? persisted.AllowedRetentionDays : fallback.AllowedRetentionDays,
                MaxRetentionDays = persisted.MaxRetentionDays > 0 ? persisted.MaxRetentionDays : fallback.MaxRetentionDays,
                DefaultEmailDeliveryMode = !string.IsNullOrWhiteSpace(persisted.DefaultEmailDeliveryMode) ? persisted.DefaultEmailDeliveryMode : fallback.DefaultEmailDeliveryMode,
                MaxEmailAttachmentMb = persisted.MaxEmailAttachmentMb > 0 ? persisted.MaxEmailAttachmentMb : fallback.MaxEmailAttachmentMb,
                FallbackToLinkIfOversized = persisted.FallbackToLinkIfOversized,
                ShareLinkTtlHours = persisted.ShareLinkTtlHours > 0 ? persisted.ShareLinkTtlHours : fallback.ShareLinkTtlHours,
                ShareLinkMaxDownloads = persisted.ShareLinkMaxDownloads > 0 ? persisted.ShareLinkMaxDownloads : fallback.ShareLinkMaxDownloads,
                MaxConcurrentPdfRenders = persisted.MaxConcurrentPdfRenders > 0 ? persisted.MaxConcurrentPdfRenders : fallback.MaxConcurrentPdfRenders,
                PdfChromiumExecutablePath = !string.IsNullOrWhiteSpace(persisted.PdfChromiumExecutablePath) ? persisted.PdfChromiumExecutablePath : fallback.PdfChromiumExecutablePath
            };
        }
        catch
        {
            return fallback;
        }
    }
}
