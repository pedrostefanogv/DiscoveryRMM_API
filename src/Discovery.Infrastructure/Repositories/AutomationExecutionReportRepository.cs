using System.Linq.Expressions;
using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.DTOs;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Repositories;

public class AutomationExecutionReportRepository : IAutomationExecutionReportRepository
{
    /// <summary>
    /// Estado terminal nunca regride. Fonte única da guarda usada pelos UPDATEs
    /// condicionais (ack/result): callbacks podem chegar fora de ordem — o agent
    /// mantém fila persistente de callbacks e reenvia o ack após uma
    /// indisponibilidade da API, então um ack tardio não pode rebaixar uma
    /// execução Completed/Failed/Cancelled de volta para Acknowledged (isso
    /// mostrava a execução como não concluída e permitia reprocessar o result).
    /// </summary>
    internal static readonly Expression<Func<AutomationExecutionReport, bool>> NotTerminal =
        x => x.Status != AutomationExecutionStatus.Completed
             && x.Status != AutomationExecutionStatus.Failed
             && x.Status != AutomationExecutionStatus.Cancelled;

    /// <summary>Mesma guarda em memória, para os curto-circuitos de idempotência.</summary>
    private static readonly Func<AutomationExecutionReport, bool> NotTerminalFunc = NotTerminal.Compile();

    private readonly DiscoveryDbContext _db;
    private readonly IAgentRepository _agentRepository;
    private readonly ISiteRepository _siteRepository;
    private readonly IAgentMessaging _messaging;

    public AutomationExecutionReportRepository(
        DiscoveryDbContext db,
        IAgentRepository agentRepository,
        ISiteRepository siteRepository,
        IAgentMessaging messaging)
    {
        _db = db;
        _agentRepository = agentRepository;
        _siteRepository = siteRepository;
        _messaging = messaging;
    }

    /// <summary>Limite máximo de caracteres para stdout/stderr em texto puro encapsulado em JSONB.</summary>
    internal const int MaxRawOutputChars = 65_536;

    /// <summary>
    /// Garante que o payload gravado em colunas <c>jsonb</c> (<c>request_metadata_json</c>,
    /// <c>ack_metadata_json</c>, <c>result_metadata_json</c>) seja sempre JSON válido:
    /// - Se já for um objeto/array JSON válido, preserva como está (removendo NUL bytes rejeitados pelo PostgreSQL).
    /// - Se for texto puro (ex.: stdout de scripts PowerShell/Bash recebidos via NATS),
    ///   encapsula em <c>{"output":"..."}</c> (com <c>outputTruncated:true</c> acima de 64 KiB),
    ///   no formato esperado por <c>executionOutputFromMetadata</c> no console web.
    /// </summary>
    internal static string? NormalizeMetadataJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var sanitized = raw.IndexOf('\0') >= 0 ? raw.Replace("\0", string.Empty) : raw;
        var trimmed = sanitized.Trim();
        if (trimmed.Length == 0)
            return null;

        if ((trimmed[0] == '{' && trimmed[^1] == '}') || (trimmed[0] == '[' && trimmed[^1] == ']'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    return trimmed;
            }
            catch (JsonException)
            {
                // Não é JSON válido — trata como texto puro abaixo.
            }
        }

        var truncated = sanitized.Length > MaxRawOutputChars;
        var text = truncated ? sanitized[..MaxRawOutputChars] : sanitized;
        return truncated
            ? JsonSerializer.Serialize(new { output = text, outputTruncated = true })
            : JsonSerializer.Serialize(new { output = text });
    }

    public async Task<AutomationExecutionReport> CreateAsync(AutomationExecutionReport report)
    {
        report.Id = IdGenerator.NewId();
        if (!string.IsNullOrWhiteSpace(report.CorrelationId) && report.CorrelationId.Length > 64)
            report.CorrelationId = report.CorrelationId[..64];
        report.RequestMetadataJson = NormalizeMetadataJson(report.RequestMetadataJson);
        report.AckMetadataJson = NormalizeMetadataJson(report.AckMetadataJson);
        report.ResultMetadataJson = NormalizeMetadataJson(report.ResultMetadataJson);
        report.CreatedAt = DateTime.UtcNow;
        report.UpdatedAt = DateTime.UtcNow;
        _db.AutomationExecutionReports.Add(report);
        await _db.SaveChangesAsync();
        await PublishDashboardEventAsync("AutomationExecutionCreated", report.AgentId, report.CommandId, report.Status, report.TaskId, report.ScriptId, report.CorrelationId);
        return report;
    }

    public async Task<AutomationExecutionReport?> GetByCommandIdAsync(Guid commandId)
    {
        return await _db.AutomationExecutionReports
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.CommandId == commandId);
    }

    public async Task<AutomationExecutionReport?> GetByIdAsync(Guid id)
    {
        return await _db.AutomationExecutionReports
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id);
    }

    public async Task<bool> MarkCancelledAsync(Guid executionId, string? errorMessage, DateTime cancelledAt)
    {
        var report = await _db.AutomationExecutionReports
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == executionId);

        if (report is null)
            return false;

        // Filtro de estado no UPDATE: atômico contra a chegada simultânea do
        // resultado do agent.
        var affected = await _db.AutomationExecutionReports
            .Where(x => x.Id == executionId
                && x.Status != AutomationExecutionStatus.Completed
                && x.Status != AutomationExecutionStatus.Failed
                && x.Status != AutomationExecutionStatus.Cancelled)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, _ => AutomationExecutionStatus.Cancelled)
                .SetProperty(x => x.ErrorMessage, _ => errorMessage)
                .SetProperty(x => x.ResultReceivedAt, _ => cancelledAt)
                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow));

        if (affected > 0)
        {
            await PublishDashboardEventAsync(
                "AutomationExecutionResult", report.AgentId, report.CommandId,
                AutomationExecutionStatus.Cancelled, report.TaskId, report.ScriptId, report.CorrelationId);
        }

        return affected > 0;
    }

    public async Task<IReadOnlyList<AutomationExecutionReport>> GetByAgentIdAsync(
        Guid agentId,
        int limit = 100,
        AutomationExecutionStatus? status = null,
        AutomationExecutionSourceType? sourceType = null,
        Guid? taskId = null,
        Guid? scriptId = null,
        string? correlationId = null)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var query = _db.AutomationExecutionReports
            .AsNoTracking()
            .Where(x => x.AgentId == agentId);

        if (status.HasValue)
            query = query.Where(x => x.Status == status.Value);
        if (sourceType.HasValue)
            query = query.Where(x => x.SourceType == sourceType.Value);
        if (taskId.HasValue)
            query = query.Where(x => x.TaskId == taskId.Value);
        if (scriptId.HasValue)
            query = query.Where(x => x.ScriptId == scriptId.Value);
        if (!string.IsNullOrWhiteSpace(correlationId))
            query = query.Where(x => x.CorrelationId == correlationId);

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .Take(safeLimit)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<AutomationExecutionReport>> GetByTaskIdAsync(Guid taskId, int limit = 100)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        return await _db.AutomationExecutionReports
            .AsNoTracking()
            .Where(x => x.TaskId == taskId)
            .OrderByDescending(x => x.CreatedAt)
            .Take(safeLimit)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<AutomationExecutionReport>> GetPageByTaskIdAsync(
        Guid taskId,
        string? cursor,
        int limit,
        AutomationExecutionStatus? status = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<Guid>? allowedAgentIds = null)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        var query = _db.AutomationExecutionReports
            .AsNoTracking()
            .Where(x => x.TaskId == taskId);

        if (status.HasValue)
            query = query.Where(x => x.Status == status.Value);

        if (allowedAgentIds is not null)
            query = query.Where(x => allowedAgentIds.Contains(x.AgentId));

        if (CursorPaginationHelper.TryDecodeCreatedAtCursor(cursor, out var cursorCreatedAt, out var cursorId))
        {
            query = CursorPaginationHelper.ApplyCreatedAtCursor(
                query, cursorCreatedAt, cursorId, x => x.CreatedAt, x => x.Id);
        }

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(safeLimit + 1)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AutomationExecutionReport>> GetByScriptIdAsync(Guid scriptId, int limit = 100)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        return await _db.AutomationExecutionReports
            .AsNoTracking()
            .Where(x => x.ScriptId == scriptId)
            .OrderByDescending(x => x.CreatedAt)
            .Take(safeLimit)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<AutomationExecutionReport>> GetPageByScriptIdAsync(
        Guid scriptId,
        string? cursor,
        int limit,
        AutomationExecutionStatus? status = null,
        string? agentSearch = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<Guid>? allowedAgentIds = null)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        var query = _db.AutomationExecutionReports
            .AsNoTracking()
            .Where(x => x.ScriptId == scriptId);

        if (status.HasValue)
            query = query.Where(x => x.Status == status.Value);

        if (allowedAgentIds is not null)
            query = query.Where(x => allowedAgentIds.Contains(x.AgentId));

        if (!string.IsNullOrWhiteSpace(agentSearch))
        {
            var term = agentSearch.Trim().ToLowerInvariant();
            var matchingAgentIds = _db.Agents
                .AsNoTracking()
                .Where(a =>
                    a.Hostname.ToLower().Contains(term) ||
                    (a.DisplayName != null && a.DisplayName.ToLower().Contains(term)))
                .Select(a => a.Id);

            query = query.Where(x => matchingAgentIds.Contains(x.AgentId));
        }

        if (CursorPaginationHelper.TryDecodeCreatedAtCursor(cursor, out var cursorCreatedAt, out var cursorId))
        {
            query = CursorPaginationHelper.ApplyCreatedAtCursor(
                query, cursorCreatedAt, cursorId, x => x.CreatedAt, x => x.Id);
        }

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(safeLimit + 1)
            .ToListAsync(cancellationToken);
    }

    public async Task UpsertPolicyExecutionAsync(
        Guid agentId,
        Guid commandId,
        Guid? taskId,
        Guid? scriptId,
        AutomationExecutionSourceType sourceType,
        AutomationExecutionStatus status,
        string? correlationId)
    {
        var existing = await _db.AutomationExecutionReports
            .SingleOrDefaultAsync(x => x.AgentId == agentId && x.CommandId == commandId);

        if (existing is not null)
        {
            // Terminal é definitivo (Failed=3 > Completed=2 na ordem do enum, então
            // comparar só numericamente permitia um result duplicado com desfecho
            // diferente trocar a execução já encerrada). Fora isso, só avança:
            // Dispatched → Acknowledged → Completed/Failed.
            if (NotTerminalFunc(existing) && status > existing.Status)
            {
                existing.Status = status;
                existing.UpdatedAt = DateTime.UtcNow;
                if (status == AutomationExecutionStatus.Acknowledged && existing.AcknowledgedAt is null)
                    existing.AcknowledgedAt = DateTime.UtcNow;
                if (status is AutomationExecutionStatus.Completed or AutomationExecutionStatus.Failed && existing.ResultReceivedAt is null)
                    existing.ResultReceivedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }

            return;
        }

        var report = new AutomationExecutionReport
        {
            Id = IdGenerator.NewId(),
            CommandId = commandId,
            AgentId = agentId,
            TaskId = taskId,
            ScriptId = scriptId,
            SourceType = sourceType,
            Status = status,
            CorrelationId = correlationId,
            AcknowledgedAt = status >= AutomationExecutionStatus.Acknowledged ? DateTime.UtcNow : null,
            ResultReceivedAt = status >= AutomationExecutionStatus.Completed ? DateTime.UtcNow : null,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _db.AutomationExecutionReports.Add(report);
        await _db.SaveChangesAsync();
    }

    public async Task UpdateAckAsync(Guid commandId, Guid? taskId, Guid? scriptId, string? ackMetadataJson, DateTime acknowledgedAt, string? correlationId)
    {
        var report = await _db.AutomationExecutionReports
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(x => x.CommandId == commandId);

        var normalizedAckJson = NormalizeMetadataJson(ackMetadataJson);

        // UPDATE condicional ao estado terminal: um ack que chega depois do
        // result (fila de callbacks do agent reenviada quando a API volta) não
        // pode regredir a execução nem republicar o evento de ack.
        var affected = await _db.AutomationExecutionReports
            .Where(x => x.CommandId == commandId)
            .Where(NotTerminal)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.TaskId, _ => taskId)
                .SetProperty(x => x.ScriptId, _ => scriptId)
                .SetProperty(x => x.AckMetadataJson, _ => normalizedAckJson)
                .SetProperty(x => x.AcknowledgedAt, _ => acknowledgedAt)
                .SetProperty(x => x.Status, _ => AutomationExecutionStatus.Acknowledged)
                .SetProperty(x => x.CorrelationId, x => correlationId ?? x.CorrelationId)
                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow));

        if (affected > 0 && report is not null)
            await PublishDashboardEventAsync("AutomationExecutionAcknowledged", report.AgentId, commandId, AutomationExecutionStatus.Acknowledged, taskId, scriptId, correlationId ?? report.CorrelationId);
    }

    public async Task UpdateResultAsync(Guid commandId, Guid? taskId, Guid? scriptId, bool success, int? exitCode, string? errorMessage, string? resultMetadataJson, DateTime resultReceivedAt, string? correlationId)
    {
        var report = await _db.AutomationExecutionReports
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(x => x.CommandId == commandId);

        // Idempotência: o mesmo comando pode reportar o resultado por dois
        // caminhos (NATS e endpoint de automação). Não reaplica nem republica
        // o evento quando o report já está em estado terminal.
        if (report is not null && !NotTerminalFunc(report))
        {
            return;
        }

        var normalizedResultJson = NormalizeMetadataJson(resultMetadataJson);

        // Filtro de status no próprio UPDATE: torna a idempotência atômica
        // mesmo com NATS e endpoint de automação reportando em paralelo.
        var affected = await _db.AutomationExecutionReports
            .Where(x => x.CommandId == commandId)
            .Where(NotTerminal)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.TaskId, _ => taskId)
                .SetProperty(x => x.ScriptId, _ => scriptId)
                .SetProperty(x => x.ResultMetadataJson, _ => normalizedResultJson)
                .SetProperty(x => x.ResultReceivedAt, _ => resultReceivedAt)
                .SetProperty(x => x.ExitCode, _ => exitCode)
                .SetProperty(x => x.ErrorMessage, _ => errorMessage)
                .SetProperty(x => x.Status, _ => success ? AutomationExecutionStatus.Completed : AutomationExecutionStatus.Failed)
                .SetProperty(x => x.CorrelationId, x => correlationId ?? x.CorrelationId)
                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow));

        if (affected > 0 && report is not null)
        {
            var finalStatus = success ? AutomationExecutionStatus.Completed : AutomationExecutionStatus.Failed;
            await PublishDashboardEventAsync("AutomationExecutionResult", report.AgentId, commandId, finalStatus, taskId, scriptId, correlationId ?? report.CorrelationId, exitCode, errorMessage);
        }
    }

    public async Task UpdateResultFromCommandAsync(Guid commandId, bool success, int? exitCode, string? errorMessage, string? resultMetadataJson, DateTime resultReceivedAt)
    {
        var report = await _db.AutomationExecutionReports
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(x => x.CommandId == commandId);

        if (report is null)
            return;

        // Idempotência: resultado já aplicado (NATS + endpoint de automação).
        if (!NotTerminalFunc(report))
            return;

        var finalStatus = success ? AutomationExecutionStatus.Completed : AutomationExecutionStatus.Failed;
        var normalizedResultJson = NormalizeMetadataJson(resultMetadataJson);

        // UPDATE condicional ao status terminal: atômico contra corrida NATS x HTTP.
        var affected = await _db.AutomationExecutionReports
            .Where(x => x.CommandId == commandId)
            .Where(NotTerminal)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ResultMetadataJson, _ => normalizedResultJson)
                .SetProperty(x => x.ResultReceivedAt, _ => resultReceivedAt)
                .SetProperty(x => x.ExitCode, _ => exitCode)
                .SetProperty(x => x.ErrorMessage, _ => errorMessage)
                .SetProperty(x => x.Status, _ => finalStatus)
                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow));

        if (affected == 0)
            return;

        // A09: o snapshot lido acima é ANTERIOR ao ExecuteUpdate e pode ter
        // TaskId/ScriptId/CorrelationId defasados (ex.: link tardio entre comando e
        // tarefa). Relê o estado efetivamente gravado para publicar o evento com os
        // valores reais.
        var updated = await _db.AutomationExecutionReports
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(x => x.CommandId == commandId);

        if (updated is not null)
            await PublishDashboardEventAsync("AutomationExecutionResult", updated.AgentId, commandId, finalStatus, updated.TaskId, updated.ScriptId, updated.CorrelationId, exitCode, errorMessage);
    }

    public async Task<int> ExpireStaleAsync(
        DateTime createdBeforeUtc,
        string errorMessage,
        DateTime expiredAtUtc,
        CancellationToken cancellationToken = default)
    {
        return await _db.AutomationExecutionReports
            .Where(x => x.CreatedAt < createdBeforeUtc)
            .Where(NotTerminal)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, _ => AutomationExecutionStatus.Failed)
                .SetProperty(x => x.ErrorMessage, _ => errorMessage)
                .SetProperty(x => x.ResultReceivedAt, _ => expiredAtUtc)
                .SetProperty(x => x.UpdatedAt, _ => expiredAtUtc),
                cancellationToken);
    }

    private async Task PublishDashboardEventAsync(
        string eventType,
        Guid agentId,
        Guid? commandId,
        AutomationExecutionStatus status,
        Guid? taskId,
        Guid? scriptId,
        string? correlationId,
        int? exitCode = null,
        string? errorMessage = null)
    {
        var agent = await _agentRepository.GetByIdAsync(agentId);
        Guid? siteId = agent?.SiteId;
        Guid? clientId = null;

        if (siteId.HasValue)
        {
            var site = await _siteRepository.GetByIdAsync(siteId.Value);
            clientId = site?.ClientId;
        }

        await _messaging.PublishDashboardEventAsync(
            DashboardEventMessage.Create(
                eventType,
                BuildExecutionResultPayload(agentId, commandId, status, taskId, scriptId, correlationId, exitCode, errorMessage),
                clientId,
                siteId));
    }

    /// <summary>
    /// Payload do evento de dashboard. O evento de RESULTADO carrega exitCode/errorMessage
    /// para o admin ver o motivo da falha (ex.: "pacote X (Winget) não autorizado para este agent")
    /// sem precisar abrir a tela de execuções. Os outros eventos passam null.
    /// </summary>
    internal static object BuildExecutionResultPayload(
        Guid agentId,
        Guid? commandId,
        AutomationExecutionStatus status,
        Guid? taskId,
        Guid? scriptId,
        string? correlationId,
        int? exitCode,
        string? errorMessage) => new
    {
        agentId,
        commandId,
        status = status.ToString(),
        taskId,
        scriptId,
        correlationId,
        exitCode,
        errorMessage
    };
}
