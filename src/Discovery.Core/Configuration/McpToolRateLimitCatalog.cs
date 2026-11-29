namespace Discovery.Core.Configuration;

/// <summary>
/// Fonte ÚNICA do rate limit de chamadas das MCP tools do chat de IA.
///
/// Duas grandezas convivem aqui:
///  • o limite POR TOOL (mcp_tool_policies.max_calls_per_minute), editável em
///    /settings/mcp-tools por escopo (global → cliente → site → agente);
///  • o TETO GLOBAL herdável (McpToolCallsPerMinute, servidor → cliente → site),
///    editável nas telas de configuração, que limita a soma das chamadas de
///    TODAS as tools do escopo.
///
/// O limite efetivo de uma tool é sempre o MENOR dos dois
/// (<c>Math.Min(limiteDaTool, tetoGlobal)</c>) — o teto global é um piso, nunca
/// um aumento.
///
/// ═══════════════════════════════════════════════════════════════════════════
/// MUDANÇA DE CONTRATO — 2026-11-28 — "instalação padrão SEM limite"
/// ═══════════════════════════════════════════════════════════════════════════
/// Pedido literal do usuário:
///   "vamos deixar sem limites de tools por minuto, no caso na instalação padrão
///    sem limites; se quiser limitar, poder fazer isso na configuração do
///    servidor e etc, podem ser herdado sobrescrito e etc."
///
/// ANTES: qualquer valor fora de 1..600 — incluindo o <c>0</c> — caía em
/// <see cref="DefaultCallsPerMinute"/> (20/min). O contrato era "o rate limit
/// NUNCA é desligado por acidente", logo 0 era tratado como INVÁLIDO.
///
/// AGORA: <see cref="UnlimitedCallsPerMinute"/> (<c>0</c>) é um valor LEGÍTIMO,
/// documentado e é o DEFAULT da instalação. O contrato passa a ser:
///  • <c>1..<see cref="MaxCallsPerMinute"/></c> = limite EXPLÍCITO (o operador
///    ligou o limite — é assim que se liga o rate limit pela configuração do
///    servidor, e a herança/override por escopo continua sendo o caminho);
///  • <c>0</c> ou valor AUSENTE (<c>null</c>) = SEM LIMITE (default da instalação);
///  • <c>&lt; 0</c>, acima de <see cref="MaxCallsPerMinute"/>, <c>int.MinValue</c>
///    ou qualquer coisa absurda = SEM LIMITE.
///
/// DECISÃO EXPLÍCITA PARA OS VALORES ABSURDOS (ex.: <c>-3</c>, <c>601</c>,
/// <c>9999</c>): eles NÃO são coercidos para um limite inventado (o antigo 20).
/// Como o default do produto é a ausência de teto, "cair no default seguro"
/// significa hoje exatamente isto — não criar limite onde o operador não pediu.
/// A alternativa (tratar absurdo como 20) seria pior: inventaria um teto que
/// ninguém configurou e recusaria chamadas legítimas. Um limite SÓ existe quando
/// o operador digita um número dentro de 1..600 em uma tela de configuração.
/// Absurdo, portanto, é tratado como "não configurado" — nunca como um limite
/// silencioso nem como um desligamento acidental, porque não HAVIA limite algum
/// para desligar.
///
/// Os textos SEM limite são a fonte única de verdade das telas de configuração
/// (<see cref="UnlimitedCallsPerMinute"/>).
/// ═══════════════════════════════════════════════════════════════════════════
///
/// Mesmo precedente dos kill switches herdáveis (M286) e da catraca
/// UpdatesTabEnabled/KnowledgeEmbeddingEnabled: a ausência de valor cai no
/// DEFAULT do produto em vez de virar um número arbitrário.
/// </summary>
public static class McpToolRateLimitCatalog
{
    /// <summary>
    /// Sentinela LEGÍTIMO de "sem limite de chamadas por minuto": o rate limit da
    /// tool / do teto global fica desligado para aquele escopo.
    ///
    /// É o valor 0 (zero) exatamente para casar com o sentinela que o runtime já
    /// usava em <c>McpToolGovernance.ResolveGlobalCeilingAsync</c> e
    /// <c>McpToolExecutor.ResolveGlobalCeilingAsync</c> ("&lt;= 0 = sem teto
    /// aplicável") e com <c>McpToolGovernance.TryConsumeRateLimitAsync</c>
    /// ("maxCallsPerMinute &lt;= 0 permite sempre"). Introduzido em 2026-11-28
    /// como o NOVO default da instalação — antes, 0 era INVÁLIDO e virava 20.
    /// </summary>
    public const int UnlimitedCallsPerMinute = 0;

    /// <summary>
    /// Padrão de chamadas por minuto por tool MCP e default do teto global do
    /// servidor.
    ///
    /// 2026-11-28: passou a apontar para <see cref="UnlimitedCallsPerMinute"/> —
    /// a instalação padrão nasce SEM limite. Era 20 (substituía os antigos 5 do
    /// servidor e 10 do agente), que agora é apenas o valor que o operador digita
    /// na tela de configuração quando QUER limitar.
    /// </summary>
    public const int DefaultCallsPerMinute = UnlimitedCallsPerMinute;

    /// <summary>
    /// Mínimo de um limite EXPLÍCITO. Continua sendo 1: não existe "limite de 0
    /// chamadas" — 0 é o sentinela de SEM LIMITE
    /// (<see cref="UnlimitedCallsPerMinute"/>), e é um valor válido, não um erro.
    /// </summary>
    public const int MinCallsPerMinute = 1;

    /// <summary>
    /// Máximo aceito — o MESMO teto aplicado pelo McpToolsController ao salvar a
    /// política de uma tool individual (Math.Min(valor, 600)).
    /// </summary>
    public const int MaxCallsPerMinute = 600;

    /// <summary>
    /// Sanitiza um valor vindo de configuração/política:
    ///  • <c>1..<see cref="MaxCallsPerMinute"/></c> devolve o próprio valor
    ///    (limite EXPLÍCITO);
    ///  • <c>0</c> devolve <see cref="UnlimitedCallsPerMinute"/> (SEM LIMITE —
    ///    valor legítimo e documentado, NÃO mais um inválido);
    ///  • <c>null</c> (ausente), negativo, <c>int.MinValue</c> ou acima do teto
    ///    devolvem <see cref="DefaultCallsPerMinute"/>, que hoje É
    ///    <see cref="UnlimitedCallsPerMinute"/> — ver o bloco "MUDANÇA DE
    ///    CONTRATO" no topo da classe para a decisão explícita sobre valores
    ///    absurdos.
    ///
    /// Nunca devolve um limite inventado: um rate limit só passa a existir quando
    /// o operador informa um número dentro da faixa.
    /// </summary>
    public static int Normalize(int? value) =>
        value is >= MinCallsPerMinute and <= MaxCallsPerMinute
            ? value.Value
            : value == UnlimitedCallsPerMinute
                ? UnlimitedCallsPerMinute
                : DefaultCallsPerMinute;

    /// <summary>Normaliza uma política já lida (nunca null).</summary>
    public static int Normalize(int value) => Normalize((int?)value);

    /// <summary>
    /// Limite EFETIVO de uma tool: o menor entre o limite por tool e o teto
    /// global. Um teto global &lt;= 0 significa "sem teto global" e deixa o limite
    /// da tool valer integralmente — o teto NUNCA cria limite onde não havia.
    ///
    /// 2026-11-28 (instalação padrão SEM limite): o caminho "&lt;= 0" deixou de ser
    /// apenas defensivo e passou a ser o caminho NORMAL — o valor lido da
    /// configuração já chega 0 (<see cref="UnlimitedCallsPerMinute"/>) por default,
    /// e é o método abaixo que preserva os dois lados sem limite quando nenhum
    /// deles foi configurado. A regra em si não mudou de propósito: ela já estava
    /// correta para o novo modelo.
    ///
    /// PONTO ÚNICO DA REGRA: governança (chat) e executor (tools de servidor)
    /// chamam ESTE método. Não reimplemente o Math.Min em nenhum dos dois.
    /// </summary>
    public static int Effective(int toolMaxCallsPerMinute, int globalMaxCallsPerMinute) =>
        globalMaxCallsPerMinute <= 0 ? toolMaxCallsPerMinute : Math.Min(toolMaxCallsPerMinute, globalMaxCallsPerMinute);
}
