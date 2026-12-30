using System.Text.Json;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.AiCost;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Estimador de custo de IA em USD. O schema de chat persiste apenas
/// tokens_used (total da resposta); preços de referência gpt-4o-mini:
/// input $0.15/1M, output $0.60/1M. Enquanto não houver persistência do
/// split prompt/completion, todo o uso é atribuído a outputTokens.
/// </summary>
public static class AiCostEstimator
{
    public const decimal InputPricePerMillion = 0.15m;
    public const decimal OutputPricePerMillion = 0.60m;

    public static double EstimateUsd(long inputTokens, long outputTokens)
        => (double)Math.Round(
            inputTokens * InputPricePerMillion / 1_000_000m
            + outputTokens * OutputPricePerMillion / 1_000_000m,
            6, MidpointRounding.AwayFromZero);
}

/// <summary>
/// Agregação do painel de custo de IA (cockpit) + leitor de custo mensal
/// usado pelo enforcement de orçamento do AiCostControlService.
/// </summary>
public class AiCostCockpitQueryHandler(DiscoveryDbContext db)
    : IRequestHandler<GetAiCostCockpitQuery, Result<AiCostCockpitDto>>, IAiMonthlyCostReader
{
    public async ValueTask<Result<AiCostCockpitDto>> Handle(GetAiCostCockpitQuery q, CancellationToken ct)
    {
        var from = q.FromUtc ?? DateTime.UtcNow.AddDays(-30);
        var to = q.ToUtc ?? DateTime.UtcNow;

        var baseQuery = db.AiChatMessages.AsNoTracking()
            .Where(m => m.CreatedAt >= from && m.CreatedAt <= to && m.Session != null)
            .Join(db.AiChatSessions.AsNoTracking(),
                m => m.SessionId, s => s.Id,
                (m, s) => new { m.Role, m.TokensUsed, m.ToolName, s.ClientId })
            .Where(r => q.ClientId == null || r.ClientId == q.ClientId);

        var clientAggs = await baseQuery
            .GroupBy(r => r.ClientId)
            .Select(g => new
            {
                ClientId = g.Key,
                InputTokens = g.Sum(x => x.Role == "user" ? (long)(x.TokensUsed ?? 0) : 0L),
                OutputTokens = g.Sum(x => x.Role == "assistant" ? (long)(x.TokensUsed ?? 0) : 0L),
                Requests = g.Count(x => x.Role == "assistant" && x.TokensUsed != null)
            })
            .ToListAsync(ct);

        var ticketAiByClient = new Dictionary<Guid, (int Requests, long OutputTokens)>();
        var ticketAiByTool = new Dictionary<string, (int Calls, long Tokens)>(StringComparer.Ordinal);

        if (db.Model.FindEntityType(typeof(LogEntry)) is not null)
        {
            var ticketAiLogs = await db.Logs.AsNoTracking()
                .Where(l => l.Type == LogType.AiChat
                    && (l.Message == "ticket_executive_summary"
                        || l.Message == "ticket_suggest_reply"
                        || l.Message == "report_explorer_ai")
                    && l.CreatedAt >= from
                    && l.CreatedAt <= to
                    && l.ClientId != null
                    && (q.ClientId == null || l.ClientId == q.ClientId))
                .Select(l => new { ClientId = l.ClientId!.Value, l.Message, l.DataJson })
                .ToListAsync(ct);

            foreach (var log in ticketAiLogs)
            {
                var (tokens, operation) = ParseTicketAiTelemetry(log.DataJson, log.Message);

                var prevClient = ticketAiByClient.GetValueOrDefault(log.ClientId);
                ticketAiByClient[log.ClientId] = (prevClient.Requests + 1, prevClient.OutputTokens + tokens);

                var prevTool = ticketAiByTool.GetValueOrDefault(operation);
                ticketAiByTool[operation] = (prevTool.Calls + 1, prevTool.Tokens + tokens);
            }
        }

        var chatByClient = clientAggs.ToDictionary(c => c.ClientId);
        var clientIds = chatByClient.Keys
            .Union(ticketAiByClient.Keys)
            .Distinct()
            .ToList();

        var clientNames = await db.Clients.AsNoTracking()
            .Where(c => clientIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name })
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var budgets = await db.ClientConfigurations.AsNoTracking()
            .Where(c => clientIds.Contains(c.ClientId))
            .Select(c => new { c.ClientId, c.AIIntegrationSettingsJson })
            .ToDictionaryAsync(c => c.ClientId, c => c.AIIntegrationSettingsJson, ct);

        var byClient = clientIds.Select(clientId =>
            {
                chatByClient.TryGetValue(clientId, out var chat);
                ticketAiByClient.TryGetValue(clientId, out var ticketAi);

                var reqs = (chat?.Requests ?? 0) + ticketAi.Requests;
                var inTok = chat?.InputTokens ?? 0L;
                var outTok = (chat?.OutputTokens ?? 0L) + ticketAi.OutputTokens;

                return new AiCostClientDto(
                    clientId,
                    clientNames.TryGetValue(clientId, out var name)
                        ? name
                        : (clientId == Guid.Empty ? "Global" : clientId.ToString()),
                    reqs,
                    inTok,
                    outTok,
                    AiCostEstimator.EstimateUsd(inTok, outTok),
                    ReadBudget(budgets.GetValueOrDefault(clientId)));
            })
            .OrderByDescending(c => c.CostUsd)
            .ToList();

        long inputTokens = byClient.Sum(c => c.InputTokens);
        long outputTokens = byClient.Sum(c => c.OutputTokens);
        var requests = byClient.Sum(c => c.Requests);
        var costUsd = AiCostEstimator.EstimateUsd(inputTokens, outputTokens);

        var topToolsRaw = await baseQuery
            .Where(r => r.Role == "tool" && r.ToolName != null && r.ToolName != "")
            .GroupBy(r => r.ToolName!)
            .Select(g => new { ToolName = g.Key, Calls = g.Count() })
            .OrderByDescending(x => x.Calls)
            .Take(50)
            .ToListAsync(ct);

        var topTools = topToolsRaw
            .Select(t => new AiCostToolDto(
                t.ToolName,
                t.Calls,
                // A execução da tool é local (sem tokens próprios); o custo do
                // LLM permanece nas mensagens assistant que geraram as tool calls.
                0d))
            .Concat(ticketAiByTool.Select(kv => new AiCostToolDto(
                kv.Key,
                kv.Value.Calls,
                AiCostEstimator.EstimateUsd(0, kv.Value.Tokens))))
            .OrderByDescending(t => t.Calls)
            .Take(50)
            .ToList();

        return Result<AiCostCockpitDto>.Success(new AiCostCockpitDto(
            from, to,
            new AiCostCockpitTotalsDto(requests, inputTokens, outputTokens, costUsd),
            byClient, topTools));
    }

    public async Task<double?> GetMonthToDateCostUsdAsync(Guid clientId, CancellationToken ct = default)
    {
        try
        {
            var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var tokens = await db.AiChatMessages.AsNoTracking()
                .Where(m => m.CreatedAt >= monthStart && m.Role == "assistant" && m.TokensUsed != null)
                .Join(db.AiChatSessions.AsNoTracking(),
                    m => m.SessionId, s => s.Id,
                    (m, s) => new { m.TokensUsed, s.ClientId })
                .Where(r => r.ClientId == clientId)
                .SumAsync(r => (long?)r.TokensUsed ?? 0, ct);

            if (db.Model.FindEntityType(typeof(LogEntry)) is not null)
            {
                var ticketAiLogs = await db.Logs.AsNoTracking()
                    .Where(l => l.CreatedAt >= monthStart
                        && l.ClientId == clientId
                        && l.Type == LogType.AiChat
                        && (l.Message == "ticket_executive_summary"
                            || l.Message == "ticket_suggest_reply"
                            || l.Message == "report_explorer_ai"))
                    .Select(l => l.DataJson)
                    .ToListAsync(ct);

                foreach (var dataJson in ticketAiLogs)
                {
                    var (ticketTokens, _) = ParseTicketAiTelemetry(dataJson, string.Empty);
                    tokens += ticketTokens;
                }
            }

            return AiCostEstimator.EstimateUsd(0, tokens);
        }
        catch
        {
            // Fail-open: sem leitura de custo, o enforcement de orçamento não bloqueia.
            return null;
        }
    }

    private static (long TokensUsed, string Operation) ParseTicketAiTelemetry(string? dataJson, string fallbackOperation)
    {
        var operation = fallbackOperation;
        long tokens = 0;

        if (string.IsNullOrWhiteSpace(dataJson))
            return (0, operation);

        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (0, operation);

            if (root.TryGetProperty("tokensUsed", out var tokProp) && tokProp.ValueKind == JsonValueKind.Number)
            {
                if (tokProp.TryGetInt64(out var parsed) && parsed > 0)
                    tokens = parsed;
            }
            if (root.TryGetProperty("operation", out var opProp) && opProp.ValueKind == JsonValueKind.String)
            {
                var opVal = opProp.GetString();
                if (!string.IsNullOrWhiteSpace(opVal))
                    operation = opVal;
            }
        }
        catch (JsonException)
        {
            return (0, operation);
        }

        return (tokens, operation);
    }

    /// <summary>Lê budgetUsdMonthly do override JSON do cliente (fail-open: null em qualquer falha).</summary>
    internal static double? ReadBudget(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
            return null;

        try
        {
            // Case-insensitive: o console grava o JSON em camelCase.
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var overrideSettings = JsonSerializer.Deserialize<AIIntegrationSettingsOverride>(settingsJson, options);
            return overrideSettings?.BudgetUsdMonthly;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}