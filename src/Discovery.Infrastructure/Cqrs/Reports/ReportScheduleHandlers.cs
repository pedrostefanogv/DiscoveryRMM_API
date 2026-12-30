using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Reports.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Services;
using Mediator;

namespace Discovery.Infrastructure.Cqrs.Reports;

public sealed class ListReportSchedulesQueryHandler(IReportScheduleRepository repo)
    : IRequestHandler<ListReportSchedulesQuery, Result<IReadOnlyList<ReportScheduleDto>>>
{
    public async ValueTask<Result<IReadOnlyList<ReportScheduleDto>>> Handle(ListReportSchedulesQuery q, CancellationToken ct)
    {
        var schedules = await repo.GetAllAsync(q.ClientId, q.IsActive, q.ForcedClientIds);
        return Result<IReadOnlyList<ReportScheduleDto>>.Success(schedules.Select(Map).ToList());
    }

    internal static ReportScheduleDto Map(ReportSchedule schedule)
    {
        var (frequency, dayOfWeek, dayOfMonth, hourUtc, minuteUtc) = ReportScheduleCalculator.ParseCron(schedule.CronExpression);

        return new ReportScheduleDto(
            schedule.Id,
            schedule.TemplateId,
            schedule.ClientId,
            string.IsNullOrWhiteSpace(schedule.ScheduleLabel) ? "Agendamento" : schedule.ScheduleLabel,
            frequency,
            dayOfWeek,
            dayOfMonth,
            hourUtc,
            minuteUtc,
            (int)schedule.Format,
            schedule.FiltersJson,
            SplitRecipients(schedule.Recipients),
            schedule.IsActive,
            schedule.LastTriggeredAt,
            schedule.NextTriggerAt,
            schedule.CreatedAt,
            schedule.UpdatedAt,
            string.IsNullOrWhiteSpace(schedule.DeliveryMode) ? "storage" : schedule.DeliveryMode,
            string.IsNullOrWhiteSpace(schedule.EmailDeliveryMode) ? "default" : schedule.EmailDeliveryMode,
            schedule.WebhookUrl,
            string.IsNullOrWhiteSpace(schedule.TimeZoneId) ? "UTC" : schedule.TimeZoneId,
            schedule.RetentionDaysOverride,
            schedule.MaxRetainedExecutions);
    }

    internal static string? JoinRecipients(IReadOnlyList<string>? recipients)
        => recipients is { Count: > 0 }
            ? string.Join(',', recipients.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()))
            : null;

    internal static IReadOnlyList<string>? SplitRecipients(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? null
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed class GetReportScheduleQueryHandler(IReportScheduleRepository repo)
    : IRequestHandler<GetReportScheduleQuery, Result<ReportScheduleDto>>
{
    public async ValueTask<Result<ReportScheduleDto>> Handle(GetReportScheduleQuery q, CancellationToken ct)
    {
        var schedule = await repo.GetByIdAsync(q.Id, q.ClientId);
        if (schedule is null)
            return Result<ReportScheduleDto>.Failure(Error.NotFound($"ReportSchedule {q.Id} not found"));

        return Result<ReportScheduleDto>.Success(ListReportSchedulesQueryHandler.Map(schedule));
    }
}

internal static class ReportScheduleValidation
{
    private const int MaxRetentionDaysCeiling = 3650;
    private const int MaxRetainedExecutionsCeiling = 1000;

    public static Error? ValidateDeliveryAndRetention(
        string deliveryMode,
        string emailDeliveryMode,
        string? webhookUrl,
        IReadOnlyList<string>? recipients,
        string timeZoneId,
        int? retentionDaysOverride,
        int? maxRetainedExecutions)
    {
        if (!ReportDeliveryService.ValidDeliveryModes.Contains(deliveryMode, StringComparer.OrdinalIgnoreCase))
            return Error.Validation("deliveryMode", $"DeliveryMode invalido. Valores suportados: {string.Join(", ", ReportDeliveryService.ValidDeliveryModes)}.");

        if (!ReportDeliveryService.ValidEmailDeliveryModes.Contains(emailDeliveryMode, StringComparer.OrdinalIgnoreCase))
            return Error.Validation("emailDeliveryMode", $"EmailDeliveryMode invalido. Valores suportados: {string.Join(", ", ReportDeliveryService.ValidEmailDeliveryModes)}.");

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out _))
            return Error.Validation("timeZoneId", $"TimeZoneId '{timeZoneId}' invalido.");

        if (retentionDaysOverride.HasValue && (retentionDaysOverride.Value < 1 || retentionDaysOverride.Value > MaxRetentionDaysCeiling))
            return Error.Validation("retentionDaysOverride", $"RetentionDaysOverride deve estar entre 1 e {MaxRetentionDaysCeiling}.");

        if (maxRetainedExecutions.HasValue && (maxRetainedExecutions.Value < 1 || maxRetainedExecutions.Value > MaxRetainedExecutionsCeiling))
            return Error.Validation("maxRetainedExecutions", $"MaxRetainedExecutions deve estar entre 1 e {MaxRetainedExecutionsCeiling}.");

        if (!string.IsNullOrWhiteSpace(webhookUrl) && !ReportDeliveryService.IsValidWebhookUrl(webhookUrl))
            return Error.Validation("webhookUrl", "WebhookUrl deve ser uma URL HTTP ou HTTPS valida.");

        if (string.Equals(deliveryMode, "webhook", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(webhookUrl))
            return Error.Validation("webhookUrl", "WebhookUrl e obrigatorio quando DeliveryMode = webhook.");

        if (recipients is { Count: > 0 })
        {
            foreach (var raw in recipients)
            {
                if (!ReportDeliveryService.IsValidEmailAddress(raw))
                    return Error.Validation("recipients", $"Endereco de e-mail invalido: '{raw}'.");
            }
        }

        if (string.Equals(deliveryMode, "email", StringComparison.OrdinalIgnoreCase) &&
            (recipients is null || recipients.All(string.IsNullOrWhiteSpace)))
        {
            return Error.Validation("recipients", "Informe ao menos um destinatario quando DeliveryMode = email.");
        }

        return null;
    }
}

public sealed class CreateReportScheduleCommandHandler(
    IReportScheduleRepository schedules,
    IReportTemplateRepository templates)
    : IRequestHandler<CreateReportScheduleCommand, Result<ReportScheduleDto>>
{
    public async ValueTask<Result<ReportScheduleDto>> Handle(CreateReportScheduleCommand cmd, CancellationToken ct)
    {
        if (cmd.Frequency is < 0 or > 2)
            return Result<ReportScheduleDto>.Failure(Error.Validation("frequency", "Frequencia invalida (0=diario, 1=semanal, 2=mensal)."));

        var deliveryMode = string.IsNullOrWhiteSpace(cmd.DeliveryMode)
            ? "storage"
            : cmd.DeliveryMode.Trim().ToLowerInvariant();
        var emailDeliveryMode = string.IsNullOrWhiteSpace(cmd.EmailDeliveryMode)
            ? "default"
            : cmd.EmailDeliveryMode.Trim().ToLowerInvariant();
        var timeZoneId = string.IsNullOrWhiteSpace(cmd.TimeZoneId)
            ? "UTC"
            : cmd.TimeZoneId.Trim();
        var webhookUrl = string.IsNullOrWhiteSpace(cmd.WebhookUrl)
            ? null
            : cmd.WebhookUrl.Trim();
        var maxRetained = cmd.MaxRetainedExecutions ?? 10;

        var validationError = ReportScheduleValidation.ValidateDeliveryAndRetention(
            deliveryMode,
            emailDeliveryMode,
            webhookUrl,
            cmd.Recipients,
            timeZoneId,
            cmd.RetentionDaysOverride,
            maxRetained);

        if (validationError is not null)
            return Result<ReportScheduleDto>.Failure(validationError);

        var template = await templates.GetByIdAsync(cmd.TemplateId, cmd.ClientId);
        if (template is null)
            return Result<ReportScheduleDto>.Failure(Error.NotFound($"ReportTemplate {cmd.TemplateId} not found"));

        // Formato: o pedido; se ausente/invalido, o padrao do template; senao Markdown.
        var scheduledFormat = ReportFormatResolver.Resolve(cmd.Format)
            ?? ReportFormatResolver.Resolve(template.DefaultFormat)
            ?? ReportFormat.Markdown;

        var now = DateTime.UtcNow;
        var schedule = new ReportSchedule
        {
            TemplateId = cmd.TemplateId,
            ClientId = cmd.ClientId ?? template.ClientId,
            Format = scheduledFormat,
            FiltersJson = cmd.FiltersJson,
            ScheduleLabel = string.IsNullOrWhiteSpace(cmd.Name) ? template.Name : cmd.Name,
            CronExpression = ReportScheduleCalculator.BuildCron(cmd.Frequency, cmd.DayOfWeek, cmd.DayOfMonth, cmd.HourUtc, cmd.MinuteUtc),
            TimeZoneId = timeZoneId,
            MaxRetainedExecutions = maxRetained,
            IsActive = cmd.IsActive,
            DeliveryMode = deliveryMode,
            EmailDeliveryMode = emailDeliveryMode,
            WebhookUrl = webhookUrl,
            RetentionDaysOverride = cmd.RetentionDaysOverride,
            Recipients = ListReportSchedulesQueryHandler.JoinRecipients(cmd.Recipients),
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = cmd.CreatedBy,
            UpdatedBy = cmd.CreatedBy,
            NextTriggerAt = cmd.IsActive
                ? ReportScheduleCalculator.ComputeNextOccurrenceUtc(cmd.Frequency, cmd.DayOfWeek, cmd.DayOfMonth, cmd.HourUtc, cmd.MinuteUtc, now)
                : null
        };

        var created = await schedules.CreateAsync(schedule);
        return Result<ReportScheduleDto>.Success(ListReportSchedulesQueryHandler.Map(created));
    }
}

public sealed class UpdateReportScheduleCommandHandler(IReportScheduleRepository schedules)
    : IRequestHandler<UpdateReportScheduleCommand, Result<ReportScheduleDto>>
{
    public async ValueTask<Result<ReportScheduleDto>> Handle(UpdateReportScheduleCommand cmd, CancellationToken ct)
    {
        var schedule = await schedules.GetByIdAsync(cmd.Id, cmd.ClientId);
        if (schedule is null)
            return Result<ReportScheduleDto>.Failure(Error.NotFound($"ReportSchedule {cmd.Id} not found"));

        if (cmd.Frequency.HasValue && cmd.Frequency.Value is < 0 or > 2)
            return Result<ReportScheduleDto>.Failure(Error.Validation("frequency", "Frequencia invalida (0=diario, 1=semanal, 2=mensal)."));

        var resolvedFormat = cmd.Format is null ? (ReportFormat?)null : ReportFormatResolver.Resolve(cmd.Format);
        if (cmd.Format is not null && resolvedFormat is null)
            return Result<ReportScheduleDto>.Failure(Error.Validation(
                "format",
                $"Format {cmd.Format} is not supported. Supported formats: {ReportFormatResolver.SupportedList()}."));

        var effectiveDeliveryMode = cmd.DeliveryMode is not null
            ? cmd.DeliveryMode.Trim().ToLowerInvariant()
            : (string.IsNullOrWhiteSpace(schedule.DeliveryMode) ? "storage" : schedule.DeliveryMode.Trim().ToLowerInvariant());
        var effectiveEmailDeliveryMode = cmd.EmailDeliveryMode is not null
            ? cmd.EmailDeliveryMode.Trim().ToLowerInvariant()
            : (string.IsNullOrWhiteSpace(schedule.EmailDeliveryMode) ? "default" : schedule.EmailDeliveryMode.Trim().ToLowerInvariant());
        var effectiveTimeZoneId = cmd.TimeZoneId is not null
            ? cmd.TimeZoneId.Trim()
            : (string.IsNullOrWhiteSpace(schedule.TimeZoneId) ? "UTC" : schedule.TimeZoneId.Trim());
        var effectiveWebhookUrl = cmd.WebhookUrl is not null
            ? (string.IsNullOrWhiteSpace(cmd.WebhookUrl) ? null : cmd.WebhookUrl.Trim())
            : schedule.WebhookUrl;
        var effectiveRecipients = cmd.Recipients is not null
            ? cmd.Recipients
            : ListReportSchedulesQueryHandler.SplitRecipients(schedule.Recipients);
        var effectiveRetention = cmd.RetentionDaysOverride ?? schedule.RetentionDaysOverride;
        var effectiveMaxRetained = cmd.MaxRetainedExecutions ?? schedule.MaxRetainedExecutions;

        var validationError = ReportScheduleValidation.ValidateDeliveryAndRetention(
            effectiveDeliveryMode,
            effectiveEmailDeliveryMode,
            effectiveWebhookUrl,
            effectiveRecipients,
            effectiveTimeZoneId,
            effectiveRetention,
            effectiveMaxRetained);

        if (validationError is not null)
            return Result<ReportScheduleDto>.Failure(validationError);

        if (cmd.Name is not null) schedule.ScheduleLabel = cmd.Name;
        if (resolvedFormat.HasValue) schedule.Format = resolvedFormat.Value;
        if (cmd.FiltersJson is not null) schedule.FiltersJson = cmd.FiltersJson;
        if (cmd.Recipients is not null) schedule.Recipients = ListReportSchedulesQueryHandler.JoinRecipients(cmd.Recipients);
        if (cmd.IsActive.HasValue) schedule.IsActive = cmd.IsActive.Value;
        if (cmd.DeliveryMode is not null) schedule.DeliveryMode = effectiveDeliveryMode;
        if (cmd.EmailDeliveryMode is not null) schedule.EmailDeliveryMode = effectiveEmailDeliveryMode;
        if (cmd.WebhookUrl is not null) schedule.WebhookUrl = effectiveWebhookUrl;
        if (cmd.TimeZoneId is not null) schedule.TimeZoneId = effectiveTimeZoneId;
        if (cmd.RetentionDaysOverride.HasValue) schedule.RetentionDaysOverride = cmd.RetentionDaysOverride.Value;
        if (cmd.MaxRetainedExecutions.HasValue) schedule.MaxRetainedExecutions = cmd.MaxRetainedExecutions.Value;

        var (currentFrequency, currentDayOfWeek, currentDayOfMonth, currentHour, currentMinute) =
            ReportScheduleCalculator.ParseCron(schedule.CronExpression);

        var frequency = cmd.Frequency ?? currentFrequency;
        var dayOfWeek = cmd.DayOfWeek ?? currentDayOfWeek;
        var dayOfMonth = cmd.DayOfMonth ?? currentDayOfMonth;
        var hour = cmd.HourUtc ?? currentHour;
        var minute = cmd.MinuteUtc ?? currentMinute;

        var scheduleChanged = cmd.Frequency.HasValue || cmd.DayOfWeek.HasValue || cmd.DayOfMonth.HasValue
            || cmd.HourUtc.HasValue || cmd.MinuteUtc.HasValue;

        if (scheduleChanged || (schedule.IsActive && schedule.NextTriggerAt is null))
        {
            schedule.CronExpression = ReportScheduleCalculator.BuildCron(frequency, dayOfWeek, dayOfMonth, hour, minute);
            schedule.NextTriggerAt = schedule.IsActive
                ? ReportScheduleCalculator.ComputeNextOccurrenceUtc(frequency, dayOfWeek, dayOfMonth, hour, minute, DateTime.UtcNow)
                : null;
        }
        else if (!schedule.IsActive)
        {
            schedule.NextTriggerAt = null;
        }

        schedule.UpdatedAt = DateTime.UtcNow;
        schedule.UpdatedBy = cmd.UpdatedBy;
        await schedules.UpdateAsync(schedule);

        return Result<ReportScheduleDto>.Success(ListReportSchedulesQueryHandler.Map(schedule));
    }
}

public sealed class DeleteReportScheduleCommandHandler(IReportScheduleRepository schedules)
    : IRequestHandler<DeleteReportScheduleCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteReportScheduleCommand cmd, CancellationToken ct)
    {
        var deleted = await schedules.DeleteAsync(cmd.Id, cmd.ClientId);
        if (!deleted)
            return Result<VoidResult>.Failure(Error.NotFound($"ReportSchedule {cmd.Id} not found"));

        return Result<VoidResult>.Success(VoidResult.Value);
    }
}
