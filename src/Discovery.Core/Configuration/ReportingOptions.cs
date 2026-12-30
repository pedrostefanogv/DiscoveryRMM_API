namespace Discovery.Core.Configuration;

public class ReportingOptions
{
    /// <summary>
    /// Timeout in seconds for report processing (data fetch + rendering + file write).
    /// Default: 300 seconds (5 minutes).
    /// </summary>
    public int ProcessingTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Timeout in seconds for file download operations.
    /// Default: 30 seconds.
    /// </summary>
    public int FileDownloadTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Maximum number of concurrent report executions when processing pending queue.
    /// Values less than 1 are normalized to 1.
    /// </summary>
    public int MaxConcurrentExecutions { get; set; } = 2;

    /// <summary>
    /// Retention period in days for report execution rows in database.
    /// Allowed values should match AllowedRetentionDays.
    /// </summary>
    public int DatabaseRetentionDays { get; set; } = 90;

    /// <summary>
    /// Retention period in days for generated report files on disk.
    /// Allowed values should match AllowedRetentionDays.
    /// </summary>
    public int FileRetentionDays { get; set; } = 90;

    /// <summary>
    /// Retention period in days for report template history snapshots.
    /// Default: 365 days. Purged daily by ReportRetentionJob.
    /// </summary>
    public int TemplateHistoryRetentionDays { get; set; } = 365;

    /// <summary>
    /// Allowed retention values for reports (in days). Configurable up to MaxRetentionDays.
    /// </summary>
    public int[] AllowedRetentionDays { get; set; } = [30, 60, 90, 180, 365, 730, 1825, 2555];

    /// <summary>
    /// Hard ceiling for configurable retention periods (in days). Default: 3650 (10 years).
    /// </summary>
    public int MaxRetentionDays { get; set; } = 3650;

    /// <summary>
    /// Default email delivery mode for scheduled reports: "attachment", "secure_link", or "both".
    /// </summary>
    public string DefaultEmailDeliveryMode { get; set; } = "secure_link";

    /// <summary>
    /// Maximum report attachment size in MB before applying FallbackToLinkIfOversized.
    /// </summary>
    public int MaxEmailAttachmentMb { get; set; } = 10;

    /// <summary>
    /// When true, oversized email attachments automatically fall back to a FileShareLink.
    /// </summary>
    public bool FallbackToLinkIfOversized { get; set; } = true;

    /// <summary>
    /// Default expiration TTL in hours for FileShareLink created for scheduled reports.
    /// </summary>
    public int ShareLinkTtlHours { get; set; } = 168;

    /// <summary>
    /// Default max downloads for FileShareLink created for scheduled reports.
    /// </summary>
    public int ShareLinkMaxDownloads { get; set; } = 25;

    /// <summary>
    /// Maximum concurrent headless Chromium PDF renders.
    /// </summary>
    public int MaxConcurrentPdfRenders { get; set; } = 2;

    /// <summary>
    /// Optional explicit path to Chromium executable for Playwright PDF rendering.
    /// </summary>
    public string? PdfChromiumExecutablePath { get; set; }
}
