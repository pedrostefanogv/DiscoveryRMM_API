using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Quartz;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Quartz job that dispatches due scheduled report generations.
/// Evaluates cron expressions and creates report executions for schedules
/// whose next trigger time has arrived.
/// Schedule: every 60 seconds.
/// </summary>
[DisallowConcurrentExecution]
public sealed class ReportScheduleDispatchJob : IJob
{
    public static readonly JobKey Key = new("report-schedule-dispatch", "reports");
    private const int BatchSize = 50;

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var logger = context.GetLogger<ReportScheduleDispatchJob>();
        var ct = context.CancellationToken;

        await using var scope = scopeFactory.CreateAsyncScope();
        var scheduleRepo = scope.ServiceProvider.GetRequiredService<IReportScheduleRepository>();
        var templateRepo = scope.ServiceProvider.GetRequiredService<IReportTemplateRepository>();
        var executionRepo = scope.ServiceProvider.GetRequiredService<IReportExecutionRepository>();
        var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
        var executionQueue = scope.ServiceProvider.GetService<IReportExecutionQueue>();

        try
        {
            var utcNow = DateTime.UtcNow;
            var dueSchedules = await scheduleRepo.GetDueSchedulesAsync(utcNow, BatchSize);

            if (dueSchedules.Count == 0)
                return;

            logger.LogInformation("Found {Count} due report schedules to process.", dueSchedules.Count);

            foreach (var schedule in dueSchedules)
            {
                ct.ThrowIfCancellationRequested();

                // Cron invalido produziria NextTriggerAt nulo para sempre — e como
                // "nulo" era tratado como vencido, o agendamento disparava a cada
                // tick (60 s) criando execucoes sem parar. Desativa e avisa.
                var nextTrigger = ComputeNextTriggerUtc(schedule.CronExpression, schedule.TimeZoneId, utcNow, logger);
                if (nextTrigger is null)
                {
                    logger.LogWarning(
                        "Report schedule {ScheduleId} ({Label}) has an invalid cron '{Cron}'. Deactivating.",
                        schedule.Id, schedule.ScheduleLabel, schedule.CronExpression);

                    schedule.IsActive = false;
                    schedule.NextTriggerAt = null;
                    await scheduleRepo.UpdateAsync(schedule);
                    continue;
                }

                // Claim atomico: evita disparo duplicado com multiplas replicas
                // e impede sobrescrever edicoes concorrentes do usuario.
                var claimed = await scheduleRepo.TryClaimDueScheduleAsync(schedule.Id, utcNow, nextTrigger.Value);
                if (!claimed)
                {
                    logger.LogDebug("Report schedule {ScheduleId} was already claimed by another replica.", schedule.Id);
                    continue;
                }

                var template = await templateRepo.GetByIdAsync(schedule.TemplateId, schedule.ClientId);
                if (template is null || !template.IsActive)
                {
                    logger.LogWarning(
                        "Report schedule {ScheduleId} ({Label}) skipped: template {TemplateId} not found or inactive.",
                        schedule.Id, schedule.ScheduleLabel, schedule.TemplateId);
                    continue;
                }

                // Resolve dynamic filters (e.g. <now-24h>)
                var resolvedFilters = ReportParameterResolver.ResolveFiltersJson(schedule.FiltersJson, utcNow);

                // Create execution
                var execution = new ReportExecution
                {
                    TemplateId = schedule.TemplateId,
                    ClientId = schedule.ClientId,
                    Format = schedule.Format,
                    FiltersJson = resolvedFilters,
                    Status = ReportExecutionStatus.Pending,
                    CreatedBy = schedule.CreatedBy ?? "ReportSchedule",
                    ScheduleId = schedule.Id
                };

                await executionRepo.CreateAsync(execution);
                executionQueue?.TryEnqueue(execution.Id, execution.ClientId);

                logger.LogInformation(
                    "Schedule {ScheduleId} ({Label}) triggered execution {ExecutionId} (next: {NextTrigger:O}, delivery: {DeliveryMode})",
                    schedule.Id, schedule.ScheduleLabel, execution.Id, nextTrigger, schedule.DeliveryMode);

                // Fire-and-forget delivery notification (will be handled after execution completes)
                if (!string.IsNullOrWhiteSpace(schedule.DeliveryMode) &&
                    !string.Equals(schedule.DeliveryMode, "storage", StringComparison.OrdinalIgnoreCase))
                {
                    await notificationService.PublishAsync(new NotificationPublishRequest(
                        EventType: "report.schedule.triggered",
                        Topic: "report-delivery",
                        Title: $"Relatorio agendado: {schedule.ScheduleLabel ?? "Scheduled Report"}",
                        Message: $"Execucao #{execution.Id} iniciada. Delivery: {schedule.DeliveryMode}. Download disponivel quando concluida.",
                        Payload: new
                        {
                            executionId = execution.Id,
                            scheduleId = schedule.Id,
                            deliveryMode = schedule.DeliveryMode
                        }));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error while dispatching scheduled report generations.");
        }
    }

    /// <summary>
    /// Computes the next trigger time from a Quartz-compatible cron expression
    /// respecting the schedule's TimeZoneId (defaults to UTC, never OS local time).
    /// </summary>
    private static DateTime? ComputeNextTriggerUtc(string cronExpression, string? timeZoneId, DateTime utcNow, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(cronExpression))
            return null;

        try
        {
            var trigger = (ICronTrigger)TriggerBuilder.Create()
                .WithCronSchedule(cronExpression, x => x.InTimeZone(ResolveTimeZone(timeZoneId, logger)))
                .Build();
            var next = trigger.GetFireTimeAfter(new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), TimeSpan.Zero));
            return next?.UtcDateTime;
        }
        catch
        {
            return null;
        }
    }

    private static TimeZoneInfo ResolveTimeZone(string? timeZoneId, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId) ||
            string.Equals(timeZoneId, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch
        {
            logger.LogWarning("Invalid TimeZoneId '{TimeZoneId}' on report schedule; falling back to UTC.", timeZoneId);
            return TimeZoneInfo.Utc;
        }
    }
}
