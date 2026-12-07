using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Discovery.Api.DependencyInjection;
using Discovery.Api.Filters;
using Discovery.Core.Configuration;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Discovery.Api.Controllers;

/// <summary>
/// Manutenção do banco de dados: diagnóstico físico (índices inválidos, bloat,
/// estatísticas, wraparound), histórico das execuções do job de manutenção e
/// leitura/edição da política de manutenção e retenção.
/// O disparo do job continua em <c>/api/v1/admin/jobs/maintenance/database-maintenance/trigger</c>.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/admin/database-maintenance")]
public class DatabaseMaintenanceController(
    IDatabaseHealthService healthService,
    DiscoveryDbContext db,
    IServerConfigurationRepository serverRepo,
    IServiceProvider services) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Diagnóstico físico do PostgreSQL (somente leitura).</summary>
    [HttpGet("health")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetHealth(CancellationToken ct)
        => Ok(await healthService.GetReportAsync(ct));

    /// <summary>Últimas execuções persistidas da manutenção física.</summary>
    [HttpGet("runs")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetRuns([FromQuery] int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 10, 1, 100);
        var runs = await db.DatabaseMaintenanceRuns.AsNoTracking()
            .OrderByDescending(r => r.StartedAtUtc)
            .Take(take)
            .Select(r => new
            {
                r.Id,
                r.StartedAtUtc,
                r.FinishedAtUtc,
                r.Succeeded,
                r.TableCount,
                r.SuccessCount,
                r.ErrorCount,
                r.DatabaseSizeBytes,
                r.ReclaimedBytes,
                r.ErrorMessage,
            })
            .ToListAsync(ct);

        return Ok(runs);
    }

    /// <summary>Detalhes de uma execução específica, incluindo todas as operações por fase/tabela.</summary>
    [HttpGet("runs/{id:guid}")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetRunDetail(Guid id, CancellationToken ct)
    {
        var run = await db.DatabaseMaintenanceRuns.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id, ct);

        if (run is null)
            return NotFound(new { error = "Execução de manutenção não encontrada." });

        List<DatabaseMaintenanceOperationDto> operations;
        try
        {
            operations = JsonSerializer.Deserialize<List<DatabaseMaintenanceOperationDto>>(run.OperationsJson, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            operations = [];
        }

        return Ok(new
        {
            run.Id,
            run.StartedAtUtc,
            run.FinishedAtUtc,
            run.Succeeded,
            run.TableCount,
            run.SuccessCount,
            run.ErrorCount,
            run.DatabaseSizeBytes,
            run.ReclaimedBytes,
            run.ErrorMessage,
            operations,
        });
    }

    /// <summary>Configuração atual de manutenção física e retenção de dados.</summary>
    [HttpGet("settings")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetSettings()
    {
        var server = await serverRepo.GetOrCreateDefaultAsync();
        var retention = ParseRetention(server.RetentionSettingsJson);
        return Ok(BuildSettingsResponse(retention));
    }

    /// <summary>Atualiza a configuração de manutenção física e retenção, reagendando o job Quartz.</summary>
    [HttpPut("settings")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> UpdateSettings([FromBody] UpdateDatabaseMaintenanceSettingsRequest? request)
    {
        if (request is null)
            return BadRequest(new { error = "Corpo da requisição é obrigatório." });

        var server = await serverRepo.GetOrCreateDefaultAsync();
        var retention = ParseRetention(server.RetentionSettingsJson);

        if (request.Maintenance is not null)
        {
            var candidate = request.Maintenance.Normalize();
            try
            {
                _ = new CronExpression(candidate.Schedule);
            }
            catch (FormatException)
            {
                return BadRequest(new { error = $"Expressão cron inválida: '{candidate.Schedule}'." });
            }
            retention.DatabaseMaintenance = candidate;
        }

        if (request.Retention is not null)
        {
            var r = request.Retention;
            if (r.LogRetentionDays.HasValue) retention.LogRetentionDays = Math.Clamp(r.LogRetentionDays.Value, 1, 3650);
            if (r.NotificationRetentionDays.HasValue) retention.NotificationRetentionDays = Math.Clamp(r.NotificationRetentionDays.Value, 1, 3650);
            if (r.PushSubscriptionRetentionDays.HasValue) retention.PushSubscriptionRetentionDays = Math.Clamp(r.PushSubscriptionRetentionDays.Value, 1, 3650);
            if (r.AgentCommandRetentionDays.HasValue) retention.AgentCommandRetentionDays = Math.Clamp(r.AgentCommandRetentionDays.Value, 1, 3650);
            if (r.SessionRetentionDays.HasValue) retention.SessionRetentionDays = Math.Clamp(r.SessionRetentionDays.Value, 1, 3650);
            if (r.TokenExpiredGraceDays.HasValue) retention.TokenExpiredGraceDays = Math.Clamp(r.TokenExpiredGraceDays.Value, 1, 3650);
            if (r.SyncPingRetentionDays.HasValue) retention.SyncPingRetentionDays = Math.Clamp(r.SyncPingRetentionDays.Value, 1, 3650);
            if (r.TelemetryRetentionDays.HasValue) retention.TelemetryRetentionDays = Math.Clamp(r.TelemetryRetentionDays.Value, 1, 3650);
            if (r.AutomationReportRetentionDays.HasValue) retention.AutomationReportRetentionDays = Math.Clamp(r.AutomationReportRetentionDays.Value, 1, 3650);
            if (r.AgentLabelChangeLogRetentionDays.HasValue) retention.AgentLabelChangeLogRetentionDays = Math.Clamp(r.AgentLabelChangeLogRetentionDays.Value, 1, 3650);
            if (r.SensorRawSampleRetentionDays.HasValue) retention.SensorRawSampleRetentionDays = Math.Clamp(r.SensorRawSampleRetentionDays.Value, 1, 3650);
            if (r.SensorRollupRetentionDays.HasValue) retention.SensorRollupRetentionDays = Math.Clamp(r.SensorRollupRetentionDays.Value, 1, 3650);
            if (r.SensorEventRetentionDays.HasValue) retention.SensorEventRetentionDays = Math.Clamp(r.SensorEventRetentionDays.Value, 1, 3650);
            if (r.AiChatExpiryDays.HasValue) retention.AiChatExpiryDays = Math.Clamp(r.AiChatExpiryDays.Value, 1, 3650);
            if (r.AiChatGraceDays.HasValue) retention.AiChatGraceDays = Math.Clamp(r.AiChatGraceDays.Value, 1, 3650);
            if (r.MaintenanceRunRetentionDays.HasValue) retention.MaintenanceRunRetentionDays = Math.Clamp(r.MaintenanceRunRetentionDays.Value, 7, 3650);
        }

        server.RetentionSettingsJson = JsonSerializer.Serialize(retention, JsonOptions);
        await serverRepo.UpdateAsync(server);

        if (request.Maintenance is not null)
        {
            await Discovery.Api.DependencyInjection.QuartzServiceCollectionExtensions
                .ApplyDatabaseMaintenanceScheduleAsync(services);
        }

        return Ok(BuildSettingsResponse(retention));
    }

    private static RetentionSettings ParseRetention(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
            return new RetentionSettings { DatabaseMaintenance = new DatabaseMaintenanceSettings() };

        try
        {
            var parsed = JsonSerializer.Deserialize<RetentionSettings>(json, JsonOptions) ?? new RetentionSettings();
            parsed.DatabaseMaintenance = (parsed.DatabaseMaintenance ?? new DatabaseMaintenanceSettings()).Normalize();
            return parsed;
        }
        catch (JsonException)
        {
            return new RetentionSettings { DatabaseMaintenance = new DatabaseMaintenanceSettings() };
        }
    }

    private static object BuildSettingsResponse(RetentionSettings retention) => new
    {
        maintenance = (retention.DatabaseMaintenance ?? new DatabaseMaintenanceSettings()).Normalize(),
        retention = new
        {
            retention.LogRetentionDays,
            retention.NotificationRetentionDays,
            retention.PushSubscriptionRetentionDays,
            retention.AgentCommandRetentionDays,
            retention.SessionRetentionDays,
            retention.TokenExpiredGraceDays,
            retention.SyncPingRetentionDays,
            retention.TelemetryRetentionDays,
            retention.AutomationReportRetentionDays,
            retention.AgentLabelChangeLogRetentionDays,
            retention.SensorRawSampleRetentionDays,
            retention.SensorRollupRetentionDays,
            retention.SensorEventRetentionDays,
            retention.AiChatExpiryDays,
            retention.AiChatGraceDays,
            retention.MaintenanceRunRetentionDays,
        },
    };

    public sealed record DatabaseMaintenanceOperationDto(
        string Phase,
        string Target,
        bool Ok,
        long DurationMs,
        string? Error);

    public sealed record UpdateDatabaseMaintenanceSettingsRequest(
        DatabaseMaintenanceSettings? Maintenance,
        UpdateRetentionSummaryRequest? Retention);

    public sealed record UpdateRetentionSummaryRequest(
        int? LogRetentionDays,
        int? NotificationRetentionDays,
        int? PushSubscriptionRetentionDays,
        int? AgentCommandRetentionDays,
        int? SessionRetentionDays,
        int? TokenExpiredGraceDays,
        int? SyncPingRetentionDays,
        int? TelemetryRetentionDays,
        int? AutomationReportRetentionDays,
        int? AgentLabelChangeLogRetentionDays,
        int? SensorRawSampleRetentionDays,
        int? SensorRollupRetentionDays,
        int? SensorEventRetentionDays,
        int? AiChatExpiryDays,
        int? AiChatGraceDays,
        int? MaintenanceRunRetentionDays);
}
