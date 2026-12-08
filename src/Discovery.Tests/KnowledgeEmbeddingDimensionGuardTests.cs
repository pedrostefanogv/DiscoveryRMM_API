using Discovery.Api.Services.Quartz;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Pgvector;

namespace Discovery.Tests;

[NonParallelizable]
public class KnowledgeEmbeddingDimensionGuardTests
{
    [SetUp]
    public void SetUp() => KnowledgeEmbeddingJob.ResetStaticStateForTests();

    [Test]
    public async Task ProcessQueueBatch_ScopedCredentialDimensionMismatch_DoesNotResetGlobalDb()
    {
        var clientId = Guid.NewGuid();
        var article = new KnowledgeArticle
        {
            Id = Guid.NewGuid(),
            Title = "Artigo Cliente",
            Content = "Conteúdo suficientemente longo para gerar chunks de teste na base.",
            Status = "Published",
            AiIndexingEnabled = true,
            ClientId = clientId,
        };
        var queueItem = new KnowledgeEmbeddingQueueItem
        {
            Id = Guid.NewGuid(),
            ArticleId = article.Id,
            Attempts = 0,
        };

        var queueRepo = new StubQueueRepo([queueItem]);
        var articleRepo = new StubArticleRepo([article]);
        var chunkRepo = new StubChunkRepo();
        var chunkingSvc = new StubChunkingService();
        var pageRepo = new StubPageRepo();
        var embProvider = new StubEmbeddingProvider(byApiKeyDims: new() { ["client-key"] = 768 }, defaultDims: 1536);
        var credResolver = new StubCredentialResolver(new()
        {
            [clientId] = new ResolvedCredential
            {
                Provider = "openai",
                EmbeddingApiKey = "client-key",
                SourceScope = AppApprovalScopeType.Client,
            }
        });
        var resetSvc = new SpyResetService();

        await using var sp = BuildServiceProvider(credResolver, resetSvc);
        await using var scope = sp.CreateAsyncScope();

        var aiSettings = new AIIntegrationSettings { EmbeddingModel = "test-model", EmbeddingDimensions = 1536 };

        await KnowledgeEmbeddingJob.ProcessQueueBatchAsync(
            scope, queueRepo, articleRepo, chunkRepo, chunkingSvc, pageRepo, embProvider, aiSettings, NullLogger.Instance);

        Assert.Multiple(() =>
        {
            Assert.That(resetSvc.ResetCalls, Is.Empty, "credencial de escopo jamais deve resetar o banco global");
            Assert.That(chunkRepo.ReplacedArticles, Is.Empty, "chunk com dimensão divergente não pode ser gravado");
            Assert.That(queueRepo.FailedItems, Has.Count.EqualTo(1));
            Assert.That(queueRepo.FailedItems[0].Delay, Is.EqualTo(TimeSpan.FromHours(1)));
        });
    }

    [Test]
    public async Task GenerateEmbeddingsBatch_ScopedCredentialDimensionMismatch_SkipsScopeWithoutResettingAndProcessesOtherScopes()
    {
        var clientBad = Guid.NewGuid();
        var clientGood = Guid.NewGuid();

        var artBad = new KnowledgeArticle { Id = Guid.NewGuid(), Title = "Bad", Status = "Published", AiIndexingEnabled = true, ClientId = clientBad };
        var artGood = new KnowledgeArticle { Id = Guid.NewGuid(), Title = "Good", Status = "Published", AiIndexingEnabled = true, ClientId = clientGood };

        var chunkBad = new KnowledgeArticleChunk { Id = Guid.NewGuid(), ArticleId = artBad.Id, Content = "Chunk bad" };
        var chunkGood = new KnowledgeArticleChunk { Id = Guid.NewGuid(), ArticleId = artGood.Id, Content = "Chunk good" };

        var articleRepo = new StubArticleRepo([artBad, artGood]);
        var chunkRepo = new StubChunkRepo([chunkBad, chunkGood]);
        var embProvider = new StubEmbeddingProvider(byApiKeyDims: new() { ["bad-key"] = 768, ["good-key"] = 1536 }, defaultDims: 1536);
        var credResolver = new StubCredentialResolver(new()
        {
            [clientBad] = new ResolvedCredential { Provider = "openai", EmbeddingApiKey = "bad-key", SourceScope = AppApprovalScopeType.Client },
            [clientGood] = new ResolvedCredential { Provider = "openai", EmbeddingApiKey = "good-key", SourceScope = AppApprovalScopeType.Global },
        });
        var resetSvc = new SpyResetService();

        await using var sp = BuildServiceProvider(credResolver, resetSvc);
        await using var scope = sp.CreateAsyncScope();

        var aiSettings = new AIIntegrationSettings { EmbeddingModel = "test-model", EmbeddingDimensions = 1536 };

        await KnowledgeEmbeddingJob.GenerateEmbeddingsBatchAsync(
            scope, articleRepo, chunkRepo, embProvider, aiSettings, batchSize: 20, NullLogger.Instance);

        Assert.Multiple(() =>
        {
            Assert.That(resetSvc.ResetCalls, Is.Empty, "credencial de escopo não deve disparar reset global");
            Assert.That(chunkRepo.UpdatedChunkIds, Does.Not.Contain(chunkBad.Id), "chunk do escopo incompatível deve ser pulado");
            Assert.That(chunkRepo.UpdatedChunkIds, Contains.Item(chunkGood.Id), "outros escopos compatíveis devem continuar sendo processados");
        });
    }

    [Test]
    public async Task GenerateEmbeddingsBatch_GlobalCredentialDimensionMismatch_TriggersReset()
    {
        var artGlobal = new KnowledgeArticle { Id = Guid.NewGuid(), Title = "Global", Status = "Published", AiIndexingEnabled = true };
        var chunkGlobal = new KnowledgeArticleChunk { Id = Guid.NewGuid(), ArticleId = artGlobal.Id, Content = "Chunk global" };

        var articleRepo = new StubArticleRepo([artGlobal]);
        var chunkRepo = new StubChunkRepo([chunkGlobal]);
        var embProvider = new StubEmbeddingProvider(byApiKeyDims: new(), defaultDims: 3072);
        var credResolver = new StubCredentialResolver(new());
        var resetSvc = new SpyResetService();

        await using var sp = BuildServiceProvider(credResolver, resetSvc);
        await using var scope = sp.CreateAsyncScope();

        var aiSettings = new AIIntegrationSettings { EmbeddingModel = "text-embedding-3-large", EmbeddingDimensions = 1536, ApiKey = "global-key" };

        await KnowledgeEmbeddingJob.GenerateEmbeddingsBatchAsync(
            scope, articleRepo, chunkRepo, embProvider, aiSettings, batchSize: 20, NullLogger.Instance);

        Assert.Multiple(() =>
        {
            Assert.That(resetSvc.ResetCalls, Is.EqualTo(new[] { 3072 }));
            Assert.That(aiSettings.EmbeddingDimensions, Is.EqualTo(3072));
        });
    }

    private static ServiceProvider BuildServiceProvider(IAiCredentialResolver credResolver, IKnowledgeEmbeddingResetService resetSvc)
    {
        var services = new ServiceCollection();
        services.AddSingleton(credResolver);
        services.AddSingleton(resetSvc);
        return services.BuildServiceProvider();
    }

    private sealed class SpyResetService : IKnowledgeEmbeddingResetService
    {
        public List<int> ResetCalls { get; } = [];
        public Task ResetAsync(int newDimensions, string updatedBy, CancellationToken ct = default)
        {
            ResetCalls.Add(newDimensions);
            return Task.CompletedTask;
        }
    }

    private sealed class StubCredentialResolver(Dictionary<Guid, ResolvedCredential> byClient) : IAiCredentialResolver
    {
        public Task<ResolvedCredential?> ResolveAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
            => Task.FromResult(clientId.HasValue && byClient.TryGetValue(clientId.Value, out var c) ? c : null);
        public Task<string?> ResolveEmbeddingApiKeyAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> ResolveChatApiKeyAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    private sealed class StubEmbeddingProvider(Dictionary<string, int> byApiKeyDims, int defaultDims) : IEmbeddingProvider
    {
        public Task<float[]> GenerateEmbeddingAsync(string text, string? modelOverride = null, string? apiKeyOverride = null, string? baseUrlOverride = null, CancellationToken ct = default)
            => Task.FromResult(new float[apiKeyOverride is not null && byApiKeyDims.TryGetValue(apiKeyOverride, out var d) ? d : defaultDims]);

        public Task<IReadOnlyList<float[]>> GenerateEmbeddingsAsync(IReadOnlyList<string> inputs, string? modelOverride = null, string? apiKeyOverride = null, string? baseUrlOverride = null, CancellationToken ct = default)
        {
            var dims = apiKeyOverride is not null && byApiKeyDims.TryGetValue(apiKeyOverride, out var d) ? d : defaultDims;
            IReadOnlyList<float[]> res = inputs.Select(_ => new float[dims]).ToList();
            return Task.FromResult(res);
        }
    }

    private sealed class StubQueueRepo(List<KnowledgeEmbeddingQueueItem> items) : IKnowledgeEmbeddingQueueRepository
    {
        public List<(Guid Id, string Error, TimeSpan Delay)> FailedItems { get; } = [];
        public Task EnqueueAsync(Guid articleId, string? reason, CancellationToken ct = default) => Task.CompletedTask;
        public Task<List<KnowledgeEmbeddingQueueItem>> ClaimBatchAsync(int limit, CancellationToken ct = default) => Task.FromResult(items);
        public Task MarkDoneAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkFailedAsync(Guid id, string errorMessage, TimeSpan retryDelay, CancellationToken ct = default)
        {
            FailedItems.Add((id, errorMessage, retryDelay));
            return Task.CompletedTask;
        }
    }

    private sealed class StubChunkingService : IKnowledgeChunkingService
    {
        public List<KnowledgeArticleChunk> ChunkArticle(KnowledgeArticle article, IReadOnlyList<KnowledgeArticlePage>? pages = null)
            => [new KnowledgeArticleChunk { Id = Guid.NewGuid(), ArticleId = article.Id, Content = article.Content ?? "chunk" }];

        public List<KnowledgeArticleChunk> ChunkArticleWithStrategy(KnowledgeArticle article, string strategy, int chunkSizeTokens, int overlapTokens)
            => ChunkArticle(article);
    }

    private sealed class StubPageRepo : IKnowledgeArticlePageRepository
    {
        public Task<KnowledgeArticlePage?> GetByIdAsync(Guid articleId, Guid pageId, CancellationToken ct = default) => Task.FromResult<KnowledgeArticlePage?>(null);
        public Task<KnowledgeArticlePage?> GetByIdWithParentAsync(Guid articleId, Guid pageId, CancellationToken ct = default) => Task.FromResult<KnowledgeArticlePage?>(null);
        public Task<List<KnowledgeArticlePage>> ListByArticleAsync(Guid articleId, CancellationToken ct = default) => Task.FromResult<List<KnowledgeArticlePage>>([]);
        public Task<KnowledgeArticlePage> CreateAsync(KnowledgeArticlePage page, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<KnowledgeArticlePage> UpdateAsync(KnowledgeArticlePage page, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid articleId, Guid pageId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetDepthAsync(Guid? parentPageId, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> GetSubtreeMaxLevelAsync(Guid pageId, CancellationToken ct = default) => Task.FromResult(0);
        public Task<bool> IsDescendantAsync(Guid ancestorId, Guid nodeId, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class StubChunkRepo(List<KnowledgeArticleChunk>? withoutEmbedding = null) : IKnowledgeChunkRepository
    {
        public List<Guid> ReplacedArticles { get; } = [];
        public List<Guid> UpdatedChunkIds { get; } = [];
        public Task<List<KnowledgeChunkSearchResult>> SearchSemanticAsync(Vector queryEmbedding, Guid? clientId, Guid? siteId, int limit = 5, double minSimilarity = 0, IReadOnlyCollection<Guid>? excludeArticleIds = null, Guid? departmentId = null, bool publishedOnly = false, CancellationToken ct = default, bool forAi = false) => Task.FromResult<List<KnowledgeChunkSearchResult>>([]);
        public Task<List<KnowledgeChunkSearchResult>> SearchSemanticByUserScopeAsync(Vector queryEmbedding, bool hasGlobalAccess, IReadOnlySet<Guid> allowedClientIds, IReadOnlySet<Guid> allowedSiteIds, int limit = 5, double minSimilarity = 0, IReadOnlyCollection<Guid>? excludeArticleIds = null, Guid? departmentId = null, bool publishedOnly = false, CancellationToken ct = default, bool forAi = false) => Task.FromResult<List<KnowledgeChunkSearchResult>>([]);
        public Task<List<KnowledgeArticleChunk>> GetChunksWithoutEmbeddingAsync(int limit = 20, CancellationToken ct = default) => Task.FromResult(withoutEmbedding ?? []);
        public Task ReplaceAllForArticleAsync(Guid articleId, List<KnowledgeArticleChunk> newChunks, CancellationToken ct = default) { ReplacedArticles.Add(articleId); return Task.CompletedTask; }
        public Task UpdateEmbeddingAsync(Guid chunkId, Vector embedding, CancellationToken ct = default) { UpdatedChunkIds.Add(chunkId); return Task.CompletedTask; }
        public Task<bool> HasAnyChunkAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class StubArticleRepo(List<KnowledgeArticle> articles) : IKnowledgeArticleRepository
    {
        public Task<KnowledgeArticle?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(articles.FirstOrDefault(a => a.Id == id));
        public Task<KnowledgeArticle?> GetWithoutChunksAsync(Guid id, CancellationToken ct = default) => GetByIdAsync(id, ct);
        public Task<KnowledgeArticle> CreateAsync(KnowledgeArticle article, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<KnowledgeArticle> UpdateAsync(KnowledgeArticle article, CancellationToken ct = default) => Task.FromResult(article);
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Discovery.Core.DTOs.ArticleListPageData> ListByUserScopeAsync(bool hasGlobalAccess, IReadOnlySet<Guid> allowedClientIds, IReadOnlySet<Guid> allowedSiteIds, string? status = null, Guid? departmentId = null, string? category = null, string? cursor = null, int limit = 20, Guid? filterClientId = null, Guid? filterSiteId = null, string? sortBy = null, string? sortDirection = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<List<KnowledgeArticle>> SearchKeywordAsync(string query, Guid? clientId, Guid? siteId, Guid? departmentId = null, bool publishedOnly = false, CancellationToken ct = default, bool forAi = false) => throw new NotSupportedException();
        public Task<List<KnowledgeArticle>> SearchKeywordByUserScopeAsync(string query, bool hasGlobalAccess, IReadOnlySet<Guid> allowedClientIds, IReadOnlySet<Guid> allowedSiteIds, Guid? departmentId = null, bool publishedOnly = false, CancellationToken ct = default, bool forAi = false) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListDistinctCategoriesByUserScopeAsync(bool hasGlobalAccess, IReadOnlySet<Guid> allowedClientIds, IReadOnlySet<Guid> allowedSiteIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<List<KnowledgeArticle>> GetArticlesNeedingChunkingAsync(int limit = 20, CancellationToken ct = default) => Task.FromResult<List<KnowledgeArticle>>([]);
        public Task<List<KnowledgeArticle>> GetByTicketAsync(Guid ticketId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> HasPublishedArticlesAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default, bool forAi = false) => Task.FromResult(false);
        public Task<int> CountPublishedAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default, bool forAi = false) => Task.FromResult(0);
        public Task<KnowledgeArticleVersion> CreateVersionAsync(KnowledgeArticleVersion version, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<List<KnowledgeArticleVersion>> GetVersionsAsync(Guid articleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<KnowledgeArticleVersion?> GetVersionAsync(Guid articleId, int versionNumber, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TicketKnowledgeLink?> GetLinkAsync(Guid ticketId, Guid articleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TicketKnowledgeLink> LinkToTicketAsync(Guid ticketId, Guid articleId, string? linkedBy, string? note, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UnlinkFromTicketAsync(Guid ticketId, Guid articleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<List<TicketKnowledgeLink>> GetTicketLinksAsync(Guid ticketId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TicketKnowledgeLink> UpdateLinkAsync(TicketKnowledgeLink link, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
