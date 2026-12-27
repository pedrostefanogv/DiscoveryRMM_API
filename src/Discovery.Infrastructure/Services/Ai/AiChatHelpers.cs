using System.Text.Json;
using System.Text.Json.Nodes;
using Discovery.Core.DTOs;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Helpers estáticos compartilhados entre os sub-orquestradores do AiChat.
/// </summary>
internal static class AiChatHelpers
{
    public static int ClampHistoryMessages(AIIntegrationSettings settings)
        => settings.MaxHistoryMessages is >= 1 and <= 50 ? settings.MaxHistoryMessages : AiChatConstants.DefaultMaxHistoryMessages;

    /// <summary>
    /// Compactação determinística de histórico longo: mantém as últimas
    /// <paramref name="historyLimit"/> mensagens na íntegra e resume mensagens
    /// anteriores em uma nota de sistema concisa (intenções do usuário + tools usadas).
    /// </summary>
    public static List<LlmMessage> BuildCompactedLlmMessages(
        IReadOnlyList<Discovery.Core.Entities.AiChatMessage> history, int historyLimit)
    {
        if (history.Count <= historyLimit)
            return AiChatToolOrchestrator.BuildLlmMessagesFromHistory([.. history]);

        var omittedCount = history.Count - historyLimit;
        var omitted = history.Take(omittedCount).ToList();
        var recent = history.Skip(omittedCount).ToList();

        var userTopics = omitted
            .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(m.Content))
            .Select(m =>
            {
                var line = m.Content.Replace('\n', ' ').Trim();
                return line.Length > 100 ? line[..100] + "..." : line;
            })
            .TakeLast(4)
            .ToList();

        var toolsUsed = omitted
            .Where(m => !string.IsNullOrWhiteSpace(m.ToolCallsJson))
            .SelectMany(m =>
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(m.ToolCallsJson!);
                    return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                        ? doc.RootElement.EnumerateArray()
                            .Select(e => e.TryGetProperty("name", out var n) ? n.GetString() : null)
                            .Where(n => !string.IsNullOrWhiteSpace(n))
                            .Cast<string>()
                            .ToList()
                        : new List<string>();
                }
                catch
                {
                    return new List<string>();
                }
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        var parts = new List<string>
        {
            $"[RESUMO DA SESSÃO ANTERIOR — {omittedCount} mensagens antigas compactadas]"
        };
        if (userTopics.Count > 0)
            parts.Add("Pedidos anteriores do usuário: " + string.Join(" | ", userTopics));
        if (toolsUsed.Count > 0)
            parts.Add("Ferramentas já executadas antes: " + string.Join(", ", toolsUsed));

        var messages = new List<LlmMessage> { new("system", string.Join("\n", parts)) };
        messages.AddRange(AiChatToolOrchestrator.BuildLlmMessagesFromHistory(recent));
        return messages;
    }

    /// <summary>
    /// Teto de SAÍDA pedido explicitamente pela configuração do tenant.
    ///
    /// Retorna <c>0</c> para sinalizar "AUTOMÁTICO" — ou seja, "sem pedido
    /// explícito": o orçamento por MODELO (AiTokenBudgetResolver/AiTokenLimits)
    /// decide o teto a partir da capacidade real do modelo e do teto do produto.
    ///
    /// Isso inclui 0, valor ausente e valores fora da faixa (1..99 são inválidos
    /// como pedido). ANTES este método devolvia <see cref="AiChatConstants.DefaultMaxTokens"/>
    /// (2048) em qualquer valor inválido — e esse era o bug: "automático"
    /// regredia silenciosamente para 2048. O retorno 0 PRECISA ser propagado
    /// até <see cref="AiTokenLimits.ResolveOutputCap"/>, que o interpreta como
    /// "sem restrição do pedido". NÃO trocar o 0 pelo default aqui.
    /// </summary>
    public static int ClampMaxTokens(AIIntegrationSettings settings)
        => settings.MaxTokensPerRequest >= AiChatConstants.MinExplicitMaxTokens
            && settings.MaxTokensPerRequest <= AiChatConstants.MaxOutputTokensCeiling
                ? settings.MaxTokensPerRequest
                : 0;

    public static double ClampTemperature(AIIntegrationSettings settings)
        => settings.Temperature is >= 0 and <= 2 ? settings.Temperature : AiChatConstants.DefaultTemperature;

    /// <summary>
    /// Resolve o orçamento de iterações do agent loop a partir das configurações.
    /// Único ponto de verdade — evita a lógica duplicada em StreamAsync,
    /// StreamMultiRoundAsync e ProcessSyncAsync.
    /// </summary>
    public static int ResolveMaxToolIterations(AIIntegrationSettings settings)
        => settings.MaxToolCallIterations is >= AiChatConstants.MinToolCallIterations
            and <= AiChatConstants.MaxToolCallIterationsLimit
            ? settings.MaxToolCallIterations
            : AiChatConstants.DefaultMaxToolCallIterations;

    /// <summary>
    /// Remove o conteúdo de itens marcados como <c>ai_only: true</c> no resultado
    /// de <c>knowledge_search</c> antes de emitir no SSE (<c>tool_result</c>) ou
    /// persistir em <c>ai_chat_messages</c>, impedindo vazamento de artigos Somente IA.
    /// O payload completo continua sendo enviado apenas em <c>llmMessages</c> no servidor.
    /// </summary>
    public static string RedactAiOnlyToolResult(string toolName, string toolResult)
    {
        if (!string.Equals(toolName, "knowledge_search", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(toolResult)
            || !toolResult.Contains("\"ai_only\":true", StringComparison.OrdinalIgnoreCase))
        {
            return toolResult;
        }

        try
        {
            var node = JsonNode.Parse(toolResult) as JsonObject;
            if (node?["results"] is not JsonArray results)
                return toolResult;

            var changed = false;
            foreach (var item in results)
            {
                if (item is JsonObject obj
                    && obj["ai_only"] is JsonValue flag
                    && flag.TryGetValue<bool>(out var isAiOnly)
                    && isAiOnly)
                {
                    obj["content"] = "[Conteúdo interno usado apenas pela IA]";
                    obj.Remove("guidance");
                    changed = true;
                }
            }

            return changed ? node.ToJsonString() : toolResult;
        }
        catch
        {
            return toolResult;
        }
    }

    // ── Notas de sistema do agent loop ─────────────────────────────────────

    /// <summary>Injetada quando o orçamento de iterações esgota e o LLM ainda queria tools.</summary>
    public const string SynthesisBudgetNote =
        "[SISTEMA] O orçamento de iterações de ferramentas esgotou. Sintetize AGORA uma resposta final, " +
        "completa e útil para o usuário, com base em tudo que já foi coletado. NÃO faça mais chamadas de ferramentas.";

    /// <summary>Injetada quando a base de conhecimento não retorna resultados repetidamente.</summary>
    public const string KbExhaustedNote =
        "[SISTEMA] A base de conhecimento não retornou resultados para as buscas realizadas. " +
        "Responda com seu conhecimento próprio. NÃO repita buscas de conteúdo; " +
        "se o usuário precisar do catálogo de artigos, use knowledge_list.";

    /// <summary>Injetada quando a execução de tool no agent expira (round pendente).</summary>
    public const string AgentRoundExpiredNote =
        "[SISTEMA] A execução da ferramenta no agent expirou (sem resposta no prazo). " +
        "Informe o usuário que a ação não pôde ser concluída no momento, explique o que foi possível apurar " +
        "e sugira alternativas (ex.: tentar novamente mais tarde).";

    /// <summary>
    /// Resultado sintético que fecha as tool calls do agent quando o orçamento
    /// do turno esgota e a ferramenta NÃO é delegada. Necessário porque a
    /// mensagem assistant com tool_calls já entrou em llmMessages; provedores
    /// OpenAI-compatible rejeitam tool_call sem tool message correspondente
    /// (400), e a síntese seguinte roda sem tools.
    /// </summary>
    public const string AgentToolBudgetExhaustedResult =
        "{\"budget_exhausted\":true,\"message\":\"Orçamento de iterações de ferramentas esgotado; a ferramenta não foi executada.\"}";

    /// <summary>
    /// Injetada quando o orçamento de rounds do turno esgota e havia ação do agent
    /// pendente. Antes o orquestrador sintetizava uma resposta final sem tools e o
    /// usuário via "não consegui executar" (sem erro real). Agora o modelo PERGUNTA
    /// se pode continuar: a autorização abre um turno novo e renova o orçamento.
    /// </summary>
    public const string AgentBudgetContinuationNote =
        "[SISTEMA] O orçamento de rounds de ferramentas DESTE turno esgotou e havia ações pendentes que NÃO foram executadas. " +
        "NÃO execute nem solicite ferramentas agora. Pergunte ao usuário, de forma curta e objetiva, se ele autoriza continuar a execução, " +
        "diga o que ficou pendente e ofereça as opções EXATAMENTE neste formato, uma por linha: \"- Continuar\" e \"- Parar\". " +
        "Se ele autorizar, a execução será retomada automaticamente no próximo turno.";

    /// <summary>
    /// Resultado sintético que fecha as tool calls abortadas pelo orçamento quando a
    /// continuação será pedida ao usuário. Diferente de
    /// <see cref="AgentToolBudgetExhaustedResult"/>: não é erro de execução, é
    /// "pendente de autorização" — assim o modelo não informa falha ao usuário.
    /// </summary>
    public const string AgentToolBudgetAwaitingConsentResult =
        "{\"budget_exhausted\":true,\"awaiting_user_consent\":true,\"message\":\"Ação ainda NÃO executada: orçamento de rounds do turno esgotado; aguardando autorização do usuário para continuar.\"}";

    /// <summary>
    /// Nota do turno seguinte à pergunta de continuação. Um turno novo reinicia o
    /// contador de rounds (orçamento renovado com o mesmo MaxToolCallIterations);
    /// esta nota faz o modelo retomar as ações que ficaram pendentes em vez de
    /// responder como se nada tivesse acontecido.
    /// </summary>
    public static string BuildBudgetRenewalResumeNote(IEnumerable<string>? pendingActions)
    {
        var list = pendingActions?.Where(a => !string.IsNullOrWhiteSpace(a)).ToList() ?? [];
        var pending = list.Count == 0 ? "(não identificadas)" : string.Join("; ", list);
        return
            "[SISTEMA] O usuário respondeu à pergunta sobre continuar a execução interrompida pelo orçamento de rounds. " +
            $"Ações pendentes: {pending}. " +
            "Se a resposta autorizar continuar (ex.: \"Continuar\", \"sim\", \"pode\"), retome AGORA exatamente essas ações, " +
            "chamando as ferramentas correspondentes com os MESMOS argumentos — o orçamento deste turno está renovado. " +
            "Cada ação continua sujeita à autorização de consentimento do usuário no agent. " +
            "Se a resposta recusar, confirme o encerramento em uma frase e NÃO chame ferramentas. " +
            "Se a mensagem do usuário for sobre OUTRO assunto (não é resposta à pergunta de continuação), ignore as ações pendentes e responda normalmente.";
    }

    /// <summary>
    /// Variante de continuação usada quando o modelo JÁ havia emitido texto antes
    /// do tool call abortado pelo orçamento: o round de síntese não roda nesse
    /// caso (conteúdo não vazio), então a pergunta de autorização ficaria sem
    /// aparecer. Pede só o acréscimo da pergunta, sem repetir o que já foi dito.
    /// </summary>
    public const string AgentBudgetContinuationFollowUpNote =
        "[SISTEMA] As ações pendentes NÃO foram executadas porque o orçamento de rounds deste turno esgotou. " +
        "Acrescente AGORA, em 1-2 linhas, a pergunta ao usuário pedindo autorização para continuar, " +
        "com as opções EXATAMENTE neste formato, uma por linha: \"- Continuar\" e \"- Parar\". " +
        "NÃO repita o que você já escreveu e NÃO solicite ferramentas.";

    /// <summary>
    /// Código do erro LOCAL de canal de gravação do agente (P2.9 do
    /// PLANO_CORRECAO_CANAL_ADMIN_IPC.md). O agente emite este código quando o
    /// named pipe admin — o único que MUTA dados — não está disponível NA
    /// MÁQUINA dele. Precisa bater com
    /// <c>IPCErrorCodeWriteUnavailable</c> em Discovery/src/app/ipc_channel_error.go.
    /// </summary>
    public const string LocalAgentWriteUnavailableCode = "LOCAL_IPC_WRITE_UNAVAILABLE";

    /// <summary>Código do circuit breaker do agente (P2.11): falha local já registrada nesta sessão.</summary>
    public const string LocalAgentWriteBlockedBySessionCode = "LOCAL_IPC_WRITE_BLOCKED_BY_SESSION";

    /// <summary>
    /// Escopo que marca "a falha é da máquina do agente, não do servidor de
    /// suporte". É a chave da regra anti-diagnóstico-errado do prompt (P2.10).
    /// </summary>
    public const string LocalAgentErrorScope = "local_agent";

    /// <summary>
    /// Nota injetada no round seguinte a uma falha LOCAL não-retentável de
    /// gravação (P2.11 no servidor).
    ///
    /// O caso real (2026-10-17): o pipe admin não existia, o erro chegou sem
    /// código/escopo e o modelo concluiu "servidor de suporte fora do ar" e
    /// repetiu create_ticket 3 vezes (~38s). Com o envelope estruturado o
    /// servidor passa a RECONHECER a condição e a proibir explicitamente o
    /// retry e o diagnóstico errado — antes, quem mandava era o reflexo genérico
    /// do WrapAgentToolError ("corrija o problema e tente novamente").
    /// </summary>
    public const string LocalAgentWriteUnavailableNote =
        "[SISTEMA] A última ferramenta FALHOU por indisponibilidade LOCAL do canal de gravação do agente " +
        "(erro com scope=\"local_agent\" e retryable=false). Isso significa que o problema está NA MÁQUINA DO USUÁRIO — " +
        "o serviço do agente não está aceitando operações de escrita — e NÃO no servidor de suporte, na API ou no portal, " +
        "que continuam no ar (as consultas funcionaram, o que comprova isso). " +
        "PROIBIDO: (a) afirmar ou insinuar que o servidor de suporte está fora do ar, instável ou em manutenção; " +
        "(b) repetir a mesma chamada de ferramenta de gravação ou tentar outra ferramenta de gravação " +
        "(criar chamado, comentar, anexar, alterar configuração, instalar/remover programas) — todas vão falhar pelo mesmo motivo; " +
        "(c) oferecer passos manuais no portal de suporte. " +
        "FAÇA: explique em linguagem simples que o canal de gravação do serviço local não está disponível, " +
        "diga que as consultas continuam funcionando (por isso o problema NÃO é do servidor), " +
        "e oriente o usuário a REINICIAR O SERVIÇO DiscoveryAgent (ou reiniciar o computador) e tentar novamente. " +
        "Se o usuário já tiver dados coletados, resuma o que foi possível apurar.";

    /// <summary>Injetada quando o LLM não produziu conteúdo visível.</summary>
    public const string EmptyContentNote =
        "[SISTEMA] Você não forneceu uma resposta visível ao usuário. Forneça uma resposta direta e útil à última pergunta do usuário.";

    /// <summary>
    /// Injetada quando a resposta criou a surface A2UI mas não enviou a definição
    /// (nenhuma mensagem updateComponents com o componente "root"). Sem ela o
    /// renderer fica preso em "Loading surface..." e o usuário não vê o card.
    /// O servidor pede UMA reemissão antes de encerrar o turno.
    /// </summary>
    public const string A2uiIncompleteDefinitionNote =
        "[SISTEMA] A interface A2UI do turno anterior ficou INCOMPLETA: chegou o createSurface, mas nenhuma mensagem updateComponents com o componente de id \"root\" foi emitida. " +
        "Reemita AGORA, em um ÚNICO bloco a2ui, uma mensagem updateComponents COMPLETA para a MESMA surfaceId (NÃO reemita createSurface), " +
        "com o componente root e TODOS os demais componentes, cada child/children apontando para ids existentes. " +
        "Mantenha CADA linha como JSON válido em uma única linha. Se não conseguir montar o JSON, responda apenas em texto.";

    /// <summary>
    /// Nota de reemissão com os surfaceIds que ficaram sem definição. Citar os
    /// ids explicitamente (em vez de só "a MESMA surfaceId") evita que o modelo
    /// invente outro id: no caminho de reparo o assistant anterior é reinserido
    /// no contexto, mas o id explícito torna a instrução à prova de dúvida.
    /// </summary>
    public static string BuildA2uiIncompleteDefinitionNote(IReadOnlyCollection<string> surfaces)
    {
        if (surfaces == null || surfaces.Count == 0) return A2uiIncompleteDefinitionNote;
        return A2uiIncompleteDefinitionNote +
            " surfaceId(s) sem definição (use EXATAMENTE estes): " + string.Join(", ", surfaces) + ".";
    }

    /// <summary>
    /// Resume as ações abortadas pelo orçamento para a nota de retomada, no formato
    /// "nome {argumentos}". Os argumentos são truncados: a nota é instrução para o
    /// LLM, não um despejo de payload. Respeita
    /// <see cref="AiChatConstants.MaxBudgetRenewalPendingActions"/>.
    /// </summary>
    public static List<string> BuildPendingActionSummary(
        IEnumerable<(string Name, string? ArgumentsJson)>? pending, int maxArgsChars = 200)
    {
        var list = new List<string>();
        if (pending is null) return list;
        foreach (var (name, argumentsJson) in pending)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (list.Count >= AiChatConstants.MaxBudgetRenewalPendingActions) break;
            var args = (argumentsJson ?? string.Empty).Trim();
            if (args.Length > maxArgsChars) args = args[..maxArgsChars] + "…";
            list.Add(string.IsNullOrEmpty(args) ? name : $"{name} {args}");
        }
        return list;
    }

    public static string ExtractKbQuery(string argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.TryGetProperty("query", out var qProp) && qProp.ValueKind == JsonValueKind.String)
                return qProp.GetString() ?? string.Empty;
        }
        catch { }
        return argumentsJson;
    }

    /// <summary>
    /// Resolve o timeout HTTP para chamadas LLM a partir das configurações.
    /// Streaming de LLM pode demorar (reasoning, tool chains longas), então usa
    /// piso de 60s para não cortar gerações que o HttpClient "AiChat" (antigo
    /// 60s fixo) já permitia. Valores configurados acima do piso são honrados.
    /// Retorna 0 quando não configurado, deixando o HttpClient usar seu default.
    /// </summary>
    /// <summary>
    /// Top-p válido (0,01–1,0). O provedor REJEITA top_p=0 (ou gera saída vazia);
    /// como top-p e penalidades não tinham clamp, um valor salvo por outra UI ou
    /// por edição direta do JSON chegava cru ao provedor e derrubava a chamada.
    /// Fora da faixa cai no padrão neutro (1,0 = considera todo o vocabulário).
    /// </summary>
    public static double ClampTopP(AIIntegrationSettings settings)
        => settings.TopP is >= 0.01 and <= 1.0 ? settings.TopP : 1.0;

    /// <summary>Penalidade válida (-2,0 a 2,0). Fora da faixa cai em 0 (neutro).</summary>
    public static double ClampPenalty(double value)
        => value is >= -2.0 and <= 2.0 ? value : 0.0;

    public static int ClampAiTimeoutMs(AIIntegrationSettings settings)
    {
        var ms = settings.TimeoutMs;
        // B9/B16: piso de 120s — modelos de raciocínio roteados pelo OpenRouter
        // (ex.: openrouter/auto → DeepSeek) frequentemente levam mais de 60s até o
        // primeiro token visível. O cap de 60s cortava a geração e o cliente
        // recebia um stream vazio.
        if (ms <= 0) return 120_000;
        return Math.Max(ms, 120_000);
    }

    // ── Tools / capacidade do modelo ───────────────────────────────────────

    /// <summary>
    /// Teto de tools enviadas por round (FIX-3). Em produção 58 schemas iam em
    /// TODOS os 78 rounds do incidente de 2026-11-12: cada round pagava o custo
    /// dos 58 no prompt, e modelos estritos derrubavam o round (400). O teto é
    /// aplicado depois de preservar as tools essenciais.
    /// </summary>
    public const int MaxToolsPerRound = 20;

    /// <summary>
    /// Tools que NUNCA saem pelo teto: removê-las tiraria a capacidade de buscar
    /// na base de conhecimento, que é o caminho de resposta mais usado.
    /// </summary>
    public static readonly string[] AlwaysKeptToolNames = ["knowledge_search", "knowledge_list"];

    /// <summary>
    /// Aplica o teto de tools por round preservando as essenciais
    /// (<see cref="AlwaysKeptToolNames"/>). Determinístico: a ordem de entrada é
    /// mantida, então o mesmo conjunto produz sempre o mesmo recorte (importante
    /// para o cache de prompt dos provedores).
    /// </summary>
    public static List<LlmTool> CapToolsPerRound(List<LlmTool> tools)
    {
        if (tools.Count <= MaxToolsPerRound) return tools;

        var kept = new List<LlmTool>(MaxToolsPerRound);
        foreach (var tool in tools)
            if (AlwaysKeptToolNames.Contains(tool.Name, StringComparer.OrdinalIgnoreCase))
                kept.Add(tool);

        foreach (var tool in tools)
        {
            if (kept.Count >= MaxToolsPerRound) break;
            if (!kept.Contains(tool)) kept.Add(tool);
        }

        return kept;
    }

    /// <summary>
    /// Decide se as tools podem ser oferecidas ao modelo. Espelha a guarda de
    /// visão (<see cref="ResolveScreenshotImagesAllowed"/>): a visão tinha guarda
    /// de capacidade e as TOOLS não tinham nenhuma — um modelo sem suporte a
    /// function calling recebia todos os schemas e devolvia 400 em cada round.
    /// A capacidade é a MESMA que <c>AiModelCatalogService.ValidateModelAsync</c>
    /// calcula (SupportedParameters contém "tools"/"tool_choice"), mas lida do
    /// cache de GetModelAsync — sem requisição extra por round.
    ///
    ///   - catálogo sem informação → mantém o comportamento (oferece);
    ///   - modelo com parâmetros declarados e SEM tools → não oferece.
    /// </summary>
    public static bool ResolveToolsAllowed(AiModelInfo? modelInfo)
    {
        if (modelInfo?.SupportedParameters is not { Count: > 0 } parameters) return true;
        return parameters.Any(p =>
            string.Equals(p, "tools", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p, "tool_choice", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Livelock de reenvio (FIX-3): o agent reenvia o MESMO lote de tool results
    /// já respondido e o modelo reemite as mesmas chamadas para sempre (no
    /// incidente: 3 rounds com o mesmo lote de 8 tools, cada um terminando em
    /// 400). Verdadeiro quando o lote NÃO está vazio e TODOS os call_ids já
    /// foram respondidos no histórico da sessão.
    /// </summary>
    public static bool IsFullyRepeatedToolBatch(
        IReadOnlyList<string> batchCallIds, IReadOnlyCollection<string> answeredCallIds)
    {
        var ids = batchCallIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        if (ids.Count == 0) return false;
        return ids.All(id => answeredCallIds.Contains(id));
    }

    // ── Imagens / captura de tela assistida ────────────────────────────────

    /// <summary>
    /// Decide se imagens de captura de tela podem ser enviadas ao LLM.
    ///
    ///   - setting desligado → nunca envia (privacidade/custo);
    ///   - modelo sem informação no catálogo → mantém o comportamento (envia);
    ///   - modelo com capacidades declaradas e SEM "vision" → não envia
    ///     (um payload image_url geraria 400 no provedor).
    /// </summary>
    public static bool ResolveScreenshotImagesAllowed(bool settingEnabled, AiModelInfo? modelInfo)
    {
        if (!settingEnabled) return false;
        if (modelInfo?.Capabilities is not { Count: > 0 } capabilities) return true;
        return capabilities.Any(c =>
            string.Equals(c, "vision", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c, "image", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Teto do payload base64 de CADA imagem (10 MB binários ≈ 14 MB base64).
    /// Alinhado ao padrão de anexos da API (TicketAttachmentSettings / storage);
    /// aqui é a última defesa antes de mandar ao provedor.
    /// </summary>
    public const int MaxImageBase64Chars = 14 * 1024 * 1024;

    /// <summary>
    /// Teto do total de base64 de imagens por turno de chat (48 MiB). Protege
    /// memória e provedor quando o usuário anexa muitas imagens de uma vez.
    /// </summary>
    public const int MaxTotalImageBase64Chars = 48 * 1024 * 1024;

    /// <summary>
    /// Teto do total de base64 de imagens de chamado/triagem por prompt (32 MiB).
    /// </summary>
    public const int MaxTotalTicketImageBase64Chars = 32 * 1024 * 1024;

    /// <summary>
    /// Extrai partes multimodais do resultado JSON de uma tool de captura de
    /// tela. Contrato do agent: {"image_base64":"...","mime":"image/png",
    /// "note":"..."}. Retorna null quando não há imagem válida (o tool result
    /// textual continua sendo a única informação, compatível com modelos sem
    /// visão).
    /// </summary>
    public static List<Discovery.Core.Interfaces.LlmContentPart>? BuildImagePartsFromToolResult(
        string toolResult, string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolResult)) return null;
        if (!toolResult.Contains("image_base64", StringComparison.Ordinal)) return null;
        var trimmed = toolResult.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '{') return null;
        try
        {
            using var doc = JsonDocument.Parse(toolResult);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("image_base64", out var b64) || b64.ValueKind != JsonValueKind.String) return null;
            var data = b64.GetString();
            if (string.IsNullOrEmpty(data) || data.Length > MaxImageBase64Chars) return null;
            if (!IsPlausibleImagePayload(root, data)) return null;
            var mime = root.TryGetProperty("mime", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() : "image/png";
            var note = root.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() : null;
            var text = string.IsNullOrWhiteSpace(note)
                ? $"Imagem capturada pela ferramenta {toolName}."
                : note!;
            return new List<Discovery.Core.Interfaces.LlmContentPart>
            {
                new("text", Text: text),
                new("image_url", ImageUrl: $"data:{mime};base64,{data}")
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sanidade do payload de imagem do agent antes de mandar ao provedor.
    ///
    /// Motivo (caso real 2026-10-09): o agent truncava o tool result em 16 KB e
    /// cortava o base64 no meio. O provedor recusava o request INTEIRO com
    /// "Provider stream error: Request could not be processed", derrubando o
    /// turno. Aqui o payload truncado/corrompido é descartado e o turno segue
    /// pelo caminho textual (o modelo explica que não conseguiu ver a imagem).
    ///
    /// Duas checagens, ambas baratas e sem decodificar a imagem toda:
    ///  1. base64 estruturalmente válido (múltiplo de 4) e com assinatura de
    ///     PNG/JPEG/WebP/GIF nos primeiros bytes;
    ///  2. quando o contrato traz "bytes" (bytes reais do arquivo), o tamanho
    ///     decodificado precisa bater — é o detector exato de truncamento.
    /// </summary>
    internal static bool IsPlausibleImagePayload(JsonElement root, string base64Data)
    {
        if (base64Data.Length < 8 || base64Data.Length % 4 != 0) return false;

        // Tamanho decodificado exato (sem alocar): len/4*3 menos o padding.
        var decodedLength = base64Data.Length / 4 * 3;
        if (base64Data.EndsWith("==", StringComparison.Ordinal)) decodedLength -= 2;
        else if (base64Data.EndsWith("=", StringComparison.Ordinal)) decodedLength -= 1;

        if (root.TryGetProperty("bytes", out var bytesEl) &&
            bytesEl.ValueKind == JsonValueKind.Number &&
            bytesEl.TryGetInt64(out var declaredBytes) &&
            declaredBytes > 0 &&
            declaredBytes != decodedLength)
        {
            return false;
        }

        try
        {
            var head = Convert.FromBase64String(base64Data[..8]);
            return IsKnownImageSignature(head);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Assinatura dos formatos de imagem aceitos no contrato de visão.</summary>
    private static bool IsKnownImageSignature(byte[] head)
    {
        if (head.Length < 4) return false;
        // PNG: 89 50 4E 47
        if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47) return true;
        // JPEG: FF D8 FF
        if (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return true;
        // WebP: "RIFF" .... "WEBP"
        if (head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F') return true;
        // GIF: "GIF8"
        if (head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'8') return true;
        return false;
    }

    /// <summary>
    /// Remove o base64 da imagem de um tool result antes de persistir no
    /// histórico do chat: o LLM já recebeu a imagem na mensagem multimodal do
    /// round atual e guardar MBs de base64 em ai_chat_messages infla a tabela e
    /// não agrega contexto nas rodadas seguintes. Metadados (mime, note, window)
    /// são preservados e um marcador documenta a omissão.
    /// </summary>
    public static string CompactToolResultForPersistence(string toolResult)
    {
        if (string.IsNullOrEmpty(toolResult) || !toolResult.Contains("\"image_base64\"", StringComparison.Ordinal))
        {
            return toolResult;
        }
        try
        {
            if (JsonNode.Parse(toolResult) is not JsonObject obj) return toolResult;
            if (obj["image_base64"] is not JsonValue value) return toolResult;
            if (!value.TryGetValue<string>(out var raw)) return toolResult;
            // Sem </>: o encoder padrão do System.Text.Json escaparia os
            // delimitadores e o marcador ficaria ilegível no histórico.
            obj["image_base64"] = $"[omitido: {raw.Length} chars base64]";
            obj["image_omitted"] = true;
            return obj.ToJsonString();
        }
        catch (JsonException)
        {
            return toolResult;
        }
    }

    /// <summary>
    /// Converte data URLs anexadas pelo usuário (campo "images" do request de
    /// chat) em partes multimodais. TODAS as imagens válidas são enviadas — não
    /// existe teto de QUANTIDADE. Os limites são por imagem
    /// (<see cref="MaxImageBase64Chars"/>) e total do turno
    /// (<see cref="MaxTotalImageBase64Chars"/>); descartes são logados e contados
    /// em <c>omitted</c> (nunca silenciosamente).
    /// </summary>
    public static List<Discovery.Core.Interfaces.LlmContentPart>? BuildImagePartsFromDataUrls(
        IEnumerable<string>? images, ILogger? logger = null)
        => BuildImagePartsFromDataUrlsWithBudget(images, logger, MaxTotalImageBase64Chars, out _);

    /// <summary>
    /// Converte bytes binários no teto de caracteres base64 correspondente
    /// (arredondado para cima, com folga para o prefixo data URL). Usado para
    /// alinhar o teto por imagem à configuração de anexos (padrão 10 MB).
    /// </summary>
    public static int Base64CharsForBytes(long bytes)
    {
        if (bytes <= 0) return MaxImageBase64Chars;
        var chars = (bytes + 2) / 3 * 4 + 64;
        return chars > int.MaxValue ? int.MaxValue : (int)chars;
    }

    /// <summary>
    /// Variante com orçamento total explícito (base64). Percorre TODAS as
    /// imagens, valida formato/tamanho por imagem, acumula o total e para ao
    /// estourar <paramref name="maxTotalBase64Chars"/>. <paramref name="omitted"/>
    /// devolve quantas imagens NÃO foram enviadas (inválidas/grandes/acima do
    /// orçamento) para o chamador avisar o usuário.
    /// </summary>
    public static List<Discovery.Core.Interfaces.LlmContentPart>? BuildImagePartsFromDataUrlsWithBudget(
        IEnumerable<string>? images, ILogger? logger, int maxTotalBase64Chars, out int omitted,
        int maxImageBase64Chars = 0)
    {
        omitted = 0;
        if (images is null) return null;

        var perImageLimit = maxImageBase64Chars > 0 ? maxImageBase64Chars : MaxImageBase64Chars;
        var list = images.ToList();
        var parts = new List<Discovery.Core.Interfaces.LlmContentPart>();
        long totalBase64Chars = 0;

        for (var i = 0; i < list.Count; i++)
        {
            var index = i + 1;
            var value = list[i]?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                omitted++;
                logger?.LogDebug("Imagem anexada #{Index} ignorada: entrada vazia.", index);
                continue;
            }
            if (value.Length > perImageLimit)
            {
                omitted++;
                logger?.LogWarning(
                    "Imagem anexada #{Index} descartada: {Length} caracteres base64 excedem o teto por imagem de {MaxChars}.",
                    index, value.Length, perImageLimit);
                continue;
            }
            if (!value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                omitted++;
                logger?.LogWarning(
                    "Imagem anexada #{Index} descartada: formato não é data URL de imagem (data:image/...).",
                    index);
                continue;
            }
            if (totalBase64Chars + value.Length > maxTotalBase64Chars)
            {
                var remaining = list.Count - i;
                omitted += remaining;
                logger?.LogWarning(
                    "Orçamento total de imagens do turno excedido ({Total}/{Max} caracteres base64): {Omitted} imagem(ns) não serão enviadas.",
                    totalBase64Chars + value.Length, maxTotalBase64Chars, remaining);
                break;
            }

            totalBase64Chars += value.Length;
            parts.Add(new Discovery.Core.Interfaces.LlmContentPart("image_url", ImageUrl: value));
        }

        if (parts.Count > 0)
        {
            logger?.LogDebug("Enviando {Count} imagem(ns) anexada(s) ao modelo ({Total} caracteres base64).",
                parts.Count, totalBase64Chars);
        }
        return parts.Count > 0 ? parts : null;
    }
}
