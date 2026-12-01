using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using DnsClient;
using DnsClient.Protocol;
using Discovery.Core.Configuration;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Descoberta automática do servidor de e-mail (módulo M3).
///
/// A cadeia de tentativas é ORDENADA e cada passo é registrado em
/// <c>EmailAutoconfigResult.Steps</c> para a UI mostrar o que foi tentado:
/// <list type="number">
/// <item>tabela estática de provedores conhecidos (sem rede);</item>
/// <item>DNS MX → provedor conhecido pelo MX (Google Workspace/365 em domínio próprio);</item>
/// <item>DNS SRV <c>_submissions._tcp</c> (RFC 8314, implicit TLS na 465) /
/// <c>_submission._tcp</c> (RFC 6186, STARTTLS na 587) / <c>_smtps._tcp</c> /
/// <c>_smtp._tcp</c>; resultado prefere implicit TLS (RFC 8314 §4.5.2);</item>
/// <item>Thunderbird autoconfig (3 URLs, XML);</item>
/// <item>Microsoft Autodiscover (POST XML, 2 URLs https + http só com a opção ligada);</item>
/// <item>heurística smtp./mail. + validação TCP real com TLS conferido.</item>
/// </list>
///
/// Dois invariantes duros:
/// <list type="bullet">
/// <item><b>NUNCA lança.</b> Toda exceção vira um passo com detalhe legível e a
/// detecção devolve Found=false. Um portal cativo ou um DNS quebrado não pode
/// derrubar o request da API.</item>
/// <item><b>TLS sempre validado pelo repositório do sistema.</b> Não existe aqui
/// — nem pode passar a existir — callback que aceite certificado inválido
/// (<c>RemoteCertificateValidationCallback</c> devolvendo true). O candidato que
/// não validar é REPROVADO com o motivo no passo.</item>
/// </list>
///
/// Nenhuma etapa envia credenciais: a descoberta só faz consultas DNS públicas,
/// GET/POST de XML público e handshake TLS sem autenticação.
/// </summary>
public sealed class EmailAutoconfigService : IEmailAutoconfigService
{
    /// <summary>
    /// Nome do HttpClient nomeado usado na descoberta. Quem registra é o M5
    /// (Program/DI) com timeout de 4s — o nome é contrato entre os dois módulos.
    /// </summary>
    public const string HttpClientName = "EmailAutoconfig";

    /// <summary>
    /// User-Agent próprio. Identificar-se é etiqueta de rede e ajuda o
    /// administrador do provedor a saber o que está batendo no servidor dele;
    /// mentir um User-Agent de browser seria pior (e alguns bloqueiam).
    /// </summary>
    public const string UserAgent = "DiscoveryRMM-EmailAutoconfig/1.0";

    /// <summary>Identificadores dos passos (rótulo estável consumido pela UI).</summary>
    public const string StepValidation = "e-mail";
    public const string StepKnownProvider = "known-provider";
    public const string StepDnsMx = "dns-mx";
    public const string StepDnsSrv = "dns-srv";
    public const string StepThunderbird = "thunderbird-autoconfig";
    public const string StepAutodiscover = "microsoft-autodiscover";
    public const string StepSmtpProbe = "smtp-probe";

    /// <summary>Fontes de detecção gravadas no EmailSettings sugerido.</summary>
    public const string SourceSrv = "srv";
    public const string SourceThunderbird = "thunderbird-autoconfig";
    public const string SourceAutodiscover = "microsoft-autodiscover";
    public const string SourceHeuristic = "heuristic";

    /// <summary>
    /// Caminho do autoconfig da draft-bucksch-autoconfig-01 (o mais recente dos
    /// três): o well-known do SUBDOMÍNIO dedicado, com o endereço na query.
    /// </summary>
    private const string ThunderbirdDraftWellKnownPath = "/.well-known/mail-v1.xml";

    /// <summary>Host público do Thunderbird (cobre domínio sem autoconfig próprio).</summary>
    public const string ThunderbirdCentralHost = "autoconfig.thunderbird.net";

    /// <summary>Caminho do serviço Autodiscover (mesmo no subdomínio e na raiz do domínio).</summary>
    private const string AutodiscoverPath = "/autodiscover/autodiscover.xml";

    /// <summary>Portas sondadas na heurística, na ordem em que fazem sentido hoje (465 → 587 → 25).</summary>
    public static readonly int[] ProbePorts = [465, 587, 25];

    /// <summary>Prefixo do banner SMTP (RFC 5321: o servidor abre com "220 ").</summary>
    private const string SmtpBannerPrefix = "220";

    /// <summary>
    /// Porta 25 (SMTP legado). Nunca é sugerida sozinha: ela é quase sempre
    /// bloqueada na saída de rede de operador e, quando aceita, costuma ser texto
    /// claro. Só entra na heurística como último recurso DEPOIS de validação real.
    /// </summary>
    private const int LegacySmtpPort = 25;

    /// <summary>Máximo de redirecionamentos HTTP seguidos à mão (contrato: 2).</summary>
    private const int MaxRedirects = 2;

    /// <summary>Teto de caracteres lidos de uma resposta HTTP (XML de autoconfig é pequeno).</summary>
    private const int MaxResponseChars = 256 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IRedisService _redis;
    private readonly EmailOptions _options;
    private readonly ILogger<EmailAutoconfigService> _logger;

    public EmailAutoconfigService(
        IHttpClientFactory httpClientFactory,
        IRedisService redis,
        IOptions<EmailOptions> options,
        ILogger<EmailAutoconfigService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _redis = redis;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Cache criado sob demanda sobre o MESMO IRedisService. Não é injetado como
    /// tipo próprio para não aumentar a superfície do DI por um detalhe interno,
    /// e o lazy evita alocar um objeto em toda instância que nem chega a consultar.
    /// </summary>
    private EmailAutoconfigCache? _cache;
    private EmailAutoconfigCache Cache => _cache ??= new EmailAutoconfigCache(_redis);

    /// <summary>Timeout de cada etapa (DNS, HTTP, TCP). Vem de EmailOptions (4s por padrão).</summary>
    private TimeSpan StepTimeout => TimeSpan.FromSeconds(Math.Clamp(_options.AutoconfigStepTimeoutSeconds, 1, 30));

    // ------------------------------------------------------------------
    // DetectAsync — orquestração
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<EmailAutoconfigResult> DetectAsync(string emailAddress, CancellationToken ct = default)
    {
        var steps = new List<EmailAutoconfigStep>();

        // Orçamento TOTAL da descoberta por cima do token de quem chamou: cada
        // passo tem o próprio timeout (4s), mas seis passos encadeados passariam
        // de 12s — e a tela ficaria esperando. O orçamento curto-circuita o resto.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.AutoconfigTotalTimeoutSeconds, 2, 60)));

        try
        {
            var address = emailAddress?.Trim();
            if (string.IsNullOrEmpty(address) || !EmailSettingsCatalog.IsValidAddress(address))
            {
                // Sem endereço válido não há domínio para consultar: encerra sem
                // tocar a rede. (Aceitar isso e "tentar o domínio da string"
                // geraria consulta DNS com lixo e tempo perdido.)
                steps.Add(Step(StepValidation, false, "Endereço de e-mail inválido: informe algo como operador@dominio.com.br.", 0));
                return EmailAutoconfigResult.NotFound(steps, "Informe um endereço de e-mail válido para descobrir o servidor.");
            }

            var domain = address[(address.LastIndexOf('@') + 1)..].Trim().TrimEnd('.').ToLowerInvariant();
            steps.Add(Step(StepValidation, true, $"Endereço válido. Domínio consultado: {domain}.", 0));

            // Cache antes de qualquer rede: 24h no sucesso, 5 min no fracasso.
            var cached = await Cache.GetAsync(domain, budget.Token);
            if (cached is not null)
            {
                var stepsFromCache = cached.Steps is { Count: > 0 }
                    ? cached.Steps
                    : [Step("cache", cached.Found, "Resultado recuperado do cache.", 0)];

                if (cached.Found && cached.Host is not null)
                {
                    var suggested = EmailSettingsCatalog.Normalize(new EmailSettings
                    {
                        Host = cached.Host,
                        Port = cached.Port,
                        Security = ParseSecurity(cached.Security, cached.Port),
                        FromAddress = address,
                        Provider = cached.Provider,
                        DetectionSource = cached.DetectionSource,
                        // Data ORIGINAL da detecção: reusar "agora" faria o
                        // console mostrar uma descoberta recente que nunca houve.
                        DetectedAtUtc = cached.DetectedAtUtc,
                    });

                    return new EmailAutoconfigResult(true, suggested, stepsFromCache, cached.Provider, null);
                }

                return EmailAutoconfigResult.NotFound(
                    stepsFromCache,
                    cached.Error ?? "Nenhum servidor de saída foi encontrado para este domínio.",
                    cached.Provider);
            }

            var result = await DetectUncachedAsync(address, domain, steps, budget.Token);

            // Guarda o resultado (sucesso OU fracasso) para a próxima chamada do
            // mesmo domínio. O TTL é decidido pela própria entrada do cache.
            await Cache.SetAsync(domain, ToCacheEntry(result), CancellationToken.None);

            return result;
        }
        catch (OperationCanceledException)
        {
            // Cancelamento do chamador e estouro do orçamento caem aqui. O
            // contrato proíbe lançar, então viram resultado negativo explicando
            // se o operador cancelou ou se o tempo acabou.
            var reason = ct.IsCancellationRequested
                ? "Descoberta cancelada."
                : $"A descoberta excedeu o tempo limite de {_options.AutoconfigTotalTimeoutSeconds}s.";
            steps.Add(Step("timeout", false, reason, 0));
            return EmailAutoconfigResult.NotFound(steps, reason);
        }
        catch (Exception ex)
        {
            // Rede de segurança: nenhum caminho deveria chegar aqui, mas a
            // descoberta roda dentro de um request da API — uma exceção
            // inesperada não pode virar 500 para o operador.
            _logger.LogWarning(ex, "Falha inesperada na descoberta de autoconfig de e-mail.");
            const string reason = "Não foi possível concluir a descoberta automática (falha inesperada).";
            steps.Add(Step("erro", false, reason, 0));
            return EmailAutoconfigResult.NotFound(steps, reason);
        }
    }

    /// <summary>A cadeia propriamente dita, já sem cache e sem tratamento externo.</summary>
    private async Task<EmailAutoconfigResult> DetectUncachedAsync(
        string address,
        string domain,
        List<EmailAutoconfigStep> steps,
        CancellationToken ct)
    {
        // (a) Tabela estática — sem rede, então roda mesmo com o orçamento estourado.
        var known = EmailKnownProviders.FindByDomain(domain);
        if (known is not null)
        {
            var detail = EmailKnownProviders.RequiresLocalBridge(known)
                ? $"Provedor '{known.Name}' reconhecido pelo domínio. Ele exige o Proton Mail Bridge local: {known.Host}:{known.Port}."
                : $"Provedor '{known.Name}' reconhecido pelo domínio: {known.Host}:{known.Port}.";
            steps.Add(Step(StepKnownProvider, true, detail, 0));
            return Found(EmailKnownProviders.BuildSuggested(known, address, EmailKnownProviders.DetectionSource), steps, known.Name);
        }

        steps.Add(Step(StepKnownProvider, false, $"O domínio {domain} não está na tabela de provedores conhecidos.", 0));

        // O MX primário é capturado mesmo quando o passo (b) não fecha a
        // descoberta: ele é a entrada da reexecução do autoconfig (passo d), que
        // é o que encontra provedor de hospedagem (Locaweb/KingHost/Hostinger).
        var mxOutcome = await TryMxAsync(domain, address, steps, ct);

        return mxOutcome.Result
            ?? await TrySrvAsync(domain, address, steps, ct)
            ?? await TryThunderbirdAsync(domain, address, mxOutcome.PrimaryMx, steps, ct)
            ?? await TryAutodiscoverAsync(address, domain, steps, ct)
            ?? await TryHeuristicAsync(domain, address, steps, ct)
            ?? EmailAutoconfigResult.NotFound(steps, "Nenhum servidor de saída foi encontrado para este domínio. "
                + "Preencha o host e a porta manualmente e use 'Testar conexão' para confirmar.");
    }

    /// <summary>Fecha a descoberta com sucesso, anexando o rótulo do provedor.</summary>
    private static EmailAutoconfigResult Found(EmailSettings suggested, List<EmailAutoconfigStep> steps, string? provider) =>
        new(true, suggested, steps, provider ?? suggested.Provider, null);

    /// <summary>Cria um passo já com o detalhe aparado (a UI mostra texto, não stack trace).</summary>
    private static EmailAutoconfigStep Step(string name, bool success, string detail, long elapsedMs) =>
        new(name, success, detail, (int)Math.Clamp(elapsedMs, 0, int.MaxValue));

    /// <summary>Detalhe de exceção sempre com o tipo na frente: "SocketException: ...".</summary>
    private static string Describe(Exception ex) => ex switch
    {
        OperationCanceledException => "tempo limite do passo esgotado",
        SocketException se => $"erro de rede (SocketException): {se.SocketErrorCode}",
        AuthenticationException => "falha de TLS: o servidor não completou o handshake",
        HttpRequestException hre => $"falha de HTTP: {hre.Message}",
        _ => $"{ex.GetType().Name}: {ex.Message}",
    };

    // ------------------------------------------------------------------
    // (b) DNS MX
    // ------------------------------------------------------------------

    /// <summary>
    /// Consulta os registros MX do domínio. Quando o MX pertence a um provedor
    /// conhecido, usa a CONVENÇÃO dele — é o caso de domínio próprio em Google
    /// Workspace/Microsoft 365, em que a tabela por domínio nunca acertaria.
    ///
    /// MX que não casa provedor conhecido NÃO vira sugestão: o MX aponta para o
    /// servidor de RECEBIMENTO e o de envio costuma ser outro (aceitar o MX como
    /// host de saída é o erro clássico que faz o envio falhar depois).
    /// </summary>
    /// <summary>
    /// Resultado do passo MX: o candidato (quando o MX identifica provedor
    /// conhecido) e o MX de maior prioridade, que a etapa seguinte reexecuta.
    ///
    /// Vem como TUPLA, e não como parâmetro <c>out</c>, porque método assíncrono
    /// não aceita <c>out</c> em C# — e o MX primário precisa sobreviver mesmo
    /// quando este passo NÃO fecha a descoberta (é justamente o caso em que a
    /// reexecução sobre o MX encontra o provedor).
    /// </summary>
    private sealed record MxStepOutcome(EmailAutoconfigResult? Result, string? PrimaryMx);

    private async Task<MxStepOutcome> TryMxAsync(
        string domain,
        string address,
        List<EmailAutoconfigStep> steps,
        CancellationToken ct)
    {
        string? primaryMx = null;
        var watch = Stopwatch.StartNew();
        try
        {
            var lookup = new LookupClient(new LookupClientOptions
            {
                // O timeout do DnsClient é por consulta; o teto do passo continua
                // sendo o orçamento do DetectAsync, que cobre a soma das tentativas.
                Timeout = StepTimeout,
                Retries = 1,
                UseCache = false,
            });

            var response = await lookup.QueryAsync(domain, QueryType.MX, cancellationToken: ct);
            var records = response.Answers.MxRecords()
                .OrderBy(r => r.Preference)
                .ToList();

            if (records.Count == 0)
            {
                steps.Add(Step(StepDnsMx, false, $"Nenhum registro MX publicado para {domain}.", watch.ElapsedMilliseconds));
                return new MxStepOutcome(null, null);
            }

            var names = records.Select(r => r.Exchange.Value.TrimEnd('.')).ToList();

            // O MX de MAIOR prioridade (menor valor numérico, já ordenado acima) é
            // o que a etapa seguinte reexecuta. Guardar aqui — e não consultar o
            // DNS de novo depois — mantém uma única consulta por descoberta.
            primaryMx = names.FirstOrDefault();

            foreach (var mx in names)
            {
                if (!EmailKnownProviders.TryMatchMx(mx, out var provider, out var matchedSuffix) || provider is null)
                    continue;

                var suggested = EmailKnownProviders.BuildSuggested(provider, address, EmailKnownProviders.MxDetectionSource);
                steps.Add(Step(StepDnsMx, true,
                    $"MX {mx} indica {provider.Name} (sufixo '{matchedSuffix}'): {provider.Host}:{provider.Port}.",
                    watch.ElapsedMilliseconds));
                return new MxStepOutcome(Found(suggested, steps, provider.Name), primaryMx);
            }

            steps.Add(Step(StepDnsMx, false,
                $"MX de {domain} ({string.Join(", ", names)}) não corresponde a nenhum provedor conhecido. "
                + "O MX indica RECEBIMENTO — o servidor de envio pode ser outro, então seguimos para as próximas tentativas.",
                watch.ElapsedMilliseconds));
            return new MxStepOutcome(null, primaryMx);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            steps.Add(Step(StepDnsMx, false, $"Consulta MX falhou: {Describe(ex)}.", watch.ElapsedMilliseconds));
            return new MxStepOutcome(null, null);
        }
    }

    // ------------------------------------------------------------------
    // (c) DNS SRV (RFC 6186 / 8314)
    // ------------------------------------------------------------------

    /// <summary>
    /// SRV consultados, com a porta canônica de cada um e a segurança esperada.
    ///
    /// ATENÇÃO AO NOME (erro fácil de cometer e já corrigido aqui): o label para
    /// IMPLICIT TLS na 465 é <c>_submissions._tcp</c> — com "s" no fim —, conforme
    /// a RFC 8314 §5.1. O <c>_submission._tcp</c> (sem "s") é o da RFC 6186 e
    /// aponta para a 587 com STARTTLS. São serviços DIFERENTES; consultar só um
    /// deles perde metade dos provedores.
    ///
    /// A ORDEM DE PREFERÊNCIA dos resultados é outra coisa (ver
    /// <see cref="PreferImplicitTls"/>): a RFC 8314 §4.5.2 diz que o cliente deve
    /// PREFERIR implicit TLS, então o resultado da 465 vence mesmo com prioridade
    /// pior — não basta consultar na ordem.
    /// </summary>
    private static readonly (string Service, int Port, EmailTransportSecurity Security)[] SrvTargets =
    [
        ("_submissions._tcp", 465, EmailTransportSecurity.SslOnConnect),
        ("_submission._tcp", 587, EmailTransportSecurity.StartTls),
        ("_smtps._tcp", 465, EmailTransportSecurity.SslOnConnect),
        ("_smtp._tcp", 25, EmailTransportSecurity.Auto),
    ];

    /// <summary>
    /// Labels SRV consultados, na ordem. Exposto para o teste poder afirmar que
    /// <c>_submissions._tcp</c> (RFC 8314, implicit TLS na 465) E
    /// <c>_submission._tcp</c> (RFC 6186, STARTTLS na 587) estão AMBOS presentes —
    /// é o erro mais fácil de cometer nesta etapa e o que mais silenciosamente
    /// reduz a cobertura da descoberta.
    /// </summary>
    public static IReadOnlyList<string> SrvServices { get; } =
        [.. SrvTargets.Select(t => t.Service)];

    /// <summary>Um SRV de envio já resolvido, guardado para a decisão final.</summary>
    private sealed record SrvCandidate(
        string QueryName,
        string Host,
        int Port,
        int Priority,
        EmailTransportSecurity Security);

    /// <summary>
    /// Verdadeiro quando o candidato usa implicit TLS — porta 465 ou o serviço
    /// <c>_submissions._tcp</c>/<c>_smtps._tcp</c>. A RFC 8314 §4.5.2 pede que o
    /// cliente PREFIRA essa forma: TLS desde o primeiro byte não depende de o
    /// servidor honrar STARTTLS depois de um hello em texto claro.
    /// </summary>
    private static bool PreferImplicitTls(SrvCandidate candidate) =>
        candidate.Port == EmailSettingsCatalog.SslOnConnectPort
        || candidate.Security == EmailTransportSecurity.SslOnConnect
        || candidate.QueryName.StartsWith("_submissions", StringComparison.OrdinalIgnoreCase)
        || candidate.QueryName.StartsWith("_smtps", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Consulta os quatro SRV de envio (ver <see cref="SrvTargets"/>) e escolhe o
    /// melhor resultado: implicit TLS primeiro (RFC 8314 §4.5.2) e, dentro da
    /// mesma classe, a menor prioridade numérica (RFC 2782).
    /// </summary>
    private async Task<EmailAutoconfigResult?> TrySrvAsync(string domain, string address, List<EmailAutoconfigStep> steps, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var attempted = new List<string>();

        try
        {
            var lookup = new LookupClient(new LookupClientOptions
            {
                Timeout = StepTimeout,
                Retries = 1,
                UseCache = false,
            });

            // Coleta TODOS os serviços antes de decidir. Motivo: a RFC 8314 §4.5.2
            // manda PREFERIR implicit TLS, então o resultado da 465 (_submissions/
            // _smtps) precisa ganhar da 587 (_submission) mesmo tendo prioridade
            // pior. Decidir no primeiro que responde escolheria a 587 sempre que
            // ela existisse, contra a recomendação.
            var encontrados = new List<SrvCandidate>();

            foreach (var (service, canonicalPort, security) in SrvTargets)
            {
                var queryName = $"{service}.{domain}";
                attempted.Add(service);

                var response = await lookup.QueryAsync(queryName, QueryType.SRV, cancellationToken: ct);
                var record = response.Answers.SrvRecords()
                    .OrderBy(r => r.Priority)
                    .ThenByDescending(r => r.Weight)
                    .FirstOrDefault();

                if (record is null)
                    continue;

                var host = EmailSettingsCatalog.NormalizeHost(record.Target.Value);
                if (host is null)
                    continue;

                // A porta do SRV é a FONTE DE VERDADE (é o ponto do registro). Só
                // quando ela vem inválida usamos a porta canônica do serviço.
                var port = record.Port is > 0 and <= 65535 ? record.Port : canonicalPort;

                encontrados.Add(new SrvCandidate(queryName, host, port, record.Priority, security));
            }

            if (encontrados.Count == 0)
            {
                steps.Add(Step(StepDnsSrv, false,
                    $"Nenhum registro SRV de envio para {domain} (consultado: {string.Join(", ", attempted)}).",
                    watch.ElapsedMilliseconds));
                return null;
            }

            // Preferência por implicit TLS (RFC 8314 §4.5.2) e, dentro da mesma
            // classe, prioridade numérica menor primeiro (RFC 2782).
            var chosen = encontrados
                .OrderByDescending(c => PreferImplicitTls(c))
                .ThenBy(c => c.Priority)
                .First();

            var srvSuggested = EmailSettingsCatalog.Normalize(new EmailSettings
            {
                Host = chosen.Host,
                Port = chosen.Port,
                // Porta 465 é SMTPS por definição: a porta manda na segurança.
                Security = chosen.Port == EmailSettingsCatalog.SslOnConnectPort
                    ? EmailTransportSecurity.SslOnConnect
                    : chosen.Security,
                FromAddress = address,
                DetectionSource = SourceSrv,
                DetectedAtUtc = DateTimeOffset.UtcNow,
            });

            steps.Add(Step(StepDnsSrv, true,
                $"SRV {chosen.QueryName} aponta para {chosen.Host}:{chosen.Port} "
                + $"(prioridade {chosen.Priority}; de {encontrados.Count} registro(s) encontrado(s)).",
                watch.ElapsedMilliseconds));
            return Found(srvSuggested, steps, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            steps.Add(Step(StepDnsSrv, false, $"Consulta SRV falhou: {Describe(ex)}.", watch.ElapsedMilliseconds));
            return null;
        }
    }

    // ------------------------------------------------------------------
    // (d) Thunderbird autoconfig
    // ------------------------------------------------------------------

    /// <summary>
    /// Domínios sobre os quais o autoconfig/ISPDB é reexecutado: o do endereço e
    /// os derivados do MX de MAIOR PRIORIDADE.
    ///
    /// Por que o MX entra aqui: provedor de hospedagem publica a configuração sob
    /// o PRÓPRIO domínio, não sob o do cliente. Locaweb é o caso de referência —
    /// o host é <c>smtplw.com.br</c>, que não segue <c>smtp.&lt;dominio&gt;</c> e
    /// por isso NÃO seria achado nem pela tabela nem pela heurística. Partindo do
    /// MX (<c>mx01.locaweb.com.br</c>) chega-se a <c>locaweb.com.br</c> e de lá o
    /// ISPDB responde.
    ///
    /// Duas derivas são tentadas, porque provedor publica sob uma ou outra:
    /// <list type="bullet">
    /// <item><c>%MXFULLDOMAIN%</c> — o próprio MX sem o primeiro componente
    /// (mx01.locaweb.com.br → locaweb.com.br);</item>
    /// <item><c>%MXBASEDOMAIN%</c> — o domínio registrável do MX
    /// (mx01.mail.empresa.com.br → empresa.com.br), que precisa da lista curta de
    /// sufixos de dois níveis (ver <see cref="RootDomain"/>).</item>
    /// </list>
    ///
    /// A ordem importa: próprio domínio primeiro (é o caso comum e mais barato),
    /// depois o MX. O teto de domínios distintos evita que um domínio com muitos
    /// MXs consuma o orçamento de 12s só montando URL.
    /// </summary>
    public static IReadOnlyList<string> BuildLookupDomains(string domain, string? primaryMx = null)
    {
        var result = new List<string>();
        var normalized = EmailSettingsCatalog.NormalizeHost(domain);
        if (normalized is not null)
            result.Add(normalized);

        var mx = EmailSettingsCatalog.NormalizeHost(primaryMx);
        if (mx is not null)
        {
            // %MXFULLDOMAIN%: MX sem o primeiro rótulo.
            var dot = mx.IndexOf('.');
            if (dot > 0 && dot < mx.Length - 1)
                AddUnique(result, mx[(dot + 1)..]);

            // %MXBASEDOMAIN%: domínio registrável do MX.
            var baseDomain = RootDomain(mx);
            if (baseDomain is not null)
                AddUnique(result, baseDomain);
        }

        return result;

        static void AddUnique(List<string> list, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)
                && !list.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(value);
            }
        }
    }

    /// <summary>
    /// URLs do Thunderbird autoconfig, na ordem VERIFICADA em 2026-11-30:
    /// <list type="number">
    /// <item><c>https://autoconfig.&lt;dominio&gt;/.well-known/mail-v1.xml?emailaddress=...</c>
    /// — draft-bucksch-autoconfig-01, a forma mais recente;</item>
    /// <item><c>https://&lt;dominio&gt;/.well-known/autoconfig/mail/config-v1.1.xml</c>
    /// — o well-known clássico no domínio;</item>
    /// <item><c>https://autoconfig.&lt;dominio&gt;/mail/config-v1.1.xml</c>
    /// — o caminho legado do subdomínio dedicado;</item>
    /// <item><c>https://autoconfig.thunderbird.net/v1.1/&lt;dominio&gt;</c>
    /// — ISPDB público do Thunderbird (confirmado ATIVO, devolve 200 para
    /// gmail/outlook/yahoo/hotmail/office365). É o que cobre domínio que não
    /// publica autoconfig próprio.</item>
    /// </list>
    ///
    /// NÃO existe base pública em <c>autoconfig.ispdb.net</c> (devolve 404) — o
    /// nome aparece em documentação antiga e é armadilha.
    /// </summary>
    /// <param name="domain">Domínio consultado (para o ISPDB) OU o domínio do MX, no caminho de re-execução.</param>
    /// <param name="emailAddress">Endereço para a query <c>emailaddress</c> da draft 01 (opcional).</param>
    public static IReadOnlyList<string> BuildThunderbirdUrls(string domain, string? emailAddress = null)
    {
        var urls = new List<string>();

        // A query só entra quando há endereço: provedor pode rejeitar
        // "emailaddress=" vazio, e aí a primeira URL falharia por detalhe nosso.
        var query = string.IsNullOrWhiteSpace(emailAddress)
            ? string.Empty
            : $"?emailaddress={Uri.EscapeDataString(emailAddress)}";

        urls.Add($"https://autoconfig.{domain}{ThunderbirdDraftWellKnownPath}{query}");
        urls.Add($"https://{domain}/.well-known/autoconfig/mail/config-v1.1.xml");
        urls.Add($"https://autoconfig.{domain}/mail/config-v1.1.xml");
        urls.Add($"https://{ThunderbirdCentralHost}/v1.1/{domain}");

        return urls;
    }

    /// <summary>
    /// Tenta as três URLs públicas do Thunderbird autoconfig. O XML é lido com o
    /// parser tolerante e, quando traz servidor de saída, o CANDIDATO AINDA PASSA
    /// pela validação TLS antes de ser aceito — um XML publicado não prova que o
    /// host responde nem que o certificado dele vale.
    /// </summary>
    private async Task<EmailAutoconfigResult?> TryThunderbirdAsync(
        string domain,
        string address,
        string? primaryMx,
        List<EmailAutoconfigStep> steps,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var attempted = new List<string>();

        // Domínios consultados: o próprio e os derivados do MX. A RE-EXECUÇÃO
        // sobre o MX é o que descobre provedor cujo host não segue o padrão
        // smtp.<dominio> — Locaweb (smtplw.com.br) é o exemplo clássico: o
        // autoconfig está publicado sob o domínio do PROVEDOR, não do cliente.
        foreach (var candidateDomain in BuildLookupDomains(domain, primaryMx))
        {
            foreach (var url in BuildThunderbirdUrls(candidateDomain, address))
            {
                attempted.Add(url);
                try
                {
                    var response = await GetTextAsync(url, ct);
                    if (response is null)
                        continue;

                    // Portal cativo/proxy devolve 200 com HTML. Aceitar isso como
                    // "autoconfig encontrado" faria a descoberta anunciar lixo —
                    // por isso o tipo declarado é conferido ANTES do parser.
                    if (response.DeclaresHtml || !response.DeclaresXml)
                    {
                        steps.Add(Step(StepThunderbird, false,
                            $"{url} respondeu com Content-Type '{response.ContentType}' (esperado XML) — resposta ignorada.",
                            watch.ElapsedMilliseconds));
                        continue;
                    }

                    // O parser já exige a raiz <clientConfig> e devolve null para
                    // HTML/XML truncado. A checagem de versão fecha o caso de XML
                    // válido mas de OUTRO formato (resposta de erro do provedor).
                    if (!ThunderbirdAutoconfigParser.IsClientConfig(response.Body))
                        continue;

                    var parsed = ThunderbirdAutoconfigParser.Parse(response.Body, out var providerLabel);
                    if (parsed is null || string.IsNullOrWhiteSpace(parsed.Host))
                        continue;

                    // Provedor que anuncia socketType "plain" está dizendo que NÃO
                    // oferece TLS. Sugerir isso entregaria uma configuração
                    // insegura com a chancela de "detectado automaticamente" — o
                    // passo é registrado como FALHO com o motivo, e a cadeia segue.
                    if (parsed.Security == EmailTransportSecurity.None)
                    {
                        steps.Add(Step(StepThunderbird, false,
                            $"{url} publicou {parsed.Host}:{parsed.Port} com socketType sem TLS "
                            + "(o provedor não anuncia TLS) — candidato descartado por segurança.",
                            watch.ElapsedMilliseconds));
                        continue;
                    }

                    var probe = await ValidateCandidateAsync(parsed.Host!, parsed.Port, parsed.Security, ct);
                    if (!probe.Valid)
                    {
                        steps.Add(Step(StepThunderbird, false,
                            $"{url} publicou {parsed.Host}:{parsed.Port}, mas a validação falhou: {probe.Detail}",
                            watch.ElapsedMilliseconds));
                        continue;
                    }

                    var suggested = EmailSettingsCatalog.Normalize(parsed with
                    {
                        FromAddress = address,
                        Provider = providerLabel,
                        DetectionSource = SourceThunderbird,
                        DetectedAtUtc = DateTimeOffset.UtcNow,
                    });

                    steps.Add(Step(StepThunderbird, true,
                        $"{url} → {suggested.Host}:{suggested.Port} validado ({probe.Detail}).",
                        watch.ElapsedMilliseconds));
                    return Found(suggested, steps, providerLabel);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Uma URL que explode não cancela as outras.
                    steps.Add(Step(StepThunderbird, false, $"{url} falhou: {Describe(ex)}.", watch.ElapsedMilliseconds));
                }
            }
        }

        steps.Add(Step(StepThunderbird, false,
            $"Nenhuma configuração Thunderbird utilizável para {domain} (tentado: {attempted.Count} URL(s)).",
            watch.ElapsedMilliseconds));
        return null;
    }

    // ------------------------------------------------------------------
    // (e) Microsoft Autodiscover
    // ------------------------------------------------------------------

    /// <summary>
    /// Endpoints do Autodiscover, na ordem de tentativa.
    ///
    /// São QUATRO na prática (não dois): provedores como IONOS/1&amp;1 publicam
    /// APENAS o último — <c>http://&lt;dominio&gt;/autodiscover/autodiscover.xml</c>
    /// com redirecionamento — e ignorá-lo deixa esses domínios sem descoberta.
    ///
    /// REGRA DE SEGURANÇA: os endpoints <c>http://</c> (porta 80) só entram com
    /// <see cref="EmailOptions.AllowPlainHttpAutodiscover"/> ligado (default
    /// false) e ficam por ÚLTIMO, para nunca serem preferidos quando o https
    /// funciona. Nesse caminho NENHUMA credencial é enviada — a requisição POX
    /// leva só o endereço do operador, que é o mínimo para o serviço responder.
    /// </summary>
    public static IReadOnlyList<string> BuildAutodiscoverUrls(string domain, bool allowPlainHttp = false)
    {
        var urls = new List<string>
        {
            // 1) e 2) https: subdomínio dedicado e raiz do domínio.
            $"https://autodiscover.{domain}{AutodiscoverPath}",
            $"https://{domain}{AutodiscoverPath}",
        };

        if (allowPlainHttp)
        {
            // 3) http no subdomínio dedicado.
            urls.Add($"http://autodiscover.{domain}{AutodiscoverPath}");
            // 4) http na RAIZ — o único que IONOS/1&1 publica (responde com
            //    redirect para o endpoint real; o redirect é seguido à mão, com
            //    revalidação de destino, no máximo 2 saltos).
            urls.Add($"http://{domain}{AutodiscoverPath}");
        }

        return urls;
    }

    /// <summary>
    /// Corpo da requisição Autodiscover (POX). Sem credencial nenhuma: o serviço
    /// responde a configuração pública a partir do endereço, e credencial em
    /// descoberta é justamente o que a seção 7.6 do contrato proíbe.
    ///
    /// A ORDEM DOS ELEMENTOS É CONTRATO: <c>&lt;EMailAddress&gt;</c> tem de vir
    /// ANTES de <c>&lt;AcceptableResponseSchema&gt;</c>. Com a ordem invertida o
    /// Exchange responde <c>&lt;ErrorCode&gt;600&lt;/ErrorCode&gt;</c> ("Invalid
    /// Request") e a descoberta falharia sem que nada estivesse errado na rede.
    /// Por isso o corpo é montado por construção (XElement na ordem certa) e não
    /// por concatenação de string — assim a ordem não depende de quem edita.
    /// </summary>
    public static string BuildAutodiscoverRequest(string emailAddress)
    {
        XNamespace ns = "http://schemas.microsoft.com/exchange/autodiscover/outlook/requestschema/2006";

        var request = new XDocument(
            new XElement(ns + "Autodiscover",
                new XElement(ns + "Request",
                    // Ordem obrigatória — não reordene.
                    new XElement(ns + "EMailAddress", emailAddress),
                    new XElement(ns + "AcceptableResponseSchema",
                        "http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006"))));

        return request.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Procura um <c>redirectUrl</c> nas respostas POX já obtidas.
    ///
    /// Recebe as URLs JÁ tentadas em vez de repetir as requisições: a resposta que
    /// pediu o redirect é a mesma que acabou de ser lida, então basta perguntar de
    /// novo a cada uma (o custo é uma requisição HTTP, não uma varredura nova).
    /// O destino passa por <see cref="IsAllowedRedirectTarget"/> antes de ser
    /// devolvido — um RedirectUrl para http:// sem a opção ligada, ou para outro
    /// esquema, é descartado.
    /// </summary>
    private async Task<string?> TryAutodiscoverRedirectAsync(
        string body,
        List<string> attempted,
        List<EmailAutoconfigStep> steps,
        CancellationToken ct)
    {
        foreach (var url in attempted)
        {
            try
            {
                var response = await PostAsync(url, body, "text/xml", ct);
                if (response is null)
                    continue;

                var redirect = MicrosoftAutodiscoverParser.ReadRedirectUrl(response.Body);
                if (redirect is null)
                    continue;

                if (!Uri.TryCreate(redirect, UriKind.Absolute, out var target) || !IsAllowedRedirectTarget(target))
                {
                    steps.Add(Step(StepAutodiscover, false,
                        $"{url} pediu redirect para '{redirect}', que não é um destino http/https permitido — ignorado.",
                        0));
                    continue;
                }

                return redirect;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Best-effort: se nem a resposta de redirect pôde ser lida, a
                // cadeia simplesmente segue para a heurística.
            }
        }

        return null;
    }

    /// <summary>
    /// POST XML no Autodiscover: duas URLs https (subdomínio dedicado e raiz) e a
    /// http:// SOMENTE com a opção ligada — o endpoint legado responde em texto
    /// claro e isso exporia o endereço do operador a quem observa a rede.
    /// </summary>
    private async Task<EmailAutoconfigResult?> TryAutodiscoverAsync(string address, string domain, List<EmailAutoconfigStep> steps, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var attempted = new List<string>();
        var body = BuildAutodiscoverRequest(address);

        foreach (var url in BuildAutodiscoverUrls(domain, _options.AllowPlainHttpAutodiscover))
        {
            attempted.Add(url);
            try
            {
                var response = await PostAsync(url, body, "text/xml", ct);
                if (response is null)
                    continue;

                var parsed = MicrosoftAutodiscoverParser.Parse(response.Body, out var providerLabel);
                if (parsed is null || string.IsNullOrWhiteSpace(parsed.Host))
                    continue;

                // Candidato que só existe na porta 25 (legado, quase sempre sem
                // TLS e bloqueado em rede de operador) NÃO vira sugestão: é
                // melhor devolver Found=false com o motivo do que entregar uma
                // configuração que não funciona (ou que manda credencial em claro).
                if (parsed.Port == LegacySmtpPort && parsed.Security == EmailTransportSecurity.None)
                {
                    steps.Add(Step(StepAutodiscover, false,
                        $"{url} indicou {parsed.Host}:25 sem TLS (SMTP legado) — candidato descartado por segurança.",
                        watch.ElapsedMilliseconds));
                    continue;
                }

                var probe = await ValidateCandidateAsync(parsed.Host!, parsed.Port, parsed.Security, ct);
                if (!probe.Valid)
                {
                    steps.Add(Step(StepAutodiscover, false,
                        $"{url} indicou {parsed.Host}:{parsed.Port}, mas a validação falhou: {probe.Detail}",
                        watch.ElapsedMilliseconds));
                    continue;
                }

                var suggested = EmailSettingsCatalog.Normalize(parsed with
                {
                    FromAddress = address,
                    Provider = providerLabel,
                    DetectionSource = SourceAutodiscover,
                    DetectedAtUtc = DateTimeOffset.UtcNow,
                });

                steps.Add(Step(StepAutodiscover, true,
                    $"{url} → {suggested.Host}:{suggested.Port} validado ({probe.Detail}).",
                    watch.ElapsedMilliseconds));
                return Found(suggested, steps, providerLabel);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                steps.Add(Step(StepAutodiscover, false, $"{url} falhou: {Describe(ex)}.", watch.ElapsedMilliseconds));
            }
        }

        // Nenhuma URL respondeu com configuração. Antes de desistir, uma última
        // tentativa: a resposta POX pode ter pedido redirectUrl — e é assim que
        // alguns provedores (IONOS/1&1) só entregam o resultado. O redirect é
        // seguido com revalidação de destino, herdando o teto de 2 saltos.
        var redirectUrl = await TryAutodiscoverRedirectAsync(body, attempted, steps, ct);
        if (redirectUrl is not null)
        {
            try
            {
                var redirected = await PostAsync(redirectUrl, body, "text/xml", ct);
                if (redirected is not null)
                {
                    var parsed = MicrosoftAutodiscoverParser.Parse(redirected.Body, out var providerLabel);
                    if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.Host))
                    {
                        var probe = await ValidateCandidateAsync(parsed.Host!, parsed.Port, parsed.Security, ct);
                        if (probe.Valid)
                        {
                            var suggested = EmailSettingsCatalog.Normalize(parsed with
                            {
                                FromAddress = address,
                                Provider = providerLabel,
                                DetectionSource = SourceAutodiscover,
                                DetectedAtUtc = DateTimeOffset.UtcNow,
                            });

                            steps.Add(Step(StepAutodiscover, true,
                                $"Redirect do Autodiscover ({redirectUrl}) → {suggested.Host}:{suggested.Port} validado ({probe.Detail}).",
                                watch.ElapsedMilliseconds));
                            return Found(suggested, steps, providerLabel);
                        }

                        steps.Add(Step(StepAutodiscover, false,
                            $"Redirect do Autodiscover indicou {parsed.Host}:{parsed.Port}, mas a validação falhou: {probe.Detail}",
                            watch.ElapsedMilliseconds));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                steps.Add(Step(StepAutodiscover, false, $"Redirect do Autodiscover falhou: {Describe(ex)}.", watch.ElapsedMilliseconds));
            }
        }

        steps.Add(Step(StepAutodiscover, false,
            $"Nenhum Autodiscover respondeu para {domain} (tentado: {string.Join(", ", attempted)}).",
            watch.ElapsedMilliseconds));
        return null;
    }

    // ------------------------------------------------------------------
    // (f) Heurística + validação TCP/TLS real
    // ------------------------------------------------------------------

    /// <summary>
    /// Último recurso: nomes convencionais (<c>smtp.&lt;dominio&gt;</c>,
    /// <c>mail.&lt;dominio&gt;</c>, <c>smtp./mail.&lt;dominio-raiz&gt;</c>)
    /// validados por conexão TCP REAL, com leitura do banner 220 (RFC 5321) e
    /// handshake TLS com validação de certificado.
    ///
    /// A validação é o que separa "chute" de "descoberta": o nome pode existir no
    /// DNS e não ter SMTP nenhum atrás. Candidato que não passar é descartado com
    /// o motivo registrado no passo.
    /// </summary>
    private async Task<EmailAutoconfigResult?> TryHeuristicAsync(string domain, string address, List<EmailAutoconfigStep> steps, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var attempted = new List<string>();
        var rejectionReasons = new List<string>();

        foreach (var host in BuildHeuristicHosts(domain))
        {
            foreach (var port in ProbePorts)
            {
                attempted.Add($"{host}:{port}");

                var security = port switch
                {
                    EmailSettingsCatalog.SslOnConnectPort => EmailTransportSecurity.SslOnConnect,
                    587 => EmailTransportSecurity.StartTls,
                    // Porta 25 é o legado: sem TLS por padrão. Fica Auto para o
                    // MailKit resolver pelo que o servidor oferecer — e o
                    // validador reprova texto claro fora de host local.
                    _ => EmailTransportSecurity.Auto,
                };

                var probe = await ValidateCandidateAsync(host, port, security, ct, collectBanner: true);
                if (!probe.Valid)
                {
                    rejectionReasons.Add($"{host}:{port} — {probe.Detail}");
                    continue;
                }

                var suggested = EmailSettingsCatalog.Normalize(new EmailSettings
                {
                    Host = host,
                    Port = port,
                    Security = security,
                    FromAddress = address,
                    DetectionSource = SourceHeuristic,
                    DetectedAtUtc = DateTimeOffset.UtcNow,
                });

                steps.Add(Step(StepSmtpProbe, true,
                    $"{host}:{port} respondeu e o certificado foi validado ({probe.Detail}).",
                    watch.ElapsedMilliseconds));
                return Found(suggested, steps, null);
            }
        }

        // O detalhe agrupa os motivos para a UI não mostrar nove linhas soltas.
        var detail = rejectionReasons.Count == 0
            ? $"Nenhum host convencional respondeu (tentado: {string.Join(", ", attempted)})."
            : $"Nenhum candidato passou na validação: {string.Join(" | ", rejectionReasons.Take(6))}"
              + (rejectionReasons.Count > 6 ? $" (+{rejectionReasons.Count - 6} tentativas)" : ".");

        steps.Add(Step(StepSmtpProbe, false, detail, watch.ElapsedMilliseconds));
        return null;
    }

    /// <summary>
    /// Nomes convencionais de servidor de saída, do mais provável ao menos.
    /// <c>smtp.&lt;raiz&gt;</c> cobre o caso comum de o domínio ser um subdomínio
    /// (mail.empresa.com.br → smtp.empresa.com.br).
    /// </summary>
    public static IReadOnlyList<string> BuildHeuristicHosts(string domain)
    {
        var normalized = EmailSettingsCatalog.NormalizeHost(domain) ?? domain.Trim().ToLowerInvariant();
        var hosts = new List<string> { $"smtp.{normalized}", $"mail.{normalized}" };

        var root = RootDomain(normalized);
        if (root is not null)
        {
            foreach (var candidate in new[] { $"smtp.{root}", $"mail.{root}" })
            {
                if (!hosts.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    hosts.Add(candidate);
            }
        }

        return hosts;
    }

    /// <summary>
    /// Domínio "raiz" (registrável) aproximado: os DOIS últimos rótulos, ou TRÊS
    /// quando os dois últimos formam um sufixo de segundo nível conhecido.
    ///
    /// O caso que obriga essa função a existir: em <c>mail.empresa.com.br</c> o
    /// "raiz" precisa ser <c>empresa.com.br</c>, não <c>com.br</c> — sem isso a
    /// heurística tentaria <c>smtp.com.br</c> (que não existe) e ainda perderia o
    /// palpite útil. O mesmo vale para co.uk, com.mx, com.ar, com.pt.
    ///
    /// LIMITAÇÃO ASSUMIDA E DOCUMENTADA: isto NÃO é a Public Suffix List. A PSL
    /// tem milhares de entradas e é publicada semanalmente; trazê-la como
    /// dependência (ou embutir os milhares de linhas) seria peso e manutenção
    /// desproporcionais ao ganho — o custo de errar aqui é tentar um host a mais,
    /// que simplesmente não responde, e a etapa seguinte continua. Por isso a
    /// lista é CURTA, EXPLÍCITA e cobre os sufixos de dois níveis relevantes para
    /// o público do produto (Brasil primeiro). Um sufixo novo entra aqui de
    /// propósito, por PR, quando aparecer em campo.
    /// </summary>
    public static string? RootDomain(string? domain)
    {
        var normalized = EmailSettingsCatalog.NormalizeHost(domain);
        if (normalized is null)
            return null;

        var labels = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length <= 2)
            return normalized;

        var lastTwo = $"{labels[^2]}.{labels[^1]}";

        // Sufixo de segundo nível conhecido: o domínio registrável são os três
        // últimos rótulos (empresa.com.br). Quando sobra só o próprio sufixo
        // (entrada "com.br"), devolvemos ele mesmo — não há rótulo a mais.
        if (KnownSecondLevelSuffixes.Contains(lastTwo))
            return labels.Length >= 3 ? $"{labels[^3]}.{lastTwo}" : lastTwo;

        return lastTwo;
    }

    /// <summary>
    /// Sufixos de DOIS níveis conhecidos (subconjunto explícito da PSL — ver a
    /// limitação documentada em <see cref="RootDomain"/>). Brasil primeiro, mais
    /// os internacionais que aparecem em caixa de operador brasileiro.
    /// </summary>
    private static readonly HashSet<string> KnownSecondLevelSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        // Brasil
        "com.br", "net.br", "org.br", "adv.br", "edu.br", "gov.br", "emp.br", "ind.br", "inf.br", "med.br", "psi.br", "tur.br", "tv.br", "art.br", "blog.br", "eco.br", "jus.br", "leg.br", "mp.br", "vet.br",
        // Internacionais comuns
        "co.uk", "org.uk", "me.uk", "com.mx", "com.ar", "com.pt", "co.jp", "com.au", "co.nz",
    };

    // ------------------------------------------------------------------
    // Validação de candidato (TCP + TLS conferido)
    // ------------------------------------------------------------------

    /// <summary>Resultado da validação de um candidato.</summary>
    /// <param name="Valid">true só quando conectou, o certificado validou E o nome do host bateu.</param>
    /// <param name="Detail">Texto legível (vai para o passo quando válido e para o motivo quando não).</param>
    public readonly record struct CandidateProbe(bool Valid, string Detail);

    /// <summary>
    /// Valida um candidato com conexão REAL.
    ///
    /// Porta 465 (<c>SSL/TLS direto</c>): TLS desde o primeiro byte, com
    /// <see cref="SslClientAuthenticationOptions.TargetHost"/> preenchido para o
    /// .NET conferir o NOME do certificado além da cadeia — sem isso um
    /// certificado VÁLIDO de outro domínio passaria e a descoberta entregaria um
    /// host de atacante. Nada de <c>RemoteCertificateValidationCallback</c>
    /// devolvendo true: quando o certificado não valida, o handshake falha aqui e
    /// o motivo vai para o passo.
    ///
    /// Demais portas: leitura do banner 220 (RFC 5321), EHLO e, quando o servidor
    /// anuncia STARTTLS, subida de TLS com a MESMA validação estrita. Servidor que
    /// NÃO oferece STARTTLS é reprovado — sugerir texto claro seria pior do que
    /// não sugerir nada.
    /// </summary>
    /// <param name="collectBanner">true para incluir o banner no detalhe (usado pelo passo heurístico).</param>
    public async Task<CandidateProbe> ValidateCandidateAsync(
        string host,
        int port,
        EmailTransportSecurity security,
        CancellationToken ct,
        bool collectBanner = false)
    {
        var timeout = StepTimeout;
        var useImplicitTls = port == EmailSettingsCatalog.SslOnConnectPort
            || security == EmailTransportSecurity.SslOnConnect;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeoutCts.Token);

            var raw = client.GetStream();

            if (useImplicitTls)
            {
                // O SslStream passa a ser o dono do stream (leaveInnerStreamOpen=false):
                // o using abaixo fecha a conexão inteira.
                using var implicitTls = await OpenTlsAsync(raw, host, timeoutCts.Token);
                var banner = await ReadSmtpResponseAsync(implicitTls, timeoutCts.Token);
                if (!IsSmtpBanner(banner))
                {
                    return new CandidateProbe(false,
                        $"porta {port} não respondeu com banner SMTP 220 após o TLS (recebido: '{Truncate(banner.Trim(), 60)}')");
                }

                var detail = collectBanner
                    ? $"SSL/TLS direto validado para '{host}'; banner: {Truncate(banner.Trim(), 80)}"
                    : $"SSL/TLS direto validado para '{host}' na porta {port}";
                return new CandidateProbe(true, detail);
            }

            using var plain = new SmtpConversation(raw);
            var plainBanner = await plain.ReadResponseAsync(timeoutCts.Token);
            if (!IsSmtpBanner(plainBanner))
            {
                return new CandidateProbe(false,
                    $"porta {port} não respondeu com banner SMTP 220 (recebido: '{Truncate(plainBanner.Trim(), 60)}')");
            }

            var capabilities = await plain.TryEhloAsync(host, timeoutCts.Token);
            var offersStartTls = capabilities.Any(c => c.StartsWith("STARTTLS", StringComparison.OrdinalIgnoreCase));
            var requiresAuth = capabilities.Any(c => c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase));

            if (!offersStartTls)
            {
                return new CandidateProbe(false,
                    $"o servidor respondeu na porta {port} mas não oferece STARTTLS "
                    + "(texto claro não é aceito pela descoberta; use um servidor com TLS)");
            }

            await plain.WriteAsync("STARTTLS\r\n", timeoutCts.Token);
            var startTlsResponse = await plain.ReadResponseAsync(timeoutCts.Token);
            if (!startTlsResponse.TrimStart().StartsWith("220", StringComparison.Ordinal))
            {
                return new CandidateProbe(false,
                    $"o servidor recusou STARTTLS: '{Truncate(startTlsResponse.Trim(), 60)}'");
            }

            using var tls = await OpenTlsAsync(raw, host, timeoutCts.Token);

            var bannerDetail = collectBanner
                ? $"banner: {Truncate(plainBanner.Trim(), 80)}"
                : "banner SMTP 220 recebido";
            var authDetail = requiresAuth ? " AUTH anunciado." : " Sem AUTH anunciado (confira usuário/senha depois).";

            return new CandidateProbe(true,
                $"{bannerDetail}, STARTTLS negociado com certificado validado para '{host}'.{authDetail}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new CandidateProbe(false,
                $"tempo limite de {timeout.TotalSeconds:0}s esgotado ao validar {host}:{port}");
        }
        catch (AuthenticationException ex)
        {
            // Aqui caem certificado expirado, nome do host errado no CN/SAN e
            // cadeia não confiável. O detalhe diz QUAL foi o problema: é o que o
            // operador precisa para decidir se é servidor interno ou interceptação.
            return new CandidateProbe(false, $"certificado TLS não validou para '{host}': {ex.Message}");
        }
        catch (Exception ex)
        {
            return new CandidateProbe(false, Describe(ex));
        }
    }

    /// <summary>
    /// Abre um SslStream sobre a conexão já estabelecida.
    ///
    /// Ponto ÚNICO de criação de TLS do serviço (SSL direto e STARTTLS passam
    /// por aqui) e onde os dois invariantes de segurança ficam visíveis:
    /// <c>TargetHost</c> preenchido (valida o NOME do certificado) e NENHUM
    /// callback de validação customizado — vale o repositório do sistema.
    /// </summary>
    private static async Task<SslStream> OpenTlsAsync(Stream inner, string host, CancellationToken ct)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                // SslProtocols.None = deixa o SO escolher (TLS 1.2+). Fixar versão
                // aqui é o caminho mais rápido para quebrar com servidor antigo.
                EnabledSslProtocols = SslProtocols.None,
                // A checagem de revogação fica com o sistema. Forçar Online aqui
                // faria a descoberta depender de um CRL/OCSP que pode não estar
                // acessível e transformaria indisponibilidade em "certificado
                // inválido" — falso negativo que assusta o operador.
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, ct);
        }
        catch
        {
            ssl.Dispose();
            throw;
        }

        return ssl;
    }

    /// <summary>Banner SMTP válido começa com "220" (RFC 5321).</summary>
    private static bool IsSmtpBanner(string response) =>
        response.TrimStart().StartsWith(SmtpBannerPrefix, StringComparison.Ordinal);

    /// <summary>Lê uma resposta SMTP completa (linhas "250-..." até "250 ").</summary>
    private static async Task<string> ReadSmtpResponseAsync(Stream stream, CancellationToken ct)
    {
        var builder = new StringBuilder();
        var single = new byte[1];
        var line = new StringBuilder();
        var lines = 0;

        while (lines < 40)
        {
            line.Clear();

            // Byte a byte de propósito: resposta SMTP é curta e o terminador é
            // CRLF. Ler em blocos exigiria buffer próprio sem ganho real, e o
            // caso que importa (parar no "220 " final) ficaria mais confuso.
            while (true)
            {
                var read = await stream.ReadAsync(single.AsMemory(0, 1), ct);
                if (read == 0)
                    break;

                var ch = (char)single[0];
                if (ch == '\n')
                    break;
                if (ch != '\r')
                    line.Append(ch);
            }

            if (line.Length == 0)
                break;

            lines++;
            builder.AppendLine(line.ToString());

            // "250-texto" continua a resposta; "250 texto" (4º char != '-') encerra.
            if (line.Length < 4 || line[3] != '-')
                break;
        }

        ct.ThrowIfCancellationRequested();
        return builder.ToString();
    }

    /// <summary>
    /// Conversa SMTP em texto claro — usada SÓ para ler o banner, pedir EHLO e
    /// disparar STARTTLS. Este serviço nunca envia AUTH nem mensagem: a
    /// descoberta não autentica em host nenhum.
    /// </summary>
    private sealed class SmtpConversation(Stream inner) : IDisposable
    {
        public Task<string> ReadResponseAsync(CancellationToken ct) => ReadSmtpResponseAsync(inner, ct);

        /// <summary>
        /// Manda EHLO e devolve as capacidades anunciadas. Servidor que recusa
        /// EHLO (appliance antigo) cai para HELO — continue, porque aqui só
        /// queremos saber o que ele oferece.
        /// </summary>
        public async Task<IReadOnlyList<string>> TryEhloAsync(string host, CancellationToken ct)
        {
            var capabilities = new List<string>();

            await WriteAsync($"EHLO {host}\r\n", ct);
            var response = await ReadResponseAsync(ct);

            if (!response.TrimStart().StartsWith("250", StringComparison.Ordinal))
            {
                await WriteAsync($"HELO {host}\r\n", ct);
                await ReadResponseAsync(ct);
                return capabilities;
            }

            foreach (var raw in response.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = raw.Trim();
                if (trimmed.Length <= 4)
                    continue;

                // Descarta o código ("250-") e guarda só a capacidade.
                capabilities.Add(trimmed[4..].Trim());
            }

            return capabilities;
        }

        public async Task WriteAsync(string command, CancellationToken ct)
        {
            var bytes = Encoding.ASCII.GetBytes(command);
            await inner.WriteAsync(bytes, ct);
            await inner.FlushAsync(ct);
        }

        public void Dispose() => inner.Dispose();
    }

    /// <summary>Corta texto vindo de terceiro antes de exibir/logar.</summary>
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";

    // ------------------------------------------------------------------
    // HTTP (sem redirecionamento automático, sem credencial)
    // ------------------------------------------------------------------

    /// <summary>
    /// Resposta HTTP já lida: corpo e Content-Type. O Content-Type NÃO é enfeite
    /// — é a única defesa contra portal cativo/proxy que devolve <b>200 com
    /// HTML</b>: sem conferir o tipo, o "sucesso" HTTP seria lido como XML válido.
    /// </summary>
    private sealed record HttpText(string Body, string? ContentType)
    {
        /// <summary>
        /// Verdadeiro quando o servidor declarou um tipo XML. Ausência do header
        /// é aceita (servidor legado que não declara), mas tipo DECLARADO e
        /// diferente de XML/texto reprova.
        /// </summary>
        public bool DeclaresXml =>
            string.IsNullOrWhiteSpace(ContentType)
            || ContentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || ContentType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase);

        /// <summary>Verdadeiro quando o tipo declarado é claramente HTML.</summary>
        public bool DeclaresHtml =>
            ContentType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>GET de texto com o HttpClient NOMEADO ("EmailAutoconfig") e sem redirect automático.</summary>
    private async Task<HttpText?> GetTextAsync(string url, CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, url, content: null, contentType: null, ct);

    /// <summary>
    /// POST de XML (Autodiscover). Sem corpo de credencial em hipótese alguma.
    ///
    /// O Content-Type é <b>text/xml</b> e isso é obrigatório: o Exchange devolve
    /// <b>415</b> quando recebe <c>application/xml</c>. Não é preferência nossa.
    /// </summary>
    private async Task<HttpText?> PostAsync(string url, string body, string contentType, CancellationToken ct) =>
        await SendAsync(HttpMethod.Post, url, body, contentType, ct);

    /// <summary>
    /// Envia a requisição seguindo redirecionamentos À MÃO, no máximo 2, e
    /// revalidando o destino a cada salto.
    ///
    /// Redirect automático é proibido de propósito: seguir para outro host sem
    /// reavaliar significaria entregar o endereço do e-mail do operador a
    /// qualquer host para onde um DNS comprometido apontasse. O cliente usado é o
    /// nomeado do contrato, registrado pelo M5 com <c>AllowAutoRedirect=false</c>
    /// e timeout de 4s.
    /// </summary>
    private async Task<HttpText?> SendAsync(HttpMethod method, string url, string? content, string? contentType, CancellationToken ct)
    {
        var current = url;

        for (var redirects = 0; redirects <= MaxRedirects; redirects++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(StepTimeout);

            using var request = new HttpRequestMessage(method, current);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.ParseAdd("application/xml, text/xml, */*;q=0.1");

            if (content is not null)
                request.Content = new StringContent(content, Encoding.UTF8, contentType ?? "text/xml");

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location;
                if (location is null)
                    return null;

                var next = location.IsAbsoluteUri ? location : new Uri(new Uri(current), location);
                if (!IsAllowedRedirectTarget(next))
                    return null;

                current = next.ToString();

                // Um salto extra é permitido no laço porque o contador é
                // incrementado aqui dentro; o teto é o contrato (2).
                continue;
            }

            if (!response.IsSuccessStatusCode)
                return null;

            var body = await ReadLimitedAsync(response, timeoutCts.Token);
            return body is null
                ? null
                : new HttpText(body, response.Content.Headers.ContentType?.MediaType);
        }

        return null;
    }

    /// <summary>
    /// Regras de destino de redirecionamento: só http/https, e http SÓ com a
    /// opção explícita ligada (o passo legado do Autodiscover). Redirecionar para
    /// ftp/file/data não é caso de uso e é vetor clássico (SSRF de arquivo local).
    /// </summary>
    private bool IsAllowedRedirectTarget(Uri target)
    {
        if (target.Scheme == Uri.UriSchemeHttps)
            return true;

        return target.Scheme == Uri.UriSchemeHttp && _options.AllowPlainHttpAutodiscover;
    }

    private static bool IsRedirect(HttpStatusCode status) => status
        is HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found
        or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    /// <summary>Lê o corpo com teto de caracteres (XML de autoconfig é pequeno).</summary>
    private static async Task<string?> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[8192];
        var builder = new StringBuilder();
        var total = 0;

        while (total < MaxResponseChars)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read == 0)
                break;

            builder.Append(buffer, 0, read);
            total += read;
        }

        return builder.ToString();
    }

    // ------------------------------------------------------------------
    // Cache (serialização do resultado)
    // ------------------------------------------------------------------

    /// <summary>
    /// Converte o resultado no que vai para o Redis. Só campos de DESCRIÇÃO
    /// entram — não há segredo nenhum a preservar aqui, já que a descoberta não
    /// autentica em lugar nenhum.
    /// </summary>
    private static EmailAutoconfigCache.CachedAutoconfig ToCacheEntry(EmailAutoconfigResult result) =>
        new(
            result.Found,
            result.Suggested?.Host,
            result.Suggested?.Port ?? EmailSettingsCatalog.DefaultPort,
            result.Suggested?.Security.ToString(),
            result.Provider ?? result.Suggested?.Provider,
            result.Suggested?.DetectionSource,
            result.Error,
            result.Suggested?.DetectedAtUtc ?? DateTimeOffset.UtcNow,
            result.Steps);

    /// <summary>
    /// Segurança lida do cache. Valor fora do enum (cache gravado por versão
    /// antiga) cai em Auto — nunca em None, que seria REBAIXAR o TLS por causa de
    /// um campo corrompido.
    /// </summary>
    private static EmailTransportSecurity ParseSecurity(string? value, int port) =>
        Enum.TryParse<EmailTransportSecurity>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : port == EmailSettingsCatalog.SslOnConnectPort
                ? EmailTransportSecurity.SslOnConnect
                : EmailTransportSecurity.Auto;
}
