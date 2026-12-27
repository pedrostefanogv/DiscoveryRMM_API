using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.ValueObjects;
using Discovery.Core.Helpers;
using Microsoft.Extensions.Logging;
using Pgvector;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Orquestra a busca na Knowledge Base (semantic / keyword / hybrid).
/// Modo semantic: embedding da query + pgvector (cosine distance), resultados
/// deduplicados por artigo (melhor chunk). Modo hybrid: cai para keyword quando
/// o motor de IA está indisponível ou não encontra nada. Modo keyword: ILIKE.
/// </summary>
public class KnowledgeSearchService(
    IKnowledgeChunkRepository chunkRepository,
    IKnowledgeArticleRepository articleRepository,
    IEmbeddingProvider embeddingProvider,
    IConfigurationResolver configurationResolver,
    IAiCredentialResolver credentialResolver,
    IScopeContext scopeContext,
    ILogger<KnowledgeSearchService> logger) : IKnowledgeSearchService
{
    public async Task<List<KnowledgeSearchHit>> SearchAsync(KnowledgeSearchRequest request, CancellationToken ct = default)
    {
        var query = (request.Query ?? string.Empty).Trim();
        if (query.Length == 0) return [];

        var max = Math.Clamp(request.MaxResults <= 0 ? 10 : request.MaxResults, 1, 50);
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "hybrid" : request.Mode.Trim().ToLowerInvariant();

        // Resolva o escopo: sempre valida ACL do usuário para impedir bypass de tenant
        // quando clientId/siteId são passados explicitamente na query.
        var scope = await scopeContext.GetAccessAsync(ResourceType.KnowledgeBase, ActionType.View);
        var hasGlobal = scope.HasGlobalAccess;
        var allowedClients = scope.AllowedClientIds.ToHashSet();
        var allowedSites = scope.AllowedSiteIds.ToHashSet();

        if (!request.UseUserScope && !hasGlobal)
        {
            var clientAllowed = !request.ClientId.HasValue || allowedClients.Contains(request.ClientId.Value);
            var siteAllowed = !request.SiteId.HasValue
                || allowedSites.Contains(request.SiteId.Value)
                || (request.ClientId.HasValue && allowedClients.Contains(request.ClientId.Value));
            if (!clientAllowed || !siteAllowed)
                return [];
        }

        // ── Semântico (semantic e hybrid) ──
        List<KnowledgeSearchHit> semanticHits = [];
        if (mode is "semantic" or "hybrid")
        {
            semanticHits = await TrySemanticAsync(query, request, max, hasGlobal, allowedClients, allowedSites, ct);
            if (mode == "semantic") return semanticHits;
        }

        // ── Keyword (ou braço keyword do hybrid com fusão RRF) ──
        var articles = request.UseUserScope
            ? await articleRepository.SearchKeywordByUserScopeAsync(
                query, hasGlobal, allowedClients, allowedSites, request.DepartmentId, publishedOnly: false, ct)
            : await articleRepository.SearchKeywordAsync(query, request.ClientId, request.SiteId, request.DepartmentId, publishedOnly: false, ct);

        if (semanticHits.Count == 0)
        {
            if (mode == "hybrid")
            {
                logger.LogInformation(
                    "[KnowledgeSearch] Semântico sem resultados/indisponível — fallback para keyword. Query={Query}",
                    LogSanitizer.Sanitize(query));
            }

            return articles.Take(max)
                .Select(a => new KnowledgeSearchHit(a, null, null, "keyword"))
                .ToList();
        }

        // Fusão RRF real (Reciprocal Rank Fusion) entre semântico e keyword
        const double rrfK = 60.0;
        var scores = new Dictionary<Guid, double>();
        var hitByArticle = new Dictionary<Guid, KnowledgeSearchHit>();

        for (var i = 0; i < semanticHits.Count; i++)
        {
            var hit = semanticHits[i];
            scores[hit.Article.Id] = scores.GetValueOrDefault(hit.Article.Id) + (1.0 / (rrfK + i + 1));
            hitByArticle.TryAdd(hit.Article.Id, hit);
        }

        for (var i = 0; i < articles.Count; i++)
        {
            var art = articles[i];
            scores[art.Id] = scores.GetValueOrDefault(art.Id) + (0.8 / (rrfK + i + 1));
            hitByArticle.TryAdd(art.Id, new KnowledgeSearchHit(art, null, null, "keyword"));
        }

        return scores
            .OrderByDescending(kv => kv.Value)
            .Take(max)
            .Select(kv => hitByArticle[kv.Key])
            .ToList();
    }

    private async Task<List<KnowledgeSearchHit>> TrySemanticAsync(
        string query,
        KnowledgeSearchRequest request,
        int max,
        bool hasGlobal,
        HashSet<Guid> allowedClients,
        HashSet<Guid> allowedSites,
        CancellationToken ct)
    {
        try
        {
            var settings = await configurationResolver.GetAISettingsAsync();

            // Credencial por escopo (Site > Client > Global) quando há escopo legado
            if (request.ClientId.HasValue || request.SiteId.HasValue)
            {
                var credential = await credentialResolver.ResolveAsync(request.ClientId, request.SiteId, ct);
                if (credential is not null)
                {
                    if (!string.IsNullOrWhiteSpace(credential.EffectiveEmbeddingApiKey))
                        settings.EmbeddingApiKey = credential.EffectiveEmbeddingApiKey;
                    if (!string.IsNullOrWhiteSpace(credential.EffectiveEmbeddingBaseUrl))
                        settings.EmbeddingBaseUrl = credential.EffectiveEmbeddingBaseUrl;
                }
            }

            var embBaseUrl = string.IsNullOrWhiteSpace(settings.EmbeddingBaseUrl) ? settings.BaseUrl : settings.EmbeddingBaseUrl;
            var embApiKey = string.IsNullOrWhiteSpace(settings.EmbeddingApiKey) ? settings.ApiKey : settings.EmbeddingApiKey;
            var embedding = await embeddingProvider.GenerateQueryEmbeddingAsync(query, settings.EmbeddingModel, embApiKey, embBaseUrl, ct);
            var vector = new Vector(embedding);

            var chunks = request.UseUserScope
                ? await chunkRepository.SearchSemanticByUserScopeAsync(
                    vector, hasGlobal, allowedClients, allowedSites,
                    max, settings.MinSimilarityScore, excludeArticleIds: null, request.DepartmentId, publishedOnly: false, ct)
                : await chunkRepository.SearchSemanticAsync(
                    vector, request.ClientId, request.SiteId,
                    max, settings.MinSimilarityScore, excludeArticleIds: null, request.DepartmentId, publishedOnly: false, ct);

            if (chunks.Count == 0) return [];

            // Dedupe por artigo (melhor chunk = menor distância) e resolve a entidade completa
            var bestByArticle = new Dictionary<Guid, KnowledgeChunkSearchResult>();
            foreach (var chunk in chunks)
            {
                if (!bestByArticle.TryGetValue(chunk.ArticleId, out var current) || chunk.Distance < current.Distance)
                    bestByArticle[chunk.ArticleId] = chunk;
            }

            var hits = new List<KnowledgeSearchHit>(bestByArticle.Count);
            foreach (var chunk in bestByArticle.Values)
            {
                var article = await articleRepository.GetWithoutChunksAsync(chunk.ArticleId, ct);
                if (article is null || article.DeletedAt != null) continue;
                hits.Add(new KnowledgeSearchHit(article, chunk, 1.0 - chunk.Distance, "semantic"));
            }

            return hits;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "[KnowledgeSearch] Falha na busca semântica (motor de IA/embedding indisponível). Query={Query}",
                LogSanitizer.Sanitize(query));
            return [];
        }
    }
}
