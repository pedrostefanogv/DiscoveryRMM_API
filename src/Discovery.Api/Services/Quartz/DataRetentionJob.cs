using System.Text.Json;
using Discovery.Core.Configuration;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Unified data retention job that purges old records across multiple tables.
/// Respects centralized RetentionSettings from ServerConfiguration.
/// 
/// Purges:
/// - Expired/revoked user sessions
/// - Expired API tokens (with grace period)
/// - Read notifications (unread are never purged)
/// - Stale Web Push subscriptions (navegador sem atividade)
/// - Old completed/failed agent commands
/// - Stale sync ping deliveries
/// - Old P2P telemetry
/// - Old automation execution reports
/// - Old agent label change history
/// - Itens antigos da fila da triagem por IA (a decisão permanece em ticket_assignment_decisions)
/// - Anexos soft-deletados antigos (arquivo no object storage + linha) — inclui
///   as imagens de artigos da base de conhecimento excluídas pelo editor
///
/// Schedule: daily at 3:30 AM (0 30 3 * * ?)
/// </summary>
[DisallowConcurrentExecution]
public sealed class DataRetentionJob : IJob
{
    public static readonly JobKey Key = new("data-retention", "maintenance");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var logger = context.GetLogger<DataRetentionJob>();
        var ct = context.CancellationToken;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
        var serverRepo = scope.ServiceProvider.GetRequiredService<IServerConfigurationRepository>();
        var server = await serverRepo.GetOrCreateDefaultAsync();

        var settings = ParseRetentionSettings(server.RetentionSettingsJson);
        var now = DateTime.UtcNow;

        var results = new Dictionary<string, int>();

        // 1. Expired/revoked user sessions
        var sessionCutoff = now.AddDays(-settings.SessionRetentionDays);
        var sessionsDeleted = await db.UserSessions
            .Where(s => s.ExpiresAt < sessionCutoff || (s.RevokedAt != null && s.RevokedAt < sessionCutoff))
            .ExecuteDeleteAsync(ct);
        if (sessionsDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} expired user sessions.", sessionsDeleted);
        results["sessions"] = sessionsDeleted;

        // 1b. Idempotency records expirados
        var idempotencyDeleted = await db.IdempotencyRecords
            .Where(r => r.ExpiresAt < now)
            .ExecuteDeleteAsync(ct);
        if (idempotencyDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} expired idempotency records.", idempotencyDeleted);
        results["idempotency"] = idempotencyDeleted;

        // 2. Expired API tokens (past expiry + grace period, or inactive for long)
        var tokenCutoff = now.AddDays(-(settings.TokenExpiredGraceDays));
        var tokensDeleted = await db.ApiTokens
            .Where(t => (t.ExpiresAt != null && t.ExpiresAt < tokenCutoff) || (!t.IsActive && t.CreatedAt < now.AddDays(-90)))
            .ExecuteDeleteAsync(ct);
        if (tokensDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} expired/revoked API tokens.", tokensDeleted);
        results["apiTokens"] = tokensDeleted;

        // 3. Read notifications
        var notifCutoff = now.AddDays(-settings.NotificationRetentionDays);
        var notifsDeleted = await db.AppNotifications
            .Where(n => n.IsRead && n.CreatedAt < notifCutoff)
            .ExecuteDeleteAsync(ct);
        if (notifsDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} read notifications.", notifsDeleted);
        results["notifications"] = notifsDeleted;

        // 3b. Inscricoes de Web Push sem atividade (browser trocado/desinstalado).
        var pushCutoff = now.AddDays(-settings.PushSubscriptionRetentionDays);
        var pushDeleted = await db.PushSubscriptions
            .Where(s => s.LastSeenAt < pushCutoff)
            .ExecuteDeleteAsync(ct);
        if (pushDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} stale push subscriptions.", pushDeleted);
        results["pushSubscriptions"] = pushDeleted;

        // 4. Completed/failed agent commands
        var cmdCutoff = now.AddDays(-settings.AgentCommandRetentionDays);
        // Deferred entra no conjunto terminal: o comando foi aceito e não executado,
        // também precisa sair do histórico por retenção (tem CompletedAt).
        var completedStatuses = new[]
        {
            Discovery.Core.Enums.CommandStatus.Completed,
            Discovery.Core.Enums.CommandStatus.Failed,
            Discovery.Core.Enums.CommandStatus.Cancelled,
            Discovery.Core.Enums.CommandStatus.Timeout,
            Discovery.Core.Enums.CommandStatus.Deferred
        };
        var cmdsDeleted = await db.AgentCommands
            .Where(c => c.CompletedAt.HasValue && c.CompletedAt < cmdCutoff && completedStatuses.Contains(c.Status))
            .ExecuteDeleteAsync(ct);
        if (cmdsDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} old agent commands.", cmdsDeleted);
        results["agentCommands"] = cmdsDeleted;

        // 5. Sync ping deliveries
        var pingCutoff = now.AddDays(-settings.SyncPingRetentionDays);
        var pingsDeleted = await db.SyncPingDeliveries
            .Where(p => p.CreatedAt < pingCutoff)
            .ExecuteDeleteAsync(ct);
        if (pingsDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} sync ping deliveries.", pingsDeleted);
        results["syncPings"] = pingsDeleted;

        // 6. P2P agent telemetry
        var telemetryCutoff = now.AddDays(-settings.TelemetryRetentionDays);
        var telemetryDeleted = await db.P2pAgentTelemetries
            .Where(t => t.ReceivedAt < telemetryCutoff)
            .ExecuteDeleteAsync(ct);
        if (telemetryDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} P2P telemetry records.", telemetryDeleted);
        results["p2pTelemetry"] = telemetryDeleted;

        // 7. Automation execution reports
        var autoReportCutoff = now.AddDays(-settings.AutomationReportRetentionDays);
        var autoReportsDeleted = await db.AutomationExecutionReports
            .Where(r => r.CreatedAt < autoReportCutoff)
            .ExecuteDeleteAsync(ct);
        if (autoReportsDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} automation execution reports.", autoReportsDeleted);
        results["automationReports"] = autoReportsDeleted;

        // 8. Historico de mudancas de labels de agentes (auditoria).
        var labelChangeCutoff = now.AddDays(-settings.AgentLabelChangeLogRetentionDays);
        var labelChangesDeleted = await db.AgentLabelChangeLogs
            .Where(log => log.OccurredAt < labelChangeCutoff)
            .ExecuteDeleteAsync(ct);
        if (labelChangesDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} agent label change log records.", labelChangesDeleted);
        results["agentLabelChanges"] = labelChangesDeleted;

        // 9. Fila da triagem por IA: itens já processados/ignorados e antigos.
        //    As linhas concluídas não têm valor operacional (a decisão fica em
        //    ticket_assignment_decisions) e a tabela seria monotônica.
        var aiQueueCutoff = now.AddDays(-30);
        var aiQueueDeleted = await db.AiAssignmentQueueItems
            .Where(item => (item.Status == AiAssignmentQueueStatus.Done
                            || item.Status == AiAssignmentQueueStatus.Skipped)
                           && item.UpdatedAt < aiQueueCutoff)
            .ExecuteDeleteAsync(ct);
        if (aiQueueDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} ai assignment queue items.", aiQueueDeleted);
        results["aiAssignmentQueue"] = aiQueueDeleted;

        // 10. Anexos soft-deletados antigos: remove o OBJETO do object storage e a
        //     linha. Era o único ponto que faltava — DeleteAttachmentAsync só marca
        //     deleted_at, então anexo excluído (inclusive imagem de artigo da KB)
        //     continuava ocupando espaço e recuperável para sempre.
        const int softDeletedAttachmentRetentionDays = 30;
        try
        {
            var attachmentService = scope.ServiceProvider.GetRequiredService<IAttachmentService>();
            var attachmentsDeleted = await attachmentService.PermanentlyDeleteExpiredAttachmentsAsync(
                softDeletedAttachmentRetentionDays, ct);
            if (attachmentsDeleted > 0)
                logger.LogInformation("DataRetention: {Count} soft-deleted attachment(s) permanently removed.", attachmentsDeleted);
            results["attachments"] = attachmentsDeleted;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "DataRetention: falha ao remover anexos soft-deletados antigos.");
        }

        // 11. Sensores: amostras BRUTAS (série curta), eventos e agregados.
        //     O estado corrente (agent_sensor_states) NUNCA é apagado.
        var rawSampleCutoff = now.AddDays(-settings.SensorRawSampleRetentionDays);
        var rawSamplesDeleted = await db.AgentSensorSamples
            .Where(s => s.CapturedAt < rawSampleCutoff)
            .ExecuteDeleteAsync(ct);
        if (rawSamplesDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} sensor sample(s).", rawSamplesDeleted);
        results["sensorSamples"] = rawSamplesDeleted;

        var sensorEventCutoff = now.AddDays(-settings.SensorEventRetentionDays);
        var sensorEventsDeleted = await db.AgentSensorEvents
            .Where(e => e.OccurredAt < sensorEventCutoff)
            .ExecuteDeleteAsync(ct);
        if (sensorEventsDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} sensor event(s).", sensorEventsDeleted);
        results["sensorEvents"] = sensorEventsDeleted;

        var sensorRollupCutoff = now.AddDays(-settings.SensorRollupRetentionDays);
        var sensorRollupsDeleted = await db.AgentSensorRollups
            .Where(r => r.BucketStart < sensorRollupCutoff)
            .ExecuteDeleteAsync(ct);
        if (sensorRollupsDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} sensor rollup row(s).", sensorRollupsDeleted);
        results["sensorRollups"] = sensorRollupsDeleted;

        // 12. Histórico de execuções de manutenção física do banco.
        var maintenanceRunCutoff = now.AddDays(-Math.Clamp(settings.MaintenanceRunRetentionDays, 7, 3650));
        var maintenanceRunsDeleted = await db.DatabaseMaintenanceRuns
            .Where(r => r.StartedAtUtc < maintenanceRunCutoff)
            .ExecuteDeleteAsync(ct);
        if (maintenanceRunsDeleted > 0)
            logger.LogInformation("DataRetention: deleted {Count} database maintenance run(s).", maintenanceRunsDeleted);
        results["databaseMaintenanceRuns"] = maintenanceRunsDeleted;

        var totalDeleted = results.Values.Sum();
        logger.LogInformation("DataRetention completed. Total purged: {Total} records across {Tables} tables.",
            totalDeleted, results.Count(r => r.Value > 0));

        // M-fix: limpeza periódica de builds inativos antigos (DB + disco).
        // Mantém os 3 builds inativos mais recentes para rollback; remove o resto.
        try
        {
            var agentUpdateService = scope.ServiceProvider.GetRequiredService<IAgentUpdateService>();
            var removedBuilds = await agentUpdateService.CleanupInactiveBuildsAsync(keepRecentCount: 3, ct);
            if (removedBuilds > 0)
                logger.LogInformation("DataRetention: {Count} agent update build(s) inativo(s) removido(s) do disco e DB.", removedBuilds);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "DataRetention: falha ao limpar agent update builds antigos.");
        }

        context.Result = results;
    }

    private static RetentionSettings ParseRetentionSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}")
            return new RetentionSettings();

        try
        {
            return JsonSerializer.Deserialize<RetentionSettings>(json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new RetentionSettings();
        }
        catch
        {
            return new RetentionSettings();
        }
    }
}
