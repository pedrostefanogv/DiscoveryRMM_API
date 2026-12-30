using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Catálogo de modelos OpenRouter e OpenAI-compatible.
/// Cache em memória com TTL configurável (padrão 60 min), segmentado por provider + fingerprint de chave.
/// </summary>
public class AiModelCatalogService : IAiModelCatalogService
{
    private static readonly HttpClient FallbackHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IMemoryCache? _memoryCache;
    private readonly IAiCredentialResolver _credentialResolver;
    private readonly ILogger<AiModelCatalogService> _logger;

    // Fallback local quando IMemoryCache não é injetado (ex.: testes unitários).
    private readonly ConcurrentDictionary<string, (DateTime CachedAt, List<AiModelInfo> Models)> _cache = new();

    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(60);

    // Cache dedicado para OpenRouter models (sem depender de credencial resolvida)
    private (DateTime CachedAt, OpenRouterModelsResponse Response)? _openRouterCache;
    private static readonly TimeSpan OpenRouterCacheTtl = TimeSpan.FromMinutes(60);

    public AiModelCatalogService(
        IAiCredentialResolver credentialResolver,
        ILogger<AiModelCatalogService> logger,
        IHttpClientFactory? httpClientFactory = null,
        IMemoryCache? memoryCache = null)
    {
        _credentialResolver = credentialResolver;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _memoryCache = memoryCache;
    }

    private HttpClient CreateHttpClient() =>
        _httpClientFactory?.CreateClient("AiModelCatalog") ?? FallbackHttpClient;

    public List<string> GetSupportedProviders() =>
    [
        AIIntegrationSettings.ProviderOpenAi,
        AIIntegrationSettings.ProviderOpenRouter,
        AIIntegrationSettings.ProviderOpenAiCompatible,
        AIIntegrationSettings.ProviderOllama
    ];

    public async Task<AiModelCatalogResponse> ListModelsAsync(
        Guid? clientId,
        Guid? siteId,
        AiModelSearchRequest request,
        CancellationToken ct = default)
    {
        var resolved = await _credentialResolver.ResolveAsync(clientId, siteId, ct);
        var apiKey = resolved?.ApiKey;
        var rawBaseUrl = resolved?.BaseUrl;
        var provider = !string.IsNullOrWhiteSpace(request.Provider)
            ? request.Provider
            : resolved?.Provider ?? AIIntegrationSettings.ProviderOpenAi;

        var isOpenRouterCredential = !string.IsNullOrWhiteSpace(apiKey)
            && apiKey.StartsWith("sk-or-", StringComparison.OrdinalIgnoreCase);
        var isOpenRouterBaseUrl = !string.IsNullOrWhiteSpace(rawBaseUrl)
            && rawBaseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(request.Provider) && (isOpenRouterCredential || isOpenRouterBaseUrl))
        {
            provider = AIIntegrationSettings.ProviderOpenRouter;
        }

        string baseUrl;
        if (string.Equals(provider, AIIntegrationSettings.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = OpenAiProvider.IsUsableOpenRouterBaseUrl(rawBaseUrl)
                ? rawBaseUrl!
                : AIIntegrationSettings.OpenRouterDefaultBaseUrl;
        }
        else
        {
            baseUrl = !string.IsNullOrWhiteSpace(rawBaseUrl)
                ? rawBaseUrl
                : ResolveDefaultBaseUrl(provider);
        }

        var cacheKey = BuildCacheKey(provider, apiKey);
        var memCacheKey = $"ai_model_catalog:{cacheKey}";

        // Cache hit?
        if (!request.ForceRefresh)
        {
            if (_memoryCache is not null &&
                _memoryCache.TryGetValue<(DateTime CachedAt, List<AiModelInfo> Models)>(memCacheKey, out var memCached) &&
                DateTime.UtcNow - memCached.CachedAt < DefaultCacheTtl)
            {
                var filtered = FilterAndSearch(memCached.Models, request);
                return new AiModelCatalogResponse(filtered, filtered.Count, provider, memCached.CachedAt, true);
            }

            if (_cache.TryGetValue(cacheKey, out var cached) &&
                DateTime.UtcNow - cached.CachedAt < DefaultCacheTtl)
            {
                var filtered = FilterAndSearch(cached.Models, request);
                return new AiModelCatalogResponse(filtered, filtered.Count, provider, cached.CachedAt, true);
            }
        }

        // Fetch do provider
        List<AiModelInfo> models;
        try
        {
            models = provider.ToLowerInvariant() switch
            {
                AIIntegrationSettings.ProviderOpenRouter => await FetchOpenRouterModelsAsync(baseUrl, apiKey, ct),
                AIIntegrationSettings.ProviderOpenAi => await FetchOpenAiModelsAsync(baseUrl, apiKey, ct),
                _ => await FetchOpenAiCompatibleModelsAsync(baseUrl, apiKey, ct)
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao buscar catálogo de modelos do provider {Provider}", provider);
            // Fallback: retorna cache expirado se existir
            if (_cache.TryGetValue(cacheKey, out var stale))
            {
                var filtered = FilterAndSearch(stale.Models, request);
                return new AiModelCatalogResponse(filtered, filtered.Count, provider, stale.CachedAt, true);
            }
            throw;
        }

        // Atualiza cache
        var now = DateTime.UtcNow;
        _cache[cacheKey] = (now, models);
        _memoryCache?.Set(memCacheKey, (now, models), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = DefaultCacheTtl,
            Size = 1
        });

        var result = FilterAndSearch(models, request);
        return new AiModelCatalogResponse(result, result.Count, provider, now, false);
    }

    public async Task<AiModelInfo?> GetModelAsync(
        Guid? clientId, Guid? siteId, string modelId, CancellationToken ct = default)
    {
        var response = await ListModelsAsync(clientId, siteId, new AiModelSearchRequest(), ct);
        return response.Models.FirstOrDefault(m =>
            m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<AiModelValidationResult> ValidateModelAsync(
        Guid? clientId, Guid? siteId, string modelId, string? capability, CancellationToken ct = default)
    {
        var resolved = await _credentialResolver.ResolveAsync(clientId, siteId, ct);
        var apiKey = resolved?.ApiKey;
        var baseUrl = resolved?.BaseUrl ?? ResolveDefaultBaseUrl(resolved?.Provider ?? "openai");

        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiModelValidationResult(false, modelId, "API key não configurada para este escopo.", null, null, null, null);

        try
        {
            // Validação leve: chama /models e verifica se modelId existe
            var response = await ListModelsAsync(clientId, siteId, new AiModelSearchRequest { ForceRefresh = true }, ct);
            var model = response.Models.FirstOrDefault(m =>
                m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));

            if (model is null)
                return new AiModelValidationResult(false, modelId, $"Modelo '{modelId}' não encontrado no catálogo do provider.", null, null, null, null);

            if (!string.IsNullOrWhiteSpace(model.IncompatibleReason))
                return new AiModelValidationResult(false, modelId, model.IncompatibleReason, model.EmbeddingDimensions, null, null, null);

            // Se pediu embedding, testa dimensão real
            int? embeddingDims = null;
            if (capability == "embeddings" && model.Capabilities.Contains("embeddings"))
            {
                embeddingDims = await TestEmbeddingDimensionsAsync(baseUrl, apiKey, modelId, ct);
            }

            var supportsTools = model.SupportedParameters.Contains("tools") || model.SupportedParameters.Contains("tool_choice");
            var supportsStreaming = model.Capabilities.Contains("streaming");

            return new AiModelValidationResult(true, modelId, "Modelo validado com sucesso.", embeddingDims, supportsTools, supportsStreaming, null);
        }
        catch (Exception ex)
        {
            return new AiModelValidationResult(false, modelId, $"Erro ao validar: {ex.Message}", null, null, null, null);
        }
    }

    // ─── Implementações específicas de provider ───

    private async Task<List<AiModelInfo>> FetchOpenRouterModelsAsync(string baseUrl, string? apiKey, CancellationToken ct)
    {
        var url = $"{baseUrl.TrimEnd('/')}/models";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var response = await CreateHttpClient().SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");

        var models = new List<AiModelInfo>();
        foreach (var item in data.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString() ?? "";
            var name = item.GetProperty("name").GetString() ?? id;
            var desc = item.TryGetProperty("description", out var d) ? d.GetString() : null;
            var contextLen = ParseInt32(item, "context_length");

            var architecture = item.TryGetProperty("architecture", out var arch) ? arch : default;
            var inputMods = ParseStringArray(architecture, "input_modalities");
            var outputMods = ParseStringArray(architecture, "output_modalities");
            var supportedParams = ParseStringArray(item, "supported_parameters");

            var pricing = ParsePricing(item);

            var capabilities = DetermineCapabilities(inputMods, outputMods, supportedParams);
            var isFree = IsFreeModel(pricing);

            int? embeddingDims = DetermineEmbeddingDimensions(id, name, outputMods);

            var incompatible = DetermineIncompatibility(capabilities, outputMods, supportedParams);

            models.Add(new AiModelInfo(
                Id: id,
                Name: name,
                Description: desc,
                Provider: "openrouter",
                Capabilities: capabilities,
                InputModalities: inputMods,
                OutputModalities: outputMods,
                SupportedParameters: supportedParams,
                ContextLength: contextLen,
                MaxCompletionTokens: ParseInt32(item, "max_completion_tokens"),
                Pricing: pricing,
                IsFree: isFree,
                IsRecommendedForChat: IsRecommendedForChat(id, capabilities, isFree),
                IsRecommendedForEmbedding: outputMods.Contains("embeddings", StringComparer.OrdinalIgnoreCase),
                EmbeddingDimensions: embeddingDims,
                IncompatibleReason: incompatible
            ));
        }

        return models;
    }

    private async Task<List<AiModelInfo>> FetchOpenAiModelsAsync(string baseUrl, string? apiKey, CancellationToken ct)
    {
        var url = $"{baseUrl.TrimEnd('/')}/models";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var response = await CreateHttpClient().SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");

        var models = new List<AiModelInfo>();
        foreach (var item in data.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString() ?? "";
            var ownedBy = item.TryGetProperty("owned_by", out var ob) ? ob.GetString() : null;

            // OpenAI expõe só id + owned_by — inferimos capacidades pelo id
            var capabilities = InferOpenAiCapabilities(id);
            var outputMods = capabilities.Contains("embeddings")
                ? new List<string> { "embeddings" }
                : new List<string> { "text" };

            var embeddingDims = DetermineEmbeddingDimensions(id, id, outputMods);

            models.Add(new AiModelInfo(
                Id: id,
                Name: id,
                Description: ownedBy,
                Provider: "openai",
                Capabilities: capabilities,
                InputModalities: new List<string> { "text" },
                OutputModalities: outputMods,
                SupportedParameters: capabilities.Contains("tools") ? new List<string> { "tools", "tool_choice" } : [],
                ContextLength: GetOpenAiContextLength(id),
                MaxCompletionTokens: GetOpenAiMaxCompletionTokens(id),
                Pricing: null,
                IsFree: false,
                IsRecommendedForChat: capabilities.Contains("chat") && !capabilities.Contains("embeddings"),
                IsRecommendedForEmbedding: capabilities.Contains("embeddings"),
                EmbeddingDimensions: embeddingDims,
                IncompatibleReason: null
            ));
        }

        return models;
    }

    private async Task<List<AiModelInfo>> FetchOpenAiCompatibleModelsAsync(string baseUrl, string? apiKey, CancellationToken ct)
    {
        // Tenta /models primeiro
        try
        {
            return await FetchOpenAiModelsAsync(baseUrl, apiKey, ct);
        }
        catch
        {
            // Fallback: lista estática de modelos conhecidos compatíveis
            _logger.LogWarning("Provider genérico não expõe /models — usando fallback manual");
            return GetFallbackModels();
        }
    }

    private async Task<int?> TestEmbeddingDimensionsAsync(string baseUrl, string apiKey, string modelId, CancellationToken ct)
    {
        try
        {
            var requestBody = JsonSerializer.Serialize(new { model = modelId, input = "test" });
            var url = $"{baseUrl.TrimEnd('/')}/embeddings";
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(requestBody, System.Text.Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            var response = await CreateHttpClient().SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("data")[0].GetProperty("embedding").GetArrayLength();
        }
        catch
        {
            return null;
        }
    }

    // ─── Helpers ───

    private static List<string> ParseStringArray(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind == JsonValueKind.Undefined) return [];
        if (!parent.TryGetProperty(propertyName, out var arr)) return [];
        if (arr.ValueKind != JsonValueKind.Array) return [];
        return arr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
    }

    internal static AiModelPricing? ParsePricing(JsonElement item)
    {
        if (!item.TryGetProperty("pricing", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return new AiModelPricing(
                PromptPerMillion: ParseDecimal(p, "prompt"),
                CompletionPerMillion: ParseDecimal(p, "completion"),
                ImagePerMillion: ParseDecimal(p, "image")
            );
        }
        catch (InvalidOperationException)
        {
            // Um item fora do formato não pode derrubar o catálogo INTEIRO: sem
            // catálogo, o guard de visão do chat fica cego (ver ParseDecimal).
            return null;
        }
    }

    /// <summary>
    /// Lê um decimal que a OpenRouter pode devolver como NUMBER (padrão) ou como
    /// STRING (ex.: <c>"0.0000012"</c>). <c>JsonElement.TryGetDecimal</c> lança
    /// <see cref="InvalidOperationException"/> quando o token é string — era isso
    /// que abortava <c>FetchOpenRouterModelsAsync</c> e deixava o catálogo vazio.
    /// Consequência: <c>ResolveScreenshotImagesAllowed(true, null)</c> devolvia
    /// true e o servidor enviava prints para modelos roteados pelo
    /// <c>openrouter/auto</c> sem visão — o provedor respondia
    /// "Provider stream error: Request could not be processed".
    /// </summary>
    internal static decimal? ParseDecimal(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetDecimal(out var n) ? n : null,
            JsonValueKind.String => decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : null,
            _ => null
        };
    }

    /// <summary>Lê um inteiro que pode vir como número ou string (tolerante a nulos).</summary>
    internal static int? ParseInt32(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetInt32(out var n) ? n : null;
        return v.ValueKind == JsonValueKind.String &&
               int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null;
    }

    private static List<string> DetermineCapabilities(List<string> inputMods, List<string> outputMods, List<string> supportedParams)
    {
        var caps = new List<string>();
        if (outputMods.Contains("text", StringComparer.OrdinalIgnoreCase)) caps.Add("chat");
        if (outputMods.Contains("embeddings", StringComparer.OrdinalIgnoreCase)) caps.Add("embeddings");
        if (supportedParams.Any(p => p.Contains("tool", StringComparison.OrdinalIgnoreCase))) caps.Add("tools");
        if (inputMods.Contains("image", StringComparer.OrdinalIgnoreCase) || inputMods.Contains("image_url", StringComparer.OrdinalIgnoreCase)) caps.Add("vision");
        if (inputMods.Contains("audio", StringComparer.OrdinalIgnoreCase)) caps.Add("audio");
        caps.Add("streaming");
        return caps;
    }

    internal static List<string> InferOpenAiCapabilities(string id)
    {
        var caps = new List<string>();
        if (id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("o4", StringComparison.OrdinalIgnoreCase))
        {
            caps.Add("chat");
            caps.Add("streaming");
            caps.Add("tools");

            var lower = id.ToLowerInvariant();
            var isVisionModel = (lower.StartsWith("gpt-4o") || lower.StartsWith("gpt-4.1")
                || lower.StartsWith("gpt-5") || lower.Contains("vision") || lower.Contains("turbo")
                || lower.StartsWith("o1") || lower.StartsWith("o3") || lower.StartsWith("o4"))
                && !lower.StartsWith("o1-mini") && !lower.StartsWith("o3-mini");
            if (isVisionModel)
                caps.Add("vision");
        }
        else if (id.Contains("embedding", StringComparison.OrdinalIgnoreCase)
              || id.Contains("embed", StringComparison.OrdinalIgnoreCase))
        {
            caps.Add("embeddings");
        }
        return caps;
    }

    private static int? GetOpenAiContextLength(string id) => id switch
    {
        string s when s.StartsWith("gpt-4-turbo") || s.StartsWith("gpt-4o") => 128000,
        string s when s.StartsWith("gpt-4") => 8192,
        string s when s.StartsWith("gpt-3.5-turbo") => 16385,
        string s when s.StartsWith("o1") => 200000,
        string s when s.StartsWith("o3") => 200000,
        string s when s.StartsWith("o4") => 200000,
        _ => null
    };

    /// <summary>
    /// Limite de tokens de SAÍDA por família de modelos OpenAI. A API /models da
    /// OpenAI não expõe esse dado (só id + owned_by), então ele é derivado do id —
    /// sem isso o catálogo devolvia null e o produto caía no teto conservador.
    /// </summary>
    private static int? GetOpenAiMaxCompletionTokens(string id) => id switch
    {
        string s when s.StartsWith("gpt-4o") || s.StartsWith("gpt-4.1") => 16384,
        string s when s.StartsWith("gpt-4-turbo") => 4096,
        string s when s.StartsWith("gpt-5") => 16384,
        string s when s.StartsWith("o1") || s.StartsWith("o3") || s.StartsWith("o4") => 32768,
        string s when s.StartsWith("gpt-3.5") => 4096,
        _ => null
    };

    private static bool IsFreeModel(AiModelPricing? pricing)
    {
        if (pricing is null) return false;
        return (pricing.PromptPerMillion ?? 0) == 0 && (pricing.CompletionPerMillion ?? 0) == 0;
    }

    private static int? DetermineEmbeddingDimensions(string id, string name, List<string> outputMods)
    {
        if (!outputMods.Contains("embeddings", StringComparer.OrdinalIgnoreCase)) return null;

        var combined = $"{id} {name}".ToLowerInvariant();

        if (combined.Contains("text-embedding-3-large")) return 3072;
        if (combined.Contains("text-embedding-3-small")) return 1536;
        if (combined.Contains("text-embedding-ada")) return 1536;
        if (combined.Contains("qwen3-embedding") || combined.Contains("qwen/qwen3-embedding")) return 1536;
        if (combined.Contains("jina-embeddings")) return 1024;
        if (combined.Contains("nomic-embed-text")) return 768;
        if (combined.Contains("bge-") || combined.Contains("bge-large")) return 1024;

        return null; // desconhecido — usuário deve validar
    }

    private static bool IsRecommendedForChat(string id, List<string> capabilities, bool isFree)
    {
        if (!capabilities.Contains("chat")) return false;
        return isFree || id.Contains("gpt-4o-mini") || id.Contains("claude") || id.Contains("gemini-flash");
    }

    private static string? DetermineIncompatibility(List<string> capabilities, List<string> outputMods, List<string> supportedParams)
    {
        if (outputMods.Count == 0) return "Sem output modalities definidas";
        if (!outputMods.Contains("text", StringComparer.OrdinalIgnoreCase) &&
            !outputMods.Contains("embeddings", StringComparer.OrdinalIgnoreCase))
            return "Modelo não gera texto nem embeddings";
        return null;
    }

    private static List<AiModelInfo> FilterAndSearch(List<AiModelInfo> models, AiModelSearchRequest request)
    {
        var query = models.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(request.Capability))
        {
            var cap = request.Capability.ToLowerInvariant();
            query = query.Where(m => m.Capabilities.Any(c => c.Equals(cap, StringComparison.OrdinalIgnoreCase)));
        }

        if (request.FreeOnly)
            query = query.Where(m => m.IsFree);

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var term = request.Search.ToLowerInvariant();
            query = query.Where(m =>
                m.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (m.Name?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (m.Description?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (m.Provider?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        return query.ToList();
    }

    private static string BuildCacheKey(string provider, string? apiKey)
    {
        var fp = string.IsNullOrWhiteSpace(apiKey) ? "nokey" : ComputeSimpleHash(apiKey);
        return $"{provider.ToLowerInvariant()}:{fp}";
    }

    private static string ComputeSimpleHash(string input)
    {
        // Hash rápido (não criptográfico) para particionar cache sem expor chave
        unchecked
        {
            int hash = 17;
            foreach (var c in input) hash = hash * 31 + c;
            return Math.Abs(hash).ToString("x8");
        }
    }

    private static string ResolveDefaultBaseUrl(string provider) => provider.ToLowerInvariant() switch
    {
        AIIntegrationSettings.ProviderOpenRouter => AIIntegrationSettings.OpenRouterDefaultBaseUrl,
        _ => AIIntegrationSettings.OpenAiDefaultBaseUrl
    };

    private static List<AiModelInfo> GetFallbackModels() =>
    [
        new AiModelInfo("gpt-4o-mini", "GPT-4o Mini", "OpenAI", "openai",
            ["chat", "streaming", "tools"], ["text"], ["text"], ["tools", "tool_choice"], 128000, 16384, null, false, true, false, null, null),
        new AiModelInfo("gpt-4o", "GPT-4o", "OpenAI", "openai",
            ["chat", "streaming", "tools", "vision"], ["text", "image"], ["text"], ["tools", "tool_choice"], 128000, 16384, null, false, false, false, null, null),
        new AiModelInfo("text-embedding-3-small", "Text Embedding 3 Small", "OpenAI", "openai",
            ["embeddings"], ["text"], ["embeddings"], [], null, null, null, false, false, true, 1536, null),
        new AiModelInfo("text-embedding-3-large", "Text Embedding 3 Large", "OpenAI", "openai",
            ["embeddings"], ["text"], ["embeddings"], [], null, null, null, false, false, true, 3072, null),
    ];

    // ─── Fase 1: OpenRouter Models dinâmico ───────────────────────────────────

    public async Task<OpenRouterModelsResponse> ListOpenRouterModelsAsync(
        string? modality = null,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        const string openRouterMemKey = "ai_model_catalog:openrouter_public";

        if (!forceRefresh)
        {
            if (_memoryCache is not null &&
                _memoryCache.TryGetValue<(DateTime CachedAt, OpenRouterModelsResponse Response)>(openRouterMemKey, out var memCached) &&
                DateTime.UtcNow - memCached.CachedAt < OpenRouterCacheTtl)
            {
                return memCached.Response with { FromCache = true };
            }

            if (_openRouterCache.HasValue &&
                DateTime.UtcNow - _openRouterCache.Value.CachedAt < OpenRouterCacheTtl)
            {
                return _openRouterCache.Value.Response with { FromCache = true };
            }
        }

        var baseUrl = AIIntegrationSettings.OpenRouterDefaultBaseUrl;

        // Busca modelos de chat e embeddings em paralelo com parse direto para evitar JsonElement disposed
        var chatTask = FetchOpenRouterModelsAsync($"{baseUrl}models", ct);
        var embedTask = FetchOpenRouterModelsAsync($"{baseUrl}embeddings/models", ct);
        var rerankTask = FetchOpenRouterModelsAsync($"{baseUrl}models?output_modalities=rerank", ct);

        await Task.WhenAll(chatTask, embedTask, rerankTask);

        var now = DateTime.UtcNow;
        var response = new OpenRouterModelsResponse(
            ChatModels: chatTask.Result,
            EmbeddingModels: embedTask.Result,
            RerankModels: rerankTask.Result,
            CachedAt: now,
            TtlMinutes: (int)OpenRouterCacheTtl.TotalMinutes,
            FromCache: false
        );

        _openRouterCache = (now, response);
        _memoryCache?.Set(openRouterMemKey, (now, response), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = OpenRouterCacheTtl,
            Size = 1
        });
        return response;
    }

    private async Task<List<OpenRouterModelItem>> FetchOpenRouterModelsAsync(string url, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "DiscoveryRMM/1.0");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await CreateHttpClient().SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(ct);

            // Deserializa para JsonElement via JsonDocument mantido vivo durante todo o parse
            using var doc = JsonDocument.Parse(body);
            var data = doc.RootElement.GetProperty("data");
            var items = data.EnumerateArray();

            var result = new List<OpenRouterModelItem>();
            foreach (var item in items)
            {
                var id = item.GetProperty("id").GetString() ?? "";
                var name = item.GetProperty("name").GetString() ?? id;
                var desc = item.TryGetProperty("description", out var d) ? d.GetString() : null;
                var contextLen = TryGetInt(item, "context_length");
                var supportedParams = ParseStringArray(item, "supported_parameters");
                var pricing = ParsePricingAsString(item);
                var isFree = pricing is not null && pricing.Prompt == "0" && (pricing.Completion == "0" || pricing.Completion == null);

                var outputMods = ParseStringArray(
                    item.TryGetProperty("architecture", out var arch) ? arch : default,
                    "output_modalities");

                var dimensions = DetermineEmbeddingDimensions(id, name, outputMods);

                result.Add(new OpenRouterModelItem(
                    Id: id,
                    Name: name,
                    Description: desc,
                    ContextLength: contextLen,
                    Pricing: pricing,
                    SupportedParameters: supportedParams,
                    EmbeddingDimensions: dimensions,
                    IsFree: isFree
                ));
            }
            _logger.LogInformation("Fetched {Count} models from {Url}", result.Count, url);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Falha ao buscar modelos de {Url}: {Error}", url, ex.Message);
            return [];
        }
    }

    private static OpenRouterModelPricing? ParsePricingAsString(JsonElement item)
    {
        if (!item.TryGetProperty("pricing", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;

        return new OpenRouterModelPricing(
            Prompt: ParsePriceString(p, "prompt"),
            Completion: ParsePriceString(p, "completion"),
            Image: ParsePriceString(p, "image"),
            Request: ParsePriceString(p, "request")
        );
    }

    private static string? ParsePriceString(JsonElement parent, string propertyName) =>
        parent.TryGetProperty(propertyName, out var v) ? v.GetRawText().Trim('"') : null;

    /// <summary>Tenta ler um int de um JsonElement que pode ser number ou string.</summary>
    private static int? TryGetInt(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var el))
            return null;

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var intVal))
            return intVal;

        if (el.ValueKind == JsonValueKind.String)
        {
            var str = el.GetString();
            if (int.TryParse(str, out var parsed))
                return parsed;
        }

        return null;
    }

    // ─── Fase 1: Validate API Key ─────────────────────────────────────────────

    public async Task<bool> ValidateApiKeyAsync(
        string provider, string baseUrl, string apiKey, CancellationToken ct = default)
    {
        var trimmedKey = apiKey?.Trim();
        var isOpenRouter = string.Equals(provider, AIIntegrationSettings.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(baseUrl) && baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase));
        var isOllama = string.Equals(provider, AIIntegrationSettings.ProviderOllama, StringComparison.OrdinalIgnoreCase);

        if (isOpenRouter)
        {
            var authUrl = $"{baseUrl.TrimEnd('/')}/auth/key";
            using var request = new HttpRequestMessage(HttpMethod.Get, authUrl);
            ApplyBearerAuth(request, trimmedKey);

            using var response = await CreateHttpClient().SendAsync(request, ct);
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(body))
                throw new InvalidOperationException("Resposta inesperada do OpenRouter ao validar a API key.");

            try
            {
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("data", out var data)
                    || data.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("Resposta inesperada do OpenRouter ao validar a API key.");
                }

                if (data.TryGetProperty("limit", out var limitEl)
                    && limitEl.ValueKind == JsonValueKind.Number
                    && data.TryGetProperty("limit_remaining", out var remEl)
                    && remEl.ValueKind == JsonValueKind.Number
                    && remEl.GetDecimal() <= 0)
                {
                    throw new InvalidOperationException("Créditos esgotados na API key do OpenRouter.");
                }
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Resposta inesperada do OpenRouter ao validar a API key.");
            }

            return true;
        }

        var url = $"{baseUrl.TrimEnd('/')}/models";
        using var modelsRequest = new HttpRequestMessage(HttpMethod.Get, url);
        if (!isOllama || !string.IsNullOrWhiteSpace(trimmedKey))
            ApplyBearerAuth(modelsRequest, trimmedKey);

        using var modelsResponse = await CreateHttpClient().SendAsync(modelsRequest, ct);
        modelsResponse.EnsureSuccessStatusCode();
        return true;
    }

    private static void ApplyBearerAuth(HttpRequestMessage request, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return;

        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("Formato inválido de API key (contém caracteres não permitidos no header HTTP).");
        }
    }

    // ─── Fase 4: Rerank ──────────────────────────────────────────────────────

    public async Task<List<AiRerankResult>> RerankAsync(
        string query,
        List<string> documents,
        string? model = null,
        int? topN = null,
        CancellationToken ct = default)
    {
        var modelId = string.IsNullOrWhiteSpace(model) ? "cohere/rerank-v3.5" : model;
        var n = topN ?? 3;
        var baseUrl = AIIntegrationSettings.OpenRouterDefaultBaseUrl;

        var body = JsonSerializer.Serialize(new { model = modelId, query, documents, top_n = n });
        var url = $"{baseUrl.TrimEnd('/')}/rerank";

        var resolved = await _credentialResolver.ResolveAsync(null, null, ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(resolved?.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", resolved.ApiKey);

        var response = await CreateHttpClient().SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var responseBody = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(responseBody);
        var results = doc.RootElement.GetProperty("results");

        return results.EnumerateArray().Select(r => new AiRerankResult(
            Index: r.GetProperty("index").GetInt32(),
            RelevanceScore: r.GetProperty("relevance_score").GetDouble(),
            Document: r.GetProperty("document").TryGetProperty("text", out var t)
                ? t.GetString() ?? ""
                : documents.ElementAtOrDefault(r.GetProperty("index").GetInt32()) ?? ""
        )).ToList();
    }
}
