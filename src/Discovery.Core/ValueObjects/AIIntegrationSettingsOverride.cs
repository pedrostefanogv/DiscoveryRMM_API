namespace Discovery.Core.ValueObjects;

/// <summary>
/// Campos de <see cref="AIIntegrationSettings"/> que podem ser sobrescritos em nível de Client ou Site.
///
/// Campos gerenciados por <see cref="AiProviderCredential"/> (herdáveis via credencial própria):
///   - ApiKey, BaseUrl, Provider (chat)
///   - EmbeddingApiKey, EmbeddingBaseUrl (embeddings)
///   Resolução: Site credential → Client credential → Global credential → AIIntegrationSettings global.
///
/// Campos globais (sem herança por escopo no MVP):
///   - EmbeddingModel, EmbeddingDimensions, EmbeddingEnabled, EmbeddingArticlesEnabled
///     (o espaço vetorial deve ser único; modelos diferentes geram vetores incompatíveis)
///   - MSPServers, TimeoutMs, RateLimitPerMinute, TokenBudgetDaily, CostControlEnabled
///
/// Semântica: null = herdar do nível superior; valor explícito = sobrescrever.
/// Salvo em AIIntegrationSettingsJson de ClientConfiguration e SiteConfiguration.
/// </summary>
public class AIIntegrationSettingsOverride
{
    /// <summary>Habilita recursos de IA neste escopo (null = herda servidor)</summary>
    public bool? Enabled { get; set; }

    /// <summary>Habilita Chat IA para este escopo (null = herda)</summary>
    public bool? ChatAIEnabled { get; set; }

    /// <summary>Habilita Base de Conhecimento neste escopo (null = herda)</summary>
    public bool? KnowledgeBaseEnabled { get; set; }

    /// <summary>Modelo de chat específico para este escopo (null = herda modelo global)</summary>
    public string? ChatModel { get; set; }

    /// <summary>Prompt template customizado para este escopo (null = herda)</summary>
    public string? PromptTemplate { get; set; }

    /// <summary>Temperatura de geração 0.0–2.0 (null = herda)</summary>
    public double? Temperature { get; set; }

    /// <summary>Máximo de tokens por requisição (null = herda)</summary>
    public int? MaxTokensPerRequest { get; set; }

    /// <summary>
    /// Orçamento mensal de custo de IA em USD para este escopo (null = herda/servidor).
    /// Persistido em AIIntegrationSettingsJson (JSON dinâmico — sem migration).
    /// </summary>
    public double? BudgetUsdMonthly { get; set; }

    /// <summary>Máximo de mensagens de histórico enviadas ao LLM (null = herda)</summary>
    public int? MaxHistoryMessages { get; set; }

    /// <summary>Máximo de tokens de contexto da KB no system prompt (null = herda)</summary>
    public int? MaxKbContextTokens { get; set; }

    /// <summary>Número máximo de chunks injetados via RAG, 1–10 (null = herda)</summary>
    public int? MaxKbChunks { get; set; }

    /// <summary>Score mínimo de similaridade para incluir chunk 0.0–1.0 (null = herda)</summary>
    public double? MinSimilarityScore { get; set; }

    /// <summary>Habilita geração automática de resumo executivo neste escopo (null = herda)</summary>
    public bool? ExecutiveSummaryAutoEnabled { get; set; }

    /// <summary>Janela de silêncio em minutos antes de gerar resumo automático (null = herda)</summary>
    public int? ExecutiveSummaryQuietWindowMinutes { get; set; }

    /// <summary>Atraso máximo em minutos para geração do resumo (null = herda)</summary>
    public int? ExecutiveSummaryMaxDelayMinutes { get; set; }

    /// <summary>Cooldown em minutos entre resumos automáticos (null = herda)</summary>
    public int? ExecutiveSummaryCooldownMinutes { get; set; }

    /// <summary>Mínimo de comentários para disparo automático (null = herda)</summary>
    public int? ExecutiveSummaryMinComments { get; set; }

    /// <summary>Mínimo de caracteres para disparo automático (null = herda)</summary>
    public int? ExecutiveSummaryMinChars { get; set; }

    /// <summary>Inclui notas internas no resumo executivo (null = herda)</summary>
    public bool? ExecutiveSummaryIncludeInternalNotes { get; set; }

    /// <summary>Gera resumo final de fechamento RAG-ready (null = herda)</summary>
    public bool? ExecutiveSummaryGenerateOnClose { get; set; }

    /// <summary>Desativa reasoning nos resumos executivos (null = herda)</summary>
    public bool? ExecutiveSummaryDisableReasoning { get; set; }

    /// <summary>Modelo econômico dedicado para resumo executivo neste escopo (null = herda; vazio/espaços = limpar override)</summary>
    public string? ExecutiveSummaryModelOverride { get; set; }

    /// <summary>Percentual máximo do orçamento diário de tokens reservado ao resumo automático em background (null = herda)</summary>
    public int? ExecutiveSummaryDailyBudgetPercent { get; set; }

    /// <summary>Overrides parciais de prompts por procedimento interno neste escopo (mesclados por chave sobre o nível superior).</summary>
    public Dictionary<string, string>? ProcedurePrompts { get; set; }

    /// <summary>Overrides parciais de instruções por tool MCP neste escopo (mesclados por chave sobre o nível superior).</summary>
    public Dictionary<string, string>? ToolPromptOverrides { get; set; }
}
