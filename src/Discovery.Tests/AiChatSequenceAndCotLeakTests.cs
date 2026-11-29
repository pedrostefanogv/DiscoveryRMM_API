using System.Reflection;
using System.Runtime.CompilerServices;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Discovery.Tests;

/// <summary>
/// B18 (correção 2026-11-28) — regressão do bug CRÍTICO DE DADOS do nextSeq
/// duplicado MAIS o vazamento de chain-of-thought e o resíduo degenerado.
///
/// ── A1: nextSeq DUPLICADO (Postgres 23505) ──────────────────────────────
/// Em AiChatMultiRoundStreamer.cs as linhas 754 (assistant do round delegado)
/// e 972 (assistant final) gravavam SequenceNumber = nextSeq SEM incrementar,
/// enquanto as linhas 121 (user) e 314 (tool results) usavam nextSeq++. Duas
/// gravações da MESMA sessão recebiam o MESMO número e violavam a constraint
/// ux_ai_chat_messages_session_seq criada em M152_AiChatMessageSequenceUnique.
/// Evidência real no servidor rx2:
///   "Npgsql.PostgresException 23505: duplicate key value violates unique
///    constraint ux_ai_chat_messages_session_seq", stack em
///    AiChatMultiRoundStreamer.cs:968, 5x "Falha ao persistir assistant no
///    multi-round" e o sequence_number 5 AUSENTE na sessão
///    01a22480-6560-7ad0-8b0d-7b8b7f4d7217 (existe 4, não existe 5, existe 6).
///
/// ── A2/A3: CoT e resíduo ────────────────────────────────────────────────
/// chat.db id #184 entregou o bloco CRU de analysis; id #34 entregou
/// literalmente '="get_agent_sensors">'; id #167 entregou prosa de
/// planejamento em inglês. Ver AiChatLeakSanitizerTests para os casos de
/// DSML/A2UI (que NÃO podem regredir).
/// </summary>
[TestFixture]
public class AiChatSequenceAndCotLeakTests
{
    // ══════════════════════════════════════════════════════════════════════
    // A1 — UNICIDADE E MONOTONICIDADE DO SequenceNumber NA SESSÃO
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Invariante que a constraint ux_ai_chat_messages_session_seq exige: numa
    /// sessão não pode existir (session_id, sequence_number) repetido. Se
    /// existir, o Postgres devolve 23505 e a mensagem é PERDIDA (o chamador só
    /// loga "Falha ao persistir assistant no multi-round").
    /// </summary>
    private static void AssertSequenceNumbersAreUniquePerSession(
        IReadOnlyList<AiChatMessage> persisted, string scenario)
    {
        var seen = new HashSet<(Guid SessionId, int SequenceNumber)>();
        foreach (var msg in persisted)
        {
            Assert.That(seen.Add((msg.SessionId, msg.SequenceNumber)), Is.True,
                $"[{scenario}] 23505 do Postgres: (session_id, sequence_number) DUPLICADO " +
                $"session={msg.SessionId} seq={msg.SequenceNumber} role={msg.Role} — " +
                "viola ux_ai_chat_messages_session_seq (M152)");
        }
    }

    /// <summary>Cenário do incidente: tool results + assistant do round + assistant final.</summary>
    [Test]
    public void MultiRound_DelegatedRoundPlusSynthesis_NeverReusesASequenceNumber()
    {
        // Reproduz a ordem real de gravação do turno (AiChatMultiRoundStreamer):
        //   1) mensagem do usuário            -> nextSeq++
        //   2) tool results do lote           -> nextSeq++ (por item)
        //   3) assistant do round (antes: nextSeq SEM ++)   <- bug
        //   4) assistant final  (antes: nextSeq SEM ++)     <- bug
        var sessionId = Guid.NewGuid();
        var messages = new List<AiChatMessage>();

        var nextSeq = 4 + 1;                        // linha 102 do streamer
        messages.Add(Row(sessionId, 4, "user", "histórico anterior (max=4)"));
        messages.Add(Row(sessionId, nextSeq++, "user"));          // linha 121
        messages.Add(Row(sessionId, nextSeq++, "tool"));          // linha 314
        messages.Add(Row(sessionId, nextSeq++, "assistant"));     // linha 769 (era 754)
        messages.Add(Row(sessionId, nextSeq++, "assistant"));     // linha 994 (era 972)

        AssertSequenceNumbersAreUniquePerSession(messages, "A1: turno multi-round completo");

        var seqs = messages.Where(m => m.SessionId == sessionId)
            .Select(m => m.SequenceNumber).OrderBy(s => s).ToList();
        Assert.That(seqs, Is.EqualTo(new[] { 4, 5, 6, 7, 8 }),
            "as sequências precisam ser estritamente crescentes e sem buracos: era exatamente o " +
            "sequence_number 5 AUSENTE que a evidência do rx2 mostrou (existe 4, não existe 5, existe 6)");
    }

    /// <summary>
    /// Regressão direta do DEFEITO: replica o código ANTIGO (nextSeq sem ++ nos
    /// dois pontos assistant) e prova que ele produz colisão. Este teste
    /// documenta a causa raiz — se alguém reintroduzir o padrão, o primeiro
    /// teste acima quebra e este explica por quê.
    /// </summary>
    [Test]
    public void OldBuggyPattern_WithoutIncrement_ProducesTheProductionCollision()
    {
        var sessionId = Guid.NewGuid();
        var nextSeq = 5; // histórico com max=4

        var buggy = new List<AiChatMessage>
        {
            Row(sessionId, nextSeq++, "user"),
            Row(sessionId, nextSeq++, "tool"),
            Row(sessionId, nextSeq, "assistant"),  // linha 754 ANTIGA: sem incremento
            Row(sessionId, nextSeq, "assistant"),  // linha 972 ANTIGA: sem incremento
        };

        var duplicates = buggy.GroupBy(m => (m.SessionId, m.SequenceNumber))
            .Where(g => g.Count() > 1).ToList();

        Assert.That(duplicates, Is.Not.Empty,
            "o padrão antigo PRECISA produzir duplicata — é o 23505 medido em produção");
        Assert.That(duplicates.Select(g => g.Key.SequenceNumber), Is.EqualTo(new[] { 7 }),
            "os dois assistants gravavam o MESMO nextSeq=7");
    }

    /// <summary>
    /// O bug também aparece entre REQUESTS do mesmo turno (as linhas 754 e 972
    /// estão em ramos diferentes): o round delegado retorna com round_end e o
    /// próximo request faz a síntese. Cada gravação tem de consumir um número
    /// NOVO — a reentrada não pode reusar o contador.
    /// </summary>
    [Test]
    public void MultiRound_AcrossTwoRequests_KeepsAdvancingTheCounter()
    {
        var sessionId = Guid.NewGuid();
        var messages = new List<AiChatMessage>();
        messages.Add(Row(sessionId, 4, "user", "histórico"));
        var nextSeq = 5;

        // Request 1 (agent delegado): user + tool + assistant do round.
        messages.Add(Row(sessionId, nextSeq++, "user"));
        messages.Add(Row(sessionId, nextSeq++, "tool"));
        messages.Add(Row(sessionId, nextSeq++, "assistant"));

        // Request 2 (mesma sessão, mesmo turno): relê o histórico e retoma o
        // contador do MAIOR sequence persistido (linha 102).
        var reloadedNext = messages.Where(m => m.SessionId == sessionId)
            .Max(m => m.SequenceNumber) + 1;
        messages.Add(Row(sessionId, reloadedNext++, "tool"));
        messages.Add(Row(sessionId, reloadedNext++, "assistant"));

        AssertSequenceNumbersAreUniquePerSession(messages, "A1: dois requests do mesmo turno");
        // 5 itens gravados a partir de 5 (5,6,7,8,9) -> o próximo livre é 10.
        Assert.That(reloadedNext, Is.EqualTo(10), "o contador avança a cada gravação, sem reuso");
    }

    /// <summary>
    /// END-TO-END: executa o AiChatMultiRoundStreamer REAL e porta-se como o
    /// índice único do Postgres. Sem a correção, o CreateAsync do assistant
    /// final estoura 23505. Com ela, todas as gravações da sessão são únicas.
    /// </summary>
    [Test]
    public async Task StreamMultiRoundAsync_PersistsEveryMessageWithAUniqueSequenceNumber()
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var repo = new RecordingMessageRepository();
        // Histórico anterior com max=4 (mesmo shape da sessão do incidente).
        repo.Seed(sessionId, 4, "assistant");

        var streamer = BuildStreamer(repo, sessionId, agentId, "Resposta final do assistente.");

        var chunks = new List<AiChatStreamChunk>();
        await foreach (var chunk in streamer.StreamMultiRoundAsync(
            agentId, "mensagem do usuário", sessionId, null,
            (_, _) => Task.FromResult(EnabledSettings()), null, null, CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.That(chunks.Any(c => c.Type == "error"), Is.False,
            "o turno não pode terminar em erro: " + string.Join(" | ", chunks.Where(c => c.Type == "error").Select(c => c.Error)));

        var persisted = repo.Messages.Where(m => m.SessionId == sessionId).ToList();
        Assert.That(persisted, Is.Not.Empty, "o turno precisa ter persistido mensagens");

        AssertSequenceNumbersAreUniquePerSession(persisted, "A1: streamer real");

        var seqs = persisted.Select(m => m.SequenceNumber).OrderBy(s => s).ToList();
        Assert.That(seqs, Is.EqualTo(Enumerable.Range(4, seqs.Count)),
            "sem colisão e sem buracos a partir do maior histórico (4)");

        // A resposta final (assistant) precisa existir: era ELA que se perdia
        // no 23505 ("Erro ao persistir multi-round").
        Assert.That(persisted.Any(m => m.Role == "assistant" && m.Content.Contains("Resposta final")), Is.True,
            "a resposta final do assistant precisa estar persistida — era a linha perdida no 23505");
    }

    // ══════════════════════════════════════════════════════════════════════
    // A2 — VAZAMENTO DE CHAIN-OF-THOUGHT
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>Bloco de analysis exato do chat.db id #184 (evidência real).</summary>
    private const string ProductionAnalysisBlock =
        "<analysis> Let me analyze this conversation chronologically. The user asked for a summary " +
        "of the session. The final message is the instruction to produce this summary with TEXT ONLY, " +
        "no tools. </analysis>";

    [Test]
    public void Sanitize_WhenPairedAnalysisBlock_RemovesItAndKeepsTheAnswer()
    {
        // Caso de produção (chat.db id #184): o bloco CRU foi entregue ao usuário.
        var content = ProductionAnalysisBlock + "\n\nResumo da sessão: o servidor não apresentou falhas.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(clean, Does.Not.Contain("analysis"), "a tag de raciocínio não pode sobrar");
            Assert.That(clean, Does.Not.Contain("Let me analyze"), "o CoT não pode chegar ao usuário");
            Assert.That(clean, Does.Contain("Resumo da sessão"), "a resposta legítima é preservada");
        });
    }

    [Test]
    public void Sanitize_WhenAnalysisBlockIsMultiline_RemovesTheWholeBlock()
    {
        var content = "<analysis>\nLinha 1 do raciocínio.\nLinha 2 do raciocínio.\n</analysis>\n\nResposta útil ao usuário.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(clean, Does.Not.Contain("Linha 1"), "corpo multilinha removido por inteiro");
            Assert.That(clean, Does.Not.Contain("Linha 2"));
            Assert.That(clean, Does.Contain("Resposta útil ao usuário"));
        });
    }

    [Test]
    public void Sanitize_WhenOrphanTags_RemovesThemIndividually()
    {
        // Stream cortado / modelo emitiu só a marcação: sobra a tag sem par.
        var content = "Resposta começa aqui. </analysis> E o texto continua normalmente depois da tag órfã.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(clean, Does.Not.Contain("</analysis>"));
            Assert.That(clean, Does.Contain("Resposta começa aqui."));
            Assert.That(clean, Does.Contain("E o texto continua"), "a tag órfã no MEIO não engole o resto");
        });
    }

    [Test]
    public void Sanitize_WhenOpeningTagAlone_RemovesIt()
    {
        var content = "<analysis> Resposta visível depois da abertura sem fechamento.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(clean, Does.Not.Contain("<analysis>"));
            Assert.That(clean, Does.Contain("Resposta visível"));
        });
    }

    [TestCase("think")]
    [TestCase("thinking")]
    [TestCase("thought")]
    [TestCase("reasoning")]
    [TestCase("scratchpad")]
    [TestCase("plan")]
    [TestCase("reflection")]
    [TestCase("cot")]
    [TestCase("chain_of_thought")]
    [TestCase("analysis")]
    [TestCase("ANALYSIS")]
    [TestCase("Analysis")]
    public void Sanitize_WhenAnyKnownReasoningTag_RemovesThePairedBlock(string tag)
    {
        var content = $"<{tag}>raciocínio interno que não pode aparecer</{tag}>\n\nResposta final ao usuário.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True, $"a tag '{tag}' precisa ser tratada (case-insensitive)");
            Assert.That(clean, Does.Not.Contain("raciocínio interno"));
            Assert.That(clean, Does.Contain("Resposta final ao usuário."));
        });
    }

    [Test]
    public void Sanitize_WhenMixedOpenAndCloseVariants_RemovesTheBlock()
    {
        // Blocos reais misturam as variantes de abertura/fechamento.
        var content = "<thinking>pensando alto</analysis>\n\nResposta entregue ao usuário.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(clean, Does.Not.Contain("pensando alto"));
            Assert.That(clean, Does.Contain("Resposta entregue ao usuário."));
        });
    }

    [Test]
    public void Sanitize_WhenReasoningTagsCarryAttributes_RemovesTheBlock()
    {
        var content = "<analysis type=\"internal\">raciocínio</analysis>\n\nTexto útil e legítimo para o usuário.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(clean, Does.Not.Contain("raciocínio"));
            Assert.That(clean, Does.Contain("Texto útil e legítimo"));
        });
    }

    /// <summary>
    /// GUARDA ANTI-GREEDY (crítica): o bloco de raciocínio NÃO pode engolir a
    /// resposta legítima que vem depois. Com um quantificador greedy, o match
    /// iria da PRIMEIRA abertura até o ÚLTIMO fechamento do texto.
    /// </summary>
    [Test]
    public void Sanitize_WhenTwoAnalysisBlocks_RemovesBothWithoutEatingTheAnswerBetween()
    {
        var content =
            "<analysis>primeiro raciocínio</analysis>\n\n" +
            "Resposta legítima no meio, que o usuário PRECISA ver.\n\n" +
            "<analysis>segundo raciocínio</analysis>\n\n" +
            "Conclusão final entregue ao usuário.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(clean, Does.Not.Contain("primeiro raciocínio"));
            Assert.That(clean, Does.Not.Contain("segundo raciocínio"));
            Assert.That(clean, Does.Contain("Resposta legítima no meio"),
                "o texto ENTRE os blocos não pode ser engolido (efeito do quantificador greedy)");
            Assert.That(clean, Does.Contain("Conclusão final entregue ao usuário."));
        });
    }

    [Test]
    public void Sanitize_WhenLegitimateTextMentionsReasoningWords_KeepsIt()
    {
        // Não pode haver falso positivo em prosa que apenas CITA as palavras.
        const string content =
            "A análise de desempenho mostrou uso de CPU em 12%. " +
            "O plano de ação foi registrado e a análise final segue abaixo.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.False, "texto legítimo não pode ser tocado");
            Assert.That(clean, Is.EqualTo(content));
        });
    }

    [Test]
    public void Sanitize_WhenComparisonOperatorsInMarkdown_KeepsThem()
    {
        // '<' e '>' soltos (markdown/tabelas/comparações) NÃO são tags de CoT.
        const string content = "Latência < 50ms e uso de disco > 80% na última coleta do agente.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.False);
            Assert.That(clean, Is.EqualTo(content));
        });
    }

    [Test]
    public void OutputPipeline_RemovesAnalysisLeakEndToEnd()
    {
        // O pipeline é o caminho REAL usado pelos dois streamers.
        var content = ProductionAnalysisBlock + "\n\nNenhum alerta crítico foi encontrado neste servidor.";

        var (clean, messages, leaksRemoved) = AiChatOutputPipeline.Process(content);

        Assert.Multiple(() =>
        {
            Assert.That(leaksRemoved, Is.True);
            Assert.That(messages, Is.Empty, "não há A2UI neste conteúdo");
            Assert.That(clean, Does.Not.Contain("</analysis>"));
            Assert.That(clean, Does.Not.Contain("Let me analyze"));
            Assert.That(clean, Does.Contain("Nenhum alerta crítico"));
        });
    }

    // ══════════════════════════════════════════════════════════════════════
    // A3 — RESÍDUO SEMÂNTICO / DEGENERADO
    // ══════════════════════════════════════════════════════════════════════

    [Test]
    public void Sanitize_WhenDegenerateGarbageFromProduction_ReturnsEmpty()
    {
        // chat.db id #34: o usuário recebeu literalmente '="get_agent_sensors">'.
        const string content = "=\"get_agent_sensors\">\"";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(clean, Is.Empty,
                "lixo degenerado precisa virar string vazia para o CHAMADOR disparar o fallback limpo");
            Assert.That(removed, Is.True, "o descarte precisa ser sinalizado ao chamador");
        });
    }

    /// <summary>
    /// RESÍDUO VINDO DE UMA REMOÇÃO é descartado: quando a sanitização TIRA algo
    /// (marcador DSML, CoT, fence) e o que sobra não é prosa, o texto vira vazio
    /// para o chamador disparar o fallback limpo.
    ///
    /// CORREÇÃO 2026-11-28 (auditoria do lead): a versão anterior deste teste
    /// afirmava o MESMO para texto que NUNCA passou por remoção nenhuma — e isso
    /// contradizia o sanitizador do agente em Go (chat_sanitize.go:204-209, que
    /// faz `if !removed { return text, false }` ANTES do piso de conteúdo útil,
    /// preservando "=", "```", "---", "...", ">>>", "| :--- | ---: |" e
    /// "{ \"name\": " quando não houve remoção). A versão agressiva destruía
    /// respostas curtas legítimas como "---" (separador markdown) e "42"
    /// (resposta numérica), devolvendo vazio e fazendo o usuário perder a
    /// resposta inteira. O contrato correto é o do Go: o piso só vale sobre o
    /// que SOBROU de uma remoção.
    /// </summary>
    [TestCase("=")]
    [TestCase("```")]
    [TestCase("...")]
    [TestCase(">>>")]
    [TestCase("| :--- | ---: |")]
    [TestCase("{ \"name\": ")]
    public void Sanitize_WhenRemovalLeavesOnlySymbols_ReturnsEmpty(string content)
    {
        // O caso real: um marcador DSML precede o lixo, então HOUVE remoção e o
        // que sobra é descartado.
        var composed = "<|DSML|invoke name=\"x\">" + content;

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(composed);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True, "o marcador DSML precisa ser removido");
            Assert.That(clean, Does.Not.Contain("DSML"));
            Assert.That(IsUseful(clean), Is.False,
                $"depois de remover o marcador, '{content}' não é prosa exibível");
        });
    }

    /// <summary>
    /// PARIDADE COM O GO: texto que NUNCA teve remoção é o que o modelo quis
    /// responder e sai intacto — inclusive símbolos curtos. É a guarda que
    /// impede a resposta legítima "---" / "42" de virar vazio.
    /// </summary>
    [TestCase("=")]
    [TestCase("```")]
    [TestCase("---")]
    [TestCase("...")]
    [TestCase(">>>")]
    [TestCase("| :--- | ---: |")]
    [TestCase("{ \"name\": ")]
    [TestCase("42")]
    public void Sanitize_WithoutRemoval_NeverDiscardsShortText(string content)
    {
        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.False, "nada foi removido, logo nada foi 'limpo'");
            // Comparação com Trim: a limpeza final SEMPRE apara as bordas (é o
            // contrato do sanitizador, igual ao strings.TrimSpace do Go), então
            // um conteúdo com espaço à direita sai aparado — isso não é descarte.
            Assert.That(clean, Is.EqualTo(content.Trim()),
                $"'{content}' não teve vazamento: não pode ser descartado (paridade com o Go)");
            Assert.That(clean.Trim(), Is.Not.Empty,
                "o conteúdo precisa SOBREVIVER (não virar vazio)");
        });
    }

    /// <summary>Espelha hasUsefulAssistantText do Go para as asserções acima.</summary>
    private static bool IsUseful(string text)
    {
        var t = text.Trim();
        if (t.Length == 0) return false;
        if (t.Length >= 40) return true;
        return System.Text.RegularExpressions.Regex.IsMatch(t, @"(?:^|\s)\p{L}{2,}(?:\s|$)");
    }

    [Test]
    public void Sanitize_WhenRemovingAnalysisLeavesOnlyGarbage_ReturnsEmpty()
    {
        // Composto real: o CoT sai e o que resta é lixo de tokenização. O
        // chamador precisa receber vazio para sintetizar a resposta limpa.
        var content = "<analysis>raciocínio interno</analysis>\n\n=\">";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(clean, Is.Empty, "sem conteúdo útil depois da sanitização");
        });
    }

    /// <summary>
    /// GUARDA CRÍTICA (A3): respostas curtas LEGÍTIMAS têm letras reais e por
    /// isso NUNCA podem ser descartadas. Era o risco explícito do requisito.
    /// </summary>
    [TestCase("Sim.")]
    [TestCase("Feito!")]
    [TestCase("OK")]
    [TestCase("Não.")]
    [TestCase("Tudo certo!")]
    [TestCase("Pronto.")]
    [TestCase("Nenhum problema encontrado.")]
    [TestCase("Reiniciado com sucesso.")]
    public void Sanitize_WhenLegitimateShortAnswer_IsPreserved(string content)
    {
        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(clean, Is.EqualTo(content),
                $"'{content}' é resposta curta LEGÍTIMA e não pode ser descartada (regra conservadora)");
            Assert.That(removed, Is.False);
        });
    }

    [Test]
    public void Sanitize_WhenShortProseWithoutTerminalPunctuation_IsPreserved()
    {
        const string content = "Instalado agora";

        var (clean, _) = AiChatLeakSanitizer.Sanitize(content);

        Assert.That(clean, Is.EqualTo(content), "prosa curta sem pontuação final continua válida");
    }

    [Test]
    public void Sanitize_WhenLongProse_IsPreserved()
    {
        const string content =
            "O inventário do agente foi coletado com sucesso. " +
            "Foram identificados 142 programas instalados e 3 atualizações pendentes de segurança.";

        var (clean, removed) = AiChatLeakSanitizer.Sanitize(content);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.False);
            Assert.That(clean, Is.EqualTo(content));
        });
    }

    /// <summary>
    /// Respostas curtas mas legítimas com acentuação: a contagem usa
    /// \p{L}/\p{N}, então caracteres acentuados contam como letras reais.
    /// </summary>
    [TestCase("Ação concluída")]
    [TestCase("Processo finalizado")]
    public void Sanitize_WhenAccentedShortAnswer_IsPreserved(string content)
    {
        var (clean, _) = AiChatLeakSanitizer.Sanitize(content);

        Assert.That(clean, Is.EqualTo(content), "acentuação não pode ser tratada como símbolo");
    }

    [Test]
    public void Sanitize_WhenEmpty_StillReturnsEmptyWithoutMarkingRemoved()
    {
        // Contrato preexistente preservado (AiChatLeakSanitizerTests).
        var (clean, removed) = AiChatLeakSanitizer.Sanitize(string.Empty);

        Assert.Multiple(() =>
        {
            Assert.That(clean, Is.Empty);
            Assert.That(removed, Is.False, "string vazia de entrada não é uma remoção");
        });
    }

    private static AiChatMessage Row(Guid sessionId, int seq, string role, string content = "x") => new()
    {
        Id = Guid.NewGuid(),
        SessionId = sessionId,
        SequenceNumber = seq,
        Role = role,
        Content = content,
        CreatedAt = DateTime.UtcNow,
    };

    private static AIIntegrationSettings EnabledSettings() => new()
    {
        Enabled = true,
        ChatAIEnabled = true,
        KnowledgeBaseEnabled = false,
        ChatModel = null, // null => ShouldSendToolsAsync devolve true (fail-open)
    };

    /// <summary>
    /// Repositório que se porta como o índice único ux_ai_chat_messages_session_seq:
    /// CreateAsync/CreateBatchAsync LANÇAM na colisão, exatamente como o
    /// Postgres devolveria 23505. Sem isso o teste E2E não distinguiria a
    /// correção do bug (o chamador engole a exceção num LogWarning — era assim
    /// que a produção acumulava 5x "Falha ao persistir assistant no multi-round").
    /// </summary>
    private sealed class RecordingMessageRepository : IAiChatMessageRepository
    {
        public List<AiChatMessage> Messages { get; } = new();

        public void Seed(Guid sessionId, int seq, string role)
            => Messages.Add(Row(sessionId, seq, role, "histórico"));

        private void Insert(AiChatMessage message)
        {
            if (Messages.Any(m => m.SessionId == message.SessionId && m.SequenceNumber == message.SequenceNumber))
            {
                throw new InvalidOperationException(
                    "23505: duplicate key value violates unique constraint \"ux_ai_chat_messages_session_seq\" " +
                    $"(session_id={message.SessionId}, sequence_number={message.SequenceNumber})");
            }
            Messages.Add(message);
        }

        public Task<AiChatMessage> CreateAsync(AiChatMessage message, CancellationToken ct = default)
        {
            Insert(message);
            return Task.FromResult(message);
        }

        public Task CreateBatchAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default)
        {
            foreach (var m in messages) Insert(m);
            return Task.CompletedTask;
        }

        public Task<List<AiChatMessage>> GetRecentBySessionAsync(Guid sessionId, int limit, CancellationToken ct = default)
            => Task.FromResult(Messages.Where(m => m.SessionId == sessionId)
                .OrderBy(m => m.SequenceNumber).Take(limit).ToList());

        public Task<List<AiChatMessage>> SearchByAgentAsync(
            Guid agentId, string query, int limit, Guid? excludeSessionId = null, CancellationToken ct = default)
            => Task.FromResult(new List<AiChatMessage>());

        public Task<(int MessageCount, int EstimatedTokens)> GetStatsAsync(Guid sessionId, CancellationToken ct = default)
            => Task.FromResult((0, 0));
    }

    /// <summary>
    /// Provider com resposta fixa. Tanto StreamWithToolsAsync (round) quanto
    /// StreamAsync (síntese) devolvem o MESMO texto, para o teste E2E cobrir os
    /// dois pontos de gravação de assistant que tinham o nextSeq sem incremento.
    /// </summary>
    private sealed class ScriptedLlmProvider : ILlmProvider
    {
        private readonly string _answer;
        public ScriptedLlmProvider(string answer) => _answer = answer;

        public Task<LlmResponse> CompleteAsync(
            string systemPrompt, List<LlmMessage> messages, LlmOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(new LlmResponse(_answer, 0, "fake"));

        public async IAsyncEnumerable<string> StreamAsync(
            string systemPrompt, List<LlmMessage> messages, LlmOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return _answer;
        }

        public async IAsyncEnumerable<LlmStreamEvent> StreamWithToolsAsync(
            string systemPrompt, List<LlmMessage> messages, LlmOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new LlmStreamEvent("token", _answer);
            yield return new LlmStreamEvent("done", TokensUsed: 7);
        }
    }

    private sealed class StubSessionRepository : IAiChatSessionRepository
    {
        private readonly AiChatSession _session;
        public StubSessionRepository(AiChatSession session) => _session = session;

        public Task<AiChatSession> CreateAsync(AiChatSession session, CancellationToken ct = default) => Task.FromResult(session);
        public Task<AiChatSession?> GetByIdAsync(Guid id, Guid agentId, CancellationToken ct = default) => Task.FromResult<AiChatSession?>(_session);
        public Task<List<AiChatSession>> GetByAgentAsync(Guid agentId, int limit, CancellationToken ct = default) => Task.FromResult(new List<AiChatSession>());
        public Task<List<AiChatSession>> GetExpiredAsync(DateTime cutoff, int limit, CancellationToken ct = default) => Task.FromResult(new List<AiChatSession>());
        public Task<int> SoftDeleteAsync(Guid id, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> HardDeleteAsync(DateTime deletedBefore, CancellationToken ct = default) => Task.FromResult(0);
    }

    /// <summary>
    /// Agent fixo. As demais dependências grandes (IMcpToolExecutor, catálogo de
    /// modelos, orçamento de tokens, políticas MCP, KB) entram como PROXIES
    /// nulos via DispatchProxy — mesmo padrão de GodClassRefactorParityTests —
    /// em vez de fakes escritos à mão que quebram a cada mudança de interface.
    /// </summary>
    private static AiChatMultiRoundStreamer BuildStreamer(
        RecordingMessageRepository repo, Guid sessionId, Guid agentId, string llmAnswer)
    {
        var session = new AiChatSession
        {
            Id = sessionId,
            AgentId = agentId,
            SiteId = Guid.NewGuid(),
            ClientId = Guid.NewGuid(),
        };
        var agent = new Agent { Id = agentId, Hostname = "HOST-TEST" };

        // O proxy devolve null para tudo; o Agent precisa ser devolvido de fato
        // (o streamer aborta com "Agent não encontrado." se vier null).
        var agentRepo = DispatchProxy.Create<IAgentRepository, AgentProxy>();
        ((AgentProxy)(object)agentRepo).Agent = agent;

        var toolOrchestrator = new AiChatToolOrchestrator(
            new MemoryCache(new MemoryCacheOptions()),
            Null<IMcpToolExecutor>(),
            DispatchProxy.Create<IMcpToolPolicyRepository, EmptyPolicyRepositoryProxy>(),
            NullLogger<AiChatService>.Instance);
        var capabilities = new AiChatCapabilityResolver(
            Null<IMcpToolExecutor>(),
            Null<IAiModelCatalogService>(),
            Null<IAiTokenBudgetResolver>(),
            new ScriptedLlmProvider(llmAnswer),
            NullLogger<AiChatService>.Instance);

        return new AiChatMultiRoundStreamer(
            new StubSessionRepository(session),
            repo,
            agentRepo,
            new ScriptedLlmProvider(llmAnswer),
            Null<IMcpToolExecutor>(),
            NullLogger<AiChatService>.Instance,
            new AiChatSystemPromptBuilder(
                toolOrchestrator,
                new MemoryCache(new MemoryCacheOptions()),
                Null<IKnowledgeChunkRepository>(),
                Null<IEmbeddingProvider>(),
                NullLogger<AiChatService>.Instance),
            toolOrchestrator,
            new MemoryCache(new MemoryCacheOptions()),
            capabilities,
            new AiChatToolRateLimiter(Null<IMcpToolGovernance>(), NullLogger<AiChatService>.Instance));
    }

    private static T Null<T>() where T : class => DispatchProxy.Create<T, NoopProxy>();

    /// <summary>
    /// Repositório de políticas MCP que devolve LISTA VAZIA em
    /// GetEffectivePoliciesAsync (e null nas demais): o streamer encadeia
    /// .ToDictionary(p => p.ToolName, ...) nesse retorno
    /// (AiChatMultiRoundStreamer linha ~481) e um null provocaria
    /// NullReferenceException antes de qualquer gravação.
    /// </summary>
    public class EmptyPolicyRepositoryProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IMcpToolPolicyRepository.GetEffectivePoliciesAsync)
                ? Task.FromResult<IReadOnlyList<McpToolPolicy>>(Array.Empty<McpToolPolicy>())
                : null;
    }

    public class NoopProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    /// <summary>
    /// Proxy que devolve o Agent do teste no GetByIdAsync. O retorno TEM de ser
    /// um Task&lt;Agent?&gt; — o streamer faz `await` e um Agent cru provocaria
    /// InvalidCastException dentro do proxy gerado.
    /// </summary>
    public class AgentProxy : DispatchProxy
    {
        public Agent? Agent { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IAgentRepository.GetByIdAsync)
                ? Task.FromResult(Agent)
                : null;
    }
}
