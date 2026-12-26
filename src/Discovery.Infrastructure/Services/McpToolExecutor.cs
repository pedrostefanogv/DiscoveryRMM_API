using Discovery.Core.Configuration;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.AgentLabels.Commands;
using Discovery.Core.Cqrs.AgentLabels.Queries;
using Discovery.Core.Cqrs.Alerts.Queries;
using Discovery.Core.Cqrs.MonitoringEvents.Queries;
using Discovery.Core.Cqrs.Tickets.Commands;
using Discovery.Core.Cqrs.Tickets.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Mediator;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Registry e executor genérico de MCP tools autorizadas via mcp_tool_policies.
/// Substitui o KnowledgeMcpTool hardcoded — agora qualquer tool registrada na tabela
/// pode ser executada se autorizada.
/// </summary>
public interface IMcpToolExecutor
{
    /// <summary>
    /// Registra uma tool handler (invocado na inicialização).
    /// </summary>
    void RegisterHandler(string toolName, Func<McpToolCallContext, Task<string>> handler);

    /// <summary>
    /// Executa uma tool call validando a política do escopo.
    /// </summary>
    Task<string> ExecuteAsync(
        string toolName,
        string argumentsJson,
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        AIIntegrationSettings aiSettings,
        IReadOnlyCollection<Guid>? excludeArticleIds = null,
        Guid? departmentId = null,
        Guid? sessionId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Retorna a lista de LlmTool disponíveis para o escopo (para registro no LLM).
    /// </summary>
    Task<List<LlmTool>> GetAvailableToolsAsync(
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        CancellationToken ct = default);

    /// <summary>
    /// Catálogo das tools de SERVIDOR com handler registrado (nome + descrição).
    /// Usado pela tela de governança para listar o que pode ser habilitado.
    /// </summary>
    IReadOnlyList<(string Name, string Description)> GetServerCatalog();

    /// <summary>
    /// Indica se a tool/capacidade está HABILITADA no escopo (herança incluída).
    /// Ausência de política = habilitada (mesmo default da governança). Usado
    /// para gate de CAPACIDADES que não são tools executáveis — hoje a A2UI.
    /// </summary>
    Task<bool> IsToolEnabledAsync(
        string toolName,
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        CancellationToken ct = default);
}

public record McpToolCallContext(
    string ToolName,
    string ArgumentsJson,
    JsonDocument Arguments,
    Guid? ClientId,
    Guid? SiteId,
    Guid? AgentId,
    McpToolPolicy Policy,
    AIIntegrationSettings AiSettings,
    IReadOnlyCollection<Guid>? ExcludeArticleIds,
    Guid? DepartmentId,
    Guid? SessionId,
    CancellationToken CancellationToken);

public class McpToolExecutor : IMcpToolExecutor
{
    private readonly IMcpToolPolicyRepository _policyRepo;
    private readonly IKnowledgeMcpTool _knowledgeMcpTool;
    private readonly IKnowledgeListMcpTool _knowledgeListMcpTool;
    private readonly IAiChatMessageRepository _messageRepo;
    private readonly IMediator _mediator;
    private readonly ISensorReadService _sensorReadService;
    private readonly ISensorSeriesService _sensorSeriesService;
    private readonly ILogger<McpToolExecutor> _logger;

    // ATENÇÃO — NÃO INJETAR IMcpToolGovernance AQUI (regressão já vista):
    // McpToolGovernance depende de IMcpToolExecutor, então injetar a governança
    // neste construtor fecha o ciclo
    //   IMcpToolExecutor -> IMcpToolGovernance -> IMcpToolExecutor
    // e o Microsoft DI ESTOURA em runtime (InvalidOperationException, "A circular
    // dependency was detected") no primeiro request do chat — o default value do
    // parâmetro NÃO protege: o container só usa o default quando o serviço NÃO
    // está registrado, e IMcpToolGovernance está registrado no Program.cs.
    // Como o build e os testes unitários (que constroem à mão) passam normalmente,
    // o defeito só aparece em runtime: por isso o teto global é resolvido aqui via
    // IConfigurationResolver, que NÃO depende do executor (grafo acíclico).
    private readonly IConfigurationResolver? _configurationResolver;
    private readonly IRedisService? _redis;
    private readonly IMcpToolAuditService? _auditService;
    private readonly ITicketQueryService? _ticketQueryService;

    private readonly ConcurrentDictionary<string, Func<McpToolCallContext, Task<string>>> _handlers = new(StringComparer.OrdinalIgnoreCase);

    // Fallback local quando Redis não está conectado (janela fixa de 60s por chave,
    // sem Task.Delay fire-and-forget).
    private sealed class LocalRateBucket
    {
        public readonly object Lock = new();
        public int Count;
        public DateTime WindowStartUtc = DateTime.UtcNow;
    }

    private static readonly ConcurrentDictionary<string, LocalRateBucket> RateLimitBuckets = new(StringComparer.OrdinalIgnoreCase);

    public McpToolExecutor(
        IMcpToolPolicyRepository policyRepo,
        IKnowledgeMcpTool knowledgeMcpTool,
        IKnowledgeListMcpTool knowledgeListMcpTool,
        IAiChatMessageRepository messageRepo,
        IMediator mediator,
        ISensorReadService sensorReadService,
        ISensorSeriesService sensorSeriesService,
        ILogger<McpToolExecutor> logger,
        IConfigurationResolver? configurationResolver = null,
        IRedisService? redis = null,
        IMcpToolAuditService? auditService = null,
        ITicketQueryService? ticketQueryService = null)
    {
        _policyRepo = policyRepo;
        _knowledgeMcpTool = knowledgeMcpTool;
        _knowledgeListMcpTool = knowledgeListMcpTool;
        _messageRepo = messageRepo;
        _mediator = mediator;
        _sensorReadService = sensorReadService;
        _sensorSeriesService = sensorSeriesService;
        _logger = logger;
        _configurationResolver = configurationResolver;
        _redis = redis;
        _auditService = auditService;
        _ticketQueryService = ticketQueryService;

        // Handlers padrão da KB: busca por assunto + catálogo.
        RegisterHandler("knowledge_search", HandleKnowledgeSearchAsync);
        RegisterHandler("knowledge_list", HandleKnowledgeListAsync);
        RegisterHandler("time.current", ctx => HandleTimeCurrentAsync(ctx));
        RegisterHandler("sequential_thinking", ctx => HandleSequentialThinkingAsync(ctx));
        RegisterHandler("memory.search", HandleMemorySearchAsync);
        RegisterHandler("request_human_support", HandleRequestHumanSupportAsync);
        RegisterHandler("list_tickets", HandleListTicketsAsync);
        RegisterHandler("get_ticket_details", HandleGetTicketDetailsAsync);

        // Tools de contexto operacional do SERVIDOR (leitura). Ficam sujeitas à
        // governança de /settings/mcp-tools como qualquer outra tool: sem policy
        // global a execução é negada, por isso a M236 faz o seed.
        RegisterHandler("get_agent_alerts", HandleGetAgentAlertsAsync);
        RegisterHandler("get_agent_labels", HandleGetAgentLabelsAsync);
        RegisterHandler("get_agent_metrics_history", HandleGetAgentMetricsHistoryAsync);

        // Sensores da máquina (leitura). Fonte DIFERENTE de get_agent_metrics_history:
        // aquela lê monitoring events (alertas), estas leem as definições/estado/
        // série de sensores do agente. Exigem o seed global da M285.
        RegisterHandler("get_agent_sensors", HandleGetAgentSensorsAsync);
        RegisterHandler("get_agent_sensor_history", HandleGetAgentSensorHistoryAsync);
    }

    /// <summary>
    /// Teto global herdável efetivo do escopo (servidor → cliente → site), ou 0
    /// (<see cref="McpToolRateLimitCatalog.UnlimitedCallsPerMinute"/>) quando não
    /// há teto configurado — o default da instalação desde 2026-11-28 — caso em
    /// que vale só o limite da política da tool. Mesmo caminho de resolução usado
    /// pela governança
    /// (<c>McpToolGovernance.ResolveGlobalCeilingAsync</c>): a cadeia
    /// agente → site → cliente e a sanitização do valor ficam em helpers
    /// compartilhados, para as duas pontas não divergirem.
    /// </summary>
    private async Task<int> ResolveGlobalCeilingAsync(
        Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct)
    {
        if (_configurationResolver is null)
            return 0;

        try
        {
            // Resolve a cadeia agente → site → cliente pelo MESMO caminho das
            // políticas: um escopo de agente herda a configuração do site dele
            // (e, sem site, do cliente). Sem isso o teto do site seria ignorado
            // para as tools executadas em nome de um agente.
            (siteId, clientId) = await _policyRepo.ResolveAgentScopeAsync(
                clientId, siteId, agentId, ct);

            if (siteId.HasValue)
            {
                var resolved = await _configurationResolver.ResolveForSiteAsync(siteId.Value);
                return resolved.McpToolCallsPerMinute;
            }

            if (clientId.HasValue)
            {
                var resolved = await _configurationResolver.ResolveForClientAsync(clientId.Value);
                return resolved.McpToolCallsPerMinute;
            }

            // Escopo de agente sem site/cliente (ou global): o nível efetivo é o
            // SERVIDOR. 2026-11-28: 0 passou a ser o valor NORMAL aqui — é o
            // sentinela de "sem limite" (McpToolRateLimitCatalog.
            // UnlimitedCallsPerMinute) e o default da instalação, não mais um
            // "desligamento silencioso". Só um número em 1..600 cria teto.
            var server = await _configurationResolver.GetServerAsync();
            return ConfigurationResolver.ResolveMcpToolCallsPerMinute(
                null, null, server.McpToolCallsPerMinute);
        }
        catch (Exception ex)
        {
            // Repropaga para o chamador logar e cair no limite da política: aqui a
            // decisão de fail-open é do fluxo de execução, não deste helper.
            _logger.LogDebug(ex, "Falha ao resolver o teto global de tools MCP (site={SiteId} client={ClientId})", siteId, clientId);
            throw;
        }
    }

    public void RegisterHandler(string toolName, Func<McpToolCallContext, Task<string>> handler)
    {
        _handlers[toolName] = handler;
        _logger.LogDebug("MCP tool handler registrado: {ToolName}", toolName);
    }

    public async Task<string> ExecuteAsync(
        string toolName,
        string argumentsJson,
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        AIIntegrationSettings aiSettings,
        IReadOnlyCollection<Guid>? excludeArticleIds = null,
        Guid? departmentId = null,
        Guid? sessionId = null,
        CancellationToken ct = default)
    {
        // 1. Validar política
        var policy = await _policyRepo.GetPolicyAsync(toolName, clientId, siteId, agentId, ct);

        if (policy is null)
        {
            _logger.LogWarning("MCP tool '{ToolName}' não tem política registrada para o escopo", toolName);
            await RecordAuditAsync(toolName, clientId, siteId, agentId, sessionId, "denied", 0, "Política não registrada para este escopo.", ct);
            return $"{{\"error\": \"Tool '{toolName}' não autorizada para este escopo.\"}}";
        }

        if (!policy.IsEnabled)
        {
            _logger.LogWarning("MCP tool '{ToolName}' desabilitada para o escopo", toolName);
            await RecordAuditAsync(toolName, clientId, siteId, agentId, sessionId, "denied", 0, "Tool desabilitada para este escopo.", ct);
            return $"{{\"error\": \"Tool '{toolName}' está desabilitada.\"}}";
        }

        // 2. Rate limiting
        //
        // O limite aplicado é o EFETIVO: o MENOR entre o limite da política da
        // tool e o TETO GLOBAL herdável das configurações (servidor → cliente →
        // site). A regra do MIN vive num ponto único
        // (McpToolRateLimitCatalog.Effective); aqui só se resolve o teto.
        //
        // A resolução é ASSÍNCRONA e roda ANTES do AddOrUpdate do contador — se
        // rodasse depois, a chamada recusada já teria consumido cota da janela.
        var effectiveMaxCallsPerMinute = McpToolRateLimitCatalog.Normalize(policy.MaxCallsPerMinute);
        try
        {
            var rawCeiling = await ResolveGlobalCeilingAsync(clientId, siteId, agentId, ct);
            effectiveMaxCallsPerMinute = McpToolRateLimitCatalog.Effective(
                effectiveMaxCallsPerMinute, rawCeiling);
        }
        catch (Exception ex)
        {
            // Fail-open: indisponibilidade da configuração não pode derrubar a
            // execução da tool; o limite da própria política continua valendo.
            _logger.LogWarning(ex,
                "Falha ao resolver o teto global de tools MCP para '{ToolName}'; usando o limite da política ({Max}/min)",
                toolName, effectiveMaxCallsPerMinute);
        }

        // 2026-11-28 (instalação padrão SEM limite): 0 = SEM LIMITE. Sem este
        // curtocircuito o executor INCREMENTARIA o contador e compararia 1 > 0,
        // recusando TODAS as chamadas quando o operador não configurou limite
        // nenhum — exatamente o oposto do pedido. Mesma regra do
        // McpToolGovernance.TryConsumeRateLimitAsync ("maxCallsPerMinute <= 0
        // permite sempre"): o custo de um Redis INCR por chamada é evitado e o
        // sem-limite não depende de nenhum contador.
        if (effectiveMaxCallsPerMinute <= McpToolRateLimitCatalog.UnlimitedCallsPerMinute)
        {
            return await ExecuteHandlerAsync(
                toolName, argumentsJson, policy, aiSettings, excludeArticleIds,
                clientId, siteId, agentId, departmentId, sessionId, ct);
        }

        var rateKey = $"mcp:ratelimit:{toolName}:{clientId}:{siteId}:{agentId}";
        long currentCount;
        if (_redis?.IsConnected == true)
        {
            currentCount = await _redis.IncrementAsync(rateKey);
            if (currentCount == 1 || currentCount > effectiveMaxCallsPerMinute)
            {
                var ttl = await _redis.GetTtlSecondsAsync(rateKey);
                if (ttl <= 0)
                    await _redis.SetExpiryAsync(rateKey, 60);
            }
        }
        else
        {
            var bucket = RateLimitBuckets.GetOrAdd(rateKey, _ => new LocalRateBucket());
            var now = DateTime.UtcNow;
            lock (bucket.Lock)
            {
                if ((now - bucket.WindowStartUtc).TotalSeconds >= 60)
                {
                    bucket.WindowStartUtc = now;
                    bucket.Count = 0;
                }
                bucket.Count++;
                currentCount = bucket.Count;
            }
        }

        if (currentCount > effectiveMaxCallsPerMinute)
        {
            _logger.LogWarning("MCP tool '{ToolName}' excedeu limite efetivo de {Max}/min (política {PolicyMax}/min)",
                toolName, effectiveMaxCallsPerMinute, policy.MaxCallsPerMinute);
            await RecordAuditAsync(toolName, clientId, siteId, agentId, sessionId, "rate_limited", 0, $"Máximo: {effectiveMaxCallsPerMinute}/min.", ct);
            return $"{{\"error\": \"Rate limit excedido para tool '{toolName}'. Máximo: {effectiveMaxCallsPerMinute}/min.\"}}";
        }

        return await ExecuteHandlerAsync(
            toolName, argumentsJson, policy, aiSettings, excludeArticleIds,
            clientId, siteId, agentId, departmentId, sessionId, ct);
    }

    /// <summary>
    /// Passos 3 e 4 do ExecuteAsync: buscar o handler e executá-lo com o timeout
    /// da política, auditando o desfecho. Extraído para um método próprio porque
    /// o caminho "SEM LIMITE" (ver o curtocircuito do rate limit em
    /// <see cref="ExecuteAsync"/>) precisa retornar a execução da tool sem passar
    /// pelo contador — a lógica de handler/timeout/auditoria é a MESMA nos dois.
    /// </summary>
    private async Task<string> ExecuteHandlerAsync(
        string toolName,
        string argumentsJson,
        McpToolPolicy policy,
        AIIntegrationSettings aiSettings,
        IReadOnlyCollection<Guid>? excludeArticleIds,
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        Guid? departmentId,
        Guid? sessionId,
        CancellationToken ct)
    {
        // 3. Buscar handler
        if (!_handlers.TryGetValue(toolName, out var handler))
        {
            _logger.LogWarning("MCP tool '{ToolName}' sem handler registrado", toolName);
            await RecordAuditAsync(toolName, clientId, siteId, agentId, sessionId, "error", 0, "Handler não registrado.", CancellationToken.None);
            return $"{{\"error\": \"Tool '{toolName}' não tem implementação registrada.\"}}";
        }

        // 4. Executar com timeout
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var argsDoc = JsonDocument.Parse(argumentsJson);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Timeout <= 0 = sem limite (a tool fica só sob o cancelamento do turno).
            if (policy.TimeoutSeconds > 0)
                cts.CancelAfter(TimeSpan.FromSeconds(policy.TimeoutSeconds));

            var context = new McpToolCallContext(
                toolName, argumentsJson, argsDoc,
                clientId, siteId, agentId,
                policy, aiSettings, excludeArticleIds,
                departmentId, sessionId, cts.Token);

            var result = await handler(context);
            sw.Stop();
            await RecordAuditAsync(toolName, clientId, siteId, agentId, sessionId, "success", (int)sw.ElapsedMilliseconds, null, CancellationToken.None);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            sw.Stop();
            await RecordAuditAsync(toolName, clientId, siteId, agentId, sessionId, "cancelled", (int)sw.ElapsedMilliseconds, "Cancelado pelo chamador.", CancellationToken.None);
            return $"{{\"error\": \"Execução da tool '{toolName}' cancelada.\"}}";
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            _logger.LogWarning("MCP tool '{ToolName}' timeout após {Timeout}s", toolName, policy.TimeoutSeconds);
            await RecordAuditAsync(toolName, clientId, siteId, agentId, sessionId, "timeout", (int)sw.ElapsedMilliseconds, $"Timeout de {policy.TimeoutSeconds}s", CancellationToken.None);
            return $"{{\"error\": \"Tool '{toolName}' excedeu timeout de {policy.TimeoutSeconds}s.\"}}";
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(ex, "Erro ao executar MCP tool '{ToolName}'", toolName);
            await RecordAuditAsync(toolName, clientId, siteId, agentId, sessionId, "error", (int)sw.ElapsedMilliseconds, ex.Message, CancellationToken.None);
            return $"{{\"error\": \"Erro interno ao executar tool '{toolName}'.\"}}";
        }
    }

    public async Task<List<LlmTool>> GetAvailableToolsAsync(
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        CancellationToken ct = default)
    {
        var policies = await _policyRepo.GetEffectivePoliciesAsync(clientId, siteId, agentId, ct);

        return policies
            .Where(p => p.IsEnabled && _handlers.ContainsKey(p.ToolName))
            .Select(p => BuildLlmTool(p))
            .ToList();
    }

    private static LlmTool BuildLlmTool(McpToolPolicy policy)
    {
        object schema;
        try
        {
            schema = !string.IsNullOrWhiteSpace(policy.ArgumentSchemaJson)
                ? JsonSerializer.Deserialize<object>(policy.ArgumentSchemaJson)!
                : new { type = "object", properties = new { }, required = Array.Empty<string>() };
        }
        catch
        {
            schema = new { type = "object", properties = new { }, required = Array.Empty<string>() };
        }

        return new LlmTool(
            Name: policy.ToolName,
            Description: GetToolDescription(policy.ToolName),
            Schema: schema);
    }

    public async Task<bool> IsToolEnabledAsync(
        string toolName,
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return true;
        var policy = await _policyRepo.GetPolicyAsync(toolName, clientId, siteId, agentId, ct);
        return policy?.IsEnabled ?? true;
    }

    public IReadOnlyList<(string Name, string Description)> GetServerCatalog() =>
        _handlers.Keys
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Select(n => (n, GetToolDescription(n)))
            .ToList();

    private static string GetToolDescription(string toolName) => toolName switch
    {
        "knowledge_search" => "Pesquisa artigos e procedimentos na base de conhecimento corporativa. Use quando o usuário perguntar sobre políticas, SOPs, sistemas internos, procedimentos de TI ou qualquer assunto documentado da empresa. O parâmetro 'query' é OBRIGATÓRIO e deve conter os termos de busca (ex: 'configurar VPN', 'política de senhas', 'instalar impressora HP'). NÃO use para perguntas genéricas de informática que não envolvam sistemas/procedimentos internos da empresa — para essas, responda com seu próprio conhecimento. Cada resultado traz 'internal_url' (discovery://knowledge/article/<id>) para abrir o artigo direto no app.",

        "knowledge_list" => "Lista os artigos PUBLICADOS da base de conhecimento acessíveis a esta máquina (id, título, categoria, escopo, tags, resumo e internal_url). Use SEMPRE que o usuário perguntar quais artigos/procedimentos existem, o que a base contém, ou quando precisar confirmar se há conteúdo sobre um assunto antes de dizer que não encontrou. NÃO exige parâmetros; opcionalmente filtre por 'category'. Para procurar o conteúdo de um assunto específico use knowledge_search. Cada item traz 'internal_url' (discovery://knowledge/article/<id>) para abrir o artigo direto no app.",

        "time.current" => "Retorna data/hora atual em UTC e horário local (America/Sao_Paulo), além do timestamp Unix. Útil para cálculos de SLA, verificação de prazos e contexto temporal. NÃO requer parâmetros — basta invocar a função. NÃO use para agendar tarefas ou definir alarmes.",

        "memory.search" => "Pesquisa no histórico PERSISTENTE das conversas ANTERIORES desta máquina (servidor) e devolve trechos de mensagens que contenham os termos. Use no INÍCIO de uma conversa NOVA para recordar o contexto, preferências e problemas já tratados neste computador. O parâmetro 'query' é OBRIGATÓRIO e deve conter palavras-chave do relato (ex: 'impressora', 'VPN', 'lentidão', 'senha'). A busca IGNORA a conversa atual — o histórico dela já está no contexto. NÃO use para buscar artigos da base de conhecimento (use 'knowledge_search') nem confunda com 'memory_list'/'memory_create': essas gravam ANOTAÇÕES LOCAIS no computador do usuário; esta lê o histórico de conversas no servidor.",

        "get_agent_alerts" => "Lê NO SERVIDOR os alertas/notificações PSADT vinculados a esta máquina (histórico, não o estado instantâneo). Use quando o usuário perguntar por que o computador está alertando, quais avisos recebeu, se algum alerta está ligado a um chamado, ou ao investigar avisos que o usuário mencionou. SOMENTE LEITURA: não cria, agenda, dispara nem cancela alertas. Parâmetros opcionais: 'status' (Draft, Scheduled, Dispatching, Dispatched, Expired, Cancelled), 'ticketId', 'cursor' e 'limit' (1–20, padrão 20). O escopo (agente/cliente/site) vem SEMPRE do contexto da conversa — nunca informe IDs de escopo; valores desconhecidos de status retornam erro claro.",

        "get_agent_labels" => "Lê NO SERVIDOR as labels aplicadas a esta máquina (automáticas por regras do tenant e manuais), com a regra que as originou quando identificável. Use para explicar por que a máquina está marcada (ex.: PROD, NOTURNO, SEM-ANTIVIRUS) e para entender a classificação operacional antes de diagnosticar sintomas. SOMENTE LEITURA e sem parâmetros; exige contexto de máquina (agentId). Não lista regras de outros agentes nem altera labels — para isso use o console de governança.",

        "get_agent_metrics_history" => "Lê NO SERVIDOR o histórico de eventos de monitoramento desta máquina (alertas de CPU, memória, disco, serviços etc.), com severidade, origem, data e resumo por severidade/origem. Use para TENDÊNCIA e picos ('CPU alta ontem entre 13h e 15h'), enquanto get_performance_snapshot mostra apenas o instante atual. SOMENTE LEITURA. Parâmetros opcionais: 'limit' (1–200, padrão 50) e 'cursor' para a página seguinte. A resposta indica 'truncated' quando há mais eventos; reduza o limit ou avance o cursor em vez de presumir que a lista está completa.",

        "get_agent_sensors" => "Lê NO SERVIDOR quais SENSORES esta máquina tem e como estão AGORA (estado corrente avaliado pelo servidor: status, severidade, canais numéricos e data da última amostra). Use quando o usuário perguntar 'quais sensores existem nesta máquina', 'como está o sensor de disco/serviço/ping' ou ao verificar se a máquina tem sensores definidos. SOMENTE LEITURA. Parâmetros opcionais: 'sensorType' (ex.: DiskSpace, Cpu, Service, Ping, Script, BitLocker, DefenderStatus), 'status' (Pending, Passing, Warning, Failing, Unknown) e 'includeInactive' (padrão false; true inclui sensores ainda sem leitura recente). Quando a máquina NÃO tem sensores definidos, a resposta traz 'hasSensors': false e uma mensagem — diga isso ao usuário, NÃO trate como erro. Não confunda com 'get_agent_metrics_history': lá são ALERTAS de monitoramento (CPU/memória/disco), aqui são SENSORES configurados. O status/severidade já vêm decididos pelo servidor: NÃO recalcule limiar nem afirme um diagnóstico próprio.",

        "get_agent_sensor_history" => "Lê NO SERVIDOR a SÉRIE HISTÓRICA de UM sensor desta máquina, com pontos ao longo do tempo e a timeline de eventos (transições de status/severidade, alertas e erros de execução). Use para TENDÊNCIA e LINHA DO TEMPO ('o disco C: encheu quando?', 'desde quando o serviço está parado?'). SOMENTE LEITURA. O parâmetro 'sensorId' é OBRIGATÓRIO — descubra-o antes com get_agent_sensors; parâmetros opcionais: 'from'/'to' (ISO 8601/UTC; padrão últimas 24h), 'channel' (um canal específico, ex.: free_percent), 'targetKey' (quando o sensor cobre vários alvos, ex.: C:) e 'limit' (1–200, padrão 50). A resposta indica 'truncated' quando a janela tem mais pontos do que o limit. Se o sensor não existir para esta máquina, a resposta vem vazia com mensagem — NÃO é erro, e o sensor pode pertencer a outra máquina (nunca presuma). O status/severidade são os que o SERVIDOR registrou: não invente limiar nem recalcule diagnóstico.",

        "sequential_thinking" => "Executa raciocínio estruturado multi-step para diagnosticar problemas complexos de TI. Use APENAS quando o problema exigir análise em etapas (ex: diagnosticar por que um computador está lento considerando CPU, memória, disco e rede). O parâmetro 'thought' é OBRIGATÓRIO e deve conter o raciocínio do passo atual. NÃO use para perguntas simples ou respostas diretas — apenas para diagnósticos que exigem múltiplas camadas de análise.",

        "request_human_support" => "Escalona o atendimento atual para um técnico humano quando o problema não puder ser resolvido pela IA ou quando o usuário solicitar falar com um atendente. Abre um novo chamado (ou adiciona comentário em 'ticketId' existente) com o resumo estruturado do diagnóstico. Parâmetro obrigatório: 'summary'. Opcionais: 'reason', 'urgency' (low, medium, high, critical), 'ticketId'.",

        "list_tickets" => "Lista os chamados (abertos e encerrados) vinculados a esta máquina no servidor. Use antes de abrir qualquer chamado novo para evitar duplicidade. Parâmetros opcionais: 'status' ('open' | 'closed'), 'text' (filtro), 'limit' (1-50, padrão 20).",

        "get_ticket_details" => "Obtém os detalhes completos de um chamado específico pelo 'ticketId' (GUID).",

        _ => $"Executa a tool '{toolName}'."
    };

    // ── Handlers padrão ──────────────────────────────────────────────────────

    private async Task<string> HandleKnowledgeSearchAsync(McpToolCallContext ctx)
    {
        var query = ctx.Arguments.RootElement.TryGetProperty("query", out var qProp) && qProp.ValueKind == JsonValueKind.String
            ? qProp.GetString() ?? string.Empty
            : string.Empty;
        var maxRes = ctx.Arguments.RootElement.TryGetProperty("max_results", out var mProp)
            && mProp.ValueKind == JsonValueKind.Number
            && mProp.TryGetInt32(out var parsedMax)
            ? parsedMax
            : 3;

        return await _knowledgeMcpTool.ExecuteWithSettingsAsync(
            ctx.ClientId,
            ctx.SiteId,
            query,
            ctx.AiSettings,
            excludeArticleIds: ctx.ExcludeArticleIds,
            maxResults: maxRes,
            departmentId: ctx.DepartmentId,
            ct: ctx.CancellationToken);
    }

    private async Task<string> HandleKnowledgeListAsync(McpToolCallContext ctx)
    {
        var root = ctx.Arguments.RootElement;

        var category = root.TryGetProperty("category", out var cProp) && cProp.ValueKind == JsonValueKind.String
            ? cProp.GetString()
            : null;

        var limit = root.TryGetProperty("limit", out var lProp)
            && lProp.ValueKind == JsonValueKind.Number
            && lProp.TryGetInt32(out var parsedLimit)
            ? parsedLimit
            : 50;

        return await _knowledgeListMcpTool.ExecuteAsync(
            ctx.ClientId, ctx.SiteId, category, limit, ctx.CancellationToken);
    }

    private static Task<string> HandleTimeCurrentAsync(McpToolCallContext ctx)
    {
        var now = DateTimeOffset.UtcNow;
        var local = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(now, "America/Sao_Paulo");
        var result = new
        {
            utc = now.ToString("O"),
            local = local.ToString("O"),
            timezone = "America/Sao_Paulo",
            unix_timestamp = now.ToUnixTimeSeconds()
        };
        return Task.FromResult(JsonSerializer.Serialize(result));
    }

    private static Task<string> HandleSequentialThinkingAsync(McpToolCallContext ctx)
    {
        // No-op: registra o pensamento no log para debug/trace, mas não afeta a execução.
        var thought = ctx.Arguments.RootElement.TryGetProperty("thought", out var tProp) && tProp.ValueKind == JsonValueKind.String
            ? tProp.GetString() ?? string.Empty
            : string.Empty;
        var step = ctx.Arguments.RootElement.TryGetProperty("step", out var sProp)
            && sProp.ValueKind == JsonValueKind.Number
            && sProp.TryGetInt32(out var parsedStep)
            ? parsedStep
            : 0;

        var result = new
        {
            acknowledged = true,
            step,
            message = $"Pensamento registrado no passo {step}. Continue a análise."
        };
        return Task.FromResult(JsonSerializer.Serialize(result));
    }

    /// <summary>
    /// Memória persistente: busca o termo nas conversas ANTERIORES da mesma
    /// máquina (agent_id), excluindo a sessão atual.
    ///
    /// Antes esta tool procurava apenas nas 50 mensagens mais recentes da PRÓPRIA
    /// sessão — exatamente o histórico que o LLM já tem no contexto. Com isso ela
    /// (a) nunca cumpria a promessa do prompt ("recordar problemas anteriores
    /// desta máquina") em conversas novas e (b) colidia com as tools de memória do
    /// agente (memory_list/memory_create/memory_delete, anotações locais),
    /// confundindo o modelo com dois conceitos de "memória" para o mesmo nome.
    /// </summary>
    private async Task<string> HandleMemorySearchAsync(McpToolCallContext ctx)
    {
        // Extração tolerante: o LLM às vezes manda tipo errado ("query": 123,
        // "max_results": "5"). GetString()/GetInt32() sem checar ValueKind
        // lançava InvalidOperationException ANTES do try e virava erro interno.
        var query = ctx.Arguments.RootElement.TryGetProperty("query", out var qProp)
                    && qProp.ValueKind == JsonValueKind.String
            ? qProp.GetString() ?? string.Empty
            : string.Empty;

        var maxResults = ctx.Arguments.RootElement.TryGetProperty("max_results", out var mrProp)
                         && mrProp.ValueKind == JsonValueKind.Number
                         && mrProp.TryGetInt32(out var parsedMax)
            ? parsedMax
            : 5;

        if (string.IsNullOrWhiteSpace(query))
        {
            return JsonSerializer.Serialize(new
            {
                results = Array.Empty<object>(),
                total = 0,
                message = "Informe 'query' com as palavras-chave a recordar (ex: 'impressora', 'VPN')."
            });
        }

        if (!ctx.AgentId.HasValue)
        {
            return JsonSerializer.Serialize(new
            {
                results = Array.Empty<object>(),
                total = 0,
                message = "Memória de conversas disponível apenas no contexto de uma máquina (agentId)."
            });
        }

        try
        {
            var matches = await _messageRepo.SearchByAgentAsync(
                ctx.AgentId.Value,
                query,
                maxResults,
                excludeSessionId: ctx.SessionId,
                ct: ctx.CancellationToken);

            var results = matches.Select(m =>
            {
                // Coluna content pode ser NULL em linhas antigas; sem a guarda o
                // Select estoura NRE e a tool devolve erro genérico.
                var text = m.Content ?? string.Empty;
                return new
                {
                    role = m.Role,
                    content = text.Length > 500 ? text[..500] + "..." : text,
                    session_id = m.SessionId,
                    created_at = m.CreatedAt.ToString("O")
                };
            }).ToList();

            return JsonSerializer.Serialize(new
            {
                results,
                total = results.Count,
                query,
                scope = "conversas anteriores desta máquina"
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao buscar memória persistente para AgentId={AgentId}", ctx.AgentId);
            return JsonSerializer.Serialize(new
            {
                results = Array.Empty<object>(),
                total = 0,
                error = "Erro ao buscar no histórico de conversas."
            });
        }
    }

    // ── Tools de contexto operacional do SERVIDOR (leitura) ──────────────────
    //
    // Regras de segurança comuns a estas três tools:
    //  • o escopo (clientId/siteId/agentId) vem SEMPRE de McpToolCallContext;
    //    nenhum ID de escopo é lido dos argumentos enviados pelo LLM;
    //  • exigem ctx.AgentId e devolvem erro claro quando a conversa não tem
    //    contexto de máquina;
    //  • o payload é limitado (limit curto + flag de truncamento);
    //  • nenhuma exceção escapa: erros viram {"error": "..."} em JSON. A única
    //    exceção é OperationCanceledException, repassada para o executor
    //    converter no erro padrão de timeout.

    private async Task<string> HandleGetAgentAlertsAsync(McpToolCallContext ctx)
    {
        if (!ctx.AgentId.HasValue)
            return ErrorJson("Alertas da máquina só estão disponíveis no contexto de um agente (agentId ausente).");

        try
        {
            var root = ctx.Arguments.RootElement;

            var status = GetStringArg(root, "status");
            if (!string.IsNullOrWhiteSpace(status)
                && !Enum.TryParse<AlertDefinitionStatus>(status, ignoreCase: true, out _))
            {
                return ErrorJson(
                    "Status inválido. Use Draft, Scheduled, Dispatching, Dispatched, Expired ou Cancelled.");
            }

            Guid? ticketId = null;
            if (root.TryGetProperty("ticketId", out var ticketProp)
                && ticketProp.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(ticketProp.GetString()))
            {
                if (!Guid.TryParse(ticketProp.GetString(), out var parsedTicket))
                    return ErrorJson("'ticketId' inválido: informe o GUID do chamado ou omita o campo.");
                ticketId = parsedTicket;
            }

            var cursor = GetStringArg(root, "cursor");
            // Teto de 20 acompanha o argument_schema_json da M236.
            var limit = Math.Clamp(GetIntArg(root, "limit", 20), 1, 20);

            var result = await _mediator.Send(
                new ListAgentAlertsQuery(
                    status,
                    nameof(AlertScopeType.Agent),
                    ctx.ClientId,
                    ctx.SiteId,
                    ctx.AgentId,
                    ticketId,
                    cursor,
                    limit,
                    IncludeParentScopes: true),
                ctx.CancellationToken);

            if (result.IsFailure || result.Value is null)
            {
                var message = result.Errors.Count > 0
                    ? string.Join(" ", result.Errors.Select(e => e.Message))
                    : "Falha ao consultar os alertas.";
                return ErrorJson(message);
            }

            var data = result.Value;
            var alerts = data.Items.Select(alert => new
            {
                id = alert.Id,
                status = alert.Status,
                severity = alert.Severity,
                // Títulos podem conter e-mail/usuário; mascara e-mail para não
                // vazar PII no contexto do LLM.
                title = RedactPii(alert.Title),
                createdAt = alert.CreatedAt,
                // A entidade AgentAlertDefinition não possui data de resolução
                // (o ciclo termina em Expired/Cancelled); o campo é mantido no
                // contrato para estabilidade e vem sempre nulo hoje.
                resolvedAt = (DateTime?)null,
                ticketId = alert.TicketId
            }).ToList();

            return JsonSerializer.Serialize(new
            {
                alerts,
                total = data.Total,
                hasMore = data.HasMore,
                nextCursor = data.NextCursor,
                truncated = data.HasMore,
                scope = "agente desta conversa",
                note = data.HasMore
                    ? "Há mais alertas; use 'cursor' para a próxima página."
                    : null
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao consultar alertas via MCP para AgentId={AgentId}", ctx.AgentId);
            return ErrorJson("Não foi possível consultar os alertas da máquina agora.");
        }
    }

    private async Task<string> HandleGetAgentLabelsAsync(McpToolCallContext ctx)
    {
        if (!ctx.AgentId.HasValue)
            return ErrorJson("Labels da máquina só estão disponíveis no contexto de um agente (agentId ausente).");

        try
        {
            var labelsResult = await _mediator.Send(
                new ListAgentLabelsQuery(ctx.AgentId.Value), ctx.CancellationToken);

            if (labelsResult.IsFailure || labelsResult.Value is null)
            {
                var message = labelsResult.Errors.Count > 0
                    ? string.Join(" ", labelsResult.Errors.Select(e => e.Message))
                    : "Falha ao consultar as labels.";
                return ErrorJson(message);
            }

            // Nome da regra que originou a label: o DTO de labels não carrega o
            // vínculo, então cruzamos com as regras por Label. É informação
            // complementar — se a consulta de regras falhar, devolvemos as
            // labels sem o nome da regra em vez de falhar a tool inteira.
            var ruleByLabel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var rulesResult = await _mediator.Send(new ListLabelRulesQuery(), ctx.CancellationToken);
                if (rulesResult.IsSuccess && rulesResult.Value is not null)
                {
                    foreach (var rule in rulesResult.Value)
                    {
                        if (!string.IsNullOrWhiteSpace(rule.Label))
                            ruleByLabel.TryAdd(rule.Label, rule.Name);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Não foi possível cruzar labels com regras (AgentId={AgentId})", ctx.AgentId);
            }

            var labels = labelsResult.Value.Select(label => new
            {
                label = label.Label,
                source = label.SourceType,
                createdAt = label.CreatedAt,
                ruleName = ruleByLabel.TryGetValue(label.Label, out var ruleName) ? ruleName : null
            }).ToList();

            return JsonSerializer.Serialize(new
            {
                labels,
                count = labels.Count,
                scope = "agente desta conversa"
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao consultar labels via MCP para AgentId={AgentId}", ctx.AgentId);
            return ErrorJson("Não foi possível consultar as labels da máquina agora.");
        }
    }

    private async Task<string> HandleGetAgentMetricsHistoryAsync(McpToolCallContext ctx)
    {
        if (!ctx.AgentId.HasValue)
            return ErrorJson("Histórico de métricas só está disponível no contexto de um agente (agentId ausente).");

        try
        {
            var root = ctx.Arguments.RootElement;
            var cursor = GetStringArg(root, "cursor");
            // Máximo 200: acima disso o payload degrada o contexto do chat.
            var limit = Math.Clamp(GetIntArg(root, "limit", 50), 1, 200);

            var result = await _mediator.Send(
                new ListMonitoringEventsQuery(ctx.AgentId, ctx.ClientId, ctx.SiteId, cursor, limit),
                ctx.CancellationToken);

            if (result.IsFailure || result.Value is null)
            {
                var message = result.Errors.Count > 0
                    ? string.Join(" ", result.Errors.Select(e => e.Message))
                    : "Falha ao consultar o histórico de eventos.";
                return ErrorJson(message);
            }

            var events = result.Value;
            var items = events.Select(evt => new
            {
                id = evt.Id,
                alertCode = evt.AlertCode,
                severity = evt.Severity,
                source = evt.Source,
                createdAt = evt.CreatedAt,
                labels = Truncate(evt.Labels, 500)
            }).ToList();

            // GroupBy com chave nula faria ToDictionary lançar e derrubar a tool
            // inteira: normaliza para "unknown".
            var bySeverity = events
                .GroupBy(e => string.IsNullOrWhiteSpace(e.Severity) ? "unknown" : e.Severity, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var bySource = events
                .GroupBy(e => string.IsNullOrWhiteSpace(e.Source) ? "unknown" : e.Source, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            // truncated conservador: se a página veio cheia, pode haver mais.
            var truncated = events.Count >= limit;
            // Cursor keyset (CreatedAt + Id) da última linha da página: o
            // handler de /monitoring-events devolve só a lista, então a tool
            // calcula o cursor para permitir a página seguinte.
            var lastEvent = events.Count > 0 ? events[^1] : null;
            var nextCursor = truncated && lastEvent is not null
                ? CursorPaginationHelper.EncodeCreatedAtCursor(lastEvent.CreatedAt, lastEvent.Id)
                : null;

            return JsonSerializer.Serialize(new
            {
                events = items,
                count = items.Count,
                limit,
                truncated,
                nextCursor,
                summary = new { bySeverity, bySource },
                scope = "agente desta conversa",
                note = truncated
                    ? "A página veio cheia: pode haver eventos mais antigos. Reduza 'limit' ou refine o período no console."
                    : null
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao consultar histórico de métricas via MCP para AgentId={AgentId}", ctx.AgentId);
            return ErrorJson("Não foi possível consultar o histórico de métricas da máquina agora.");
        }
    }

// ── Sensores do agente (servidor, leitura) ──────────────────────────────
    //
    // Fonte de dados DIFERENTE da get_agent_metrics_history: lá são monitoring
    // events (alertas), aqui são as definições/estado/série de SENSORES.
    //
    // Regras de segurança (as mesmas das tools de contexto acima):
    //  • o escopo (clientId/siteId/agentId) vem SEMPRE de McpToolCallContext;
    //    o 'sensorId' é validado contra o agente do contexto pelo próprio
    //    serviço (ResolveApplicableAsync), então um sensor de OUTRA máquina
    //    devolve resposta vazia em vez de vazar dados;
    //  • exigem ctx.AgentId e devolvem erro claro quando a conversa não tem
    //    contexto de máquina;
    //  • NÃO recalculam status/severidade: devolvem o que o servidor já decidiu;
    //  • nenhuma exceção escapa (exceto OperationCanceledException, repassada
    //    para o executor converter no erro padrão de timeout).

    private async Task<string> HandleGetAgentSensorsAsync(McpToolCallContext ctx)
    {
        if (!ctx.AgentId.HasValue)
            return ErrorJson("Sensores da máquina só estão disponíveis no contexto de um agente (agentId ausente).");

        try
        {
            var root = ctx.Arguments.RootElement;

            var sensorType = GetStringArg(root, "sensorType");
            if (!string.IsNullOrWhiteSpace(sensorType)
                && !Enum.TryParse<SensorType>(sensorType, ignoreCase: true, out _))
            {
                // Tipo desconhecido não é erro fatal: devolvemos a mensagem com a
                // lista de tipos válidos em vez de estourar o parse.
                var valid = string.Join(", ", Enum.GetNames<SensorType>());
                return ErrorJson($"'sensorType' inválido. Use um destes: {valid}.");
            }

            var status = GetStringArg(root, "status");
            if (!string.IsNullOrWhiteSpace(status)
                && !Enum.TryParse<SensorStatus>(status, ignoreCase: true, out _))
            {
                return ErrorJson("'status' inválido. Use Pending, Passing, Warning, Failing ou Unknown.");
            }

            var includeInactive = GetBoolArg(root, "includeInactive", false);

            var payload = await _sensorReadService.GetForAgentAsync(ctx.AgentId.Value, ctx.CancellationToken);

            // GetForAgentAsync devolve null quando o agente não existe (ou não é
            // visível). Não é um erro de tool: a resposta é vazia e explicativa.
            if (payload is null)
            {
                return JsonSerializer.Serialize(new
                {
                    hasSensors = false,
                    agentId = ctx.AgentId,
                    count = 0,
                    sensors = Array.Empty<object>(),
                    message = "Máquina não encontrada no escopo desta conversa."
                });
            }

            IEnumerable<SensorItemDto> items = payload.Items;

            if (!string.IsNullOrWhiteSpace(sensorType) && Enum.TryParse<SensorType>(sensorType, ignoreCase: true, out var parsedType))
                items = items.Where(i => i.SensorType == parsedType);

            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<SensorStatus>(status, ignoreCase: true, out var parsedStatus))
                items = items.Where(i => i.Status == parsedStatus);

            // includeInactive=false (padrão): esconde os sensores que ainda não
            // têm leitura recente (Pending / desatualizados), que só poluem a
            // resposta do chat.
            if (!includeInactive)
                items = items.Where(i => i.Status != SensorStatus.Pending && !i.IsStale);

            var sensors = items.Select(item => new
            {
                sensorId = item.SensorId,
                key = item.Key,
                name = item.Name,
                type = item.SensorType.ToString(),
                target = item.Target,
                targetKey = item.TargetKey,
                currentStatus = item.Status.ToString(),
                statusSince = item.LastStatusChangedAt,
                lastSampleAt = item.LastRunAt,
                isStale = item.IsStale,
                // Severidade JÁ decidida pelo servidor; nunca recalculada aqui.
                severity = item.Severity?.ToString(),
                message = item.Message,
                channels = item.CurrentChannels,
                primaryChannel = item.PrimaryChannel,
                primaryValue = item.PrimaryValue,
                isInherited = item.IsInherited,
                sourceScope = item.SourceScope?.ToString()
            }).ToList();

            return JsonSerializer.Serialize(new
            {
                hasSensors = payload.Items.Count > 0,
                agentId = payload.AgentId,
                generatedAt = payload.GeneratedAt,
                count = sensors.Count,
                totalForAgent = payload.Items.Count,
                sensors,
                counts = new
                {
                    total = payload.Counts.Total,
                    passing = payload.Counts.Passing,
                    warning = payload.Counts.Warning,
                    failing = payload.Counts.Failing,
                    pending = payload.Counts.Pending,
                    unknown = payload.Counts.Unknown,
                    stale = payload.Counts.Stale
                },
                synced = payload.UpToDate,
                scope = "agente desta conversa",
                message = payload.Items.Count == 0
                    ? "Esta máquina não tem sensores definidos."
                    : (sensors.Count == 0
                        ? "A máquina tem sensores, mas nenhum casa com os filtros informados."
                        : null),
                note = "Status e severidade são avaliados pelo servidor; não recalcule limiares. " +
                       "Para tendência ao longo do tempo use get_agent_sensor_history."
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao consultar sensores via MCP para AgentId={AgentId}", ctx.AgentId);
            return ErrorJson("Não foi possível consultar os sensores da máquina agora.");
        }
    }

    private async Task<string> HandleGetAgentSensorHistoryAsync(McpToolCallContext ctx)
    {
        if (!ctx.AgentId.HasValue)
            return ErrorJson("Histórico de sensores só está disponível no contexto de um agente (agentId ausente).");

        try
        {
            var root = ctx.Arguments.RootElement;

            var sensorIdRaw = GetStringArg(root, "sensorId");
            if (string.IsNullOrWhiteSpace(sensorIdRaw) || !Guid.TryParse(sensorIdRaw, out var sensorId))
            {
                return ErrorJson(
                    "Informe 'sensorId' com o GUID do sensor desta máquina (use get_agent_sensors para descobrir os IDs).");
            }

            var channel = GetStringArg(root, "channel");
            var targetKey = GetStringArg(root, "targetKey");
            // Teto de 200 pontos: acima disso o payload degrada o contexto do chat.
            var limit = Math.Clamp(GetIntArg(root, "limit", 50), 1, 200);

            var to = ParseDateArg(root, "to") ?? DateTime.UtcNow;
            var from = ParseDateArg(root, "from") ?? to.AddHours(-24);
            if (from >= to)
                return ErrorJson("'from' precisa ser anterior a 'to'.");

            var channels = string.IsNullOrWhiteSpace(channel) ? null : new[] { channel };

            // O SensorSeriesService valida que o sensor se APLICA ao agente
            // (ResolveApplicableAsync) e devolve null caso contrário — é o guard
            // de escopo que impede ler histórico de sensor de outra máquina.
            var series = await _sensorSeriesService.GetSeriesAsync(
                ctx.AgentId.Value, sensorId, targetKey, from, to, channels, ctx.CancellationToken);

            // Curto-circuito ANTES de consultar os eventos: quando o sensor não se
            // aplica ao agente do contexto (sensor inexistente/de outra máquina) a
            // resposta é vazia e não há por que tocar a tabela de eventos. O
            // GetSeriesAsync já fez o guard de escopo via ResolveApplicableAsync.
            if (series is null)
            {
                return JsonSerializer.Serialize(new
                {
                    hasData = false,
                    sensorId,
                    targetKey,
                    channels = Array.Empty<object>(),
                    points = Array.Empty<object>(),
                    events = Array.Empty<object>(),
                    message = "Este sensor não existe (ou não se aplica) para esta máquina. " +
                              "Confirme os IDs com get_agent_sensors."
                });
            }

            var events = await _sensorSeriesService.GetEventsAsync(
                ctx.AgentId.Value, sensorId, targetKey, cursor: null, limit, ctx.CancellationToken);

            // Achata os canais em pontos { at, value | channels } respeitando o
            // Alinha canais pelo timestamp exato (em vez de índice posicional) para evitar
            // mesclar amostras de instantes diferentes quando algum canal tem lacuna.
            var channelList = series.Channels.ToList();
            var byTimestamp = new SortedDictionary<DateTime, Dictionary<string, double>>();
            foreach (var ch in channelList)
            {
                foreach (var point in ch.Points)
                {
                    if (!point.V.HasValue) continue;
                    if (!byTimestamp.TryGetValue(point.T, out var values))
                    {
                        values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        byTimestamp[point.T] = values;
                    }
                    values[ch.Key] = point.V.Value;
                }
            }

            var points = byTimestamp
                .Skip(Math.Max(0, byTimestamp.Count - limit))
                .Select(kvp => (object)new
                {
                    at = kvp.Key,
                    value = kvp.Value.Count == 1 ? kvp.Value.Values.First() : (double?)null,
                    channels = kvp.Value
                })
                .ToList();

            var eventItems = events.Items.Select(evt => new
            {
                at = evt.OccurredAt,
                kind = evt.Kind.ToString(),
                status = evt.Status.ToString(),
                severity = evt.Severity?.ToString(),
                previousStatus = evt.PreviousStatus?.ToString(),
                message = evt.Message
            }).ToList();

            return JsonSerializer.Serialize(new
            {
                hasData = points.Count > 0 || eventItems.Count > 0,
                sensorId,
                targetKey = series.TargetKey,
                from = series.From,
                to = series.To,
                resolution = series.Resolution,
                stepSeconds = series.StepSeconds,
                channels = channelList.Select(c => new
                {
                    key = c.Key,
                    label = c.Label,
                    unit = c.Unit.ToString(),
                    stats = new
                    {
                        min = c.Stats.Min,
                        avg = c.Stats.Avg,
                        max = c.Stats.Max,
                        p95 = c.Stats.P95,
                        last = c.Stats.Last,
                        count = c.Stats.Count
                    }
                }),
                points,
                count = points.Count,
                limit,
                events = eventItems,
                eventCount = eventItems.Count,
                nextEventCursor = events.NextCursor,
                truncated = byTimestamp.Count > limit,
                // Limiares são INFORMATIVOS: quem decide status é o servidor.
                thresholds = new
                {
                    warning = series.WarningThreshold,
                    critical = series.CriticalThreshold,
                    unit = series.ThresholdUnit.ToString(),
                    comparison = series.Comparison.ToString()
                },
                scope = "agente desta conversa",
                note = "Pontos e status vêm do servidor (retenção de 90 dias). " +
                       "Não recalcule limiar nem afirme severidade própria."
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao consultar histórico de sensores via MCP para AgentId={AgentId}", ctx.AgentId);
            return ErrorJson("Não foi possível consultar o histórico do sensor agora.");
        }
    }

    private static string ErrorJson(string message) => JsonSerializer.Serialize(new { error = message });


    /// <summary>Extrai string de argumento tolerando tipo errado enviado pelo LLM.</summary>
    private static string? GetStringArg(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    /// <summary>Extrai inteiro de argumento tolerando tipo errado enviado pelo LLM.</summary>
    private static int GetIntArg(JsonElement root, string name, int fallback)
        => root.TryGetProperty(name, out var prop)
           && prop.ValueKind == JsonValueKind.Number
           && prop.TryGetInt32(out var value)
            ? value
            : fallback;

    /// <summary>
    /// Extrai booleano de argumento tolerando tipo errado enviado pelo LLM
    /// (ex.: "includeInactive": "true" ou 1). Sem a tolerância, o parse estoura
    /// e a tool inteira vira erro interno.
    /// </summary>
    private static bool GetBoolArg(JsonElement root, string name, bool fallback)
    {
        if (!root.TryGetProperty(name, out var prop))
            return fallback;

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(prop.GetString(), out var parsed) ? parsed : fallback,
            JsonValueKind.Number => prop.TryGetDouble(out var number) ? number != 0 : fallback,
            _ => fallback
        };
    }

    /// <summary>
    /// Extrai data ISO 8601 de um argumento opcional. Aceita texto e devolve
    /// SEMPRE UTC (a série é consultada em UTC); valor inválido ou ausente cai
    /// no default do chamador em vez de derrubar a tool.
    /// </summary>
    private static DateTime? ParseDateArg(JsonElement root, string name)
    {
        var raw = GetStringArg(root, name);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return DateTime.TryParse(
            raw,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    /// <summary>Mascara e-mails em textos livres (títulos de alerta) antes de expor ao LLM.</summary>
    private static string RedactPii(string? text)
        => string.IsNullOrEmpty(text)
            ? string.Empty
            : System.Text.RegularExpressions.Regex.Replace(
                text, @"[\w.+-]+@[\w-]+\.[\w.-]+", "[email]");

    /// <summary>Corta textos longos (snapshot de labels) para não estourar o payload.</summary>
    private static string? Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= maxLength)
            return text;
        return text[..maxLength] + "...";
    }

    private Task RecordAuditAsync(
        string toolName, Guid? clientId, Guid? siteId, Guid? agentId, Guid? sessionId,
        string status, int durationMs, string? errorMessage, CancellationToken ct)
    {
        if (_auditService is null)
            return Task.CompletedTask;

        return _auditService.RecordAsync(new McpToolAuditLog
        {
            ToolName = toolName,
            Origin = "server",
            ClientId = clientId,
            SiteId = siteId,
            AgentId = agentId,
            SessionId = sessionId,
            Status = status,
            DurationMs = durationMs,
            ErrorMessage = errorMessage,
            CreatedAt = DateTime.UtcNow
        }, ct);
    }

    private async Task<string> HandleRequestHumanSupportAsync(McpToolCallContext ctx)
    {
        var summary = GetStringArg(ctx.Arguments.RootElement, "summary");
        if (string.IsNullOrWhiteSpace(summary))
            return JsonSerializer.Serialize(new { error = "O parâmetro 'summary' é obrigatório para escalonar ao suporte humano." });

        var reason = GetStringArg(ctx.Arguments.RootElement, "reason");
        var urgencyRaw = GetStringArg(ctx.Arguments.RootElement, "urgency")?.Trim().ToLowerInvariant();
        var ticketIdRaw = GetStringArg(ctx.Arguments.RootElement, "ticketId");

        var body = string.IsNullOrWhiteSpace(reason)
            ? $"[Escalonamento automático da IA]\n\n{summary.Trim()}"
            : $"[Escalonamento automático da IA]\nMotivo: {reason.Trim()}\n\n{summary.Trim()}";

        if (Guid.TryParse(ticketIdRaw, out var existingTicketId))
        {
            if (!ctx.ClientId.HasValue)
                return JsonSerializer.Serialize(new { error = "Contexto de cliente ausente para validar acesso ao chamado." });

            var existingRes = await _mediator.Send(new GetTicketByIdQuery(existingTicketId), ctx.CancellationToken);
            if (!existingRes.IsSuccess || existingRes.Value is null)
                return JsonSerializer.Serialize(new { error = existingRes.Errors.FirstOrDefault()?.Message ?? "Chamado não encontrado." });

            var existingTicket = existingRes.Value;
            if (existingTicket.ClientId != ctx.ClientId.Value ||
                (ctx.AgentId.HasValue && existingTicket.AgentId.HasValue && existingTicket.AgentId.Value != ctx.AgentId.Value))
            {
                return JsonSerializer.Serialize(new { error = "Chamado não pertence ao escopo desta máquina." });
            }

            var commentRes = await _mediator.Send(
                new AddTicketCommentCommand(existingTicketId, body, IsInternal: false, UserId: null, UserName: "Assistente IA (Escalonamento)"),
                ctx.CancellationToken);

            if (!commentRes.IsSuccess)
                return JsonSerializer.Serialize(new { error = commentRes.Errors.FirstOrDefault()?.Message ?? "Falha ao comentar no chamado." });

            return JsonSerializer.Serialize(new
            {
                escalated = true,
                ticketId = existingTicketId,
                commentId = commentRes.Value!.CommentId,
                deepLink = $"discovery://support/ticket/{existingTicketId}",
                message = "Resumo anexado ao chamado existente para atendimento humano."
            });
        }

        if (!ctx.ClientId.HasValue)
            return JsonSerializer.Serialize(new { error = "Contexto de cliente ausente para abrir chamado de escalonamento." });

        var priority = urgencyRaw switch
        {
            "low" => TicketPriority.Low,
            "high" => TicketPriority.High,
            "critical" => TicketPriority.Critical,
            _ => TicketPriority.Medium
        };

        var titleSummary = summary.Trim().Split('\n')[0];
        if (titleSummary.Length > 110) titleSummary = titleSummary[..110] + "...";

        var createRes = await _mediator.Send(new CreateTicketCommand(
            Title: $"[Escalonamento IA] {titleSummary}",
            Description: body,
            Priority: priority,
            ClientId: ctx.ClientId.Value,
            SiteId: ctx.SiteId,
            AgentId: ctx.AgentId,
            DepartmentId: ctx.DepartmentId,
            WorkflowProfileId: null,
            AssignedToUserId: null,
            Category: "Escalonamento IA"), ctx.CancellationToken);

        if (!createRes.IsSuccess)
            return JsonSerializer.Serialize(new { error = createRes.Errors.FirstOrDefault()?.Message ?? "Falha ao criar chamado de escalonamento." });

        var ticket = createRes.Value!;
        return JsonSerializer.Serialize(new
        {
            escalated = true,
            ticketId = ticket.Id,
            deepLink = $"discovery://support/ticket/{ticket.Id}",
            message = "Chamado aberto e encaminhado à fila de suporte humano."
        });
    }

    private async Task<string> HandleListTicketsAsync(McpToolCallContext ctx)
    {
        if (!ctx.ClientId.HasValue || !ctx.AgentId.HasValue)
            return JsonSerializer.Serialize(new { error = "Contexto de cliente/agente ausente para listar chamados." });

        var status = GetStringArg(ctx.Arguments.RootElement, "status")?.Trim().ToLowerInvariant();
        bool? isClosed = status switch
        {
            "open" => false,
            "closed" => true,
            _ => null
        };
        var text = GetStringArg(ctx.Arguments.RootElement, "text");
        var limit = GetIntArg(ctx.Arguments.RootElement, "limit", 20);
        if (limit < 1) limit = 1;
        if (limit > 50) limit = 50;

        var filter = new TicketFilterQuery(
            ClientId: ctx.ClientId.Value,
            AgentId: ctx.AgentId.Value,
            IsClosed: isClosed,
            Text: string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
            Limit: limit,
            HasGlobalAccess: false,
            AllowedClientIds: [ctx.ClientId.Value]);

        CursorPageDto<Discovery.Core.Cqrs.Tickets.Dtos.TicketListItemDto> page;
        if (_ticketQueryService is not null)
        {
            // Chat do agente não tem UserId humano no ScopeContext; consultar o
            // ITicketQueryService diretamente evita que ListTicketsQueryHandler
            // aplique RLS de usuário (UserId=null -> página vazia) mantendo
            // isolamento explícito por ClientId + AgentId.
            page = await _ticketQueryService.ListTicketsAsync(filter, ctx.CancellationToken);
        }
        else
        {
            var res = await _mediator.Send(new ListTicketsQuery(filter), ctx.CancellationToken);
            if (!res.IsSuccess)
                return JsonSerializer.Serialize(new { error = res.Errors.FirstOrDefault()?.Message ?? "Falha ao listar chamados." });
            page = res.Value!;
        }
        var items = page.Items.Select(t => new
        {
            id = t.Id,
            title = t.Title,
            priority = t.Priority.ToString(),
            workflowStateId = t.WorkflowStateId,
            isOpen = t.ClosedAt == null,
            createdAt = t.CreatedAt,
            closedAt = t.ClosedAt,
            deepLink = $"discovery://support/ticket/{t.Id}"
        }).ToList();

        return JsonSerializer.Serialize(new
        {
            total = items.Count,
            truncated = page.HasMore,
            tickets = items
        });
    }

    private async Task<string> HandleGetTicketDetailsAsync(McpToolCallContext ctx)
    {
        var ticketIdRaw = GetStringArg(ctx.Arguments.RootElement, "ticketId");
        if (!Guid.TryParse(ticketIdRaw, out var ticketId))
            return JsonSerializer.Serialize(new { error = "Parâmetro obrigatório 'ticketId' (GUID) ausente ou inválido." });

        var res = await _mediator.Send(new GetTicketByIdQuery(ticketId), ctx.CancellationToken);
        if (!res.IsSuccess)
            return JsonSerializer.Serialize(new { error = res.Errors.FirstOrDefault()?.Message ?? "Chamado não encontrado." });

        if (!ctx.ClientId.HasValue)
            return JsonSerializer.Serialize(new { error = "Contexto de cliente ausente para validar acesso ao chamado." });

        var t = res.Value!;
        if (t.ClientId != ctx.ClientId.Value ||
            (ctx.AgentId.HasValue && t.AgentId.HasValue && t.AgentId.Value != ctx.AgentId.Value))
            return JsonSerializer.Serialize(new { error = "Chamado não pertence ao escopo desta máquina." });

        return JsonSerializer.Serialize(new
        {
            id = t.Id,
            title = t.Title,
            description = t.Description,
            category = t.Category,
            priority = t.Priority.ToString(),
            workflowStateId = t.WorkflowStateId,
            isOpen = t.ClosedAt == null,
            createdAt = t.CreatedAt,
            updatedAt = t.UpdatedAt,
            closedAt = t.ClosedAt,
            deepLink = $"discovery://support/ticket/{t.Id}"
        });
    }
}
