using Discovery.Core.Entities;
using Discovery.Core.DTOs;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Discovery.Infrastructure.Repositories;

public class LogRepository : ILogRepository
{
    private readonly DiscoveryDbContext _db;
    private readonly IAgentMessaging _messaging;
    private readonly ILogger<LogRepository> _logger;

    public LogRepository(DiscoveryDbContext db, IAgentMessaging messaging, ILogger<LogRepository> logger)
    {
        _db = db;
        _messaging = messaging;
        _logger = logger;
    }

    public async Task<LogEntry> CreateAsync(LogEntry entry)
    {
        entry.Id = IdGenerator.NewId();
        entry.CreatedAt = DateTime.UtcNow;

        const int maxFkRetries = 3;
        for (var attempt = 0; attempt <= maxFkRetries; attempt++)
        {
            _db.Logs.Add(entry);
            try
            {
                await _db.SaveChangesAsync();
                break;
            }
            catch (DbUpdateException ex) when (attempt < maxFkRetries && ex.InnerException is PostgresException { SqlState: "23503" } pgEx)
            {
                // Desanexa para nunca envenenar o ChangeTracker do DbContext da request.
                _db.Entry(entry).State = EntityState.Detached;

                // Postgres reporta apenas uma violação de FK por INSERT; o loop trata
                // múltiplos campos inválidos (ex.: ClientId e SiteId simultaneamente).
                switch (pgEx.ConstraintName)
                {
                    case "fk_logs_client" when entry.ClientId.HasValue:
                        entry.ClientId = null;
                        break;
                    case "fk_logs_site" when entry.SiteId.HasValue:
                        entry.SiteId = null;
                        break;
                    case "fk_logs_agent" when entry.AgentId.HasValue:
                        entry.AgentId = null;
                        break;
                    default:
                        entry.ClientId = null;
                        entry.SiteId = null;
                        entry.AgentId = null;
                        break;
                }
            }
            catch
            {
                _db.Entry(entry).State = EntityState.Detached;
                throw;
            }
        }

        // Publish dashboard event de forma resiliente — falhas de NATS não devem quebrar a request.
        // Isso pode acontecer quando o agent é órfão (clientId nulo) ou o NATS está indisponível.
        try
        {
            await _messaging.PublishDashboardEventAsync(
                DashboardEventMessage.Create(
                    "LogCreated",
                    new
                    {
                        logId = entry.Id,
                        entry.ClientId,
                        entry.SiteId,
                        entry.AgentId,
                        level = entry.Level.ToString(),
                        type = entry.Type.ToString()
                    },
                    entry.ClientId,
                    entry.SiteId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Falha ao publicar evento dashboard LogCreated para AgentId={AgentId}. Log persistido no DB normalmente.",
                entry.AgentId);
        }

        return entry;
    }

    public async Task<IEnumerable<LogEntry>> QueryAsync(LogQuery query)
    {
        var logQuery = BuildFilteredQuery(query);

        var limit = Math.Clamp(query.Limit, 1, 500);
        var offset = query.Offset < 0 ? 0 : query.Offset;

        return await logQuery
            .OrderByDescending(log => log.CreatedAt)
            .ThenByDescending(log => log.Id)
            .Skip(offset)
            .Take(limit)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<LogEntry>> QueryPageAsync(LogQuery query)
    {
        var limit = Math.Clamp(query.Limit, 1, 500);
        var logQuery = BuildFilteredQuery(query);

        if (query.CursorCreatedAtUtc.HasValue && query.CursorId.HasValue)
        {
            var cursorCreatedAtUtc = query.CursorCreatedAtUtc.Value;
            var cursorId = query.CursorId.Value;

            logQuery = logQuery.Where(log =>
                log.CreatedAt < cursorCreatedAtUtc ||
                (log.CreatedAt == cursorCreatedAtUtc && log.Id.CompareTo(cursorId) < 0));
        }

        return await logQuery
            .OrderByDescending(log => log.CreatedAt)
            .ThenByDescending(log => log.Id)
            .Take(limit + 1)
            .ToListAsync();
    }

    public async Task<LogSummaryRawDto> GetSummaryAsync(LogQuery query)
    {
        var logQuery = BuildFilteredQuery(query);

        var total = await logQuery.CountAsync();

        var levelsRaw = await logQuery
            .GroupBy(log => log.Level)
            .Select(group => new { Key = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Key)
            .ToListAsync();

        var sourcesRaw = await logQuery
            .GroupBy(log => log.Source)
            .Select(group => new { Key = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Key)
            .ToListAsync();

        var typesRaw = await logQuery
            .GroupBy(log => log.Type)
            .Select(group => new { Key = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Key)
            .ToListAsync();

        var clients = await logQuery
            .Where(log => log.ClientId.HasValue)
            .GroupBy(log => log.ClientId!.Value)
            .Select(group => new { Id = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Id)
            .Take(10)
            .ToListAsync();

        var sites = await logQuery
            .Where(log => log.SiteId.HasValue)
            .GroupBy(log => log.SiteId!.Value)
            .Select(group => new { Id = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Id)
            .Take(10)
            .ToListAsync();

        var agents = await logQuery
            .Where(log => log.AgentId.HasValue)
            .GroupBy(log => log.AgentId!.Value)
            .Select(group => new { Id = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Id)
            .Take(10)
            .ToListAsync();

        return new LogSummaryRawDto(
            total,
            levelsRaw.Select(item => new LogFacetCountDto(item.Key.ToString(), item.Count)).ToList(),
            sourcesRaw.Select(item => new LogFacetCountDto(item.Key.ToString(), item.Count)).ToList(),
            typesRaw.Select(item => new LogFacetCountDto(item.Key.ToString(), item.Count)).ToList(),
            clients.Select(item => (item.Id, item.Count)).ToList(),
            sites.Select(item => (item.Id, item.Count)).ToList(),
            agents.Select(item => (item.Id, item.Count)).ToList());
    }

    public async Task<int> PurgeAsync(DateTime cutoff)
    {
        return await _db.Logs
            .Where(log => log.CreatedAt < cutoff)
            .ExecuteDeleteAsync();
    }

    private static string JsonPairDocument(string key, string value) =>
        "{\"" + key + "\":" + System.Text.Json.JsonSerializer.Serialize(value) + "}";

    /// <summary>
    /// Match exato de chave-valor (com e sem espaço após ':') para providers sem
    /// jsonb — evita falso positivo de substring em valores parciais.
    /// </summary>
    private static bool MatchesJsonString(string? dataJson, string key, string value)
    {
        if (string.IsNullOrEmpty(dataJson))
            return false;

        var lower = dataJson.ToLowerInvariant();
        var lowerValue = value.ToLowerInvariant();
        return lower.Contains("\"" + key + "\":\"" + lowerValue + "\"") ||
               lower.Contains("\"" + key + "\": \"" + lowerValue + "\"");
    }

    private IQueryable<LogEntry> BuildFilteredQuery(LogQuery query)
    {
        IQueryable<LogEntry> logQuery = _db.Logs.AsNoTracking();

        if (!query.HasGlobalAccess)
        {
            var allowedClientIds = query.AllowedClientIds.Distinct().ToArray();
            var allowedSiteIds = query.AllowedSiteIds.Distinct().ToArray();

            if (allowedClientIds.Length == 0 && allowedSiteIds.Length == 0)
                return _db.Logs.Where(_ => false);

            // When filtering by a specific agent, include logs that match the agent
            // even if they lack client_id/site_id (agent-scoped logs).
            // The controller enforces permission checks separately.
            if (query.AgentId.HasValue)
            {
                logQuery = logQuery.Where(log =>
                    log.AgentId == query.AgentId.Value ||
                    (log.ClientId.HasValue && allowedClientIds.Contains(log.ClientId.Value)) ||
                    (log.SiteId.HasValue && allowedSiteIds.Contains(log.SiteId.Value)));
            }
            else
            {
                logQuery = logQuery.Where(log =>
                    (log.ClientId.HasValue && allowedClientIds.Contains(log.ClientId.Value)) ||
                    (log.SiteId.HasValue && allowedSiteIds.Contains(log.SiteId.Value)));
            }
        }

        if (query.ClientId.HasValue)
            logQuery = logQuery.Where(log => log.ClientId == query.ClientId);
        if (query.SiteId.HasValue)
            logQuery = logQuery.Where(log => log.SiteId == query.SiteId);
        if (query.AgentId.HasValue)
            logQuery = logQuery.Where(log => log.AgentId == query.AgentId);
        if (query.Type.HasValue)
            logQuery = logQuery.Where(log => log.Type == query.Type.Value);
        if (query.Level.HasValue)
            logQuery = logQuery.Where(log => log.Level == query.Level.Value);
        if (query.Source.HasValue)
            logQuery = logQuery.Where(log => log.Source == query.Source.Value);
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var search = query.SearchText.Trim().ToLowerInvariant();
            logQuery = logQuery.Where(log =>
                log.Message.ToLower().Contains(search) ||
                (log.DataJson != null && log.DataJson.ToLower().Contains(search)));
        }
        // Filtros sobre data_json: no Postgres usamos contenção jsonb (@>), que
        // compara chave/valor exatos — evita o falso positivo do match por
        // substring. Providers sem jsonb (ex.: InMemory nos testes) usam match
        // exato de chave-valor no texto.
        var useJsonb = _db.Database.IsNpgsql();

        // As chaves gravadas em data_json são PascalCase (JsonSerializer.Serialize
        // sem política de nomes), mas aceitamos também camelCase como defesa.
        if (!string.IsNullOrWhiteSpace(query.TraceId))
        {
            var traceId = query.TraceId.Trim();
            if (useJsonb)
            {
                var pascal = JsonPairDocument("TraceId", traceId);
                var camel = JsonPairDocument("traceId", traceId);
                logQuery = logQuery.Where(log =>
                    log.DataJson != null &&
                    (EF.Functions.JsonContains(log.DataJson, pascal) ||
                     EF.Functions.JsonContains(log.DataJson, camel)));
            }
            else
            {
                logQuery = logQuery.Where(log => MatchesJsonString(log.DataJson, "traceid", traceId));
            }
        }
        if (!string.IsNullOrWhiteSpace(query.CorrelationId))
        {
            var correlationId = query.CorrelationId.Trim();
            if (useJsonb)
            {
                var pascal = JsonPairDocument("CorrelationId", correlationId);
                var camel = JsonPairDocument("correlationId", correlationId);
                logQuery = logQuery.Where(log =>
                    log.DataJson != null &&
                    (EF.Functions.JsonContains(log.DataJson, pascal) ||
                     EF.Functions.JsonContains(log.DataJson, camel)));
            }
            else
            {
                logQuery = logQuery.Where(log => MatchesJsonString(log.DataJson, "correlationid", correlationId));
            }
        }
        if (!string.IsNullOrWhiteSpace(query.RequestPath))
        {
            var requestPath = query.RequestPath.Trim();
            var lowerPath = requestPath.ToLowerInvariant();
            if (useJsonb)
            {
                var pathPascal = JsonPairDocument("Path", requestPath);
                var requestPathPascal = JsonPairDocument("RequestPath", requestPath);
                var pathCamel = JsonPairDocument("path", requestPath);
                var requestPathCamel = JsonPairDocument("requestPath", requestPath);
                logQuery = logQuery.Where(log =>
                    log.Message.ToLower().Contains(lowerPath) ||
                    (log.DataJson != null &&
                     (EF.Functions.JsonContains(log.DataJson, pathPascal) ||
                      EF.Functions.JsonContains(log.DataJson, requestPathPascal) ||
                      EF.Functions.JsonContains(log.DataJson, pathCamel) ||
                      EF.Functions.JsonContains(log.DataJson, requestPathCamel))));
            }
            else
            {
                logQuery = logQuery.Where(log =>
                    log.Message.ToLower().Contains(lowerPath) ||
                    (log.DataJson != null &&
                     (MatchesJsonString(log.DataJson, "path", requestPath) ||
                      MatchesJsonString(log.DataJson, "requestpath", requestPath))));
            }
        }
        if (query.StatusCode.HasValue)
        {
            var statusCode = query.StatusCode.Value;
            if (useJsonb)
            {
                var pascal = "{\"StatusCode\":" + statusCode + "}";
                var camel = "{\"statusCode\":" + statusCode + "}";
                logQuery = logQuery.Where(log =>
                    log.DataJson != null &&
                    (EF.Functions.JsonContains(log.DataJson, pascal) ||
                     EF.Functions.JsonContains(log.DataJson, camel)));
            }
            else
            {
                var statusCodeNeedle = "\"statuscode\":" + statusCode;
                var statusCodeNeedleWithSpace = "\"statuscode\": " + statusCode;
                logQuery = logQuery.Where(log =>
                    log.DataJson != null &&
                    (log.DataJson.ToLower().Contains(statusCodeNeedle) ||
                     log.DataJson.ToLower().Contains(statusCodeNeedleWithSpace)));
            }
        }
        if (query.From.HasValue)
            logQuery = logQuery.Where(log => log.CreatedAt >= query.From.Value);
        if (query.To.HasValue)
            logQuery = logQuery.Where(log => log.CreatedAt <= query.To.Value);

        return logQuery;
    }
}
