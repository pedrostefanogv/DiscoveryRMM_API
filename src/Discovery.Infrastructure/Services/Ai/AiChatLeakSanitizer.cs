using System.Text;
using System.Text.RegularExpressions;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Sanitização de vazamentos de tool calls / marcações internas do LLM no
/// texto enviado ao usuário (agent).
///
/// 2026 (revisão do processo de chat): além dos padrões originais (DSML,
/// arrays de invokes, ação A2UI), adicionados: objeto único de invoke,
/// mensagens A2UI com version "v0.9" e blocos a2ui completos (fallback
/// para caminhos que não passam pelo A2uiExtractor).
///
/// B18 (correção 2026-11-28) — VAZAMENTO DE CHAIN-OF-THOUGHT: nenhuma camada
/// tratava as tags de raciocínio do modelo. Evidência real: a resposta final
/// do turno (chat.db id #184) entregou ao usuário o bloco CRU
/// "&lt;analysis&gt; Let me analyze this conversation chronologically... The
/// final message is the instruction to produce this summary with TEXT ONLY,
/// no tools. &lt;/analysis&gt;". O passo 6 remove esses blocos (pareados E tags
/// órfãs) e o passo 7 descarta resíduo degenerado.
/// </summary>
public static partial class AiChatLeakSanitizer
{
    [GeneratedRegex(@"<\s*[｜|]\s*DSML\s*[｜|]\s*(?:function_calls|tool_calls|calls|tool_invokes)\b[^>]*>[\s\S]*?<\s*/\s*[｜|]\s*DSML\s*[｜|]\s*(?:function_calls|tool_calls|calls|tool_invokes)\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DsmlOuterBlockRegex();

    [GeneratedRegex(@"<\s*[｜|]\s*DSML\s*[｜|]\s*invoke\b[^>]*>[\s\S]*?<\s*/\s*[｜|]\s*DSML\s*[｜|]\s*invoke\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DsmlInvokeBlockRegex();

    [GeneratedRegex(@"<\s*[｜|]\s*DSML\s*[｜|]\s*parameter\b[^>]*>[\s\S]*?<\s*/\s*[｜|]\s*DSML\s*[｜|]\s*parameter\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DsmlParameterBlockRegex();

    [GeneratedRegex(@"<\s*[｜|]\s*DSML\s*[｜|][\s\S]*$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DsmlUnclosedTailRegex();

    [GeneratedRegex(@"<\s*/?\s*[｜|]\s*DSML\s*[｜|][^>]*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DsmlAnyTagRegex();

    [GeneratedRegex(@"/?\s*[｜|]\s*DSML\s*[｜|][^>\n]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DsmlFragmentRegex();

    [GeneratedRegex(@"<invoke\s+name=""[^""]*"">.*?</invoke>", RegexOptions.Singleline)]
    private static partial Regex InvokeTagRegex();

    [GeneratedRegex(@"<parameter\s+name=""[^""]*"">.*?</parameter>", RegexOptions.Singleline)]
    private static partial Regex ParameterTagRegex();

    [GeneratedRegex(@"</?[｜|]?tool_invokes[｜|]?>")]
    private static partial Regex ToolInvokesTagRegex();

    // Blocos de código json (```json ... ``` ou ``` ... ```) com vazamento.
    [GeneratedRegex("```(?:json)?\\s*([\\s\\S]*?)```", RegexOptions.Singleline)]
    private static partial Regex JsonFenceRegex();

    // Blocos ```a2ui ... ``` (C7): fallback para caminhos sem extractor.
    [GeneratedRegex("```a2ui[\\s\\S]*?(?:```|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex A2uiFenceRegex();

    [GeneratedRegex(@"^\s*\[\s*\{\s*""name""\s*:")]
    private static partial Regex InvokeArrayRegex();

    // C6: objeto único de tool call emitido como texto.
    [GeneratedRegex(@"^\s*\{\s*""name""\s*:")]
    private static partial Regex InvokeObjectRegex();

    [GeneratedRegex(@"^\s*\{\s*""version""\s*:\s*""a2ui""")]
    private static partial Regex A2uiActionRegex();

    // C5: protocolo A2UI real usa version "v0.9" com verbos do catálogo (independente da ordem das chaves).
    [GeneratedRegex(@"^\s*\{(?=[\s\S]*""(createSurface|updateComponents|updateDataModel|deleteSurface)""\s*:)", RegexOptions.Singleline)]
    private static partial Regex A2uiV09Regex();

    // ── B18: CHAIN-OF-THOUGHT do modelo (ver evidência no summary da classe) ──
    // Nomes de tags de raciocínio conhecidos (mínimo exigido: analysis, think,
    // thinking, thought, reasoning, scratchpad, plan, reflection, cot,
    // chain_of_thought). O grupo de abertura NÃO é obrigado a casar com o de
    // fechamento (não se usa backreference): blocos reais misturam variantes,
    // ex.: "<thinking>...</analysis>".
    private const string CotTagNames =
        "analysis|think|thinking|thought|reasoning|scratchpad|plan|reflection|cot|chain_of_thought";

    /// <summary>
    /// Bloco de raciocínio PAREADO: "&lt;analysis&gt;...&lt;/analysis&gt;"
    /// (qualquer combinação das tags conhecidas), case-insensitive e multilinha.
    /// </summary>
    /// <remarks>
    /// Quantificador LAZY [\s\S]*? + Singleline de propósito: um greedy ".*"
    /// engoliria tudo até o ÚLTIMO fechamento do texto e apagaria a resposta
    /// legítima que vem DEPOIS do bloco — exatamente a classe de bug que este
    /// arquivo já sofreu no fallback do ```a2ui. O [\s\S] permite corpo
    /// multilinha, que é o formato real do CoT.
    /// </remarks>
    [GeneratedRegex(@"<\s*(?:" + CotTagNames + @")\b[^>]*>[\s\S]*?<\s*/\s*(?:" + CotTagNames + @")\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CotPairedBlockRegex();

    /// <summary>
    /// Tag de raciocínio ÓRFÃ: abertura ou fechamento SEM par — stream cortado
    /// no meio ou o modelo só emitiu a marcação. Foi o caso do chat.db id #184,
    /// onde a abertura sobreviveu sozinha no texto exibido ao usuário.
    /// </summary>
    [GeneratedRegex(@"<\s*/?\s*(?:" + CotTagNames + @")\b[^>]*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CotOrphanTagRegex();

    // ── B18: resíduo degenerado (regra documentada em IsDegenerateResidue) ──
    // PALAVRA DE PROSA: 2+ letras Unicode (acentos inclusos) DELIMITADAS por
    // início/fim ou espaço — e não por aspas, underscore, dígito ou sinal, que
    // são a assinatura de IDENTIFICADOR TÉCNICO (nome de tool, chave JSON,
    // fragmento de marcador).
    // Medição que motivou este critério (probe real no sanitizador):
    //   "get_agent_sensors" -> \p{L}{2,} casa ("get"/"agent"/"sensors"), mas é
    //     NOME DE TOOL, não prosa; o texto do chat.db id #34 que o usuário
    //     recebeu foi '="get_agent_sensors">"'.
    //   "Sim." / "Feito!" / "OK" -> palavras delimitadas por espaço/início ->
    //     contam como prosa e são PRESERVADAS.
    [GeneratedRegex(@"(?:^|\s)\p{L}{2,}(?:\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ProseWordRegex();

    // ── B18/C2: CAUDA DE TAG ÓRFÃ (paridade com Go e JS) ────────────────────
    // EVIDÊNCIA REAL (chat.db id #34): a resposta final entregue ao usuário foi
    // literalmente '="get_agent_sensors">' — o rabo de um envelope DSML cortado
    // no meio do stream. Não há tag completa para as regexes de marcador
    // removerem, então o resíduo ia para a tela.
    //
    // O C# era a ÚNICA das três camadas sem esta remoção (o Go tem
    // stripOrphanTagTails e o JS tem stripOrphanTagTailsJS). Sem ela, o resíduo
    // só podia ser pego pela regra grossa de "conteúdo inútil" — que é
    // deliberadamente conservadora e por isso o preserva.
    //
    // Candidato: o padrão ="valor"> ou ='valor'>.
    [GeneratedRegex("=\\s*[\"'][^\"'\\n<>]{0,80}[\"']\\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex OrphanTagTailRegex();

    // Contexto LEGÍTIMO: o candidato está DENTRO de uma tag ainda aberta e
    // colado a um nome de atributo (ex.: <div class|="card">). O '<' inicial é
    // obrigatório — sem ele, prosa terminando em palavra seria confundida com
    // HTML. Uma versão anterior sem esta checagem destruía HTML legítimo,
    // deixando "<div classolá</div>".
    [GeneratedRegex(@"<[^>]*[A-Za-z_][A-Za-z0-9_.:-]*$")]
    private static partial Regex AttrNameBeforeRegex();

    /// <summary>
    /// Qualquer letra ou dígito Unicode. Um texto SEM NENHUM destes é
    /// exclusivamente pontuação/símbolo — não é resposta, por definição.
    /// </summary>
    /// <remarks>
    /// Este teste tem PRECEDÊNCIA sobre a condição de "pontuação final de
    /// frase" em <see cref="IsDegenerateResidue"/>: sem ele, '...' passaria
    /// como "enunciado completo" só porque termina em ponto.
    /// </remarks>
    [GeneratedRegex(@"[\p{L}\p{N}]", RegexOptions.CultureInvariant)]
    private static partial Regex AlphanumericRegex();

    /// <summary>
    /// Teto de comprimento do resíduo: acima disto NUNCA se descarta. Um texto
    /// degenerado real é CURTO (chat.db id #34 tinha 21 chars). De quebra, este
    /// teto torna o descarte impossível para respostas de conversa comuns.
    /// </summary>
    private const int MaxResidueLength = 80;
    /// <summary>
    /// Remove vazamentos de tool calls e marcações internas do LLM de um
    /// texto de resposta. Retorna o texto limpo e um booleano indicando se
    /// algo foi removido.
    /// </summary>
    public static (string Clean, bool Removed) Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return (text, false);

        var clean = text;
        var removed = false;

        // 1. Remove blocos DSML (externo, invoke, parameter), cauda aberta e tags/fragmentos restantes.
        foreach (var re in new[]
        {
            DsmlOuterBlockRegex(),
            DsmlInvokeBlockRegex(),
            DsmlParameterBlockRegex(),
            DsmlUnclosedTailRegex(),
            DsmlAnyTagRegex(),
            DsmlFragmentRegex(),
        })
        {
            if (re.IsMatch(clean))
            {
                clean = re.Replace(clean, string.Empty);
                removed = true;
            }
        }
        // 2. Remove invoke/parameter/tool_invokes soltos (sem prefixo DSML).
        foreach (var re in new[] { InvokeTagRegex(), ParameterTagRegex(), ToolInvokesTagRegex() })
        {
            if (re.IsMatch(clean))
            {
                clean = re.Replace(clean, string.Empty);
                removed = true;
            }
        }

        // 4. Remove blocos json com invokes/A2UI (o LLM "prometeu" executar
        // tools como texto).
        clean = JsonFenceRegex().Replace(clean, m =>
        {
            var body = m.Groups[1].Value.Trim();
            if (InvokeArrayRegex().IsMatch(body) || A2uiActionRegex().IsMatch(body) || A2uiV09Regex().IsMatch(body) || InvokeObjectRegex().IsMatch(body))
            {
                removed = true;
                return string.Empty;
            }
            return m.Value;
        });

        // 5. Remove blocos a2ui que sobraram (fallback — o caminho normal
        // extrai via A2uiExtractor antes da sanitização).
        if (A2uiFenceRegex().IsMatch(clean))
        {
            clean = A2uiFenceRegex().Replace(clean, string.Empty);
            removed = true;
        }

        // 6. B18: remove CHAIN-OF-THOUGHT do modelo. Roda sempre (não depende de
        //    "removed"), porque o vazamento de CoT é independente de tool call.
        //    (a) bloco pareado completo; (b) tags órfãs remanescentes (abertura
        //    sem fechamento, fechamento sem abertura, stream cortado).
        //    Evidência: chat.db id #184 entregou o bloco <analysis> CRU ao usuário.
        if (CotPairedBlockRegex().IsMatch(clean))
        {
            clean = CotPairedBlockRegex().Replace(clean, string.Empty);
            removed = true;
        }
        if (CotOrphanTagRegex().IsMatch(clean))
        {
            clean = CotOrphanTagRegex().Replace(clean, string.Empty);
            removed = true;
        }

        // Limpeza final: colapsa linhas vazias em excesso das remoções.
        // IMPORTANTE: roda SEMPRE (mesmo com removed=false) — senão o texto
        // limpo pelo passo 7 abaixo sairia com as quebras de linha do CoT.
        clean = clean.Trim();
        clean = Regex.Replace(clean, "\n{3,}", "\n\n");

        // 7. B18: resíduo degenerado. Depois de remover o CoT, o que sobra pode
        //    ser lixo puro — e é ISSO que chegava ao usuário: chat.db id #34
        //    entregou literalmente '="get_agent_sensors">' (21 chars de sobra de
        //    tokenização) e o id #167 entregou prosa de planejamento em inglês.
        //    Devolver vazio faz o CHAMADOR disparar o fallback limpo
        //    (AiChatMultiRoundStreamer: "Não foi possível gerar uma resposta...")
        //    em vez de exibir o lixo.
        //    A regra é CONSERVADORA de propósito (ver IsDegenerateResidue):
        //    respostas curtas legítimas ('Sim.', 'Feito!', 'OK') NÃO são descartadas.
        // 6b. B18/C2: remove CAUDAS DE TAG ÓRFÃS deixadas por um envelope cortado
        //     no meio (chat.db id #34: a resposta final foi literalmente
        //     '="get_agent_sensors">'). A remoção é feita por uma função que
        //     preserva HTML/XML legítimo (ver StripOrphanTagTails).
        var (stripped, tailRemoved) = StripOrphanTagTails(clean);
        if (tailRemoved)
        {
            clean = stripped;
            removed = true;
        }

        //    GUARDA (correção 2026-11-28): a checagem só roda quando ALGO foi
        //    removido. Sem esta guarda ela destruía respostas curtas LEGÍTIMAS que
        //    nunca tiveram vazamento nenhum — a auditoria do lead pegou 5 casos
        //    reais: "42", "---", "<div class=\"card\">Ola</div>", um caminho de
        //    arquivo ("C:\Program Files\Discovery\agent.exe") e "\\(^o^)/",
        //    todos devolvidos como string VAZIA (o usuário perderia a resposta
        //    inteira e veria o fallback "Não foi possível gerar uma resposta").
        //    Um texto que NUNCA teve vazamento é, por definição, o que o modelo
        //    quis responder: devolvê-lo intacto é o comportamento correto.
        //    É a mesma guarda do sanitizador do agente (chat_sanitize.go:204-209,
        //    `if !removed { return text, false }` antes de hasUsefulAssistantText).
        if (removed && IsDegenerateResidue(clean))
            return (string.Empty, true);

        return (clean, removed);
    }

    /// <summary>
    /// Regra (B18) que decide se o texto restante é resíduo DEGENERADO — lixo de
    /// tokenização/protocolo que não deve ser exibido — em vez de resposta curta
    /// legítima. Devolver true faz <see cref="Sanitize"/> retornar string vazia
    /// (o chamador então dispara o fallback limpo).
    /// </summary>
    /// <remarks>
    /// A regra é deliberadamente NÃO-destrutiva: ela só descarta quando o texto
    /// claramente NÃO é prosa. Para tanto exige TODAS estas condições:
    ///   1) não há NENHUMA palavra de prosa (2+ letras Unicode delimitadas por
    ///      espaço/início/fim — <see cref="ProseWordRegex"/>). Respostas curtas
    ///      legítimas como 'Sim.', 'OK', 'Feito!' e 'Tudo certo!' satisfazem
    ///      esse teste por terem palavra delimitada, e por isso são preservadas
    ///      por menor que sejam. Identificadores técnicos entre aspas/underscore
    ///      (ex.: "get_agent_sensors") NÃO contam como prosa;
    ///   2) o texto é curto (até <see cref="MaxResidueLength"/> chars). Lixo
    ///      degenerado real é curto — o caso do chat.db id #34 tinha 21 chars;
    ///   3) não termina em pontuação de FRASE ('.', '!', '?'), que é a marca de
    ///      um enunciado completo;
    ///   4) nenhuma linha é um parágrafo ('\n\n'), que caracteriza prosa.
    ///
    /// Casos reais cobertos (evidência chat.db):
    ///   - id #34: '="get_agent_sensors">"' -> sem palavra real (só pedaços de
    ///     nome de tool entre aspas) -> DESCARTADO;
    ///   - fragmentos de marcador/protocolo ('=', '```', '| :--- | ---: |',
    ///     '{ "name": ') -> DESCARTADOS.
    /// Consequência assumida e documentada: um texto CURTO sem palavra real mas
    /// com conteúdo (ex.: "42", "CPU 90%", "---") é preservado apenas se tiver
    /// pontuação final de frase/parágrafo; o risco de apagar uma resposta curta
    /// real é pior que o de exibir um fragmento — e é o requisito explícito de
    /// NÃO quebrar respostas legítimas curtas.
    /// </remarks>
    /// <summary>
    /// Remove CAUDAS DE ATRIBUTO ÓRFÃS do texto, preservando HTML/XML bem
    /// formado (paridade com <c>stripOrphanTagTails</c> do agente em Go e
    /// <c>stripOrphanTagTailsJS</c> do frontend).
    ///
    /// EVIDÊNCIA REAL (chat.db id #34): a resposta final entregue ao usuário foi
    /// literalmente '="get_agent_sensors">' — o rabo de um envelope DSML que o
    /// stream cortou no meio. As regexes de marcador não pegam nada (não há tag
    /// completa), então o resíduo ia para a tela.
    ///
    /// O candidato (<c>="valor"></c>) NÃO é removido quando está precedido por um
    /// nome de atributo dentro de uma tag aberta (class= em &lt;div class="card"&gt;,
    /// src= em &lt;img src="foto.png"&gt;): ali é marcação legítima. Sem essa
    /// checagem, uma versão anterior destruía o HTML e devolvia
    /// "&lt;div classolá&lt;/div&gt;".
    /// </summary>
    private static (string Clean, bool Removed) StripOrphanTagTails(string text)
    {
        if (string.IsNullOrEmpty(text) || !OrphanTagTailRegex().IsMatch(text))
            return (text, false);

        var removed = false;
        var builder = new StringBuilder(text.Length);
        var last = 0;

        foreach (Match match in OrphanTagTailRegex().Matches(text))
        {
            var prefix = text[last..match.Index];
            // Contexto legítimo: um nome de atributo termina exatamente onde o
            // candidato começa (ex.: <div class|="card">). Mantém intacto.
            if (AttrNameBeforeRegex().IsMatch(prefix))
                continue;

            builder.Append(prefix);
            last = match.Index + match.Length;
            removed = true;
        }

        if (!removed)
            return (text, false);

        builder.Append(text[last..]);
        return (builder.ToString(), true);
    }

    private static bool IsDegenerateResidue(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        // (1) Prosa sempre tem palavra delimitada: é o teste decisivo.
        if (ProseWordRegex().IsMatch(text))
            return false;

        // (2) Lixo degenerado é curto; texto longo é preservado por segurança.
        if (text.Length > MaxResidueLength)
            return false;

        // (2b) Só pontuação/símbolos (nenhuma letra nem dígito) nunca é
        // resposta — e isto precede a condição de pontuação final abaixo,
        // senão '...' seria aceito como enunciado completo.
        if (!AlphanumericRegex().IsMatch(text))
            return true;

        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0)
            // Só espaços/quebras: nada a exibir.
            return true;

        // (3) Pontuação final de frase = enunciado completo ("Sim."/"OK!").
        if (trimmed[^1] is '.' or '!' or '?')
            return false;

        // (4) Parágrafo ('\n\n') caracteriza prosa estruturada.
        if (text.Contains("\n\n", StringComparison.Ordinal))
            return false;

        // Sem nenhuma palavra real, curto, sem fim de frase e sem parágrafo:
        // é sobra de tokenização — não é uma resposta.
        return true;
    }
}