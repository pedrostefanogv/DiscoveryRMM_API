using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services.Ai;
using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Erro de stream do provider (objeto "error" no SSE). Separado de
/// InvalidOperationException para o catch dos loops não confundir com erros
/// inesperados e não logar o chunk como "malformado".
/// </summary>
public sealed class ProviderStreamErrorException : Exception
{
    public ProviderStreamErrorException(string message) : base(message) { }
}

public class OpenAiProvider : ILlmProvider
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OpenAiProvider> _logger;

    public OpenAiProvider(IHttpClientFactory httpClientFactory, ILogger<OpenAiProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Cria um HttpClient para chamadas LLM. Quando TimeoutMs é especificado no
    /// LlmOptions, aplica esse timeout por request; caso contrário usa o client
    /// nomeado "AiChat" (default 60s). Isso torna o timeout configurável via
    /// AIIntegrationSettings.TimeoutMs, que antes era ignorado.
    /// </summary>
    private HttpClient BuildHttpClient(LlmOptions options)
    {
        // A6: NÃO mutar client.Timeout em HttpClient da IHttpClientFactory
        // (race/InvalidOperationException em concorrência). O timeout é
        // aplicado por request via CancelAfter nos chamadores.
        return _httpClientFactory.CreateClient("AiChat");
    }

    /// <summary>Trunca um texto para log sem depender de helpers externos.</summary>
    private static string Shorten(string? value, int max)
        => string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= max ? value : value[..max] + "...");

    /// <summary>
    /// Cria um CTS com timeout por request, encadeado ao token do chamador.
    /// Substitui o cap fixo de 60s do HttpClient "AiChat" por LlmOptions.TimeoutMs.
    /// </summary>
    private static CancellationTokenSource CreateTimeoutCts(CancellationToken ct, int timeoutMs)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs > 0 ? timeoutMs : 180_000);
        return cts;
    }

    private static bool IsTransientStatusCode(System.Net.HttpStatusCode statusCode) =>
        statusCode is System.Net.HttpStatusCode.TooManyRequests
            or System.Net.HttpStatusCode.BadGateway
            or System.Net.HttpStatusCode.ServiceUnavailable
            or System.Net.HttpStatusCode.GatewayTimeout;

    private async Task<HttpResponseMessage> SendWithTransientRetryAsync(
        HttpClient client,
        Func<HttpRequestMessage> buildRequest,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        int[] backoffMs = [500, 1500];
        for (var attempt = 0; ; attempt++)
        {
            using var req = buildRequest();
            try
            {
                var response = await client.SendAsync(req, completionOption, ct);
                if (IsTransientStatusCode(response.StatusCode) && attempt < backoffMs.Length)
                {
                    var status = (int)response.StatusCode;
                    var delayMs = backoffMs[attempt] + Random.Shared.Next(50, 250);
                    if (response.Headers.RetryAfter?.Delta is { } retryAfterDelta)
                        delayMs = Math.Clamp((int)retryAfterDelta.TotalMilliseconds, 200, 10_000);
                    response.Dispose();
                    _logger.LogWarning("LLM retornou HTTP {Status} (tentativa {Attempt}/{Max}); aguardando {Delay}ms para retentar",
                        status, attempt + 1, backoffMs.Length + 1, delayMs);
                    await Task.Delay(delayMs, ct);
                    continue;
                }
                return response;
            }
            catch (HttpRequestException ex) when (attempt < backoffMs.Length && !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Falha transiente ao chamar LLM (tentativa {Attempt}/{Max}); aguardando {Delay}ms",
                    attempt + 1, backoffMs.Length + 1, backoffMs[attempt]);
                await Task.Delay(backoffMs[attempt], ct);
            }
        }
    }

    private static void ValidateAndApplyAuth(HttpRequestMessage request, string effectiveProvider, string? apiKey)
    {
        var isOllama = string.Equals(effectiveProvider, AIIntegrationSettings.ProviderOllama, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(apiKey) && !isOllama)
            throw new InvalidOperationException("API key de IA não definida no banco para o escopo atual.");

        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    /// <summary>
    /// Resolve a BaseUrl padrão ou da opção. Suporta Ollama como provider explícito.
    /// </summary>
    internal static string ResolveDefaultBaseUrl(string? provider)
    {
        if (string.Equals(provider, AIIntegrationSettings.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase))
            return AIIntegrationSettings.OpenRouterDefaultBaseUrl;
        if (string.Equals(provider, AIIntegrationSettings.ProviderOllama, StringComparison.OrdinalIgnoreCase))
            return AIIntegrationSettings.OllamaDefaultBaseUrl;
        return AIIntegrationSettings.OpenAiDefaultBaseUrl;
    }

    /// <summary>
    /// Resolve o par (provider, baseUrl) efetivo antes de montar a requisição.
    ///
    /// Regras:
    /// 1. Modelo com "/" (org/model) ou baseUrl contendo openrouter.ai => OpenRouter
    ///    (auto-detecção para evitar 404 quando o provider está "openai").
    /// 2. provider == "openrouter" => SEMPRE OpenRouter. Se a baseUrl configurada for
    ///    vazia ou apontar para o host de outro provedor conhecido (api.openai.com),
    ///    ela é substituída pelo default do OpenRouter. Sem isso, uma baseUrl
    ///    herdada de default/migração vencia o provider correto e o chat devolvia
    ///    401 invalid_api_key (credencial sk-or-v1 enviada à OpenAI).
    /// 3. Qualquer outra baseUrl customizada legítima (proxy self-hosted, gateway
    ///    interno, ollama, openrouter.ai) é preservada intacta.
    /// </summary>
    internal static (string Provider, string BaseUrl) AutoCorrectProviderAndBaseUrl(
        string? provider, string? baseUrl, string model)
    {
        // Modelos OpenAI nativos NÃO têm "/" no nome (gpt-4o-mini, gpt-4, o1, o3-mini, etc.)
        // Modelos OpenRouter SEMPRE têm "/" (meta-llama/llama-3.2-1b, nex-agi/nex-n2-mini, etc.)
        var isOpenRouterModel = model.Contains('/')
            && !model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase)
            && !model.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
            && !model.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
            && !model.StartsWith("o4", StringComparison.OrdinalIgnoreCase);

        // Credencial por escopo pode ter BaseUrl = openrouter.ai com Provider
        // diferente de "openrouter" (default "openai" do AiProviderCredential) e
        // modelo sem "/" (ex: gpt-oss-120b sem prefixo). O alvo real da
        // requisição é a baseUrl — ela define o provider efetivo.
        var isOpenRouterBaseUrl = !string.IsNullOrWhiteSpace(baseUrl)
            && baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);

        // Provider explicitamente "openrouter" é uma declaração de intenção do
        // usuário: a baseUrl resultante TEM de ser do OpenRouter. Uma baseUrl
        // apontando para o host de OUTRO provedor (ex: api.openai.com herdado de
        // um default/migração) é dado inconsistente, não customização — enviar
        // uma API key sk-or-v1 para api.openai.com devolve 401 invalid_api_key.
        var providerIsOpenRouter = string.Equals(
            provider, AIIntegrationSettings.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase);

        if (isOpenRouterModel || isOpenRouterBaseUrl || providerIsOpenRouter)
        {
            var effectiveProvider = AIIntegrationSettings.ProviderOpenRouter;

            // Só preservamos a baseUrl configurada quando ela é de fato utilizável
            // para o OpenRouter: o próprio OpenRouter, ou um host de terceiro
            // legítimo (proxy/gateway self-hosted, ollama, etc.). Hosts de outro
            // provedor conhecido (openai) são descartados em favor do default.
            var effectiveBaseUrl = IsUsableOpenRouterBaseUrl(baseUrl)
                ? baseUrl!
                : AIIntegrationSettings.OpenRouterDefaultBaseUrl;

            return (effectiveProvider, effectiveBaseUrl);
        }

        var finalBaseUrl = !string.IsNullOrWhiteSpace(baseUrl)
            ? baseUrl
            : ResolveDefaultBaseUrl(provider);

        return (provider ?? AIIntegrationSettings.ProviderOpenAi, finalBaseUrl!);
    }

    /// <summary>
    /// Indica se uma baseUrl configurada pode ser usada como destino do OpenRouter.
    /// Vazia => não (usa o default). Host de outro provedor conhecido (api.openai.com
    /// / platform.openai.com) => não, é configuração inconsistente. Qualquer outro
    /// host é tratado como customização legítima (proxy self-hosted, gateway interno,
    /// ollama, openrouter.ai já correto) e é preservado.
    /// </summary>
    internal static bool IsUsableOpenRouterBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return false;

        // Hosts que comprovadamente NÃO pertencem ao OpenRouter. Requisições para
        // eles com credencial OpenRouter falham com 401.
        if (baseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase)
            || baseUrl.Contains("platform.openai.com", StringComparison.OrdinalIgnoreCase)
            || baseUrl.Contains("chatgpt.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Aplica headers OpenRouter se o provider for openrouter OU se a baseUrl
    /// resolver para openrouter.ai. Credenciais por escopo (AiProviderCredential)
    /// podem ter BaseUrl apontando pro OpenRouter com Provider diferente
    /// (default "openai") — nesse caso o OpenRouter registrava o app como
    /// "Unknown". Espelha a lógica do OpenAiEmbeddingProvider (check por baseUrl).
    /// </summary>
    internal static void ApplyOpenRouterHeaders(HttpRequestMessage request, LlmOptions options, string baseUrl)
    {
        var isOpenRouter = string.Equals(options.Provider, AIIntegrationSettings.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(baseUrl)
                && baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase));

        if (!isOpenRouter)
            return;

        // Sempre enviar HTTP-Referer e X-Title para identificar o app nos logs do OpenRouter
        // Fallback para defaults se não configurados (mantém consistência com embeddings)
        request.Headers.TryAddWithoutValidation("HTTP-Referer",
            !string.IsNullOrWhiteSpace(options.OpenRouterReferer)
                ? options.OpenRouterReferer
                : "https://discovery-rmm.local");

        // Headers canônicos atuais (docs: app-attribution). X-OpenRouter-Title é
        // exigido para URLs não rastreáveis publicamente (ex: .local); X-Title
        // mantido por compatibilidade.
        request.Headers.TryAddWithoutValidation("X-OpenRouter-Title",
            !string.IsNullOrWhiteSpace(options.OpenRouterTitle)
                ? options.OpenRouterTitle
                : "Discovery RMM");
        request.Headers.TryAddWithoutValidation("X-Title",
            !string.IsNullOrWhiteSpace(options.OpenRouterTitle)
                ? options.OpenRouterTitle
                : "Discovery RMM");

        if (!string.IsNullOrWhiteSpace(options.OpenRouterCategories))
        {
            request.Headers.TryAddWithoutValidation("X-OpenRouter-Categories", options.OpenRouterCategories);
            request.Headers.TryAddWithoutValidation("X-Categories", options.OpenRouterCategories);
        }

        // Sticky session routing: garante mesmo provider em todos os turnos da conversa
        // e habilita prompt caching para reduzir latência e custo
        if (!string.IsNullOrWhiteSpace(options.SessionId))
            request.Headers.TryAddWithoutValidation("x-session-id", options.SessionId);
    }

    /// <summary>
    /// PONTO ÚNICO de montagem do payload de Chat Completions, usado pelos TRÊS
    /// caminhos (CompleteAsync / StreamAsync / StreamWithToolsAsync).
    ///
    /// Existe por dois motivos:
    ///  1. TESTABILIDADE — o payload inteiro (model, messages, max_tokens,
    ///     sampling, tools, stream, session_id e o controle de reasoning) pode
    ///     ser inspecionado sem tocar a rede. O bug do vazamento de raciocínio
    ///     nasceu de um campo que o app NÃO enviava, e não havia onde assertar
    ///     isso. Testar só o AddReasoningToPayload cobriria apenas o reasoning.
    ///  2. CONSISTÊNCIA — antes os três caminhos repetiam o dicionário à mão e
    ///     já tinham divergido (o caminho sem tools omitia "stream").
    ///
    /// <paramref name="includeTools"/> separa o caminho sem tools (StreamAsync)
    /// dos demais; a chave "stream" é controlada por <paramref name="stream"/>
    /// porque o CompleteAsync é justamente o caminho NÃO-streaming.
    ///
    /// <paramref name="openAiMessages"/> vem de BuildOpenAiMessages (ponto único
    /// que aplica o invariante de pareamento tool_call/tool), para que a montagem
    /// do payload não dependa de como as mensagens foram serializadas.
    /// </summary>
    internal static Dictionary<string, object?> BuildChatPayload(
        LlmOptions options, List<object> openAiMessages, bool includeTools, bool stream)
    {
        object? responseFormatObj = null;
        if (!string.IsNullOrWhiteSpace(options.ResponseFormat))
            responseFormatObj = new Dictionary<string, object> { ["type"] = options.ResponseFormat.Trim() };

        var payloadDict = new Dictionary<string, object?>
        {
            ["model"] = options.Model,
            ["messages"] = openAiMessages,
            ["max_tokens"] = options.MaxTokens,
            ["temperature"] = options.Temperature,
            // A7: parâmetros opcionais (null = omitido no payload).
            ["top_p"] = options.TopP,
            ["frequency_penalty"] = options.FrequencyPenalty,
            ["presence_penalty"] = options.PresencePenalty,
            ["seed"] = options.Seed,
            ["response_format"] = responseFormatObj,
        };

        if (stream)
        {
            payloadDict["stream"] = true;
            payloadDict["stream_options"] = new Dictionary<string, object> { ["include_usage"] = true };
        }

        if (includeTools && options.EnableTools && options.Tools != null)
        {
            payloadDict["tools"] = options.Tools.Select(t => new
            {
                type = "function",
                function = new { name = t.Name, description = t.Description, parameters = t.Schema }
            }).ToList();
        }

        AddSessionIdToPayload(payloadDict, options);
        AddReasoningToPayload(payloadDict, options);
        return payloadDict;
    }
    /// <summary>
    /// Adiciona session_id ao payload JSON para sticky sessions no OpenRouter.
    /// Funciona para qualquer provider compatível com OpenAI/OpenRouter.
    /// </summary>
    private static void AddSessionIdToPayload(Dictionary<string, object?> payloadDict, LlmOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.SessionId))
            payloadDict["session_id"] = options.SessionId;
    }

    /// <summary>
    /// CAMADA 1 do fix de vazamento de raciocínio: controla EXPLICITAMENTE a
    /// exposição do reasoning no OpenRouter, em vez de deixar o provedor decidir.
    ///
    /// MOTIVO (medido, não suposto): o modelo em produção
    /// (deepseek/deepseek-v4.1-flash-1017) tem reasoning.default_enabled = TRUE no
    /// catálogo do OpenRouter — ele PENSA mesmo sem o app pedir. Como o código só
    /// enviava a chave quando ReasoningEnabled=true (e o default da config era
    /// false), o app não mandava NADA e o provedor devolvia o CoT junto do texto
    /// (turno 1046: 2167 de 3890 chars eram raciocínio, no MESMO contínuo).
    ///
    /// SHAPE CORRETO (docs oficiais do OpenRouter, "reasoning-tokens"):
    ///   "Reasoning tokens are included in the response by default if the model
    ///    decides to output them. On Chat Completions they appear in the reasoning
    ///    field of each message, and reasoning.exclude can omit them."
    ///
    /// Ou seja: no Chat Completions (o nosso caso) o controle de EXCLUSÃO é
    /// <c>reasoning.exclude</c>, um campo DENTRO do objeto <c>reasoning</c> —
    /// NÃO um <c>include_reasoning</c> booleano de topo. (O catálogo do modelo
    /// lista "include_reasoning" em supported_parameters, mas o campo que a doc
    /// documenta para omitir o raciocínio da resposta é reasoning.exclude.)
    ///
    /// ENVIAMOS SEMPRE o objeto (decisão do usuário: o raciocínio continua ATIVO
    /// — ajuda no diagnóstico de logs; o objetivo é parar de EXIBIR, não de
    /// pensar):
    ///   • reasoning.effort  = esforço configurado (default "high", o default do
    ///     próprio modelo no catálogo — antes era "medium", um valor que o modelo
    ///     nem lista entre supported_efforts).
    ///   • reasoning.exclude = true SEMPRE: pede que o raciocínio NÃO volte na
    ///     resposta. Pensar e não devolver são coisas independentes — é este
    ///     campo que impede o CoT de contaminar o texto exibido, sem desligar o
    ///     raciocínio.
    ///
    /// Só para OpenRouter: os demais provedores não conhecem esses campos e
    /// devolveriam 400.
    /// </summary>
    internal static void AddReasoningToPayload(Dictionary<string, object?> payloadDict, LlmOptions options)
    {
        var (provider, baseUrl) = AutoCorrectProviderAndBaseUrl(options.Provider, options.BaseUrl, options.Model ?? string.Empty);
        var isOpenRouter = string.Equals(provider, AIIntegrationSettings.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(baseUrl) && baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase));
        if (!isOpenRouter) return;

        // Reasoning ATIVO por padrão (decisão do usuário); quando explicitamente
        // desativado pelo chamador (ex.: resumo executivo em background para
        // FinOps), envia effort="none" mantendo exclude=true.
        var effort = options.ReasoningEnabled
            ? ResolveReasoningEffort(options)
            : "none";

        // UMA chave, dois controles — "exclude" é o que impede o vazamento.
        // Enviado SEMPRE (não só quando habilitado): o modelo pensa por
        // default_enabled=true, então a ausência da chave deixava o provedor
        // decidir a favor de devolver o CoT (o bug medido no turno 1046).
        payloadDict["reasoning"] = new Dictionary<string, object?>
        {
            ["effort"] = effort,
            ["exclude"] = true,
        };
    }

    /// <summary>Esforços aceitos pelo OpenRouter; qualquer outro valor vira o default.</summary>
    private static readonly string[] ValidReasoningEfforts = ["max", "high", "medium", "low", "none"];

    /// <summary>
    /// Esforço de reasoning efetivo. Default "high" (o default do próprio modelo
    /// no catálogo medido, e o valor que preserva a qualidade do diagnóstico).
    /// Um valor não suportado pelo provedor é descartado em favor do default em
    /// vez de arriscar 400 — a config é texto livre vindo da UI.
    /// </summary>
    private static string ResolveReasoningEffort(LlmOptions options)
    {
        var configured = options.ReasoningEffort?.Trim();
        if (!string.IsNullOrEmpty(configured)
            && ValidReasoningEfforts.Contains(configured, StringComparer.OrdinalIgnoreCase))
        {
            return configured.ToLowerInvariant();
        }
        return DefaultReasoningEffort;
    }

    /// <summary>Esforço default do produto: "high" (ver ResolveReasoningEffort).</summary>
    public const string DefaultReasoningEffort = "high";

    public async Task<LlmResponse> CompleteAsync(
        string systemPrompt,
        List<LlmMessage> messages,
        LlmOptions options,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CreateTimeoutCts(cancellationToken, options.TimeoutMs);
            var requestToken = timeoutCts.Token;

            var model = options.Model;
            if (string.IsNullOrWhiteSpace(model))
                throw new InvalidOperationException("Modelo de IA não definido no banco para o escopo atual.");

            // Auto-corrigir provider/baseUrl com base no nome do modelo
            var (effectiveProvider, baseUrl) = AutoCorrectProviderAndBaseUrl(
                options.Provider, options.BaseUrl, model);
            var apiKey = options.ApiKey;
            var isOllama = string.Equals(effectiveProvider, AIIntegrationSettings.ProviderOllama, StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(apiKey) && !isOllama)
                throw new InvalidOperationException("API key de IA não definida no banco para o escopo atual.");

            // IMPORTANTE: NUNCA logar _apiKey
            _logger.LogInformation(
                "Calling LLM provider={Provider} with {MessageCount} messages, maxTokens={MaxTokens}, model={Model}",
                effectiveProvider, messages.Count, options.MaxTokens, model);

            var openAiMessages = BuildOpenAiMessages(systemPrompt, messages);

            // Payload pelo ponto ÚNICO (stream: false = caminho não-streaming).
            var payloadDict = BuildChatPayload(options, openAiMessages, includeTools: true, stream: false);
            var payloadJson = JsonSerializer.Serialize(payloadDict, SJsonOpts);

            var requestUri = BuildRequestUri(baseUrl);
            var openRouterOpts = options with { Provider = effectiveProvider };
            var httpClient = BuildHttpClient(options);
            using var response = await SendWithTransientRetryAsync(
                httpClient,
                () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, requestUri)
                    {
                        Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                    };
                    ValidateAndApplyAuth(req, effectiveProvider, apiKey);
                    ApplyOpenRouterHeaders(req, openRouterOpts, baseUrl);
                    return req;
                },
                HttpCompletionOption.ResponseContentRead,
                requestToken);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(requestToken);
                _logger.LogError("OpenAI API error: {StatusCode} - {Error}",
                    response.StatusCode, errorBody);
                throw new HttpRequestException(BuildProviderErrorMessage(response.StatusCode, errorBody));
            }

            var responseBody = await response.Content.ReadAsStringAsync(requestToken);
            var result = JsonSerializer.Deserialize<OpenAiChatResponse>(responseBody)
                ?? throw new InvalidOperationException("Failed to deserialize OpenAI response");

            var choice = result.Choices.FirstOrDefault()
                ?? throw new InvalidOperationException("No choices in OpenAI response");

            // Verificar se há tool_calls
            List<LlmToolCall>? toolCalls = null;
            if (choice.Message.ToolCalls != null && choice.Message.ToolCalls.Any())
            {
                toolCalls = choice.Message.ToolCalls.Select(tc => new LlmToolCall(
                    tc.Id,
                    tc.Function.Name,
                    tc.Function.Arguments
                )).ToList();
            }

            // SOMENTE Content vira resposta. choice.Message.Reasoning é
            // deliberadamente IGNORADO (camada 2): o raciocínio nunca é
            // concatenado ao texto exibido. Ver OpenAiMessage.Reasoning.
            return new LlmResponse(
                choice.Message.Content ?? string.Empty,
                result.Usage?.TotalTokens ?? 0,
                result.Model,
                toolCalls
            );
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("OpenAI request timeout");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calling OpenAI API");
            throw;
        }
    }

    /// <summary>
    /// Chama a OpenAI com stream=true e yield os tokens incrementalmente via IAsyncEnumerable.
    /// Não suporta tool calls — a resposta é apenas texto.
    /// </summary>
    public async IAsyncEnumerable<string> StreamAsync(
        string systemPrompt,
        List<LlmMessage> messages,
        LlmOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CreateTimeoutCts(cancellationToken, options.TimeoutMs);
        var requestToken = timeoutCts.Token;

        var model = options.Model;
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Modelo de IA não definido no banco para o escopo atual.");

        // Auto-corrigir provider/baseUrl com base no nome do modelo
        var (effectiveProvider, baseUrl) = AutoCorrectProviderAndBaseUrl(
            options.Provider, options.BaseUrl, model);
        var apiKey = options.ApiKey;
        var isOllama = string.Equals(effectiveProvider, AIIntegrationSettings.ProviderOllama, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(apiKey) && !isOllama)
            throw new InvalidOperationException("API key de IA não definida no banco para o escopo atual.");

        _logger.LogInformation(
            "StreamAsync LLM provider={Provider}: {MessageCount} messages, model={Model}",
            effectiveProvider, messages.Count, model);

        var openAiMessages = BuildOpenAiMessages(systemPrompt, messages);
        var payloadDict = BuildChatPayload(options, openAiMessages, includeTools: false, stream: true);
        var payloadJson = JsonSerializer.Serialize(payloadDict, SJsonOpts);

        var requestUri = BuildRequestUri(baseUrl);
        var openRouterOpts = options with { Provider = effectiveProvider };
        var httpClient = BuildHttpClient(options);
        using var response = await SendWithTransientRetryAsync(
            httpClient,
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };
                ValidateAndApplyAuth(req, effectiveProvider, apiKey);
                ApplyOpenRouterHeaders(req, openRouterOpts, baseUrl);
                return req;
            },
            HttpCompletionOption.ResponseHeadersRead,
            requestToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(requestToken);
            _logger.LogError("OpenAI stream error: {StatusCode} - {Error}", response.StatusCode, errorBody);
            throw new HttpRequestException(BuildProviderErrorMessage(response.StatusCode, errorBody));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(requestToken);
        using var reader = new System.IO.StreamReader(stream, Encoding.UTF8);

        string? line;
        // Detecção de stream TRUNCADO: sem [DONE] o enumerador terminaria como
        // se a resposta estivesse completa (ver aviso ao final do método).
        var streamTerminated = false;
        var streamedChars = 0;
        while ((line = await reader.ReadLineAsync(requestToken)) != null)
        {
            requestToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(line))
                continue;

            // Cada linha SSE começa com "data: "
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var data = line.StartsWith("data: ", StringComparison.Ordinal)
                ? line["data: ".Length..]
                : line["data:".Length..];

            if (data == "[DONE]")
            {
                streamTerminated = true;
                yield break;
            }

            string? token = null;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var errProp))
                {
                    var msg = errProp.ValueKind == JsonValueKind.String
                        ? errProp.GetString()
                        : errProp.TryGetProperty("message", out var m) ? m.GetString() : errProp.GetRawText();
                    throw new ProviderStreamErrorException($"Provider stream error: {Shorten(msg, 400)}");
                }
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                {
                    var choice = choices[0];
                    if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object
                        && delta.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
                    {
                        token = contentProp.GetString();
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or ProviderStreamErrorException)
            {
                if (ex is ProviderStreamErrorException) throw;
                // linha malformada — ignorar
                continue;
            }

            if (!string.IsNullOrEmpty(token))
            {
                streamedChars += token.Length;
                yield return token;
            }
        }

        // Chegou aqui SEM [DONE]: o provider encerrou o stream no meio (queda de
        // conexão/timeout/lote cortado). Antes isso era indistinguível de uma
        // resposta completa — foi assim que um card A2UI chegou cortado dentro do
        // JSON em 2026-10-08 02:11Z, sem nenhum erro nos logs.
        if (!streamTerminated)
        {
            _logger.LogWarning(
                "Stream do provider terminou SEM [DONE] — resposta possivelmente TRUNCADA ({Chars} chars, model={Model})",
                streamedChars, options.Model);
        }
    }

    /// <summary>
    /// Streaming SSE com suporte a tool calls. Emite LlmStreamEvent (token, tool_calls, done)
    /// em vez de strings. Detecta finish_reason=tool_calls e emite as tool calls acumuladas.
    /// </summary>
    public async IAsyncEnumerable<LlmStreamEvent> StreamWithToolsAsync(
        string systemPrompt,
        List<LlmMessage> messages,
        LlmOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CreateTimeoutCts(cancellationToken, options.TimeoutMs);
        var requestToken = timeoutCts.Token;

        var model = options.Model;
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Modelo de IA não definido no banco para o escopo atual.");

        // Auto-corrigir provider/baseUrl com base no nome do modelo
        var (effectiveProvider, baseUrl) = AutoCorrectProviderAndBaseUrl(
            options.Provider, options.BaseUrl, model);
        var apiKey = options.ApiKey;
        var isOllama = string.Equals(effectiveProvider, AIIntegrationSettings.ProviderOllama, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(apiKey) && !isOllama)
            throw new InvalidOperationException("API key de IA não definida no banco para o escopo atual.");

        _logger.LogInformation(
            "StreamWithToolsAsync LLM provider={Provider}: {MessageCount} messages, model={Model}, tools={Tools}",
            effectiveProvider, messages.Count, model, options.EnableTools && options.Tools != null);

        // FIX-1 (P0): a serialização passa pelo ponto ÚNICO (BuildOpenAiMessages),
        // que aplica o invariante de pareamento imediatamente antes do envio.
        var openAiMessages = BuildOpenAiMessages(systemPrompt, messages);
        var payloadDict = BuildChatPayload(options, openAiMessages, includeTools: true, stream: true);
        var payloadJson = JsonSerializer.Serialize(payloadDict, SJsonOpts);

        var requestUri = BuildRequestUri(baseUrl);
        var openRouterOpts = options with { Provider = effectiveProvider };
        var httpClient = BuildHttpClient(options);
        using var response = await SendWithTransientRetryAsync(
            httpClient,
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };
                ValidateAndApplyAuth(req, effectiveProvider, apiKey);
                ApplyOpenRouterHeaders(req, openRouterOpts, baseUrl);
                return req;
            },
            HttpCompletionOption.ResponseHeadersRead,
            requestToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(requestToken);
            _logger.LogError("OpenAI stream error: {StatusCode} - {Error}", response.StatusCode, errorBody);
            throw new HttpRequestException(BuildProviderErrorMessage(response.StatusCode, errorBody));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(requestToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        // Acumuladores de tool calls (delta.tool_calls chega em chunks incrementais)
        var pendingToolCalls = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();

        // Detecção de stream TRUNCADO: sem [DONE]/finish_reason o enumerador
        // terminaria como resposta completa (ver aviso no fim do método).
        var streamTerminated = false;
        var streamedChars = 0;
        string? line;
        string? pendingFinishReason = null;
        int? pendingTokensUsed = null;
        var hasPendingTerminal = false;

        while ((line = await reader.ReadLineAsync(requestToken)) != null)
        {
            requestToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(line)) continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line.StartsWith("data: ", StringComparison.Ordinal)
                ? line["data: ".Length..]
                : line["data:".Length..]; // A10: gateways que enviam "data:{json}" sem espaço
            if (data == "[DONE]")
            {
                streamTerminated = true;
                if (pendingToolCalls.Count > 0)
                {
                    yield return new LlmStreamEvent(Type: "tool_calls",
                        ToolCalls: pendingToolCalls.Values.Select(tc => new LlmToolCall(
                            tc.Id, tc.Name, tc.Args.ToString())).ToList(),
                        TokensUsed: pendingTokensUsed,
                        FinishReason: pendingFinishReason ?? "tool_calls");
                }
                else
                {
                    yield return new LlmStreamEvent(Type: "done",
                        TokensUsed: pendingTokensUsed,
                        FinishReason: pendingFinishReason);
                }
                yield break;
            }

            // ── Parse chunk (fora de try-catch para permitir yield) ──
            LlmStreamEvent? parsed = null;
            try
            {
                parsed = ParseStreamChunk(data, pendingToolCalls);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or ProviderStreamErrorException)
            {
                if (ex is ProviderStreamErrorException) throw;
                _logger.LogWarning("Chunk SSE invalido do provider (ignorado): {Data}", Shorten(data, 300));
                continue;
            }

            if (parsed is not null)
            {
                if (parsed.Type == "token" && parsed.Content is not null)
                {
                    streamedChars += parsed.Content.Length;
                    yield return parsed;
                    if (!string.IsNullOrEmpty(parsed.FinishReason))
                    {
                        hasPendingTerminal = true;
                        pendingFinishReason ??= parsed.FinishReason;
                        if (parsed.TokensUsed is > 0)
                            pendingTokensUsed = parsed.TokensUsed;
                    }
                }
                else if (parsed.Type == "usage")
                {
                    if (parsed.TokensUsed is > 0)
                        pendingTokensUsed = parsed.TokensUsed;
                }
                else if (parsed.Type is "tool_calls" or "done")
                {
                    // Aguarda chunk trailing de usage ou [DONE] antes de encerrar,
                    // pois OpenAI/OpenRouter enviam usage em chunk choices:[] logo após finish_reason.
                    streamTerminated = true;
                    hasPendingTerminal = true;
                    pendingFinishReason ??= parsed.FinishReason;
                    if (parsed.TokensUsed is > 0)
                        pendingTokensUsed = parsed.TokensUsed;
                    if (string.Equals(parsed.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning(
                            "Provider encerrou por LIMITE DE SAÍDA (finish_reason=length) — resposta possivelmente TRUNCADA ({Chars} chars, model={Model})",
                            streamedChars, model);
                    }
                }
                else
                {
                    yield return parsed;
                }
            }
        }

        if (hasPendingTerminal)
        {
            if (pendingToolCalls.Count > 0)
            {
                yield return new LlmStreamEvent(Type: "tool_calls",
                    ToolCalls: pendingToolCalls.Values.Select(tc => new LlmToolCall(
                        tc.Id, tc.Name, tc.Args.ToString())).ToList(),
                    TokensUsed: pendingTokensUsed,
                    FinishReason: pendingFinishReason ?? "tool_calls");
            }
            else
            {
                yield return new LlmStreamEvent(Type: "done",
                    TokensUsed: pendingTokensUsed,
                    FinishReason: pendingFinishReason);
            }
            yield break;
        }

        // Chegou aqui SEM [DONE]/finish_reason: o provider encerrou o stream no
        // meio. Antes isso era indistinguível de uma resposta completa — foi
        // assim que o card A2UI de 2026-10-08 02:11Z chegou cortado dentro do
        // JSON (409 chars, terminando em '{"id') sem nenhum erro nos logs.
        if (!streamTerminated)
        {
            _logger.LogWarning(
                "Stream do provider terminou SEM [DONE]/finish_reason — resposta possivelmente TRUNCADA ({Chars} chars, {Pending} tool call(s) pendente(s), model={Model})",
                streamedChars, pendingToolCalls.Count, model);
        }
    }

    /// <summary>
    /// CAMADA 2 (defesa em profundidade): extrai o texto de raciocínio de um
    /// delta, quando o provedor o separa do conteúdo.
    ///
    /// Aceita as duas chaves conhecidas: "reasoning" (a documentada pelo
    /// OpenRouter no Chat Completions) e "reasoning_content" (variante usada por
    /// alguns gateways compatíveis). Retorna false quando não há raciocínio.
    ///
    /// O chamador DESCARTA o valor — este método existe para que a leitura seja
    /// explícita e testável, e para documentar que o campo é reconhecido de
    /// propósito (e nunca somado ao content).
    /// </summary>
    internal static bool TryGetReasoningDelta(JsonElement delta, out string? reasoning)
    {
        reasoning = null;
        if (delta.ValueKind != JsonValueKind.Object) return false;

        if (!delta.TryGetProperty("reasoning", out var prop)
            && !delta.TryGetProperty("reasoning_content", out prop))
        {
            return false;
        }

        reasoning = prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
        return !string.IsNullOrEmpty(reasoning);
    }
    /// <summary>
    /// Parse um chunk SSE e retorna o LlmStreamEvent correspondente.
    /// Extraído para método separado para evitar yield dentro de try-catch.
    /// </summary>
    internal static LlmStreamEvent? ParseStreamChunk(string data, Dictionary<int, (string Id, string Name, StringBuilder Args)> pendingToolCalls)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;

        // OpenRouter (e outros gateways) podem enviar um objeto de erro no meio
        // do stream, sem "choices". Vira evento estruturado tratado pelo orquestrador.
        if (root.TryGetProperty("error", out var errProp))
        {
            var msg = errProp.ValueKind == JsonValueKind.String
                ? errProp.GetString()
                : errProp.TryGetProperty("message", out var m) ? m.GetString() : errProp.GetRawText();
            return LlmStreamEvent.Error($"Provider stream error: {Shorten(msg, 400)}");
        }

        int? tokensUsed = null;
        if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object
            && usageProp.TryGetProperty("total_tokens", out var ttProp) && ttProp.ValueKind == JsonValueKind.Number)
            tokensUsed = ttProp.GetInt32();

        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            return tokensUsed is > 0
                ? new LlmStreamEvent(Type: "usage", TokensUsed: tokensUsed)
                : null;
        }

        var choice = choices[0];
        var hasDelta = choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object;

        string? finishReason = null;
        if (choice.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
            finishReason = frProp.GetString();
        if (string.IsNullOrEmpty(finishReason)
            && choice.TryGetProperty("native_finish_reason", out var nfr) && nfr.ValueKind == JsonValueKind.String)
            finishReason = nfr.GetString();

        // 1. Acumula tool_calls PRIMEIRO: alguns providers emitem content e
        // tool_calls no MESMO chunk; retornar o token antes de acumular perdia
        // os deltas de argumentos (B16-r2).
        if (hasDelta && delta.TryGetProperty("tool_calls", out var tcProp) && tcProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in tcProp.EnumerateArray())
            {
                if (tc.ValueKind != JsonValueKind.Object) continue;
                if (!tc.TryGetProperty("index", out var idxProp) || idxProp.ValueKind != JsonValueKind.Number) continue;
                var index = idxProp.GetInt32();

                if (!pendingToolCalls.ContainsKey(index))
                {
                    var id = tc.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                        ? idProp.GetString()! : string.Empty;
                    var name = tc.TryGetProperty("function", out var fn0)
                        && fn0.ValueKind == JsonValueKind.Object
                        && fn0.TryGetProperty("name", out var n0) && n0.ValueKind == JsonValueKind.String
                        ? n0.GetString()! : string.Empty;
                    pendingToolCalls[index] = (id, name, new StringBuilder());
                }

                var existing = pendingToolCalls[index];
                // A1: alguns providers (OpenRouter/Anthropic/Gemini) enviam id/name
                // em chunks SUBSEQUENTES ao de criação — merge abaixo.
                if (tc.TryGetProperty("id", out var idDelta) && idDelta.ValueKind == JsonValueKind.String)
                {
                    var idVal = idDelta.GetString();
                    if (!string.IsNullOrEmpty(idVal)) existing.Id = idVal;
                }
                if (tc.TryGetProperty("function", out var fnDelta) && fnDelta.ValueKind == JsonValueKind.Object)
                {
                    if (fnDelta.TryGetProperty("name", out var nameDelta) && nameDelta.ValueKind == JsonValueKind.String)
                    {
                        var nameVal = nameDelta.GetString();
                        if (!string.IsNullOrEmpty(nameVal)) existing.Name = nameVal;
                    }
                    if (fnDelta.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.String)
                        existing.Args.Append(argsProp.GetString());
                }
                pendingToolCalls[index] = existing;
            }
        }

        // 2. RACIOCÍNIO — CAMADA 2 (defesa em profundidade).
        //
        // O parser lia APENAS delta.content, então o raciocínio NÃO chegava
        // pelo stream (o vazamento medido no turno 1046 veio pelo content, por
        // causa da camada 1 — ver AddReasoningToPayload). Este bloco existe para
        // que, se o provedor passar a separar o CoT em delta.reasoning, ele
        // NUNCA vire um evento "token" exibido ao usuário.
        //
        // Descartado EM SILÊNCIO (sem evento): o orquestrador só reage a
        // "token"/"tool_calls"/"done"/"error", então um tipo novo só adicionaria
        // contrato para manter. O conteúdo é logado em Debug para diagnóstico.
        if (hasDelta && TryGetReasoningDelta(delta, out var reasoningText))
        {
            // NÃO retorna token: o raciocínio é descartado aqui de propósito.
            // (O valor é lido apenas para o log de diagnóstico abaixo.)
            System.Diagnostics.Debug.WriteLine(
                $"[MCP] delta.reasoning descartado ({reasoningText!.Length} chars) — nunca vira token visível.");
        }

        // 3. content token. Prioridade sobre finish_reason: um chunk com
        // content + finish não pode perder o texto nem o finish_reason/usage.
        if (hasDelta && delta.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
        {
            var token = contentProp.GetString();
            if (!string.IsNullOrEmpty(token))
                return new LlmStreamEvent(Type: "token", Content: token, TokensUsed: tokensUsed, FinishReason: finishReason);
        }

        // 4. finish_reason terminal: se há tool calls acumuladas, emite-as mesmo
        // que o provider envie finish_reason="stop" (comum em gateways OpenAI-compatible).
        if (!string.IsNullOrEmpty(finishReason))
        {
            if (pendingToolCalls.Count > 0 &&
                (string.Equals(finishReason, "tool_calls", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(finishReason, "stop", StringComparison.OrdinalIgnoreCase)))
            {
                var parsedToolCalls = pendingToolCalls.Values.Select(tc => new LlmToolCall(
                    tc.Id, tc.Name, tc.Args.ToString())).ToList();
                return new LlmStreamEvent(Type: "tool_calls", ToolCalls: parsedToolCalls, TokensUsed: tokensUsed,
                    FinishReason: finishReason);
            }
            return new LlmStreamEvent(Type: "done", TokensUsed: tokensUsed, FinishReason: finishReason);
        }

        return tokensUsed is > 0
            ? new LlmStreamEvent(Type: "usage", TokensUsed: tokensUsed)
            : null;
    }
    // DTOs internos para deserialização da resposta OpenAI
    private record OpenAiChatResponse(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("choices")] List<OpenAiChoice> Choices,
        [property: JsonPropertyName("usage")] OpenAiUsage? Usage
    );

    private record OpenAiChoice(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("message")] OpenAiMessage Message,
        [property: JsonPropertyName("finish_reason")] string FinishReason
    );

    private record OpenAiMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] List<OpenAiToolCall>? ToolCalls,
        /// <summary>
        /// CAMADA 2 (caminho NÃO-streaming). O OpenRouter documenta que, no Chat
        /// Completions, os tokens de raciocínio aparecem no campo "reasoning" da
        /// mensagem. Mapeamos o campo EXPLICITAMENTE para que ele NUNCA seja
        /// somado a <see cref="Content"/>: antes ele simplesmente não existia no
        /// record e era descartado pelo System.Text.Json — funcionava por omissão,
        /// não por intenção, e uma futura mudança de DTO poderia reintroduzir o
        /// vazamento sem ninguém notar. Lido apenas para log de diagnóstico.
        /// </summary>
        [property: JsonPropertyName("reasoning")] string? Reasoning = null
    );

    private record OpenAiToolCall(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("function")] OpenAiFunction Function
    );

    private record OpenAiFunction(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("arguments")] string Arguments
    );

    private record OpenAiUsage(
        [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
        [property: JsonPropertyName("completion_tokens")] int CompletionTokens,
        [property: JsonPropertyName("total_tokens")] int TotalTokens
    );

    // A9: options JSON estáticas — antes cada chamada instanciava uma nova.
    private static readonly JsonSerializerOptions SJsonOpts = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    // A4: Uri relativa via new Uri(new Uri(baseUrl), ...) perde o último
    // segmento quando baseUrl não termina em "/" (ex.: ".../v1" some).
    private static Uri BuildRequestUri(string baseUrl)
        => new(baseUrl.TrimEnd('/') + "/chat/completions");

    // Multimodal: quando a mensagem tem partes de conteúdo (texto + imagem),
    // "content" vira um ARRAY no formato OpenAI vision. Sem partes, mantém
    // string (compatibilidade total com o comportamento anterior).
    private static object MessageContent(LlmMessage msg)
    {
        if (msg.ContentParts is not { Count: > 0 })
        {
            return msg.Content;
        }
        return msg.ContentParts
            .Select(p => p.Type == "image_url"
                ? (object)new { type = "image_url", image_url = new { url = p.ImageUrl } }
                : new { type = "text", text = p.Text ?? string.Empty })
            .ToList();
    }

    // A8: serialização comum de mensagens (role=tool e assistant.tool_calls) —
    // compartilhada por CompleteAsync, StreamAsync e StreamWithToolsAsync.
    // FIX-1 (P0): este é o ÚLTIMO ponto antes do payload ir para a rede, então é
    // aqui que o invariante de pareamento é aplicado sem exceção. O multi-round
    // acrescenta os tool results DEPOIS de normalizar o histórico
    // (AiChatStreamingOrchestrator:1128) — sem esta chamada o payload real ia ao
    // provedor com function_call_output órfão/duplicado, e o provedor estrito
    // (meta/muse-ember no OpenRouter) devolvia 400 "No function call found for
    // function call output with call_id ...". O helper é idempotente: reaplicá-lo
    // a um payload já normalizado não muda nada.
    private List<object> BuildOpenAiMessages(string systemPrompt, List<LlmMessage> messages)
    {
        // Descarte de resposta órfã registrado no log do request (o gancho é
        // AsyncLocal: sem isso o descarte seria silencioso e o 400 opaco).
        AiChatToolOrchestrator.OrphanDropLogger.Value = orphans =>
            _logger.LogWarning(
                "A8: function_call_output órfã descartada antes do envio — call_id(s): {CallIds}",
                string.Join(", ", orphans));

        var normalized = AiChatToolOrchestrator.NormalizeToolCallPairs(messages);
        if (normalized.Count != messages.Count)
        {
            // Diagnóstico do próximo incidente: sem esta linha o descarte fica
            // invisível (era exatamente o caso do 400 acima).
            _logger.LogInformation(
                "A8: pareamento de tool calls normalizado antes do envio — {Before} -> {After} mensagem(ns)",
                messages.Count, normalized.Count);
        }

        var openAiMessages = new List<object> { new { role = "system", content = systemPrompt } };
        foreach (var msg in normalized)
        {
            if (msg.Role == "tool")
            {
                openAiMessages.Add(new { role = "tool", tool_call_id = msg.ToolCallId, content = msg.Content });
            }
            else if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                openAiMessages.Add(new
                {
                    role = "assistant",
                    content = string.IsNullOrEmpty(msg.Content) ? null : msg.Content,
                    tool_calls = msg.ToolCalls.Select(tc => new
                    {
                        id = tc.Id,
                        type = "function",
                        function = new
                        {
                            name = tc.Name,
                            arguments = tc.ArgumentsJson
                        }
                    }).ToList()
                });
            }
            else
            {
                openAiMessages.Add(new { role = msg.Role, content = MessageContent(msg) });
            }
        }
        return openAiMessages;
    }

    // A3: mensagem de erro rica (status + corpo truncado) com mapeamento
    // específico de erros comuns do OpenRouter (402 créditos, 429 rate limit).
    internal static string BuildProviderErrorMessage(System.Net.HttpStatusCode statusCode, string errorBody)
    {
        var body = errorBody;
        if (body.Length > 500) body = body[..500] + "...";
        return statusCode switch
        {
            System.Net.HttpStatusCode.PaymentRequired =>
                $"Provedor LLM retornou 402 (créditos insuficientes — verifique saldo OpenRouter). Detalhe: {body}",
            System.Net.HttpStatusCode.TooManyRequests =>
                $"Provedor LLM retornou 429 (limite de requisições). Tente novamente em instantes. Detalhe: {body}",
            System.Net.HttpStatusCode.Unauthorized =>
                $"Provedor LLM retornou 401 (API key inválida). Detalhe: {body}",
            _ => $"Provedor LLM retornou {(int)statusCode}. Detalhe: {body}"
        };
    }
}
