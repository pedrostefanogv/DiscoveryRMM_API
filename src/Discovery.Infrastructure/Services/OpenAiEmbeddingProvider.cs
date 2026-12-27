using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Gera embeddings via API compatível com OpenAI (OpenAI, OpenRouter, genérico).
/// Suporta batching quando o provider aceita input como array de strings.
/// </summary>
public class OpenAiEmbeddingProvider : IEmbeddingProvider
{
    private const int MaxInputChars = 16000; // ~6000-7000 tokens de segurança (PT-BR/código/logs)
    private const string DefaultEmbeddingModel = "text-embedding-3-small";
    private const int MaxQueryCacheEntries = 500;
    private static readonly TimeSpan QueryCacheTtl = TimeSpan.FromHours(24);

    private static readonly Meter EmbeddingMeter = new("Discovery.Embeddings", "1.0");
    private static readonly Counter<long> TokensCounter = EmbeddingMeter.CreateCounter<long>(
        "ai_embedding_tokens_total", unit: "tokens",
        description: "Total de tokens consumidos em chamadas de embeddings");
    private static readonly Counter<long> RequestsCounter = EmbeddingMeter.CreateCounter<long>(
        "ai_embedding_requests_total", unit: "requests",
        description: "Total de chamadas HTTP à API de embeddings");
    private static readonly Counter<long> CacheHitsCounter = EmbeddingMeter.CreateCounter<long>(
        "ai_embedding_cache_hits_total", unit: "hits",
        description: "Total de hits no cache de embeddings de consulta");

    private static readonly ConcurrentDictionary<string, (float[] Vector, DateTime ExpiresAtUtc)> QueryCache = new();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OpenAiEmbeddingProvider> _logger;

    public OpenAiEmbeddingProvider(IHttpClientFactory httpClientFactory, ILogger<OpenAiEmbeddingProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>Aplica headers OpenRouter se a base URL for OpenRouter</summary>
    private static void ApplyOpenRouterHeaders(HttpRequestMessage request, string? baseUrl)
    {
        if (baseUrl is null || !baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
            return;

        request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://discovery-rmm.local");
        request.Headers.TryAddWithoutValidation("X-Title", "Discovery RMM");
    }

    /// <summary>
    /// Resolve a baseUrl efetiva dos embeddings, aplicando a mesma invariante do
    /// chat (<see cref="OpenAiProvider.AutoCorrectProviderAndBaseUrl"/>): uma
    /// credencial OpenRouter NUNCA deve ser enviada para o host de outro provedor.
    ///
    /// A detecção do OpenRouter é feita pela própria credencial/baseUrl, porque a
    /// assinatura de IEmbeddingProvider não carrega o provider configurado:
    ///   - apiKey com prefixo "sk-or-" (chave OpenRouter) => OpenRouter;
    ///   - baseUrl contendo openrouter.ai            => OpenRouter.
    ///
    /// Nesses casos, uma baseUrl apontando para api.openai.com (ou vazia) é
    /// substituída pelo default do OpenRouter. Customizações legítimas
    /// (proxy self-hosted, gateway interno, openrouter.ai) são preservadas.
    /// </summary>
    internal static string ResolveEmbeddingBaseUrl(string? baseUrlOverride, string? apiKey)
    {
        var isOpenRouterCredential = !string.IsNullOrWhiteSpace(apiKey)
            && apiKey.StartsWith("sk-or-", StringComparison.OrdinalIgnoreCase);

        var isOpenRouterBaseUrl = !string.IsNullOrWhiteSpace(baseUrlOverride)
            && baseUrlOverride.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);

        var isOpenRouter = isOpenRouterCredential || isOpenRouterBaseUrl;

        if (!string.IsNullOrWhiteSpace(baseUrlOverride))
        {
            // baseUrl de outro provedor conhecido + credencial OpenRouter => inconsistente.
            if (isOpenRouter && !OpenAiProvider.IsUsableOpenRouterBaseUrl(baseUrlOverride))
                return AIIntegrationSettings.OpenRouterDefaultBaseUrl;

            return baseUrlOverride;
        }

        return isOpenRouter
            ? AIIntegrationSettings.OpenRouterDefaultBaseUrl
            : AIIntegrationSettings.OpenAiDefaultBaseUrl;
    }

    internal static string BuildEmbeddingRequestBody(string model, object input, string inputType = "document")
    {
        if (model.Contains("perplexity", StringComparison.OrdinalIgnoreCase))
        {
            return JsonSerializer.Serialize(new
            {
                model,
                input,
                input_type = inputType
            });
        }

        return JsonSerializer.Serialize(new
        {
            model,
            input
        });
    }

    public Task<float[]> GenerateEmbeddingAsync(string text, string? modelOverride = null, string? apiKeyOverride = null, string? baseUrlOverride = null, CancellationToken ct = default)
        => GenerateEmbeddingInternalAsync(text, "document", modelOverride, apiKeyOverride, baseUrlOverride, ct);

    public async Task<float[]> GenerateQueryEmbeddingAsync(string text, string? modelOverride = null, string? apiKeyOverride = null, string? baseUrlOverride = null, CancellationToken ct = default)
    {
        var embeddingModel = string.IsNullOrWhiteSpace(modelOverride) ? DefaultEmbeddingModel : modelOverride;
        var resolvedBaseUrl = ResolveEmbeddingBaseUrl(baseUrlOverride, apiKeyOverride);
        var cacheKey = BuildQueryCacheKey(embeddingModel, resolvedBaseUrl, text);

        if (QueryCache.TryGetValue(cacheKey, out var cached))
        {
            if (cached.ExpiresAtUtc > DateTime.UtcNow)
            {
                CacheHitsCounter.Add(1);
                return cached.Vector;
            }
            QueryCache.TryRemove(cacheKey, out _);
        }

        var vector = await GenerateEmbeddingInternalAsync(text, "query", modelOverride, apiKeyOverride, baseUrlOverride, ct);

        if (QueryCache.Count >= MaxQueryCacheEntries)
        {
            var expired = QueryCache.Where(kv => kv.Value.ExpiresAtUtc <= DateTime.UtcNow).Select(kv => kv.Key).Take(100).ToList();
            foreach (var key in expired) QueryCache.TryRemove(key, out _);
            if (QueryCache.Count >= MaxQueryCacheEntries)
                QueryCache.Clear();
        }
        QueryCache[cacheKey] = (vector, DateTime.UtcNow.Add(QueryCacheTtl));
        return vector;
    }

    private static string BuildQueryCacheKey(string model, string baseUrl, string query)
    {
        var normalized = (query ?? string.Empty).Trim().ToLowerInvariant();
        var raw = $"{model}|{baseUrl.TrimEnd('/')}|{normalized}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static int ExtractUsageTokens(JsonDocument doc)
    {
        if (!doc.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return 0;
        if (usage.TryGetProperty("total_tokens", out var total) && total.ValueKind == JsonValueKind.Number)
            return total.GetInt32();
        if (usage.TryGetProperty("prompt_tokens", out var prompt) && prompt.ValueKind == JsonValueKind.Number)
            return prompt.GetInt32();
        return 0;
    }

    private async Task<float[]> GenerateEmbeddingInternalAsync(string text, string inputType, string? modelOverride, string? apiKeyOverride, string? baseUrlOverride, CancellationToken ct)
    {
        var embeddingModel = string.IsNullOrWhiteSpace(modelOverride)
            ? DefaultEmbeddingModel
            : modelOverride;

        if (string.IsNullOrWhiteSpace(apiKeyOverride))
            throw new InvalidOperationException("API key de IA não definida no banco para geração de embeddings.");

        // Trunca texto se muito longo (segurança)
        var input = text.Length > MaxInputChars ? text[..MaxInputChars] : text;

        var requestBody = BuildEmbeddingRequestBody(embeddingModel, input, inputType);

        var resolvedBaseUrl = ResolveEmbeddingBaseUrl(baseUrlOverride, apiKeyOverride);

        var requestUri = new Uri(new Uri(resolvedBaseUrl.TrimEnd('/') + '/'), "embeddings");
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKeyOverride);
        ApplyOpenRouterHeaders(request, resolvedBaseUrl);

        var httpClient = _httpClientFactory.CreateClient("AiChat");
        var response = await httpClient.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            _logger.LogError("Embeddings API erro {Status} em {Host}: {Body}",
                response.StatusCode, requestUri.Host, errorBody);
            throw new HttpRequestException($"Embeddings falhou: {response.StatusCode}");
        }

        var responseBody = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(responseBody);

        var embeddingArray = doc.RootElement
            .GetProperty("data")[0]
            .GetProperty("embedding")
            .EnumerateArray()
            .Select(v => v.GetSingle())
            .ToArray();

        RequestsCounter.Add(1, new KeyValuePair<string, object?>("model", embeddingModel));
        var tokensUsed = ExtractUsageTokens(doc);
        if (tokensUsed > 0)
            TokensCounter.Add(tokensUsed, new KeyValuePair<string, object?>("model", embeddingModel));

        _logger.LogDebug("Embedding gerado: {Dims} dimensões, {Tokens} tokens para texto de {Chars} chars",
            embeddingArray.Length, tokensUsed, input.Length);

        return embeddingArray;
    }

    /// <summary>
    /// Gera embeddings em batch usando input como array de strings (suportado por OpenAI e OpenRouter).
    /// Muito mais eficiente que chamadas individuais — reduz latência e custo.
    /// </summary>
    public async Task<IReadOnlyList<float[]>> GenerateEmbeddingsAsync(
        IReadOnlyList<string> inputs,
        string? modelOverride = null,
        string? apiKeyOverride = null,
        string? baseUrlOverride = null,
        CancellationToken ct = default)
    {
        if (inputs.Count == 0)
            return Array.Empty<float[]>();

        if (inputs.Count == 1)
        {
            var single = await GenerateEmbeddingAsync(inputs[0], modelOverride, apiKeyOverride, baseUrlOverride, ct);
            return new[] { single };
        }

        var embeddingModel = string.IsNullOrWhiteSpace(modelOverride)
            ? DefaultEmbeddingModel
            : modelOverride;

        if (string.IsNullOrWhiteSpace(apiKeyOverride))
            throw new InvalidOperationException("API key de IA não definida no banco para geração de embeddings.");

        var truncated = inputs
            .Select(t => t.Length > MaxInputChars ? t[..MaxInputChars] : t)
            .ToList();

        var requestBody = BuildEmbeddingRequestBody(embeddingModel, truncated, "document");

        var resolvedBaseUrl = ResolveEmbeddingBaseUrl(baseUrlOverride, apiKeyOverride);

        var requestUri = new Uri(new Uri(resolvedBaseUrl.TrimEnd('/') + '/'), "embeddings");
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKeyOverride);
        ApplyOpenRouterHeaders(request, resolvedBaseUrl);

        var httpClient2 = _httpClientFactory.CreateClient("AiChat");
        var response = await httpClient2.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            _logger.LogError("Embeddings batch API erro {Status} em {Host}: {Body}",
                response.StatusCode, requestUri.Host, errorBody);
            throw new HttpRequestException($"Embeddings batch falhou: {response.StatusCode}");
        }

        var responseBody = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(responseBody);

        var dataArray = doc.RootElement.GetProperty("data");
        var indexed = new List<(int Index, float[] Emb)>(dataArray.GetArrayLength());

        var fallbackIdx = 0;
        foreach (var item in dataArray.EnumerateArray())
        {
            var idx = item.TryGetProperty("index", out var idxProp) && idxProp.ValueKind == JsonValueKind.Number
                ? idxProp.GetInt32()
                : fallbackIdx;
            var emb = item.GetProperty("embedding")
                .EnumerateArray()
                .Select(v => v.GetSingle())
                .ToArray();
            indexed.Add((idx, emb));
            fallbackIdx++;
        }

        indexed.Sort((a, b) => a.Index.CompareTo(b.Index));
        var results = indexed.Select(x => x.Emb).ToList();

        RequestsCounter.Add(1, new KeyValuePair<string, object?>("model", embeddingModel));
        var batchTokensUsed = ExtractUsageTokens(doc);
        if (batchTokensUsed > 0)
            TokensCounter.Add(batchTokensUsed, new KeyValuePair<string, object?>("model", embeddingModel));

        _logger.LogDebug("Embeddings batch: {Count} vetores de {Dims} dimensões, {Tokens} tokens para {InputCount} inputs",
            results.Count, results.Count > 0 ? results[0].Length : 0, batchTokensUsed, truncated.Count);

        return results;
    }
}
