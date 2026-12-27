using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pgvector;
using Quartz;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;

namespace Discovery.Api.Services.Quartz;

/// <summary>
/// Quartz job unificado que substitui <see cref="Services.KnowledgeEmbeddingBackgroundService"/>
/// e <see cref="Services.KnowledgeEmbeddingQueueBackgroundService"/>.
/// Consolida re-chunking, geração de embeddings em batch e processamento da fila
/// LISTEN/NOTIFY em um único job com <see cref="DisallowConcurrentExecutionAttribute"/>.
///
/// Schedule: a cada 30s (SimpleSchedule), com trigger manual via JobsController.
/// Métricas: OpenTelemetry Meter para chunks processados e latência.
/// </summary>
[DisallowConcurrentExecution]
public sealed class KnowledgeEmbeddingJob : IJob
{
    public static readonly JobKey Key = new("knowledge-embedding", "kb");

    private static readonly Meter Meter = new("Discovery.KnowledgeEmbedding", "1.0");
    private static readonly Counter<long> ChunksProcessedCounter = Meter.CreateCounter<long>(
        "knowledge_embedding_chunks_processed", unit: "chunks",
        description: "Total de chunks com embedding gerado");
    private static readonly Counter<long> ArticlesChunkedCounter = Meter.CreateCounter<long>(
        "knowledge_embedding_articles_chunked", unit: "articles",
        description: "Total de artigos re-chunkados");
    private static readonly Counter<long> ErrorsCounter = Meter.CreateCounter<long>(
        "knowledge_embedding_errors", unit: "errors",
        description: "Total de erros no ciclo de embedding");
    private static readonly Counter<long> ResetsCounter = Meter.CreateCounter<long>(
        "knowledge_embedding_resets_total", unit: "resets",
        description: "Total de resets de embedding executados");
    private static readonly Histogram<double> CycleDurationHistogram = Meter.CreateHistogram<double>(
        "knowledge_embedding_cycle_duration_ms", unit: "ms",
        description: "Duração do ciclo de embedding em milissegundos");

    // Workers unificados; DisallowConcurrentExecution do Quartz garante
    // que uma única instância executa por vez. O semáforo abaixo protege
    // contra calls de trigger manual enquanto um ciclo já está rodando.
    private static readonly SemaphoreSlim EmbeddingSemaphore = new(1, 1);

    // ── Circuit breaker: evita resets consecutivos ─────────────────────
    private static DateTime _lastResetAt = DateTime.MinValue;
    private static readonly TimeSpan ResetCooldown = TimeSpan.FromMinutes(5);

    // ── Flag por ciclo: previne que AutoSync + GenerateBatch disparem 2 resets ──
    private static bool _resetPerformedThisCycle;

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        if (!await EmbeddingSemaphore.WaitAsync(TimeSpan.Zero))
        {
            var logger = context.GetLogger<KnowledgeEmbeddingJob>();
            logger.LogInformation("Ciclo de embedding já em andamento — pulando esta execução.");
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            await ProcessCycleAsync(context);
        }
        catch (Exception ex)
        {
            var logger = context.GetLogger<KnowledgeEmbeddingJob>();
            logger.LogError(ex, "Erro no ciclo de embedding da KB.");
            ErrorsCounter.Add(1);
        }
        finally
        {
            sw.Stop();
            CycleDurationHistogram.Record(sw.ElapsedMilliseconds);
            EmbeddingSemaphore.Release();
        }
    }

    private static async Task ProcessCycleAsync(IJobExecutionContext context)
    {
        var scopeFactory = context.GetScopedService<IServiceScopeFactory>();
        var logger = context.GetLogger<KnowledgeEmbeddingJob>();

        await using var scope = scopeFactory.CreateAsyncScope();
        var articleRepository = scope.ServiceProvider.GetRequiredService<IKnowledgeArticleRepository>();
        var chunkRepository = scope.ServiceProvider.GetRequiredService<IKnowledgeChunkRepository>();
        var chunkingService = scope.ServiceProvider.GetRequiredService<IKnowledgeChunkingService>();
        var pageRepository = scope.ServiceProvider.GetRequiredService<IKnowledgeArticlePageRepository>();
        var embeddingProvider = scope.ServiceProvider.GetRequiredService<IEmbeddingProvider>();
        var resolver = scope.ServiceProvider.GetRequiredService<IConfigurationResolver>();
        var queueRepository = scope.ServiceProvider.GetRequiredService<IKnowledgeEmbeddingQueueRepository>();
        var resetService = scope.ServiceProvider.GetRequiredService<IKnowledgeEmbeddingResetService>();
        var serverRepo = scope.ServiceProvider.GetRequiredService<IServerConfigurationRepository>();
        var dbContext = scope.ServiceProvider.GetService<DiscoveryDbContext>();

        // Trava distribuída PostgreSQL para proteger ambientes multi-réplica.
        // IMPORTANTE: pg_try_advisory_lock é session-level; manter a mesma conexão
        // física aberta durante o ciclo garante que pg_advisory_unlock rode na mesma sessão.
        const long kbAdvisoryLockKey = 88421019L;
        var acquiredDistributedLock = false;
        var openedConnectionForLock = false;
        if (dbContext is not null && dbContext.Database.IsRelational())
        {
            try
            {
                await dbContext.Database.OpenConnectionAsync();
                openedConnectionForLock = true;
                var locked = await dbContext.Database
                    .SqlQueryRaw<bool>($"SELECT pg_try_advisory_lock({kbAdvisoryLockKey}) AS \"Value\"")
                    .FirstOrDefaultAsync();
                if (!locked)
                {
                    logger.LogInformation("Outra réplica já detém o advisory lock do KnowledgeEmbeddingJob — pulando ciclo.");
                    await dbContext.Database.CloseConnectionAsync();
                    return;
                }
                acquiredDistributedLock = true;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Advisory lock indisponível neste provedor de banco; seguindo com lock local.");
                if (openedConnectionForLock)
                {
                    try { await dbContext.Database.CloseConnectionAsync(); } catch { }
                    openedConnectionForLock = false;
                }
            }
        }

        try
        {

        var aiSettings = await resolver.GetAISettingsAsync();

        // Reseta flag de ciclo
        _resetPerformedThisCycle = false;

        // ── Quais consumidores de embedding estão habilitados? ───────────
        // O AutoSync de dimensão precisa rodar quando QUALQUER consumidor está
        // ativo: com artigos desligados e respostas ligadas, a dimensão da coluna
        // de respostas nunca seria realinhada ao modelo da API.
        var articlesEnabled = aiSettings.EmbeddingEnabled && aiSettings.EmbeddingArticlesEnabled;
        var ticketAnswersEnabled = aiSettings.EmbeddingEnabled && aiSettings.EmbeddingTicketAnswersEnabled;

        if (!articlesEnabled && !ticketAnswersEnabled)
        {
            logger.LogDebug("Embeddings desativados para este ciclo.");
            return;
        }

        // ── Passo 0: Auto-detectar e corrigir dimensão de embedding ────────
        await AutoSyncEmbeddingDimensionsAsync(scope, aiSettings, embeddingProvider, serverRepo, resetService, logger);

        var queueProcessed = false;
        var articlesChunked = 0;
        var chunksEmbedded = 0;

        if (articlesEnabled)
        {
            // ── Passo 1: Processar fila LISTEN/NOTIFY ────────────────────
            queueProcessed = await ProcessQueueBatchAsync(
                scope, queueRepository, articleRepository, chunkRepository,
                chunkingService, pageRepository, embeddingProvider, aiSettings, logger);

            // ── Passo 2: Re-chunking ──────────────────────────────────────
            var batchSize = 20;
            articlesChunked = await ReChunkArticlesAsync(
                articleRepository, chunkRepository, chunkingService, pageRepository, batchSize, logger);

            // ── Passo 3: Geração de Embeddings ────────────────────────────
            chunksEmbedded = await GenerateEmbeddingsBatchAsync(
                scope, articleRepository, chunkRepository, embeddingProvider,
                aiSettings, batchSize, logger);
        }

        // As respostas do questionário são processadas pelo job DEDICADO
        // (TicketAnswerEmbeddingJob), que segue o padrão de periodicidade
        // configurável do catálogo Winget. Aqui fica apenas o AutoSync de
        // dimensão, dono único do reset (evita dois jobs competindo).
        if (queueProcessed || articlesChunked > 0 || chunksEmbedded > 0)
        {
            logger.LogInformation(
                "Ciclo KB concluído: queue={QueueProcessed}, chunked={ArticlesChunked}, embedded={ChunksEmbedded}",
                queueProcessed, articlesChunked, chunksEmbedded);
        }
        }
        finally
        {
            if (acquiredDistributedLock && dbContext is not null)
            {
                try
                {
                    await dbContext.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_unlock({kbAdvisoryLockKey})");
                }
                catch { }
            }
            if (openedConnectionForLock && dbContext is not null)
            {
                try { await dbContext.Database.CloseConnectionAsync(); } catch { }
            }
        }
    }

    internal static async Task<bool> ProcessQueueBatchAsync(
        AsyncServiceScope scope,
        IKnowledgeEmbeddingQueueRepository queueRepository,
        IKnowledgeArticleRepository articleRepository,
        IKnowledgeChunkRepository chunkRepository,
        IKnowledgeChunkingService chunkingService,
        IKnowledgeArticlePageRepository pageRepository,
        IEmbeddingProvider embeddingProvider,
        Discovery.Core.ValueObjects.AIIntegrationSettings aiSettings,
        ILogger logger)
    {
        var items = await queueRepository.ClaimBatchAsync(5);
        if (items.Count == 0)
            return false;

        foreach (var item in items)
        {
            try
            {
                var article = await articleRepository.GetByIdAsync(item.ArticleId);
                if (article == null || article.DeletedAt != null
                    || (article.Status != "Published" && article.Status != "Internal" && article.Status != "AiOnly"))
                {
                    await queueRepository.MarkDoneAsync(item.Id);
                    continue;
                }

                if (!article.AiIndexingEnabled)
                {
                    await chunkRepository.ReplaceAllForArticleAsync(article.Id, []);
                    article.LastChunkedAt = null;
                    await articleRepository.UpdateAsync(article);
                    await queueRepository.MarkDoneAsync(item.Id);
                    continue;
                }

                var pages = await pageRepository.ListByArticleAsync(article.Id);
                var chunks = chunkingService.ChunkArticle(article, pages);
                var inputs = chunks.Select(c =>
                    string.IsNullOrEmpty(c.SectionTitle)
                        ? c.Content
                        : $"{c.SectionTitle}\n\n{c.Content}").ToList();

                var (embBaseUrl, embApiKey, isScopedCredential) = await ResolveEmbeddingCredentialsAsync(
                    scope, article.ClientId, article.SiteId, aiSettings);

                var allEmbeddings = await embeddingProvider.GenerateEmbeddingsAsync(
                    inputs, aiSettings.EmbeddingModel, embApiKey, embBaseUrl);

                if (allEmbeddings.Count > 0 && allEmbeddings[0].Length != aiSettings.EmbeddingDimensions)
                {
                    if (isScopedCredential)
                    {
                        logger.LogError(
                            "Credencial de escopo (ClientId={ClientId}, SiteId={SiteId}) retornou dimensão {Actual} diferente da global {Expected} para ArticleId={ArticleId}. Reset global bloqueado para preservar o espaço vetorial único.",
                            article.ClientId, article.SiteId, allEmbeddings[0].Length, aiSettings.EmbeddingDimensions, article.Id);
                        ErrorsCounter.Add(1);
                        await queueRepository.MarkFailedAsync(item.Id,
                            $"Credencial de escopo retornou dimensão incompatível ({allEmbeddings[0].Length} != {aiSettings.EmbeddingDimensions}). Verifique o endpoint de embeddings do cliente/site.",
                            TimeSpan.FromHours(1));
                        continue;
                    }

                    logger.LogWarning(
                        "Dimensão do embedding ({Actual}) difere da configurada ({Expected}). Auto-corrigindo...",
                        allEmbeddings[0].Length, aiSettings.EmbeddingDimensions);
                    var resetOk = await TryResetAsync(scope, allEmbeddings[0].Length, "KnowledgeEmbeddingJob (queue batch)", logger);
                    if (resetOk)
                        aiSettings.EmbeddingDimensions = allEmbeddings[0].Length;
                    // Reprocessa o artigo no próximo ciclo
                    await queueRepository.MarkFailedAsync(item.Id,
                        $"Dimensão auto-corrigida: {allEmbeddings[0].Length} (reprocessando)",
                        TimeSpan.FromSeconds(60));
                    continue;
                }

                for (int i = 0; i < chunks.Count && i < allEmbeddings.Count; i++)
                {
                    chunks[i].Embedding = new Vector(allEmbeddings[i]);
                    chunks[i].EmbeddingGeneratedAt = DateTime.UtcNow;
                }

                await chunkRepository.ReplaceAllForArticleAsync(article.Id, chunks);

                article.LastChunkedAt = DateTime.UtcNow;
                await articleRepository.UpdateAsync(article);

                await queueRepository.MarkDoneAsync(item.Id);
                ChunksProcessedCounter.Add(chunks.Count);
                ArticlesChunkedCounter.Add(1);
                logger.LogInformation(
                    "Fila KB processada via batch para ArticleId={ArticleId} ({ChunkCount} chunks).",
                    article.Id, chunks.Count);
            }
            catch (Exception ex)
            {
                var retryDelay = item.Attempts >= 5
                    ? TimeSpan.FromHours(1)
                    : TimeSpan.FromMinutes(2);

                await queueRepository.MarkFailedAsync(item.Id, ex.Message, retryDelay);
                ErrorsCounter.Add(1);
                logger.LogWarning(ex,
                    "Falha ao processar embedding da fila KB. ArticleId={ArticleId}, Attempts={Attempts}.",
                    item.ArticleId, item.Attempts);
            }
        }

        return true;
    }

    private static async Task<int> ReChunkArticlesAsync(
        IKnowledgeArticleRepository articleRepository,
        IKnowledgeChunkRepository chunkRepository,
        IKnowledgeChunkingService chunkingService,
        IKnowledgeArticlePageRepository pageRepository,
        int batchSize,
        ILogger logger)
    {
        var articles = await articleRepository.GetArticlesNeedingChunkingAsync(batchSize);
        if (articles.Count == 0)
            return 0;

        logger.LogInformation("Re-chunking {Count} artigos...", articles.Count);

        foreach (var article in articles)
        {
            try
            {
                var pages = await pageRepository.ListByArticleAsync(article.Id);
                var chunks = chunkingService.ChunkArticle(article, pages);
                await chunkRepository.ReplaceAllForArticleAsync(article.Id, chunks);

                article.LastChunkedAt = DateTime.UtcNow;
                await articleRepository.UpdateAsync(article);

                ArticlesChunkedCounter.Add(1);
                logger.LogDebug("Artigo {Id} chunkado em {Count} partes.", article.Id, chunks.Count);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erro ao chunkar artigo {Id}", article.Id);
                ErrorsCounter.Add(1);
            }
        }

        return articles.Count;
    }

    internal static async Task<int> GenerateEmbeddingsBatchAsync(
        AsyncServiceScope scope,
        IKnowledgeArticleRepository articleRepository,
        IKnowledgeChunkRepository chunkRepository,
        IEmbeddingProvider embeddingProvider,
        Discovery.Core.ValueObjects.AIIntegrationSettings aiSettings,
        int batchSize,
        ILogger logger)
    {
        var chunks = await chunkRepository.GetChunksWithoutEmbeddingAsync(batchSize);
        if (chunks.Count == 0)
            return 0;

        logger.LogInformation("Gerando embeddings para {Count} chunks em batch...", chunks.Count);

        try
        {
            // Agrupa chunks por escopo (ClientId, SiteId) usando c.Article já carregado (sem N+1 em produção);
            // fallback para GetWithoutChunksAsync/GetByIdAsync apenas quando a navegação não está populada (ex.: testes unitários).
            var scopeByChunk = new Dictionary<Guid, (Guid? ClientId, Guid? SiteId)>();
            var articleScopeCache = new Dictionary<Guid, (Guid? ClientId, Guid? SiteId)>();
            foreach (var c in chunks)
            {
                if (c.Article is not null)
                {
                    scopeByChunk[c.Id] = (c.Article.ClientId, c.Article.SiteId);
                    continue;
                }
                if (!articleScopeCache.TryGetValue(c.ArticleId, out var resolvedScope))
                {
                    var art = await articleRepository.GetByIdAsync(c.ArticleId);
                    resolvedScope = (art?.ClientId, art?.SiteId);
                    articleScopeCache[c.ArticleId] = resolvedScope;
                }
                scopeByChunk[c.Id] = resolvedScope;
            }

            var totalProcessed = 0;
            foreach (var scopeGroup in chunks.GroupBy(c => scopeByChunk[c.Id]))
            {
                var groupChunks = scopeGroup.ToList();
                var inputs = groupChunks.Select(c =>
                    string.IsNullOrEmpty(c.SectionTitle)
                        ? c.Content
                        : $"{c.SectionTitle}\n\n{c.Content}").ToList();

                var (embBaseUrl, embApiKey, isScopedCredential) = await ResolveEmbeddingCredentialsAsync(
                    scope, scopeGroup.Key.ClientId, scopeGroup.Key.SiteId, aiSettings);

                var allEmbeddings = await embeddingProvider.GenerateEmbeddingsAsync(
                    inputs, aiSettings.EmbeddingModel, embApiKey, embBaseUrl);

                if (allEmbeddings.Count > 0 && allEmbeddings[0].Length != aiSettings.EmbeddingDimensions)
                {
                    if (isScopedCredential)
                    {
                        logger.LogError(
                            "Credencial de escopo (ClientId={ClientId}, SiteId={SiteId}) retornou dimensão {Actual} diferente da global {Expected}. Reset global bloqueado; escopo ignorado neste lote.",
                            scopeGroup.Key.ClientId, scopeGroup.Key.SiteId, allEmbeddings[0].Length, aiSettings.EmbeddingDimensions);
                        ErrorsCounter.Add(1);
                        continue;
                    }

                    logger.LogWarning(
                        "Dimensão do embedding ({Actual}) difere da configurada ({Expected}). Auto-corrigindo via reset...",
                        allEmbeddings[0].Length, aiSettings.EmbeddingDimensions);
                    var resetOk = await TryResetAsync(scope, allEmbeddings[0].Length, "KnowledgeEmbeddingJob (batch)", logger);
                    if (resetOk)
                        aiSettings.EmbeddingDimensions = allEmbeddings[0].Length;
                    return totalProcessed; // Chunks serão reprocessados no próximo ciclo com a nova dimensão
                }

                for (int i = 0; i < groupChunks.Count && i < allEmbeddings.Count; i++)
                {
                    await chunkRepository.UpdateEmbeddingAsync(groupChunks[i].Id, new Vector(allEmbeddings[i]));
                }

                ChunksProcessedCounter.Add(allEmbeddings.Count);
                totalProcessed += allEmbeddings.Count;
            }

            logger.LogInformation("Embeddings batch concluído: {Count} chunks processados.", totalProcessed);
            return totalProcessed;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Erro no batch de embeddings. Tentando fallback individual...");
            ErrorsCounter.Add(1);
            var fallbackProcessed = 0;

            foreach (var chunk in chunks)
            {
                try
                {
                    var artFallback = chunk.Article ?? await articleRepository.GetWithoutChunksAsync(chunk.ArticleId);
                    var (embBaseUrlFallback, embApiKeyFallback, _) = await ResolveEmbeddingCredentialsAsync(
                        scope, artFallback?.ClientId, artFallback?.SiteId, aiSettings);

                    var input = string.IsNullOrEmpty(chunk.SectionTitle)
                        ? chunk.Content
                        : $"{chunk.SectionTitle}\n\n{chunk.Content}";

                    var floats = await embeddingProvider.GenerateEmbeddingAsync(
                        input, aiSettings.EmbeddingModel, embApiKeyFallback, embBaseUrlFallback);

                    if (floats.Length != aiSettings.EmbeddingDimensions)
                    {
                        logger.LogError(
                            "Fallback individual: dimensão do embedding ({Actual}) difere da global configurada ({Expected}) para Chunk={ChunkId} (ClientId={ClientId}, SiteId={SiteId}). Chunk ignorado.",
                            floats.Length, aiSettings.EmbeddingDimensions, chunk.Id, artFallback?.ClientId, artFallback?.SiteId);
                        ErrorsCounter.Add(1);
                        continue;
                    }

                    await chunkRepository.UpdateEmbeddingAsync(chunk.Id, new Vector(floats));
                    ChunksProcessedCounter.Add(1);
                    fallbackProcessed++;
                }
                catch (Exception inner)
                {
                    logger.LogError(inner, "Erro ao gerar embedding para chunk {Id}", chunk.Id);
                    ErrorsCounter.Add(1);
                }
            }

            return fallbackProcessed;
        }
    }

    private static async Task<(string? baseUrl, string? apiKey, bool isScopedCredential)> ResolveEmbeddingCredentialsAsync(
        AsyncServiceScope scope,
        Guid? clientId,
        Guid? siteId,
        Discovery.Core.ValueObjects.AIIntegrationSettings aiSettings)
    {
        var credentialResolver = scope.ServiceProvider.GetRequiredService<IAiCredentialResolver>();

        // Sempre tenta o resolver primeiro (scope-specific ou global)
        var resolved = await credentialResolver.ResolveAsync(clientId, siteId);

        if (resolved is not null && (!string.IsNullOrWhiteSpace(resolved.EffectiveEmbeddingApiKey) || !string.IsNullOrWhiteSpace(resolved.ApiKey)))
        {
            var baseUrl = resolved.EffectiveEmbeddingBaseUrl
                ?? resolved.BaseUrl
                ?? (string.IsNullOrWhiteSpace(aiSettings.EmbeddingBaseUrl) ? aiSettings.BaseUrl : aiSettings.EmbeddingBaseUrl);
            var apiKey = resolved.EffectiveEmbeddingApiKey
                ?? resolved.ApiKey
                ?? (string.IsNullOrWhiteSpace(aiSettings.EmbeddingApiKey) ? aiSettings.ApiKey : aiSettings.EmbeddingApiKey);
            var isScopedCredential = resolved.SourceScope != AppApprovalScopeType.Global;
            return (baseUrl, apiKey, isScopedCredential);
        }

        // Fallback: usa configuração de AI
        var embBaseUrl = string.IsNullOrWhiteSpace(aiSettings.EmbeddingBaseUrl)
            ? aiSettings.BaseUrl
            : aiSettings.EmbeddingBaseUrl;
        var embApiKey = string.IsNullOrWhiteSpace(aiSettings.EmbeddingApiKey)
            ? aiSettings.ApiKey
            : aiSettings.EmbeddingApiKey;

        return (embBaseUrl, embApiKey, false);
    }

    /// <summary>
    /// Auto-detecta a dimensão real do modelo de embedding e auto-corrige
    /// a configuração e o banco se houver divergência. Roda uma vez por ciclo de vida do processo.
    /// </summary>
    private static int _autoSyncedDim;
    private static string? _autoSyncedModel;

    private static async Task AutoSyncEmbeddingDimensionsAsync(
        AsyncServiceScope scope,
        Discovery.Core.ValueObjects.AIIntegrationSettings aiSettings,
        IEmbeddingProvider embeddingProvider,
        IServerConfigurationRepository serverRepo,
        IKnowledgeEmbeddingResetService resetService,
        ILogger logger)
    {
        // Já sincronizado para o modelo atual
        if (_autoSyncedDim > 0 && string.Equals(_autoSyncedModel, aiSettings.EmbeddingModel, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            var credentialResolver = scope.ServiceProvider.GetRequiredService<IAiCredentialResolver>();
            
            // Tenta resolver credencial global primeiro, depois site-specific
            var resolved = await credentialResolver.ResolveAsync(null, null);
            
            var apiKey = resolved?.EffectiveEmbeddingApiKey
                ?? resolved?.ApiKey;
            var baseUrl = resolved?.EffectiveEmbeddingBaseUrl
                ?? resolved?.BaseUrl;

            // Se não tem credencial, usa fallback do aiSettings (que pode ter vindo do credential resolver via GetAISettingsAsync)
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                apiKey = aiSettings.EmbeddingApiKey;
                baseUrl ??= aiSettings.EmbeddingBaseUrl;
            }
            if (string.IsNullOrWhiteSpace(apiKey))
                apiKey = aiSettings.ApiKey;
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = aiSettings.BaseUrl;

            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(baseUrl))
            {
                logger.LogDebug("Auto-sync ignorado: sem credenciais de embedding disponíveis.");
                return;
            }

            var testEmbedding = await embeddingProvider.GenerateEmbeddingAsync(
                "test", aiSettings.EmbeddingModel, apiKey, baseUrl, CancellationToken.None);
            var actualDim = testEmbedding.Length;

            var server = await serverRepo.GetAsync() ?? await serverRepo.GetOrCreateDefaultAsync();
            var dbDim = server.CurrentEmbeddingDimensions > 0 ? server.CurrentEmbeddingDimensions : 0;

            if (actualDim == dbDim)
            {
                _autoSyncedDim = actualDim;
                _autoSyncedModel = aiSettings.EmbeddingModel;
                // Sincroniza aiSettings também — evita que GenerateBatch dispare reset falso
                if (aiSettings.EmbeddingDimensions != actualDim)
                    aiSettings.EmbeddingDimensions = actualDim;
                return;
            }

            logger.LogWarning(
                "Dimensão real ({Actual}) != banco ({DbDim}). Auto-corrigindo e resetando KB...",
                actualDim, dbDim);

            var ok = await TryResetAsync(scope, actualDim, "KnowledgeEmbeddingJob (auto-sync)", logger);
            if (ok)
            {
                aiSettings.EmbeddingDimensions = actualDim;
                _autoSyncedDim = actualDim;
                _autoSyncedModel = aiSettings.EmbeddingModel;
            }
        }
        catch (Exception ex)
        {
            // Não grava _autoSyncedDim definitivo em caso de falha transitória de rede
            logger.LogWarning(ex, "Auto-sync de dimensão falhou (API indisponível, sem credenciais ou erro de rede). Fallback temporário: {FallbackDim}", aiSettings.EmbeddingDimensions);
        }
    }

    /// <summary>
    /// Executa reset com circuit breaker: bloqueia se cooldown ativo OU se já houve reset neste ciclo.
    /// Retorna true se o reset foi executado, false se bloqueado.
    /// </summary>
    private static async Task<bool> TryResetAsync(
        AsyncServiceScope scope,
        int newDimensions,
        string reason,
        ILogger logger)
    {
        // Circuit breaker: cooldown entre resets
        if (DateTime.UtcNow - _lastResetAt < ResetCooldown)
        {
            logger.LogWarning(
                "Reset bloqueado: último reset foi em {LastReset} (cooldown={Cooldown}). Motivo: {Reason}",
                _lastResetAt, ResetCooldown, reason);
            return false;
        }

        // Previne reset duplo no mesmo ciclo (AutoSync + GenerateBatch)
        if (_resetPerformedThisCycle)
        {
            logger.LogWarning(
                "Reset bloqueado: já houve reset neste ciclo. Motivo: {Reason}", reason);
            return false;
        }

        _resetPerformedThisCycle = true;
        _lastResetAt = DateTime.UtcNow;

        try
        {
            var resetSvc = scope.ServiceProvider.GetRequiredService<IKnowledgeEmbeddingResetService>();
            await resetSvc.ResetAsync(newDimensions, reason, ct: default);
            ResetsCounter.Add(1);
            logger.LogInformation("Reset KB executado: dimensão={Dim}, motivo={Reason}", newDimensions, reason);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Reset KB falhou. Dimensão={Dim}", newDimensions);
            ErrorsCounter.Add(1);
            return false;
        }
    }

    internal static void ResetStaticStateForTests()
    {
        _lastResetAt = DateTime.MinValue;
        _resetPerformedThisCycle = false;
        _autoSyncedDim = 0;
        _autoSyncedModel = null;
    }
}
