using Discovery.Core.Configuration;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Options;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Quartz job that purges old report executions and their generated files.
/// Replaces ReportRetentionBackgroundService.
/// Schedule: daily at 4 AM (0 0 4 * * ?)
/// </summary>
[DisallowConcurrentExecution]
public sealed class ReportRetentionJob : IJob
{
    public static readonly JobKey Key = new("report-retention", "maintenance");
    private const int DefaultRetentionDays = 90;

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var optionsMonitor = context.GetScopedService<IOptionsMonitor<ReportingOptions>>();
        var logger = context.GetLogger<ReportRetentionJob>();
        var ct = context.CancellationToken;

        var fallback = optionsMonitor.CurrentValue;
        await using var scope = scopeFactory.CreateAsyncScope();

        var serverRepo = scope.ServiceProvider.GetRequiredService<IServerConfigurationRepository>();
        var server = await serverRepo.GetOrCreateDefaultAsync();
        var options = ReportingOptionsMerger.Merge(server.ReportingSettingsJson, fallback);
        var dbRetentionDays = ValidateRetentionDays(options.DatabaseRetentionDays, options.MaxRetentionDays, logger, "DatabaseRetentionDays");
        var fileRetentionDays = ValidateRetentionDays(options.FileRetentionDays, options.MaxRetentionDays, logger, "FileRetentionDays");

        var dbCutoff = DateTime.UtcNow.AddDays(-dbRetentionDays);
        var fileCutoff = DateTime.UtcNow.AddDays(-fileRetentionDays);

        var reportRepo = scope.ServiceProvider.GetRequiredService<IReportExecutionRepository>();
        var templateRepo = scope.ServiceProvider.GetRequiredService<IReportTemplateRepository>();
        var storageFactory = scope.ServiceProvider.GetRequiredService<IObjectStorageProviderFactory>();

        // Historico de template nao depende do object storage: limpa SEMPRE.
        var historyRetentionDays = options.TemplateHistoryRetentionDays > 0 ? options.TemplateHistoryRetentionDays : 365;
        var historyCutoff = DateTime.UtcNow.AddDays(-historyRetentionDays);
        var historyDeleted = await templateRepo.DeleteHistoryOlderThanAsync(historyCutoff);

        var storageValidationErrors = await storageFactory.ValidateConfigurationAsync();
        if (storageValidationErrors.Count > 0)
        {
            logger.LogWarning("Report file/row retention skipped: object storage misconfigured. {Errors}. Purged {HistoryCount} template history rows.",
                storageValidationErrors, historyDeleted);
            context.Result = new { dbDeleted = 0, filesDeleted = 0, filesFailed = 0, historyDeleted };
            return;
        }

        // Loop limitado para drenar backlog > 1000 sem travar o scheduler.
        const int batchSize = 1000;
        const int maxBatches = 10;
        var candidateCutoff = fileCutoff >= dbCutoff ? fileCutoff : dbCutoff;
        var storage = await storageFactory.CreateObjectStorageServiceAsync(ct);

        var filesDeleted = 0;
        var filesFailed = 0;
        var dbDeleted = 0;

        for (var batch = 0; batch < maxBatches; batch++)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = await reportRepo.GetExpiredAsync(candidateCutoff, batchSize);
            if (candidates.Count == 0)
                break;

            var idsToDelete = new List<Guid>(candidates.Count);

            foreach (var execution in candidates)
            {
                ct.ThrowIfCancellationRequested();

                var rowExpired = execution.CreatedAt <= dbCutoff;
                var fileExpired = execution.CreatedAt <= fileCutoff;
                var fileRemoved = !fileExpired || string.IsNullOrWhiteSpace(execution.StorageObjectKey);

                if (fileExpired && !string.IsNullOrWhiteSpace(execution.StorageObjectKey))
                {
                    try
                    {
                        await storage.DeleteAsync(execution.StorageObjectKey, ct);
                        filesDeleted++;
                        fileRemoved = true;
                        if (!rowExpired)
                            await reportRepo.ClearStorageFieldsAsync(execution.Id);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to delete report file {Key}", execution.StorageObjectKey);
                        filesFailed++;
                    }
                }

                // Mantem a linha quando o arquivo ainda nao foi removido para a
                // proxima execucao tentar de novo (evita orfao sem rastro).
                if (rowExpired && fileRemoved)
                    idsToDelete.Add(execution.Id);
            }

            if (idsToDelete.Count > 0)
                dbDeleted += await reportRepo.DeleteByIdsAsync(idsToDelete);

            if (candidates.Count < batchSize || idsToDelete.Count == 0)
                break;
        }

        logger.LogInformation(
            "Report retention: purged {Count} DB records (>={DbDays}d), deleted {FileCount} files (>={FileDays}d), {Failed} failures, purged {HistoryCount} template history rows (>={HistoryDays}d).",
            dbDeleted, dbRetentionDays, filesDeleted, fileRetentionDays, filesFailed, historyDeleted, historyRetentionDays);
        context.Result = new { dbDeleted, filesDeleted, filesFailed, historyDeleted };
    }

    private static int ValidateRetentionDays(int value, int maxRetentionDays, ILogger logger, string settingName)
    {
        var max = maxRetentionDays > 0 ? maxRetentionDays : 3650;
        if (value >= 1 && value <= max)
            return value;

        logger.LogWarning("Report retention setting {SettingName}={Value} is invalid (allowed range: 1..{Max}); falling back to {Fallback} days.",
            settingName, value, max, DefaultRetentionDays);
        return DefaultRetentionDays;
    }
}
