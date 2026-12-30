using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Orquestrador de tool calls: registro, enriquecimento, validação,
/// hints de erro imperativos, XML fallback e reconstrução de histórico.
/// </summary>
public class AiChatToolOrchestrator
{
    private readonly IMemoryCache _cache;
    private readonly IMcpToolExecutor _mcpToolExecutor;
    private readonly IMcpToolPolicyRepository _policyRepository;
    private readonly ILogger<AiChatService> _logger;

    private static readonly Regex XmlToolCallRegex = new(
        @"<(\w+)>\s*(\{[^}]*\})\s*</\w+>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    // Detecta a marcação DSML nativa do modelo (DeepSeek) — o LLM às vezes
    // emite tool calls nessa marcação em vez de function call nativa. O
    // separador ｜ é U+FF5C (fullwidth); também aceita | ASCII e espaços/atributos
    // opcionais. Usada apenas para LOG de diagnóstico — a recuperação no stream
    // é feita por AiChatDsmlToolCallRecovery e a remoção por AiChatLeakSanitizer.
    private static readonly Regex DsmlDiagnosticRegex = new(
        @"<\s*/?\s*[｜|]\s*DSML\s*[｜|][^>]*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Dictionary<string, string> XmlToolAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["knowledgesearch"] = "knowledge_search",
        ["searchknowledge"] = "knowledge_search",
        ["kbsearch"] = "knowledge_search",
        ["timecurrent"] = "time.current",
        ["gettime"] = "time.current",
        ["memorysearch"] = "memory.search",
        ["sequentialthinking"] = "sequential_thinking",
    };

    // ── Fonte única de verdade para hints de "argumentos vazios" ─────────────
    // Evita drift entre os 3 pontos que emitem hints de erro (antes havia 3
    // switches duplicados com textos levemente diferentes, bug de packageId).
    private const string EmptyArgHintDefault = "VOCÊ ENVIOU PARÂMETROS VAZIOS. Leia o histórico, extraia os valores corretos e tente novamente AGORA.";
    private const string EmptyArgHintDefaultAscii = "VOCE ENVIOU PARAMETROS VAZIOS. Leia o historico, extraia os valores corretos e tente novamente AGORA.";

    private static readonly Dictionary<string, string> EmptyArgHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["software"] = "VOCÊ CHAMOU software COM PARÂMETROS VAZIOS. Informe 'action' (search, list_installed, list_start_menu, pending_updates, actions, install, upgrade, upgrade_all, uninstall). Para 'search', informe 'query'; para 'install'/'upgrade'/'uninstall', informe o 'id' obtido em action='search'.",
        ["search_packages"] = "VOCÊ CHAMOU search_packages COM query VAZIA. ISSO É UM ERRO GRAVE. Leia a mensagem do usuário no histórico e extraia o nome do programa. Se o usuário disse \"Quero instalar o Foxit\", você DEVE chamar search_packages com query=\"Foxit\". NÃO desista. NÃO mude de assunto. NÃO pergunte ao usuário o que ele quer — ele JÁ disse. CORRIJA o parâmetro query e chame search_packages novamente AGORA.",
        ["ask_user"] = "VOCÊ CHAMOU ask_user COM question VAZIA. Leia o histórico da conversa e formule uma pergunta clara baseada no contexto.",
        ["create_ticket"] = "VOCÊ CHAMOU create_ticket COM PARÂMETROS VAZIOS. Extraia do histórico: título, descrição, departmentId e prioridade (1-4). NÃO pergunte ao usuário — ele JÁ forneceu as informações.",
        ["install_package"] = "VOCÊ CHAMOU install_package COM PARÂMETROS VAZIOS. Você precisa do 'id' exato — execute search_packages PRIMEIRO para obter o ID correto do programa. NUNCA invente um ID. Se ainda não executou search_packages, faça isso AGORA.",
    };

    private static readonly Dictionary<string, string> EmptyArgHintsAscii = new(StringComparer.OrdinalIgnoreCase)
    {
        ["software"] = "VOCE CHAMOU software COM PARAMETROS VAZIOS. Informe 'action' e os parametros necessarios ('query' para search, 'id' para install/upgrade/uninstall).",
        ["search_packages"] = "VOCE CHAMOU search_packages COM query VAZIA. Leia a mensagem do usuario no historico e extraia o nome do programa. Se o usuario disse \"Quero instalar o Adobe Acrobat\", voce DEVE chamar search_packages com query=\"Adobe Acrobat\". NAO desista. CORRIJA o parametro query e chame search_packages novamente AGORA.",
        ["ask_user"] = "VOCE CHAMOU ask_user COM question VAZIA. Leia o historico e formule uma pergunta clara.",
        ["create_ticket"] = "VOCE CHAMOU create_ticket COM PARAMETROS VAZIOS. Extraia do historico: titulo, descricao, departmentId e prioridade (1-4).",
        ["install_package"] = "VOCE CHAMOU install_package COM PARAMETROS VAZIOS. Extraia do historico o nome/id do programa.",
    };

    public static string GetEmptyArgHint(string toolName)
        => EmptyArgHints.TryGetValue(toolName, out var hint) ? hint : EmptyArgHintDefault;

    public static string GetEmptyArgHintAscii(string toolName)
        => EmptyArgHintsAscii.TryGetValue(toolName, out var hint) ? hint : EmptyArgHintDefaultAscii;

    public AiChatToolOrchestrator(
        IMemoryCache cache,
        IMcpToolExecutor mcpToolExecutor,
        IMcpToolPolicyRepository policyRepository,
        ILogger<AiChatService> logger)
    {
        _cache = cache;
        _mcpToolExecutor = mcpToolExecutor;
        _policyRepository = policyRepository;
        _logger = logger;
    }

    // ── Agent Tool Registration & Cache ──────────────────────────────────────

    /// <summary>
    /// Provedores OpenAI/OpenRouter exigem nomes de tool no padrão
    /// ^[a-zA-Z0-9_-]{1,64}$. Um nome fora dele derruba o TURNO INTEIRO com
    /// "Provider stream error: Invalid 'tools[0].function.name'" — foi o que
    /// aconteceu com memory/list, memory/create e memory/delete (o usuário via a
    /// mensagem "ir depois" porque o turno com o print falhava e era repetido).
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex ProviderSafeToolNamePattern =
        new("^[a-zA-Z0-9_-]{1,64}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Valida o nome da tool contra o padrão exigido pelos provedores.</summary>
    public static bool IsProviderSafeToolName(string? name)
        => !string.IsNullOrWhiteSpace(name) && ProviderSafeToolNamePattern.IsMatch(name!);

    /// <summary>
    /// Mescla as tools da base de conhecimento com as do agent removendo nomes
    /// repetidos: nome duplicado no payload do provedor é ambíguo (e provedores
    /// OpenAI recusam função repetida). Preserva a ordem e o primeiro vence — as
    /// tools da base de conhecimento têm prioridade sobre as do agent.
    /// </summary>
    public static List<LlmTool> MergeDistinctTools(IEnumerable<LlmTool>? primary, IEnumerable<LlmTool>? extra)
    {
        var merged = new List<LlmTool>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddAll(IEnumerable<LlmTool>? source)
        {
            if (source is null) return;
            foreach (var tool in source)
            {
                if (tool is null || string.IsNullOrWhiteSpace(tool.Name)) continue;
                if (!seen.Add(tool.Name)) continue;
                merged.Add(tool);
            }
        }

        AddAll(primary);
        AddAll(extra);
        return merged;
    }

    /// <summary>
    /// Aplica overrides configurados pelo administrador às descrições/instruções das ferramentas MCP.
    /// </summary>
    public static List<LlmTool> ApplyToolPromptOverrides(
        List<LlmTool> tools, IReadOnlyDictionary<string, string>? overrides)
    {
        if (tools.Count == 0 || overrides is null || overrides.Count == 0)
            return tools;

        var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in overrides)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                lookup[kv.Key.Trim()] = kv.Value.Trim();
        }
        if (lookup.Count == 0) return tools;

        return tools.Select(t =>
            lookup.TryGetValue(t.Name, out var custom)
                ? new LlmTool(t.Name, custom, t.Schema)
                : t).ToList();
    }

    public async Task RegisterAgentToolsAsync(Guid agentId, Guid siteId,
        List<AgentToolRegistration> tools, CancellationToken ct = default)
    {
        // Nome inválido não pode mais derrubar o chat: a tool é ignorada (e o
        // erro fica explícito no log) em vez de ir para o provedor.
        var invalidNames = tools.Where(t => !IsProviderSafeToolName(t.Name))
            .Select(t => t.Name ?? "<null>").ToList();
        if (invalidNames.Count > 0)
        {
            _logger.LogError(
                "[AgentTools] {Count} tool(s) ignoradas por nome inválido para o provedor (^[a-zA-Z0-9_-]{{1,64}}$): {Names}. Corrija no agente — um nome inválido derruba o turno inteiro.",
                invalidNames.Count, string.Join(", ", invalidNames));
        }

        var llmTools = tools.Where(t => IsProviderSafeToolName(t.Name)).Select(t =>
        {
            object schema;
            try
            {
                schema = JsonSerializer.Deserialize<object>(t.ParametersSchemaJson)!;
                schema = EnrichAgentToolSchema(t.Name, t.ParametersSchemaJson, schema);
                ValidateAgentToolSchema(t.Name, t.ParametersSchemaJson);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[AgentTools] Schema inválido para tool '{ToolName}' do AgentId={AgentId}: {Error}",
                    t.Name, agentId, ex.Message);
                schema = new { type = "object", properties = new { } };
            }

            var description = EnrichAgentToolDescription(t.Name, t.Description);
            return new LlmTool(t.Name, description, schema);
        }).ToList();

        var cacheKey = $"agent_tools_{agentId}";
        _cache.Set(cacheKey, llmTools, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = AiChatConstants.AgentToolsCacheTtl,
            Size = 1
        });
        _logger.LogInformation("[AgentTools] {Count} tools registradas para AgentId={AgentId}", llmTools.Count, agentId);

        // Governança: garante uma política GLOBAL para cada tool do agente para
        // que ela apareça na tela de settings e possa ser habilitada/desabilitada
        // por cliente/site/agente. Não sobrescreve políticas já existentes.
        try
        {
            await _policyRepository.EnsureGlobalPoliciesAsync(
                McpToolSources.Agent,
                llmTools.Select(t => (t.Name, (string?)t.Description)),
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AgentTools] Falha ao garantir policies globais das tools do agente (AgentId={AgentId})", agentId);
        }
    }

    public List<LlmTool>? GetCachedAgentTools(Guid agentId)
    {
        var cacheKey = $"agent_tools_{agentId}";
        return _cache.TryGetValue(cacheKey, out List<LlmTool>? tools) ? tools : null;
    }

    /// <summary>
    /// Tools do agente JÁ filtradas pelas políticas de escopo (enable/disable).
    /// A ausência de política significa "habilitada" (herança); uma política com
    /// IsEnabled=false no escopo (ou herdada de um nível superior) remove a tool
    /// da lista enviada ao LLM. Locked num nível superior impede a sobrescrita.
    /// </summary>
    public async Task<List<LlmTool>?> GetAgentToolsForScopeAsync(
        Guid agentId, Guid? clientId, Guid? siteId, CancellationToken ct = default)
    {
        var cached = GetCachedAgentTools(agentId);
        if (cached is null || cached.Count == 0)
            return cached;

        var policies = await _policyRepository.GetEffectivePoliciesAsync(clientId, siteId, agentId, ct);
        var disabled = policies
            .Where(p => !p.IsEnabled)
            .Select(p => p.ToolName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (disabled.Count == 0)
            return cached;

        var filtered = cached.Where(t => !disabled.Contains(t.Name)).ToList();
        if (filtered.Count != cached.Count)
        {
            _logger.LogInformation(
                "[AgentTools] {Removed} tool(s) do agente removidas por política de escopo (AgentId={AgentId})",
                cached.Count - filtered.Count, agentId);
        }

        return filtered;
    }

    /// <summary>Políticas efetivas dos escopos (usada para rate limit e timeout).</summary>
    public Task<IReadOnlyList<McpToolPolicy>> GetEffectivePoliciesAsync(
        Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) =>
        _policyRepository.GetEffectivePoliciesAsync(clientId, siteId, agentId, ct);

    // ── Schema Enrichment ────────────────────────────────────────────────────

    public static object EnrichAgentToolSchema(string toolName, string rawSchemaJson, object parsedSchema)
    {
        if (toolName is not ("search_packages" or "install_package" or "ask_user" or "create_ticket"))
            return parsedSchema;

        try
        {
            using var doc = JsonDocument.Parse(rawSchemaJson);
            var root = doc.RootElement;

            var hasRequired = root.TryGetProperty("required", out var requiredEl);
            var requiredList = hasRequired && requiredEl.ValueKind == JsonValueKind.Array
                ? requiredEl.EnumerateArray().Select(e => e.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var missingRequired = toolName switch
            {
                "search_packages" => !requiredList.Contains("query"),
                "install_package" => !requiredList.Contains("id"),
                "ask_user" => !requiredList.Contains("question"),
                "create_ticket" => !requiredList.Contains("title") || !requiredList.Contains("description"),
                _ => false
            };

            if (!missingRequired) return parsedSchema;

            var enrichedJson = new Dictionary<string, object> { ["type"] = "object" };

            if (root.TryGetProperty("properties", out var props))
                enrichedJson["properties"] = JsonSerializer.Deserialize<object>(props.GetRawText())!;

            if (root.TryGetProperty("additionalProperties", out var ap))
                enrichedJson["additionalProperties"] = ap.ValueKind == JsonValueKind.False ? false : true;

            var newRequired = new List<string>(requiredList);
            var toAdd = toolName switch
            {
                "search_packages" => new[] { "query" },
                "install_package" => new[] { "id" },
                "ask_user" => new[] { "question" },
                "create_ticket" => new[] { "title", "description", "departmentId" },
                _ => Array.Empty<string>()
            };
            foreach (var r in toAdd)
                if (!newRequired.Contains(r, StringComparer.OrdinalIgnoreCase))
                    newRequired.Add(r);

            enrichedJson["required"] = newRequired;
            return enrichedJson;
        }
        catch { return parsedSchema; }
    }

    public void ValidateAgentToolSchema(string toolName, string rawSchemaJson)
    {
        if (toolName is not ("search_packages" or "install_package" or "ask_user" or "create_ticket"))
            return;

        try
        {
            using var doc = JsonDocument.Parse(rawSchemaJson);
            var root = doc.RootElement;

            if (!root.TryGetProperty("required", out var requiredEl) || requiredEl.ValueKind != JsonValueKind.Array)
            {
                _logger.LogWarning("[AgentTools] Tool '{ToolName}' registrada sem campo 'required' no schema. Schema: {Schema}",
                    toolName, rawSchemaJson[..Math.Min(rawSchemaJson.Length, 200)]);
                return;
            }

            var requiredFields = requiredEl.EnumerateArray().Select(e => e.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var expected = toolName switch
            {
                "search_packages" => new[] { "query" },
                "install_package" => new[] { "id" },
                "ask_user" => new[] { "question" },
                "create_ticket" => new[] { "title", "description" },
                _ => Array.Empty<string>()
            };

            if (!expected.Any(e => requiredFields.Contains(e)))
            {
                _logger.LogWarning("[AgentTools] Tool '{ToolName}' sem campos obrigatórios relevantes. Esperado: {Expected}. Atual: {Actual}",
                    toolName, string.Join(", ", expected), string.Join(", ", requiredFields));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AgentTools] Erro ao validar schema da tool '{ToolName}'", toolName);
        }
    }

    // ── Description Enrichment ───────────────────────────────────────────────

    public static string EnrichAgentToolDescription(string toolName, string originalDescription)
    {
        var enrichment = toolName switch
        {
            "software" => "Gerencia aplicativos e pacotes winget. Para buscar softwares use action='search' com 'query'; para instalar/atualizar/desinstalar obtenha o 'id' exato antes via action='search' ou 'list_installed'.",

            "search_packages" => "Busca softwares e aplicativos disponíveis para instalação nos repositórios do RMM. Use APENAS quando o usuário solicitar instalar, atualizar ou buscar informações sobre programas (ex: 'Quero o Firefox', 'Tem Adobe?'). NÃO use esta ferramenta para buscar scripts de automação, configurações de rede, status de hardware ou logs de eventos. O parâmetro 'query' é OBRIGATÓRIO e deve conter o nome ou parte do nome do software (ex: 'chrome', 'office 365', 'adobe'). NUNCA envie query vazia. Se o usuário não especificou qual software, pergunte antes de chamar a ferramenta.",

            "install_package" => "Instala um programa no computador do usuário. PRÉ-REQUISITO: você DEVE ter obtido o 'id' exato da ferramenta 'search_packages' ANTES de chamar esta função. NUNCA invente ou adivinhe um ID — se ainda não tem o ID, chame 'search_packages' primeiro. NÃO use para desinstalar, atualizar ou reparar programas — apenas para instalação limpa. Aguarde a confirmação do usuário antes de instalar.",

            "ask_user" => "Faz uma pergunta ao usuário quando você precisar de mais informações para prosseguir. Use APENAS como último recurso, quando a informação necessária NÃO estiver disponível no histórico da conversa. NÃO use para perguntar o que o usuário já disse ou para iniciar conversa. O parâmetro 'question' é OBRIGATÓRIO e deve ser uma pergunta clara e contextualizada (ex: 'Qual versão do Office você precisa: 2019, 2021 ou Microsoft 365?'). NUNCA envie question vazia.",

            "list_ticket_templates" => "Lista os templates (modelos) de abertura de chamado disponíveis para esta máquina/cliente, incluindo os campos personalizados de cada um (tipo, obrigatório, opções, máscara). Use SEMPRE antes de abrir um chamado: se houver templates, apresente as opções ao usuário (preferencialmente renderizando um formulário A2UI); se não houver, siga o fluxo normal de create_ticket.",

            "list_tickets" => "Lista os chamados vinculados a esta máquina em formato resumido (id, title, description curta, category, priority, workflowStateId, isOpen, createdAt, closedAt), com os ABERTOS primeiro e os contadores total/openCount/returned/truncated. Chame SEMPRE antes de create_ticket para verificar se já existe chamado ABERTO (isOpen=true, equivalente a ClosedAt nulo) sobre o MESMO assunto e evitar chamado duplicado. Se existir, NÃO abra duplicata: informe o usuário e ofereça complementar o chamado existente com add_ticket_comment. Se truncated=true, existem chamados fora do recorte — não conclua que não há duplicata sem considerar isso. Use get_ticket_details(ticketId) para o texto completo. Use também quando o usuário perguntar quais chamados ele tem.",

            "create_ticket" => "Abre um chamado de suporte técnico. PRÉ-REQUISITO ANTIDUPLICIDADE: antes de abrir, chame list_tickets e confirme que NÃO existe chamado aberto (ClosedAt nulo) sobre o mesmo assunto; se existir, ofereça add_ticket_comment no existente. Parâmetros obrigatórios: title, description, departmentId (obtido via list_departments). Parâmetros opcionais: priority (inteiro: 1=Baixa, 2=Média, 3=Alta, 4=Crítica), category, templateId, answers e customFields. NUNCA envie parâmetros vazios.",

            _ => null
        };

        if (enrichment == null) return originalDescription;
        if (originalDescription.Length > 60)
            return enrichment + " — " + originalDescription;
        return enrichment;
    }

    public static string FormatAgentToolsDescription(List<LlmTool> tools)
    {
        var sb = new StringBuilder();
        sb.AppendLine("O agente possui as seguintes ferramentas que podem ser usadas via function calling:");
        var hasCreateTicket = false;
        var hasSearchPackages = false;
        var hasInstallPackage = false;
        var hasAskUser = false;
        var hasTicketTemplates = false;
        var hasListTickets = false;

        foreach (var tool in tools)
        {
            var desc = tool.Description;
            var firstLine = desc.Split('\n', '\r')[0];
            if (firstLine.Length > 120) firstLine = firstLine[..117] + "...";
            sb.AppendLine($"- `{tool.Name}`: {firstLine}");

            if (tool.Name == "create_ticket") hasCreateTicket = true;
            if (tool.Name == "search_packages") hasSearchPackages = true;
            if (tool.Name == "install_package") hasInstallPackage = true;
            if (tool.Name == "ask_user") hasAskUser = true;
            if (tool.Name == "list_ticket_templates") hasTicketTemplates = true;
            if (tool.Name == "list_tickets") hasListTickets = true;
        }
        sb.AppendLine();

        if (hasSearchPackages)
            sb.AppendLine(" `search_packages`: use APENAS para buscar softwares para instalação. NÃO use para scripts, configurações ou hardware. O parâmetro `query` é OBRIGATÓRIO — extraia o nome do programa da mensagem do usuário. Ex: 'Quero instalar o Adobe Acrobat' → query='Adobe Acrobat'. Query vazia causa falha.");

        if (hasInstallPackage)
        {
            sb.AppendLine(" `install_package`: REQUER que `search_packages` tenha sido chamada primeiro para obter o `id`. NUNCA invente um ID — se não tem o ID, execute `search_packages` antes. SEMPRE aguarde a confirmação do usuário antes de instalar.");
            sb.AppendLine("    NÃO use `install_package` para desinstalar, atualizar ou reparar — apenas para instalação limpa.");
        }

        if (hasAskUser)
            sb.AppendLine(" `ask_user`: use APENAS como último recurso, quando a informação NÃO está no histórico. O parâmetro `question` é OBRIGATÓRIO — SEMPRE preencha com uma pergunta clara e contextualizada.");

        if (hasTicketTemplates)
            sb.AppendLine(" `list_ticket_templates`: use ANTES de abrir um chamado para conhecer os modelos disponíveis. Se houver modelos, apresente as opções (A2UI ou ask_user) e use o escolhido em `create_ticket` via `templateId`; preencha `customFields` com os valores informados.");

        if (hasListTickets)
            sb.AppendLine(" `list_tickets`: lista os chamados da máquina (abertos e encerrados, com `ClosedAt`). OBRIGATÓRIO antes de `create_ticket`: se já houver chamado ABERTO (`ClosedAt` nulo) sobre o mesmo assunto, NÃO abra duplicata — avise o usuário e ofereça `add_ticket_comment` no chamado existente.");

        if (hasCreateTicket)
        {
            sb.AppendLine(" `create_ticket`: use APENAS quando esgotou as tentativas de solução OU o usuário pediu explicitamente. ANTES de abrir, confirme com `list_tickets` que não existe chamado aberto sobre o mesmo assunto (sem duplicidade). Preencha title, description, category e priority baseado no que foi discutido. Só execute APÓS confirmação do usuário. Quando um template foi escolhido, envie `templateId` e `customFields`.");
            // Departamento é obrigatório na API: sem ele o chamado nasce sem
            // responsável/perfil (SLA), então a IA precisa escolher ou perguntar.
            sb.AppendLine(" `create_ticket` EXIGE `departmentId` (obrigatório). Antes de abrir, chame `list_departments` e escolha o departamento que melhor se enquadra no relato; se não conseguir decidir, use `ask_user` mostrando os departamentos e só abra após a resposta.");
        }

        sb.AppendLine();
        sb.AppendLine("Use estas ferramentas quando o usuário solicitar ações relacionadas. Sempre preencha todos os parâmetros obrigatórios com os valores fornecidos pelo usuário.");
        return sb.ToString();
    }

    // ── Error Wrapping ───────────────────────────────────────────────────────

    public static string WrapAgentToolError(string rawResult, string toolName)
    {
        // B10: contrato estruturado com o agent — resultados são JSON e erros
        // vêm como {"error":"..."}. Se o resultado é um objeto JSON, respeita
        // como veio (as heurísticas de substring abaixo ficam apenas para
        // agents LEGADOS que devolvem texto cru).
        var trimmed = rawResult.TrimStart();
        if (trimmed.StartsWith("{"))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out _))
                {
                    // P2.9/P2.11 (PLANO_CORRECAO_CANAL_ADMIN_IPC.md §4): erro
                    // com retryable=false é DEFINITIVO. O texto original é
                    // preservado byte a byte (o agent já manda code/scope/detail
                    // e o prompt precisa desses campos), mas anexamos a
                    // orientação que proíbe o retry cego e o diagnóstico
                    // "servidor fora do ar" — sem isso o modelo aplicava o
                    // reflexo genérico "corrija e tente de novo" (3 × create_ticket
                    // no incidente de 2026-10-17).
                    return AppendNonRetryableGuidance(doc, trimmed);
                }
            }
            catch (JsonException) { } // JSON inválido: cai nas heurísticas
            return rawResult; // JSON válido sem "error" = resultado de sucesso
        }

        var lower = rawResult.ToLowerInvariant();

        if (lower.Contains("nao pode ser vazio") || lower.Contains("não pode ser vazio")
            || lower.Contains("cannot be empty") || lower.Contains("is required")
            || lower.Contains("é obrigatório") || lower.Contains("e obrigatorio")
            || lower.Contains("parameter") && lower.Contains("missing"))
        {
            var hint = GetEmptyArgHint(toolName);

            return JsonSerializer.Serialize(new { error = rawResult.Trim(), tool = toolName, hint });
        }

        if (rawResult.Length < 100 && (lower.Contains("erro") || lower.Contains("error") || lower.Contains("falha") || lower.Contains("fail")))
        {
            return JsonSerializer.Serialize(new { error = rawResult.Trim(), tool = toolName, hint = "A ferramenta retornou erro. Analise a mensagem de erro e corrija o problema antes de tentar novamente." });
        }

        return rawResult;
    }

    // ── P2.9/P2.11: erro LOCAL de gravação do agente (não-retentável) ───────

    /// <summary>
    /// Resultado do reconhecimento do envelope de erro do agent.
    /// <paramref name="IsLocalAgentFailure"/> marca falha NA MÁQUINA DO AGENTE;
    /// <paramref name="Retryable"/> é <c>false</c> quando repetir a chamada é inútil.
    /// </summary>
    public readonly record struct AgentToolErrorInfo(
        bool IsLocalAgentFailure,
        bool NonRetryable,
        string? Code,
        string? Scope,
        bool Retryable);

    /// <summary>
    /// Lê o envelope estruturado <c>{"error":{"code","scope","retryable","detail"}}</c>
    /// produzido pelo agente (P2.9). Erro em texto cru (agents LEGADOS, que
    /// mandam <c>{"error":"..."}</c>) devolve <c>default</c> — nenhuma heurística
    /// de texto aqui: a decisão de abortar o retry não pode sair de substring.
    /// </summary>
    public static AgentToolErrorInfo InspectAgentToolError(string? rawResult)
    {
        if (string.IsNullOrWhiteSpace(rawResult)) return default;
        var trimmed = rawResult.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '{') return default;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return InspectAgentToolError(doc.RootElement);
        }
        catch (JsonException) { return default; }
    }

    /// <summary>Variante sobre um elemento já parseado (evita re-parse no WrapAgentToolError).</summary>
    public static AgentToolErrorInfo InspectAgentToolError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return default;
        if (!root.TryGetProperty("error", out var err) || err.ValueKind != JsonValueKind.Object) return default;

        var code = err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var scope = err.TryGetProperty("scope", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        // Ausente = tratado como retentável (conservador): só um retryable=false
        // EXPLÍCITO bloqueia o retry.
        var retryable = !(err.TryGetProperty("retryable", out var r) && r.ValueKind == JsonValueKind.False);
        if (retryable && err.TryGetProperty("retryable", out var r2) && r2.ValueKind == JsonValueKind.True) retryable = true;

        var isLocal = string.Equals(scope, AiChatHelpers.LocalAgentErrorScope, StringComparison.OrdinalIgnoreCase);
        return new AgentToolErrorInfo(isLocal, isLocal && !retryable, code, scope, retryable);
    }

    /// <summary>
    /// Reconhece falha LOCAL não-retentável de gravação — a condição que abre o
    /// circuit breaker do servidor (P2.11).
    /// </summary>
    public static bool IsNonRetryableLocalAgentWrite(string? rawResult)
        => InspectAgentToolError(rawResult).NonRetryable;

    /// <summary>
    /// Preserva o envelope do agent e acrescenta a orientação de tratamento
    /// para erros <c>retryable=false</c>. O objeto "error" original NÃO é
    /// alterado (code/scope/detail são contrato com o prompt e com os
    /// testes); a orientação entra em um campo irmão.
    /// </summary>
    private static string AppendNonRetryableGuidance(JsonDocument doc, string trimmed)
    {
        var info = InspectAgentToolError(doc.RootElement);
        if (!info.NonRetryable) return trimmed; // retentável ou sem envelope: intacto

        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject())
                    prop.WriteTo(writer);
                writer.WriteBoolean("retryable", false);
                writer.WriteString("hint", AiChatHelpers.LocalAgentWriteUnavailableNote);
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (Exception)
        {
            // Nunca falhar o turno por causa do enriquecimento: o envelope
            // original já carrega code/scope/retryable suficientes.
            return trimmed;
        }
    }

    // ── B11: extração XML com balanceamento de chaves ──────────────────────

    public sealed record BalancedXmlToolCall(string FullMatch, string ToolName, string ArgumentsJson);

    /// <summary>
    /// Encontra chamadas <toolname>{json}</toolname> no texto extraindo o JSON
    /// com contagem balanceada de chaves (respeitando strings). Substitui a
    /// regex XmlToolCallRegex, que não suportava objetos/arrays aninhados.
    /// </summary>
    internal static List<BalancedXmlToolCall> ExtractBalancedXmlToolCalls(string content)
    {
        var calls = new List<BalancedXmlToolCall>();
        var openIdx = content.IndexOf('<');
        while (openIdx >= 0 && openIdx < content.Length - 1)
        {
            var closeName = content.IndexOf('>', openIdx + 1);
            if (closeName < 0) break;
            var toolName = content.Substring(openIdx + 1, closeName - openIdx - 1).Trim();
            if (toolName.Length == 0 || toolName.Contains('<') || toolName.Contains(' '))
            {
                openIdx = content.IndexOf('<', openIdx + 1);
                continue;
            }

            // Procura o primeiro '{' após a tag de abertura
            var jsonStart = content.IndexOf('{', closeName + 1);
            var closingTag = "</" + toolName + ">";
            var tagEnd = content.IndexOf(closingTag, closeName + 1, StringComparison.OrdinalIgnoreCase);
            if (jsonStart < 0 || tagEnd < 0 || jsonStart > tagEnd)
            {
                openIdx = content.IndexOf('<', openIdx + 1);
                continue;
            }

            // Scanner balanceado de chaves (string-aware)
            var depth = 0; var inStr = false; var esc = false; var jsonEnd = -1;
            for (var i = jsonStart; i < tagEnd; i++)
            {
                var c = content[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) { jsonEnd = i; break; }
                }
            }

            if (jsonEnd > 0)
            {
                var fullEnd = Math.Min(content.Length, tagEnd + closingTag.Length);
                var full = content[openIdx..fullEnd];
                calls.Add(new BalancedXmlToolCall(full, toolName, content.Substring(jsonStart, jsonEnd - jsonStart + 1)));
                openIdx = fullEnd;
            }
            else
            {
                openIdx = content.IndexOf('<', openIdx + 1);
            }
        }
        return calls;
    }

    // ── Argument Validation ──────────────────────────────────────────────────

    /// <summary>
    /// HeurÃ­stica de parÃ¢metros obrigatÃ³rios por nome de tool, usada somente
    /// quando o schema registrado da tool nÃ£o estÃ¡ disponÃ­vel no servidor.
    /// </summary>
    private static readonly Dictionary<string, string[]> CriticalToolProps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["search_packages"] = ["query"],
        ["ask_user"] = ["question"],
        ["create_ticket"] = ["title", "description"],
        ["install_package"] = ["id"],
    };

    public static (bool IsValid, string? ErrorJson) ValidateAgentToolArguments(string toolName, string argumentsJson)
        => ValidateAgentToolArguments(toolName, argumentsJson, schema: null);

    /// <summary>
    /// B17: validaÃ§Ã£o agnÃ³stica de modelo. A regra antiga rejeitava "{}" para
    /// TODA tool (exceto list_ticket_templates), o que reprovava tools sem
    /// parÃ¢metros (get_pending_updates, get_package_actions, ...) e fazia o
    /// modelo repetir a chamada atÃ© o orquestrador cair no fallback seco.
    /// Agora usa o schema registrado (required) quando disponÃ­vel; sem schema,
    /// exige apenas os parÃ¢metros das tools conhecidamente obrigatÃ³rias.
    /// </summary>
    public static (bool IsValid, string? ErrorJson) ValidateAgentToolArguments(string toolName, string argumentsJson, object? schema)
    {
        var normalized = NormalizeToolArguments(argumentsJson);
        if (normalized is null)
        {
            return (false, JsonSerializer.Serialize(new
            {
                error = "JSON invalido nos argumentos",
                tool = toolName,
                hint = "Corrija a formataÃ§Ã£o JSON dos argumentos."
            }));
        }

        var required = ExtractRequiredParams(schema);
        if (required is null && CriticalToolProps.TryGetValue(toolName, out var hardcoded))
            required = hardcoded;
        required ??= [];

        foreach (var propName in required)
        {
            if (!normalized.TryGetValue(propName, out var value) || value is null
                || (value is string s && string.IsNullOrWhiteSpace(s)))
            {
                var errorMsg = propName switch
                {
                    "query" => "query nao pode ser vazia â€” extraia o nome do programa da mensagem do usuario",
                    "question" => "question nao pode ser vazia â€” formule uma pergunta baseada no contexto",
                    "title" => "title nao pode ser vazio â€” extraia do historico da conversa",
                    "description" => "description nao pode ser vazio â€” extraia do historico da conversa",
                    "id" => "id nao pode ser vazio",
                    _ => $"parametro obrigatorio '{propName}' nao preenchido"
                };
                return (false, JsonSerializer.Serialize(new { error = errorMsg, tool = toolName, hint = GetEmptyArgHintAscii(toolName) }));
            }
        }

        return (true, null);
    }

    /// <summary>
    /// Normaliza argumentos de tool para um dicionÃ¡rio plano. Tolera as
    /// variaÃ§Ãµes comuns entre modelos/providers: null/vazio, "{}", wrapper de
    /// chave vazia {"": {...}} (visto em produÃ§Ã£o), JSON duplamente codificado
    /// como string e vÃ­rgula final. Retorna null se nÃ£o for objeto JSON vÃ¡lido.
    /// </summary>
    private static Dictionary<string, object?>? NormalizeToolArguments(string? argumentsJson)
    {
        var text = argumentsJson?.Trim();
        if (string.IsNullOrEmpty(text) || text == "null")
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        // JSON duplamente codificado ("{\"query\":\"x\"}").
        if (text[0] == '"')
        {
            try { text = JsonSerializer.Deserialize<string>(text)?.Trim(); } catch { /* segue */ }
            if (string.IsNullOrEmpty(text))
                return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }

        // VÃ­rgula final antes de } / ] (comum em modelos pequenos).
        text = System.Text.RegularExpressions.Regex.Replace(text, @",\s*}", "}");
        text = System.Text.RegularExpressions.Regex.Replace(text, @",\s*]", "]");

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            // Alguns clientes embrulham os args em {"": { ... }}.
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("", out var inner) && inner.ValueKind == JsonValueKind.Object)
                root = inner;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in root.EnumerateObject())
            {
                result[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => prop.Value.GetRawText()
                };
            }
            return result;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Extrai a lista de parÃ¢metros obrigatÃ³rios do schema registrado da tool.
    /// Retorna null quando o schema nÃ£o Ã© reconhecido (cai no fallback heurÃ­stico).
    /// </summary>
    private static string[]? ExtractRequiredParams(object? schema)
    {
        if (schema is null) return null;
        try
        {
            // SerializeToElement cobre qualquer forma que o schema assuma em
            // runtime: JsonElement, JsonNode, Dictionary<string,object>,
            // Dictionary<string,JsonElement>, anonymous types, etc. Antes, tipos
            // não reconhecidos caíam silenciosamente na heurística hardcoded e a
            // validação por schema ficava inefetiva.
            JsonElement el = schema as JsonElement? ?? JsonSerializer.SerializeToElement(schema);
            return RequiredFromJson(el);
        }
        catch { return null; }
    }

    private static string[] RequiredFromJson(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return [];
        if (!el.TryGetProperty("required", out var req) || req.ValueKind != JsonValueKind.Array) return [];
        return req.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
    }

    // ── XML Tool Call Fallback ───────────────────────────────────────────────

    public async Task<(string Content, int NextSeq)> ParseAndExecuteXmlToolCallsAsync(
        string content, List<LlmTool> availableTools,
        Guid scopeClientId, Guid scopeSiteId, Guid agentId,
        AIIntegrationSettings aiSettings, Guid? departmentId,
        List<LlmMessage> llmMessages, List<AiChatMessage> toolMessagesToPersist,
        Guid sessionId, int nextSeq, string traceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(content)) return (content, nextSeq);

        // Diagnóstico: detecta marcação DSML nativa do modelo que tenha sobrado
        // no output (invokes válidos já são recuperados no stream via
        // AiChatDsmlToolCallRecovery; o restante é sanitizado pelo AiChatLeakSanitizer).
        if (DsmlDiagnosticRegex.IsMatch(content))
        {
            _logger.LogWarning("[{TraceId}] Marcação DSML nativa detectada no output do LLM (tool calls emitidas como texto). " +
                "Verifique o System Prompt / modelo — o ideal é que o modelo use function call nativa. " +
                "O conteúdo será sanitizado pelo AiChatLeakSanitizer.", traceId);
        }

        // B11: extração com balanceamento de chaves (string-aware) — a regex
        // antiga \{[^}]*\} falhava em argumentos com objetos/arrays aninhados.
        var matches = ExtractBalancedXmlToolCalls(content);
        if (matches.Count == 0) return (content, nextSeq);

        var knownToolNames = availableTools.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = content;
        var executedCount = 0;

        foreach (var match in matches)
        {
            var rawToolName = match.ToolName;
            var argsJson = match.ArgumentsJson;

            var toolName = XmlToolAliases.TryGetValue(rawToolName, out var resolved) ? resolved : rawToolName;

            if (!knownToolNames.Contains(toolName))
            {
                _logger.LogDebug("[{TraceId}] XML tool call ignorada (tool desconhecida): {ToolName}", traceId, toolName);
                continue;
            }

            _logger.LogInformation("[{TraceId}] XML tool call detectada: {ToolName} args={Args}", traceId, toolName, argsJson);

            try
            {
                var toolResult = await _mcpToolExecutor.ExecuteAsync(toolName, argsJson, scopeClientId, scopeSiteId, agentId, aiSettings, null, departmentId, sessionId, ct);
                var toolCallId = $"xml_{Guid.NewGuid():N}";

                llmMessages.Add(new LlmMessage("assistant", string.Empty));
                llmMessages.Add(new LlmMessage("tool", toolResult, toolCallId, toolName));

                toolMessagesToPersist.Add(new AiChatMessage
                {
                    Id = Guid.NewGuid(),
                    SessionId = sessionId,
                    SequenceNumber = nextSeq++,
                    Role = "tool",
                    Content = toolResult,
                    ToolCallId = toolCallId,
                    ToolName = toolName,
                    CreatedAt = DateTime.UtcNow,
                    TraceId = traceId
                });

                _logger.LogDebug("[{TraceId}] XML tool '{ToolName}' executada com sucesso", traceId, toolName);
                executedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[{TraceId}] XML tool '{ToolName}' falhou", traceId, toolName);
            }

            result = result.Replace(match.FullMatch, string.Empty);
        }

        if (executedCount > 0)
            _logger.LogInformation("[{TraceId}] {Count} XML tool(s) executadas e removidas do output", traceId, executedCount);

        return (result, nextSeq);
    }

    // ── History Reconstruction ───────────────────────────────────────────────

    public static List<LlmAssistantToolCall>? ParseToolCallsFromJson(string? toolCallsJson)
    {
        if (string.IsNullOrWhiteSpace(toolCallsJson)) return null;

        try
        {
            using var doc = JsonDocument.Parse(toolCallsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array) return null;

            var result = new List<LlmAssistantToolCall>();
            foreach (var item in root.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString()! : string.Empty;
                var name = item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String ? nameProp.GetString()! : string.Empty;
                // B12: formato único de arguments = STRING JSON (padrão OpenAI).
                // Aceita objeto (serializa), string (valida) e normaliza inválido
                // para "{}" em vez de propagar JSON quebrado ao provedor.
                string args;
                if (item.TryGetProperty("arguments", out var argsProp))
                {
                    if (argsProp.ValueKind == JsonValueKind.String)
                    {
                        var raw = argsProp.GetString();
                        if (string.IsNullOrWhiteSpace(raw)) raw = "{}";
                        else if (raw.TrimStart().StartsWith("{"))
                        {
                            try { using var v = JsonDocument.Parse(raw); }
                            catch (JsonException) { raw = "{}"; } // argumento inválido normalizado
                        }
                        args = raw;
                    }
                    else
                    {
                        args = argsProp.GetRawText(); // objeto → string JSON
                    }
                }
                else
                {
                    args = "{}";
                }
                result.Add(new LlmAssistantToolCall(id, name, args));
            }
            return result.Count > 0 ? result : null;
        }
        catch { return null; }
    }

    public static List<LlmMessage> BuildLlmMessagesFromHistory(List<AiChatMessage> history)
    {
        // O corte de histórico (GetRecentBySessionAsync: últimas N por
        // SequenceNumber) pode cair no MEIO de um grupo de tool calls. O payload
        // passava a ter function_call_output SEM o function_call que o declarou
        // -> provedor 400 "No function call found for function call output with
        // call_id '...'" (o status real é 400; o cliente pode exibir 500): o chat
        // só voltava a funcionar "limpando o chat" (sessão nova, janela nunca
        // cortada no meio do grupo).
        // A normalização roda no ponto ÚNICO onde histórico vira mensagens LLM,
        // então vale para os 3 consumidores (sync, stream e multi-round).
        //
        // FIX-2 (P0): este ponto é o HISTÓRICO, não o payload final. O multi-round
        // ANEXA os tool results do round DEPOIS desta normalização
        // (AiChatStreamingOrchestrator:1128), então uma declaração cujas respostas
        // ainda não existem no histórico era "não resolvida" e o normalizador a
        // rebaixava a TEXTO PURO — a declaração desaparecia do payload e as
        // respostas anexadas em seguida viravam órfãs (400 "No function call
        // found..." do meta/muse-ember). O normalizador continua sendo a rede de
        // segurança; o que não pode é ele APAGAR uma declaração que o round
        // corrente ainda vai responder. Aqui a declaração é preservada (o
        // pareamento é responsabilidade do payload final, ver
        // NormalizeToolCallPairs e OpenAiProvider.BuildOpenAiMessages), mas as
        // respostas ÓRFÃS do histórico continuam sendo descartadas.
        var source = history.Select(m => new OrderedLlmMessage(
            m.SequenceNumber,
            new LlmMessage(m.Role, m.Content, m.ToolCallId, m.ToolName, ParseToolCallsFromJson(m.ToolCallsJson))))
            .ToList();

        var declaredAnywhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in source)
            if (entry.Message.Role == "assistant" && entry.Message.ToolCalls is { Count: > 0 })
                foreach (var call in entry.Message.ToolCalls)
                    if (!string.IsNullOrWhiteSpace(call.Id)) declaredAnywhere.Add(call.Id);

        var kept = source.Where(entry =>
            entry.Message.Role != "tool"
            || string.IsNullOrWhiteSpace(entry.Message.ToolCallId)
            || declaredAnywhere.Contains(entry.Message.ToolCallId!))
            .ToList();

        // O normalizador REBAIXA a texto puro toda declaração sem todas as
        // respostas — é a decisão certa para o PAYLOAD FINAL, mas errada aqui:
        // no multi-round as respostas do round corrente ainda não existem no
        // histórico e são anexadas depois (AiChatStreamingOrchestrator:1128).
        // Preserva-se apenas a ÚLTIMA declaração (a do round em aberto): é ela
        // que absorve os tool results anexados. As declarações ANTERIORES
        // continuam sob a regra estrita (uma declaração antiga sem resposta é
        // histórico inconsistente e não pode ir ao provedor).
        var lastDeclarerIndex = -1;
        for (var i = 0; i < kept.Count; i++)
            if (kept[i].Message.Role == "assistant" && kept[i].Message.ToolCalls is { Count: > 0 })
                lastDeclarerIndex = i;

        // A ÚLTIMA declaração é o round em ABERTO quando ainda não tem resposta
        // no histórico: o multi-round anexa essas respostas logo depois
        // (AiChatStreamingOrchestrator:1128). O normalizador rebaixaria essa
        // declaração a texto puro (não resolvida) e as respostas anexadas
        // ficariam órfãs — o 400 de produção.
        var openDeclarer = (OrderedLlmMessage?)null;
        if (lastDeclarerIndex >= 0)
        {
            var decl = kept[lastDeclarerIndex].Message;
            var declIds = decl.ToolCalls!.Select(c => c.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id)).ToList();

            // "Respondida" = existe resposta (ToolCallId) para QUALQUER call_id da
            // declaração — mesma definição do normalizador.
            var answered = declIds.Any(id => kept.Any(e =>
                !string.IsNullOrWhiteSpace(e.Message.ToolCallId)
                && string.Equals(e.Message.ToolCallId, id, StringComparison.OrdinalIgnoreCase)));

            if (!answered)
            {
                openDeclarer = kept[lastDeclarerIndex];
                kept.RemoveAt(lastDeclarerIndex);
            }
        }

        var normalized = NormalizeToolCallPairs(kept);

        // Reinsere a declaração em ABERTO no fim (é a última do histórico) para
        // que as respostas anexadas pelo orquestrador tenham declarer.
        if (openDeclarer is { } open) normalized.Add(open.Message);

        return normalized;
    }

    /// <summary>Mensagem LLM + SequenceNumber: mantém a ordenação do histórico determinística.</summary>
    internal readonly record struct OrderedLlmMessage(long SequenceNumber, LlmMessage Message);

    /// <summary>
    /// Diagnóstico do descarte de respostas órfãs. O gancho é AsyncLocal para o
    /// método estático registrar sem alterar assinatura nem vazar estado entre
    /// requests concorrentes (o provider o preenche com o ILogger do escopo).
    /// Antes o descarte era SILENCIOSO e foi preciso reconstruí-lo a partir do
    /// journal de produção para achar o 400 de 2026-11-12.
    /// </summary>
    internal static readonly AsyncLocal<Action<IReadOnlyList<string>>?> OrphanDropLogger = new();

    /// <summary>
    /// Mesmo invariante aplicado diretamente às mensagens LLM (usado pelos
    /// consumidores que já têm <see cref="LlmMessage"/> em memória — o
    /// multi-round não reescreve o histórico, só acrescenta tool results).
    /// </summary>
    public static List<LlmMessage> NormalizeToolCallPairs(List<LlmMessage> messages)
        => NormalizeToolCallPairs(messages.Select(
            (m, index) => new OrderedLlmMessage(index, m)));

    /// <summary>
    /// Garante o invariante exigido pelos provedores OpenAI-compatible:
    /// <list type="bullet">
    /// <item>toda mensagem <c>role='tool'</c> tem, ANTES dela no mesmo payload, o
    /// assistant que declarou aquele <c>call_id</c>; e</item>
    /// <item>todo <c>call_id</c> declarado por um assistant tem exatamente UMA
    /// resposta <c>role='tool'</c>.</item>
    /// </list>
    /// <para>
    /// Nada de conteúdo inventado: a resposta órfã é DESCARTADA (um tool result
    /// sintético mentiria para o modelo) e um assistant que declara calls sem
    /// todas as respostas volta como TEXTO PURO — assim o payload nunca carrega
    /// function_call sem function_call_output nem o inverso. Uma declaração
    /// completa que ficaria como ÚLTIMA mensagem (função sem resposta no fim)
    /// também é removida.
    /// </para>
    /// </summary>
    internal static List<LlmMessage> NormalizeToolCallPairs(IEnumerable<OrderedLlmMessage> ordered)
    {
        var source = ordered.OrderBy(m => m.SequenceNumber).Select(m => m.Message).ToList();
        if (source.Count == 0) return source;

        // Dois conceitos, com semânticas diferentes:
        //   DECLARER = assistant com tool_calls. Obriga o payload a conter,
        //              DEPOIS dele, exatamente uma resposta por call_id.
        //   RESPOSTA = mensagem role='tool' OU mensagem com ToolCallId. O agente
        //              às vezes responde o ÚLTIMO call da cadeia numa mensagem
        //              assistant (o modelo repete o resultado como JSON e a linha
        //              recebe ToolCallId) — em produção foi exatamente assim na
        //              sessão 01a1cd68 (call_856c0949dcd0b375_2). O que o
        //              provedor exige é uma function_call_output por function_call,
        //              então qualquer linha com ToolCallId conta como resposta;
        //              ao ir ao payload ela é reescrita para role='tool' (única
        //              forma aceita).
        var declares = new List<HashSet<string>>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (source[i].Role == "assistant" && source[i].ToolCalls is { Count: > 0 })
                foreach (var call in source[i].ToolCalls!)
                    if (!string.IsNullOrWhiteSpace(call.Id)) ids.Add(call.Id);
            declares.Add(ids);
        }

        // Resposta = PRIMEIRA linha com ToolCallId daquele call_id; a dona é o
        // ÚLTIMO declarer ANTES dela (pareamento posicional, igual ao provedor).
        // Sem declarer antes -> órfã (a declaração ficou fora da janela).
        var declarerOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var answerOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < source.Count; i++)
        {
            var id = source[i].ToolCallId;
            if (string.IsNullOrWhiteSpace(id) || answerOf.ContainsKey(id!)) continue;

            var owner = -1;
            for (var j = i - 1; j >= 0; j--)
                if (declares[j].Contains(id!)) { owner = j; break; }
            if (owner < 0) continue; // órfã: nenhum assistant declara este call_id

            declarerOf[id!] = owner;
            answerOf[id!] = i;
        }

        var resolved = new bool[source.Count];
        for (var i = 0; i < source.Count; i++)
        {
            if (declares[i].Count == 0) continue;
            resolved[i] = declares[i].All(id => answerOf.TryGetValue(id, out var a) && a > i);
        }

        // Quando o declarer ORIGINAL de um call_id está fora da janela, a
        // resposta dele fica órfã. Se outro declarer anterior à resposta declara o MESMO
        // call_id, a resposta é reaproveitada para ele em vez de ser descartada.
        foreach (var pair in answerOf.ToList())
        {
            if (declarerOf[pair.Key] >= 0 && resolved[declarerOf[pair.Key]]) continue;
            for (var d = 0; d < pair.Value; d++)
            {
                if (!declares[d].Contains(pair.Key)) continue;
                declarerOf[pair.Key] = d;
                break;
            }
        }
        for (var i = 0; i < source.Count; i++)
        {
            if (declares[i].Count == 0) continue;
            resolved[i] = declares[i].All(id => answerOf.TryGetValue(id, out var a) && a > i);
        }

        var payload = new List<LlmMessage>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            var msg = source[i];
            var id = msg.ToolCallId;
            var isCanonicalAnswer = !string.IsNullOrWhiteSpace(id)
                && answerOf.TryGetValue(id!, out var answerIndex) && answerIndex == i;

            if (msg.Role == "tool")
            {
                // Respostas: só a canônica de um declarer resolvido (duplicatas e
                // órfãs saem — function_call_output sem function_call é 400).
                if (isCanonicalAnswer && declarerOf.TryGetValue(id!, out var owner) && resolved[owner])
                    payload.Add(msg);
                continue;
            }

            // assistant (declarer ou não) e demais papéis.
            if (isCanonicalAnswer)
            {
                // A resposta veio nesta linha (assistant com ToolCallId): vira
                // tool message para casar com o function_call — é a única forma
                // de function_call_output aceita pelo provedor. O dono é sempre
                // ANTERIOR a esta linha (escolhido assim no pareamento), então a
                // ordem exigida já está garantida.
                if (declarerOf.TryGetValue(id!, out var respOwner) && respOwner < i && resolved[respOwner])
                {
                    payload.Add(new LlmMessage("tool", msg.Content, id, msg.ToolName));
                    continue;
                }
                payload.Add(msg with { ToolCallId = null }); // texto puro: nunca output solto
                continue;
            }

            if (declares[i].Count > 0 && !resolved[i])
                msg = msg with { ToolCalls = null }; // function_call sem output é 400
            else if (!string.IsNullOrWhiteSpace(id))
                msg = msg with { ToolCallId = null }; // output solto: vira texto

            payload.Add(msg);
        }

        // FIX-2: o par final SÓ pode ser removido quando está INCOMPLETO.
        // O código anterior fazia:
        //   while (tail >= 0 && payload[tail].Role == "tool") tail--;   // PULA as respostas
        //   if (tail > 0 && ...ToolCalls...) { var hadResponse = tail + 1 < Count; payload.RemoveRange(tail, ...); }
        // O laço para ANTES da última linha não-tool, ou seja, "hadResponse" media
        // se existia QUALQUER linha depois do declarer — não se as respostas
        // estavam completas. Com o par final RESPONDIDO (caso normal!),
        // hadResponse era TRUE e o RemoveRange apagava declarer E respostas
        // válidas; com o par final incompleto, apagava o declarer e deixava as
        // respostas órfãs (o ramo !hadResponse era inalcançável). Os dois
        // resultados quebravam o provedor: 400 "No function call found for
        // function call output" / "Each function_call must have exactly one
        // matching function_call_output".
        // Correto: mantém o par final RESOLVIDO; se o declarer final estiver
        // incompleto, remove a declaração E as respostas dela.
        var tail = payload.Count - 1;
        while (tail >= 0 && payload[tail].Role == "tool") tail--;
        if (tail > 0 && payload[tail].Role == "assistant" && payload[tail].ToolCalls is { Count: > 0 })
        {
            var tailIds = new HashSet<string>(
                payload[tail].ToolCalls!.Select(c => c.Id).Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);

            // Respostas emitidas DEPOIS do declarer final (só tool rows, por
            // construção do laço acima).
            var answeredTailIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = tail + 1; i < payload.Count; i++)
                if (!string.IsNullOrWhiteSpace(payload[i].ToolCallId)) answeredTailIds.Add(payload[i].ToolCallId!);

            // Par final completo -> payload válido, nada a fazer.
            if (!tailIds.IsSubsetOf(answeredTailIds))
                payload.RemoveRange(tail, payload.Count - tail);
        }

        // Rede de segurança final do invariante (independente do caminho que
        // montou o payload): nenhuma tool message pode sobreviver sem o
        // declarer ANTES dela. O caso real é o consumidor que ANEXA tool
        // results DEPOIS da normalização (multi-round,
        // AiChatStreamingOrchestrator:1128) — a linha anexada não tem declarer
        // no payload e o provedor estrito recusa o round inteiro.
        var declaredAt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var droppedOrphans = new List<string>();
        for (var i = 0; i < payload.Count; i++)
        {
            var msg = payload[i];
            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                foreach (var call in msg.ToolCalls)
                    if (!string.IsNullOrWhiteSpace(call.Id)) declaredAt.Add(call.Id);
                continue;
            }
            if (msg.Role != "tool") continue;
            if (!string.IsNullOrWhiteSpace(msg.ToolCallId) && declaredAt.Contains(msg.ToolCallId!)) continue;

            droppedOrphans.Add(msg.ToolCallId ?? "(sem call_id)");
            payload.RemoveAt(i);
            i--;
        }

        if (droppedOrphans.Count > 0)
            OrphanDropLogger.Value?.Invoke(droppedOrphans);

        return payload;
    }
}
