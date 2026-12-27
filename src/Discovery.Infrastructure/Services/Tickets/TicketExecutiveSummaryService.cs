using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Discovery.Infrastructure.Services.Tickets;

/// <summary>
/// Orquestra agendamento (debounce/cooldown/fechamento), deduplicação por hash,
/// governança FinOps, segurança contra prompt injection e geração/persistência
/// de resumos executivos RAG-ready de chamados.
/// </summary>
public sealed class TicketExecutiveSummaryService(
    DiscoveryDbContext db,
    ITicketRepository ticketRepo,
    IConfigurationResolver configurationResolver,
    IAiChatService aiChat,
    IAiCredentialResolver credentialResolver,
    IAiTokenBudgetResolver tokenBudgetResolver,
    IAiCostControlService costControl,
    ILlmProvider llmProvider,
    TicketAiContextBuilder contextBuilder,
    ILogger<TicketExecutiveSummaryService> logger,
    IAiMonthlyCostReader? monthlyCostReader = null) : ITicketExecutiveSummaryService
{
    public async Task ScheduleOnActivityAsync(Guid ticketId, bool isClosingEvent, CancellationToken ct = default)
    {
        try
        {
            var ticket = await LoadTicketNoTrackingAsync(ticketId, ct);
            if (ticket is null)
                return;

            var (settings, _) = await ResolveAiSettingsAsync(ticket.SiteId, ticket.ClientId, ct);
            if (!settings.Enabled || !settings.ChatAIEnabled || !settings.ExecutiveSummaryAutoEnabled)
                return;

            var now = DateTimeOffset.UtcNow;
            var existing = await db.TicketAiSummaries.FirstOrDefaultAsync(s => s.TicketId == ticketId, ct);

            if (isClosingEvent && settings.ExecutiveSummaryGenerateOnClose)
            {
                if (existing is null)
                {
                    db.TicketAiSummaries.Add(new TicketAiSummary
                    {
                        TicketId = ticket.Id,
                        ClientId = ticket.ClientId,
                        SiteId = ticket.SiteId,
                        DepartmentId = ticket.DepartmentId,
                        Category = ticket.Category,
                        SummaryKind = "closure",
                        IncludesInternalNotes = settings.ExecutiveSummaryIncludeInternalNotes,
                        Status = "pending",
                        NextRunAfterUtc = now,
                        MaxRunAtUtc = now,
                        UpdatedAtUtc = now
                    });
                }
                else
                {
                    existing.ClientId = ticket.ClientId;
                    existing.SiteId = ticket.SiteId;
                    existing.DepartmentId = ticket.DepartmentId;
                    existing.Category = ticket.Category;
                    existing.SummaryKind = "closure";
                    existing.Status = "pending";
                    existing.NextRunAfterUtc = now;
                    existing.MaxRunAtUtc = now;
                    existing.UpdatedAtUtc = now;
                }

                await db.SaveChangesAsync(ct);
                return;
            }

            // Evento contínuo (não-fechamento): aplica limiares mínimos e debounce/cooldown.
            var commentCount = 0;
            var commentChars = 0;
            if (db.Model.FindEntityType(typeof(TicketComment)) is not null)
            {
                var commentQuery = db.TicketComments.AsNoTracking()
                    .Where(c => c.TicketId == ticketId && c.DeletedAt == null);
                if (!settings.ExecutiveSummaryIncludeInternalNotes)
                    commentQuery = commentQuery.Where(c => !c.IsInternal);

                var lengths = await commentQuery.Select(c => c.Content.Length).ToListAsync(ct);
                commentCount = lengths.Count;
                commentChars = lengths.Sum();
            }

            var totalChars = (ticket.Description?.Length ?? 0) + commentChars;
            var minComments = Math.Clamp(settings.ExecutiveSummaryMinComments, 0, 20);
            var minChars = Math.Clamp(settings.ExecutiveSummaryMinChars, 0, 5000);
            if (commentCount < minComments && totalChars < minChars)
                return;

            var quiet = Math.Clamp(settings.ExecutiveSummaryQuietWindowMinutes, 1, 120);
            var maxDelay = Math.Clamp(settings.ExecutiveSummaryMaxDelayMinutes, quiet, 240);
            var quietTarget = now.AddMinutes(quiet);
            var maxRunAt = existing?.MaxRunAtUtc is { } prevMax && existing.Status == "pending"
                ? prevMax
                : now.AddMinutes(maxDelay);
            var cooldownFloor = existing?.CooldownUntilUtc ?? DateTimeOffset.MinValue;
            var candidate = quietTarget > cooldownFloor ? quietTarget : cooldownFloor;
            var nextRunAfter = candidate < maxRunAt ? candidate : maxRunAt;

            if (existing is null)
            {
                db.TicketAiSummaries.Add(new TicketAiSummary
                {
                    TicketId = ticket.Id,
                    ClientId = ticket.ClientId,
                    SiteId = ticket.SiteId,
                    DepartmentId = ticket.DepartmentId,
                    Category = ticket.Category,
                    SummaryKind = "ongoing",
                    IncludesInternalNotes = settings.ExecutiveSummaryIncludeInternalNotes,
                    Status = "pending",
                    NextRunAfterUtc = nextRunAfter,
                    MaxRunAtUtc = maxRunAt,
                    UpdatedAtUtc = now
                });
            }
            else
            {
                existing.ClientId = ticket.ClientId;
                existing.SiteId = ticket.SiteId;
                existing.DepartmentId = ticket.DepartmentId;
                existing.Category = ticket.Category;
                existing.NextRunAfterUtc = nextRunAfter;
                existing.MaxRunAtUtc = maxRunAt;
                existing.UpdatedAtUtc = now;

                if (!string.Equals(existing.Status, "processing", StringComparison.Ordinal))
                {
                    existing.Status = "pending";
                    existing.SummaryKind = "ongoing";
                    existing.RagReady = false;
                }
            }

            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Hook best-effort: nunca deve quebrar mutações de chamados.
            logger.LogWarning(ex, "Falha best-effort ao agendar resumo executivo para o chamado {TicketId}.", ticketId);
        }
    }

    public async Task<TicketExecutiveSummaryDto?> GetSummaryAsync(Guid ticketId, CancellationToken ct = default)
    {
        var ticket = await LoadTicketNoTrackingAsync(ticketId, ct);
        if (ticket is null)
            return null;

        AIIntegrationSettings settings;
        try
        {
            (settings, _) = await ResolveAiSettingsAsync(ticket.SiteId, ticket.ClientId, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Falha ao resolver configurações de IA ao consultar resumo do chamado {TicketId}.", ticketId);
            settings = new AIIntegrationSettings();
        }

        var existing = await db.TicketAiSummaries.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TicketId == ticketId, ct);

        var isClosed = await IsTicketClosedAsync(ticket, ct);

        if (existing is null)
        {
            var initialKind = isClosed && settings.ExecutiveSummaryGenerateOnClose ? "closure" : "ongoing";
            return new TicketExecutiveSummaryDto(
                TicketId: ticket.Id,
                Summary: null,
                SummaryKind: initialKind,
                Status: "none",
                IsStale: false,
                NewCommentsSinceSummary: 0,
                IncludesInternalNotes: settings.ExecutiveSummaryIncludeInternalNotes,
                AutoEnabled: settings.ExecutiveSummaryAutoEnabled,
                RagReady: false,
                GeneratedAtUtc: null,
                NextScheduledAtUtc: null,
                ModelVersion: null,
                TokensUsed: 0);
        }

        return await BuildDtoAsync(ticket, existing, settings, isClosed, ct);
    }

    public async Task<TicketExecutiveSummaryDto> GenerateAndPersistAsync(Guid ticketId, bool force, CancellationToken ct = default)
    {
        var ticket = await LoadTicketNoTrackingAsync(ticketId, ct)
            ?? throw new KeyNotFoundException($"Ticket {ticketId} not found");

        var (settings, effectiveSiteId) = await ResolveAiSettingsAsync(ticket.SiteId, ticket.ClientId, ct);
        if (!settings.Enabled)
            throw new InvalidOperationException("IA não configurada.");
        if (!settings.ChatAIEnabled)
            throw new InvalidOperationException("Chat IA desabilitado.");

        var existing = await db.TicketAiSummaries.FirstOrDefaultAsync(s => s.TicketId == ticketId, ct);
        var isClosed = await IsTicketClosedAsync(ticket, ct);
        var summaryKind = isClosed && settings.ExecutiveSummaryGenerateOnClose
            ? "closure"
            : "ongoing";

        var procedureKey = summaryKind == "closure" ? "ticket_closure_summary" : "ticket_summary";
        var defaultPrompt = summaryKind == "closure"
            ? AIIntegrationSettings.DefaultTicketClosureSummaryPrompt
            : AIIntegrationSettings.DefaultTicketSummaryPrompt;
        var effectivePrompt = settings.ResolveProcedurePrompt(procedureKey, defaultPrompt);
        var promptVersionHash = ComputeSha256Hex(effectivePrompt);

        var scopeSiteId = effectiveSiteId ?? Guid.Empty;
        var modelOverride = string.IsNullOrWhiteSpace(settings.ExecutiveSummaryModelOverride)
            ? null
            : settings.ExecutiveSummaryModelOverride.Trim();
        var budgetSettings = modelOverride is not null
            ? new AIIntegrationSettings
            {
                ChatModel = modelOverride,
                MaxTokensPerRequest = settings.MaxTokensPerRequest
            }
            : settings;

        var budget = await tokenBudgetResolver.ResolveAsync(scopeSiteId, ticket.ClientId, budgetSettings, 1024, null, ct);
        var maxContextChars = budget.MaxPromptChars > 0 ? budget.MaxPromptChars : 16_000;

        var runStartedAtUtc = DateTimeOffset.UtcNow;

        var context = await contextBuilder.BuildAsync(
            ticket,
            settings.ExecutiveSummaryIncludeInternalNotes,
            includeDepartments: false,
            maxContextChars,
            ct);

        var now = DateTimeOffset.UtcNow;

        // Fail-closed: suspeita de prompt injection nunca invoca o LLM.
        if (context.IsInjectionSuspected)
        {
            var reason = Truncate($"Prompt injection suspected: {string.Join(", ", context.InjectionSignals)}", 500);
            logger.LogWarning(
                "Resumo executivo do chamado {TicketId} bloqueado (fail-closed) por suspeita de prompt injection: {Signals}",
                ticketId, string.Join(", ", context.InjectionSignals));

            existing = UpsertSummaryEntity(existing, ticket, summaryKind);
            existing.Status = "blocked_injection";
            existing.LastError = reason;
            existing.SourceContentHash = context.SourceContentHash;
            existing.SourceLastActivityAtUtc = context.LastActivityAtUtc;
            existing.SourceCommentCount = context.NonDeletedCommentCount;
            existing.IncludesInternalNotes = settings.ExecutiveSummaryIncludeInternalNotes;
            existing.RagReady = false;
            existing.NextRunAfterUtc = null;
            existing.MaxRunAtUtc = null;
            existing.UpdatedAtUtc = now;

            await db.SaveChangesAsync(ct);
            return await BuildDtoAsync(ticket, existing, settings, isClosed, ct);
        }

        // Deduplicação por hash: evita custo redundante quando conteúdo, tipo e prompt não mudaram.
        if (!force
            && existing is not null
            && !string.IsNullOrEmpty(existing.SummaryMarkdown)
            && existing.Status is "ready" or "pending" or "processing"
            && existing.SourceContentHash == context.SourceContentHash
            && existing.SummaryKind == summaryKind
            && (summaryKind != "closure" || existing.RagReady)
            && existing.PromptVersionHash == promptVersionHash
            && existing.IncludesInternalNotes == settings.ExecutiveSummaryIncludeInternalNotes)
        {
            if (existing.Status != "ready" || existing.NextRunAfterUtc is not null || existing.MaxRunAtUtc is not null)
            {
                existing.Status = "ready";
                existing.LastError = null;
                existing.NextRunAfterUtc = null;
                existing.MaxRunAtUtc = null;
                existing.UpdatedAtUtc = now;
                await db.SaveChangesAsync(ct);
            }

            return await BuildDtoAsync(ticket, existing, settings, isClosed, ct);
        }

        // FinOps 1: orçamento mensal (USD) por cliente.
        if (settings.BudgetUsdMonthly is double monthlyBudget && monthlyBudget > 0 && monthlyCostReader is not null)
        {
            var monthCost = await monthlyCostReader.GetMonthToDateCostUsdAsync(ticket.ClientId, ct);
            if (monthCost is double currentCost && currentCost >= monthlyBudget)
            {
                throw new AiUsageLimitException(
                    AiUsageLimitReason.Budget,
                    "Orçamento mensal de IA atingido.");
            }
        }

        // FinOps 2: sub-cota diária de background (somente execuções automáticas !force).
        if (!force)
        {
            var bgAllowed = await costControl.TryCheckBackgroundQuotaAsync(ticket.ClientId, scopeSiteId, settings, ct);
            if (!bgAllowed)
            {
                existing = UpsertSummaryEntity(existing, ticket, summaryKind);
                existing.Status = "pending";
                existing.LastError = "Sub-cota diária de resumo automático atingida.";
                existing.NextRunAfterUtc = now.AddHours(1);
                existing.UpdatedAtUtc = now;
                await db.SaveChangesAsync(ct);

                return await BuildDtoAsync(ticket, existing, settings, isClosed, ct);
            }
        }

        // Execução LLM: via IAiChatService (quando há site) ou fallback direto sem site.
        var effectiveMaxTokens = Math.Clamp(
            budget.MaxOutputTokens,
            AiTokenLimits.MinimumOutputTokens,
            AiChatConstants.MaxOutputTokensCeiling);
        var reasoningEnabled = !settings.ExecutiveSummaryDisableReasoning;

        LlmResponse response;
        if (effectiveSiteId.HasValue)
        {
            response = await aiChat.ProcessProcedurePromptAsync(
                procedureKey,
                effectivePrompt,
                context.UserMessage,
                effectiveSiteId.Value,
                effectiveMaxTokens,
                temperature: 0.2,
                departmentId: null,
                responseFormat: null,
                images: null,
                reasoningEnabledOverride: reasoningEnabled,
                modelOverride: modelOverride,
                ct: ct);
        }
        else
        {
            response = await ExecuteWithoutSiteAsync(
                ticket,
                settings,
                effectivePrompt,
                context.UserMessage,
                effectiveMaxTokens,
                reasoningEnabled,
                modelOverride,
                ct);
        }

        var completedAt = DateTimeOffset.UtcNow;
        var cooldown = Math.Clamp(settings.ExecutiveSummaryCooldownMinutes, 5, 1440);

        var concurrentRow = !force && existing is not null
            ? await db.TicketAiSummaries.AsNoTracking()
                .Where(s => s.TicketId == ticketId)
                .Select(s => new { s.Status, s.NextRunAfterUtc, s.MaxRunAtUtc, s.UpdatedAtUtc })
                .FirstOrDefaultAsync(ct)
            : null;
        var hasConcurrentActivity = !force && existing is not null && (
            (existing.Status == "processing" && existing.NextRunAfterUtc.HasValue && existing.UpdatedAtUtc > runStartedAtUtc)
            || (concurrentRow is not null
                && concurrentRow.Status is "processing" or "pending"
                && concurrentRow.NextRunAfterUtc.HasValue
                && concurrentRow.UpdatedAtUtc > runStartedAtUtc));

        existing = UpsertSummaryEntity(existing, ticket, summaryKind);
        existing.SummaryKind = summaryKind;
        existing.SummaryMarkdown = response.Content?.Trim();
        existing.SourceContentHash = context.SourceContentHash;
        existing.SourceLastActivityAtUtc = context.LastActivityAtUtc;
        existing.SourceCommentCount = context.NonDeletedCommentCount;
        existing.IncludesInternalNotes = settings.ExecutiveSummaryIncludeInternalNotes;
        existing.LastError = null;
        existing.ModelVersion = response.ModelVersion is { Length: > 120 } mv ? mv[..120] : response.ModelVersion;
        existing.TokensUsed = response.TokensUsed;
        existing.PromptVersionHash = promptVersionHash;
        existing.Version = existing.Version <= 0 ? 1 : (existing.GeneratedAtUtc.HasValue ? existing.Version + 1 : existing.Version);
        existing.RagReady = summaryKind == "closure";
        existing.RagIndexedAtUtc = null;
        existing.GeneratedAtUtc = completedAt;
        existing.CooldownUntilUtc = completedAt.AddMinutes(cooldown);
        if (hasConcurrentActivity)
        {
            existing.Status = "pending";
            existing.NextRunAfterUtc = concurrentRow?.NextRunAfterUtc ?? existing.NextRunAfterUtc;
            existing.MaxRunAtUtc = concurrentRow?.MaxRunAtUtc ?? existing.MaxRunAtUtc;
        }
        else
        {
            existing.Status = "ready";
            existing.NextRunAfterUtc = null;
            existing.MaxRunAtUtc = null;
        }
        existing.UpdatedAtUtc = completedAt;

        if (db.Model.FindEntityType(typeof(LogEntry)) is not null)
        {
            db.Logs.Add(new LogEntry
            {
                Id = Guid.NewGuid(),
                ClientId = ticket.ClientId,
                SiteId = ticket.SiteId,
                AgentId = ticket.AgentId,
                Type = LogType.AiChat,
                Level = Discovery.Core.Enums.LogLevel.Info,
                Source = LogSource.Api,
                Message = "ticket_executive_summary",
                DataJson = JsonSerializer.Serialize(new
                {
                    operation = "ticket_executive_summary",
                    ticketId = ticket.Id,
                    summaryKind,
                    tokensUsed = response.TokensUsed,
                    modelVersion = response.ModelVersion
                }),
                CreatedAt = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync(ct);

        if (!force && response.TokensUsed > 0)
        {
            await costControl.RecordBackgroundUsageAsync(ticket.ClientId, scopeSiteId, response.TokensUsed, ct);
        }

        return await BuildDtoAsync(ticket, existing, settings, isClosed, ct);
    }

    public async Task<int> ProcessDueBatchAsync(int batchSize, CancellationToken ct = default)
    {
        var limit = Math.Clamp(batchSize, 1, 100);
        var claimed = await ClaimDueBatchAsync(limit, ct);
        if (claimed.Count == 0)
            return 0;

        var processed = 0;
        foreach (var item in claimed)
        {
            if (ct.IsCancellationRequested)
                break;

            try
            {
                await GenerateAndPersistAsync(item.TicketId, force: false, ct);
                processed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await RevertToPendingAsync(item.TicketId, "Processamento interrompido.", TimeSpan.FromMinutes(1), CancellationToken.None);
                throw;
            }
            catch (AiUsageLimitException ex)
            {
                var delay = ex.Reason == AiUsageLimitReason.Budget
                    ? TimeSpan.FromHours(1)
                    : TimeSpan.FromMinutes(10);
                await RevertToPendingAsync(item.TicketId, ex.Message, delay, ct);
            }
            catch (Exception ex) when (IsPermanentConfigError(ex))
            {
                logger.LogWarning(ex, "Erro permanente ao gerar resumo executivo do chamado {TicketId}.", item.TicketId);
                await MarkFailedAsync(item.TicketId, ex.Message, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Erro transiente ao gerar resumo executivo do chamado {TicketId}; reagendando.", item.TicketId);
                await RevertToPendingAsync(item.TicketId, ex.Message, TimeSpan.FromMinutes(10), ct);
            }
        }

        return processed;
    }

    // ── Helpers privados ─────────────────────────────────────────────────────

    private async Task<LlmResponse> ExecuteWithoutSiteAsync(
        Ticket ticket,
        AIIntegrationSettings settings,
        string systemPrompt,
        string userMessage,
        int maxTokens,
        bool reasoningEnabled,
        string? modelOverride,
        CancellationToken ct)
    {
        var effectiveSettings = new AIIntegrationSettings
        {
            Enabled = settings.Enabled,
            ChatAIEnabled = settings.ChatAIEnabled,
            Provider = settings.Provider,
            BaseUrl = settings.BaseUrl,
            ApiKey = settings.ApiKey,
            ChatModel = modelOverride ?? settings.ChatModel,
            TimeoutMs = settings.TimeoutMs,
            TopP = settings.TopP,
            FrequencyPenalty = settings.FrequencyPenalty,
            PresencePenalty = settings.PresencePenalty,
            Seed = settings.Seed,
            CostControlEnabled = settings.CostControlEnabled,
            RateLimitPerMinute = settings.RateLimitPerMinute,
            TokenBudgetDaily = settings.TokenBudgetDaily,
            BudgetUsdMonthly = settings.BudgetUsdMonthly,
            ReasoningEnabled = reasoningEnabled,
            ReasoningEffort = settings.ReasoningEffort
        };

        var cred = await credentialResolver.ResolveAsync(ticket.ClientId, null, ct);
        if (cred is not null)
        {
            if (!string.IsNullOrWhiteSpace(cred.ApiKey)) effectiveSettings.ApiKey = cred.ApiKey;
            if (!string.IsNullOrWhiteSpace(cred.BaseUrl)) effectiveSettings.BaseUrl = cred.BaseUrl;
            if (!string.IsNullOrWhiteSpace(cred.Provider)) effectiveSettings.Provider = cred.Provider;
        }

        if (string.IsNullOrWhiteSpace(effectiveSettings.ApiKey))
            throw new InvalidOperationException("IA não configurada.");

        var acquired = false;
        if (effectiveSettings.CostControlEnabled || effectiveSettings.BudgetUsdMonthly is > 0)
        {
            acquired = await costControl.TryAcquireAsync(ticket.ClientId, Guid.Empty, effectiveSettings, ct);
            if (!acquired)
            {
                throw new AiUsageLimitException(
                    AiUsageLimitReason.RateOrBudget,
                    "rate limit ou budget diário de IA atingido");
            }
        }

        var options = new LlmOptions(
            maxTokens,
            0.2,
            effectiveSettings.ChatModel,
            effectiveSettings.BaseUrl,
            effectiveSettings.ApiKey,
            Provider: effectiveSettings.Provider,
            TimeoutMs: effectiveSettings.TimeoutMs,
            TopP: AiChatHelpers.ClampTopP(effectiveSettings),
            FrequencyPenalty: AiChatHelpers.ClampPenalty(effectiveSettings.FrequencyPenalty),
            PresencePenalty: AiChatHelpers.ClampPenalty(effectiveSettings.PresencePenalty),
            Seed: effectiveSettings.Seed,
            ReasoningEnabled: reasoningEnabled,
            ReasoningEffort: effectiveSettings.ReasoningEffort);

        try
        {
            var response = await llmProvider.CompleteAsync(
                systemPrompt,
                [new LlmMessage("user", userMessage)],
                options,
                ct);

            if (acquired && response.TokensUsed > 0)
                await costControl.RecordUsageAsync(ticket.ClientId, Guid.Empty, response.TokensUsed, ct);

            return response;
        }
        catch (AiUsageLimitException)
        {
            throw;
        }
        catch
        {
            if (acquired)
                await costControl.ReleaseAsync(ticket.ClientId, Guid.Empty, effectiveSettings, ct);
            throw;
        }
    }

    private async Task<List<TicketAiSummary>> ClaimDueBatchAsync(int limit, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            const string sql = @"
                UPDATE ticket_ai_summaries
                SET status = 'processing',
                    updated_at_utc = now()
                WHERE ticket_id IN (
                    SELECT ticket_id
                    FROM ticket_ai_summaries
                    WHERE (status = 'pending' AND next_run_after_utc <= now())
                       OR (status = 'processing' AND updated_at_utc < now() - interval '15 minutes')
                    ORDER BY next_run_after_utc ASC NULLS LAST
                    LIMIT @limit
                    FOR UPDATE SKIP LOCKED
                )
                RETURNING ticket_id";

            var conn = db.Database.GetDbConnection();
            var wasClosed = conn.State != System.Data.ConnectionState.Open;
            if (wasClosed)
                await db.Database.OpenConnectionAsync(ct);

            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                cmd.CommandText = sql;
                cmd.Parameters.Add(new NpgsqlParameter("limit", limit));

                var claimed = new List<TicketAiSummary>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (!reader.IsDBNull(0))
                        claimed.Add(new TicketAiSummary { TicketId = reader.GetGuid(0), Status = "processing" });
                }

                return claimed;
            }
            finally
            {
                if (wasClosed)
                    await db.Database.CloseConnectionAsync();
            }
        }

        var now = DateTimeOffset.UtcNow;
        var staleCutoff = now.AddMinutes(-15);
        var due = await db.TicketAiSummaries
            .Where(s => (s.Status == "pending" && s.NextRunAfterUtc != null && s.NextRunAfterUtc <= now)
                     || (s.Status == "processing" && s.UpdatedAtUtc < staleCutoff))
            .OrderBy(s => s.NextRunAfterUtc)
            .Take(limit)
            .ToListAsync(ct);

        if (due.Count == 0)
            return due;

        foreach (var item in due)
        {
            item.Status = "processing";
            item.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);
        foreach (var item in due)
            db.Entry(item).State = EntityState.Detached;

        return due;
    }

    private async Task RevertToPendingAsync(Guid ticketId, string errorMessage, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            db.ChangeTracker.Clear();
            var row = await db.TicketAiSummaries.FirstOrDefaultAsync(s => s.TicketId == ticketId, ct);
            if (row is null) return;

            var now = DateTimeOffset.UtcNow;
            row.Status = "pending";
            row.LastError = Truncate(errorMessage, 500);
            row.NextRunAfterUtc = now.Add(delay);
            row.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao reverter resumo {TicketId} para pending.", ticketId);
        }
    }

    private async Task MarkFailedAsync(Guid ticketId, string errorMessage, CancellationToken ct)
    {
        try
        {
            db.ChangeTracker.Clear();
            var row = await db.TicketAiSummaries.FirstOrDefaultAsync(s => s.TicketId == ticketId, ct);
            if (row is null) return;

            var now = DateTimeOffset.UtcNow;
            row.Status = "failed";
            row.LastError = Truncate(errorMessage, 500);
            row.NextRunAfterUtc = null;
            row.MaxRunAtUtc = null;
            row.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao marcar resumo {TicketId} como failed.", ticketId);
        }
    }

    private static bool IsPermanentConfigError(Exception ex)
        => ex is KeyNotFoundException
           || (ex is InvalidOperationException && ex is not AiUsageLimitException
               && (ex.Message.Contains("IA não configurada", StringComparison.OrdinalIgnoreCase)
                   || ex.Message.Contains("Chat IA desabilitado", StringComparison.OrdinalIgnoreCase)));

    private TicketAiSummary UpsertSummaryEntity(TicketAiSummary? existing, Ticket ticket, string summaryKind)
    {
        if (existing is not null)
        {
            existing.ClientId = ticket.ClientId;
            existing.SiteId = ticket.SiteId;
            existing.DepartmentId = ticket.DepartmentId;
            existing.Category = ticket.Category;
            return existing;
        }

        var created = new TicketAiSummary
        {
            TicketId = ticket.Id,
            ClientId = ticket.ClientId,
            SiteId = ticket.SiteId,
            DepartmentId = ticket.DepartmentId,
            Category = ticket.Category,
            SummaryKind = summaryKind,
            Version = 1
        };
        db.TicketAiSummaries.Add(created);
        return created;
    }

    private async Task<Ticket?> LoadTicketNoTrackingAsync(Guid ticketId, CancellationToken ct)
    {
        var fromDb = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.DeletedAt == null, ct);
        if (fromDb is not null)
            return fromDb;

        return await ticketRepo.GetByIdAsync(ticketId);
    }

    private async Task<(AIIntegrationSettings Settings, Guid? EffectiveSiteId)> ResolveAiSettingsAsync(
        Guid? ticketSiteId, Guid clientId, CancellationToken ct)
    {
        var siteId = await AiSiteScopeResolver.ResolveAsync(db, ticketSiteId, clientId, ct);
        if (siteId.HasValue)
        {
            var resolved = await configurationResolver.ResolveForSiteAsync(siteId.Value);
            return (resolved.AIIntegration ?? new AIIntegrationSettings(), siteId);
        }

        try
        {
            var resolvedClient = await configurationResolver.ResolveForClientAsync(clientId);
            return (resolvedClient.AIIntegration ?? new AIIntegrationSettings(), null);
        }
        catch (NotSupportedException)
        {
            var fallback = await configurationResolver.GetAISettingsAsync();
            return (fallback, null);
        }
    }

    private async Task<bool> IsTicketClosedAsync(Ticket ticket, CancellationToken ct)
    {
        if (ticket.ClosedAt.HasValue)
            return true;

        if (db.Model.FindEntityType(typeof(WorkflowState)) is not null)
        {
            return await db.WorkflowStates.AsNoTracking()
                .AnyAsync(ws => ws.Id == ticket.WorkflowStateId && ws.IsFinal, ct);
        }

        return false;
    }

    private async Task<TicketExecutiveSummaryDto> BuildDtoAsync(
        Ticket ticket,
        TicketAiSummary row,
        AIIntegrationSettings settings,
        bool isClosed,
        CancellationToken ct)
    {
        var newCommentsSinceSummary = 0;
        if (row.GeneratedAtUtc.HasValue && db.Model.FindEntityType(typeof(TicketComment)) is not null)
        {
            var commentQuery = db.TicketComments.AsNoTracking()
                .Where(c => c.TicketId == ticket.Id && c.DeletedAt == null);
            if (!row.IncludesInternalNotes)
                commentQuery = commentQuery.Where(c => !c.IsInternal);

            var createdAts = await commentQuery.Select(c => c.CreatedAt).ToListAsync(ct);
            var totalCount = createdAts.Count;
            var countByDelta = Math.Max(0, totalCount - row.SourceCommentCount);
            var countByTime = row.SourceLastActivityAtUtc.HasValue
                ? createdAts.Count(dt => ToUtcOffset(dt) > row.SourceLastActivityAtUtc.Value)
                : countByDelta;
            newCommentsSinceSummary = Math.Max(countByDelta, countByTime);
        }

        var isStale = row.GeneratedAtUtc.HasValue && (
            newCommentsSinceSummary > 0
            || row.IncludesInternalNotes != settings.ExecutiveSummaryIncludeInternalNotes
            || (string.Equals(row.SummaryKind, "ongoing", StringComparison.Ordinal)
                && isClosed
                && settings.ExecutiveSummaryGenerateOnClose));

        return new TicketExecutiveSummaryDto(
            TicketId: row.TicketId,
            Summary: row.SummaryMarkdown,
            SummaryKind: row.SummaryKind,
            Status: row.Status,
            IsStale: isStale,
            NewCommentsSinceSummary: newCommentsSinceSummary,
            IncludesInternalNotes: row.IncludesInternalNotes,
            AutoEnabled: settings.ExecutiveSummaryAutoEnabled,
            RagReady: row.RagReady,
            GeneratedAtUtc: row.GeneratedAtUtc,
            NextScheduledAtUtc: row.NextRunAfterUtc,
            ModelVersion: row.ModelVersion,
            TokensUsed: row.TokensUsed);
    }

    private static DateTimeOffset ToUtcOffset(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : dt.ToUniversalTime();
        return new DateTimeOffset(utc);
    }

    private static string ComputeSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= maxLen ? value : value[..maxLen];
    }
}
