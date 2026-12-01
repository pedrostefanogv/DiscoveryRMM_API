using System.Xml;
using System.Xml.Linq;
using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Parser do XML do Thunderbird Autoconfig (formato "config-v1.1.xml",
/// https://wiki.mozilla.org/Thunderbird:Autoconfiguration:ConfigFileFormat).
///
/// É <b>público e sem I/O</b> de propósito: o formato é a parte da descoberta
/// que mais tem caso estranho (portal cativo devolvendo HTML, XML truncado,
/// provider sem <c>outgoingServer</c>) e é a parte que dá para testar de verdade
/// sem rede. O serviço só cola o resultado no EmailSettings.
///
/// Tolerância é regra, não detalhe: capturamos <see cref="XmlException"/> e
/// qualquer outra falha de leitura, devolvendo null. XML inválido NUNCA pode
/// subir como exceção — a descoberta inteira falharia por causa de um provedor
/// quebrado.
/// </summary>
public static class ThunderbirdAutoconfigParser
{
    /// <summary>
    /// Verdadeiro quando o texto é o XML do formato: raiz <c>clientConfig</c>
    /// (com ou sem namespace).
    ///
    /// Existe separado do <see cref="Parse"/> porque o SERVIÇO precisa rejeitar
    /// resposta que não é autoconfig ANTES de tentar interpretá-la: portal
    /// cativo pode devolver <b>200 com HTML</b> e um XML qualquer de outro
    /// serviço pode ter estrutura parecida. Sem esta checagem, uma resposta de
    /// erro do provedor com as tags certas por acidente viraria sugestão.
    /// </summary>
    public static bool IsClientConfig(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return false;

        try
        {
            var readerSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            };

            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, readerSettings);
            var document = XDocument.Load(reader);

            return string.Equals(
                document.Root?.Name.LocalName,
                "clientConfig",
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Extrai o servidor de SAÍDA (SMTP) do XML.
    ///
    /// Devolve null — em vez de lançar ou devolver algo parcial — quando:
    /// o texto não é XML (HTML de portal cativo, por exemplo), o XML não tem
    /// <c>outgoingServer</c>, ou o host do servidor está vazio. Um candidato
    /// sem host não serve para nada e deixar passar só empurraria o erro para a
    /// validação de TCP, gastando orçamento de tempo à toa.
    /// </summary>
    /// <param name="xml">Conteúdo bruto da resposta HTTP.</param>
    /// <param name="providerLabel">
    /// Rótulo do provedor vindo do bloco &lt;provider&gt; (ex.: "Google Mail"),
    /// quando presente. Serve para a UI dizer de QUEM é a configuração.
    /// </param>
    public static EmailSettings? Parse(string? xml, out string? providerLabel)
    {
        providerLabel = null;

        if (string.IsNullOrWhiteSpace(xml))
            return null;

        try
        {
            // DTD proibido e sem resolver: XML de terceiro não pode arrastar
            // entidade externa (XXE) para dentro do processo. Aqui só lemos
            // elementos de texto, então não há perda nenhuma de funcionalidade.
            var readerSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            };

            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, readerSettings);
            var document = XDocument.Load(reader);

            var provider = document.Root?.Element("emailProvider")
                ?? document.Descendants("emailProvider").FirstOrDefault();
            if (provider is null)
                return null;

            providerLabel = FirstNonEmpty(
                (string?)provider.Element("displayName"),
                (string?)provider.Element("displayShortName"),
                (string?)provider.Attribute("id"));

            var outgoing = provider.Element("outgoingServer");
            if (outgoing is null)
                return null;

            // O host pode vir como atributo (formato antigo) ou elemento (atual).
            var host = FirstNonEmpty(
                (string?)outgoing.Element("hostname"),
                (string?)outgoing.Attribute("hostname"));

            host = EmailSettingsCatalog.NormalizeHost(host);
            if (host is null)
                return null;

            var port = ParsePort((string?)outgoing.Element("port"), (string?)outgoing.Attribute("port"))
                ?? EmailSettingsCatalog.DefaultPort;

            var socketType = FirstNonEmpty(
                (string?)outgoing.Element("socketType"),
                (string?)outgoing.Attribute("socketType"));

            // A descoberta NÃO autentica: usuário/senha ficam para o operador.
            // O <username> do formato é ignorado de propósito — a parte local do
            // endereço do operador não vira credencial sugerida.
            return EmailSettingsCatalog.Normalize(new EmailSettings
            {
                Host = host,
                Port = port,
                Security = MapSocketType(socketType, port),
            });
        }
        catch (Exception)
        {
            // Inclui XmlException, InvalidOperationException, IOException e
            // qualquer surpresa do XDocument. Tolerância total: quem chama
            // apenas segue para o próximo passo da cadeia.
            return null;
        }
    }

    /// <summary>
    /// Traduz o <c>socketType</c> do Thunderbird para o enum do produto.
    ///
    /// A porta entra como desempate porque o formato é frouxo: há provedor que
    /// publica <c>SSL</c> na 587 e <c>STARTTLS</c> na 465. Como 465 é SMTPS por
    /// definição (pedir STARTTLS nessa porta faz o cliente falar texto claro com
    /// um listener TLS e morrer no handshake), a PORTA vence nesse caso — é o
    /// que o servidor realmente escuta.
    /// </summary>
    public static EmailTransportSecurity MapSocketType(string? socketType, int port)
    {
        var value = socketType?.Trim().ToUpperInvariant();

        return value switch
        {
            "SSL" or "SMTPS" => EmailTransportSecurity.SslOnConnect,
            "STARTTLS" or "TLS" => port == EmailSettingsCatalog.SslOnConnectPort
                ? EmailTransportSecurity.SslOnConnect
                : EmailTransportSecurity.StartTls,
            // "PLAIN" é o provedor anunciando servidor SEM TLS. Vira None de
            // propósito — NÃO para sugerir texto claro, mas para o SERVIÇO poder
            // REPROVAR o candidato com detalhe explícito ("o provedor não anuncia
            // TLS"). Se devolvesse Auto, o MailKit tentaria STARTTLS e a falha
            // apareceria só no envio, longe daqui, sem explicar a causa.
            "PLAIN" or "NONE" or "NONE_OR_STARTTLS" => EmailTransportSecurity.None,
            // Sem socketType o default do produto é Auto, que o MailKit resolve
            // pela porta (465→SSL direto, 587→STARTTLS).
            _ => EmailTransportSecurity.Auto,
        };
    }

    /// <summary>Porta do elemento/atributo, ignorando lixo (0, negativo, texto, fora da faixa).</summary>
    private static int? ParsePort(string? fromElement, string? fromAttribute)
    {
        foreach (var raw in new[] { fromElement, fromAttribute })
        {
            if (int.TryParse(raw?.Trim(), out var port)
                && port >= EmailSettingsCatalog.MinimumPort
                && port <= EmailSettingsCatalog.MaximumPort)
            {
                return port;
            }
        }

        return null;
    }

    /// <summary>Primeiro valor não vazio, já aparado (o formato usa atributo OU elemento).</summary>
    internal static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                return trimmed;
        }

        return null;
    }
}

/// <summary>
/// Parser da resposta do Microsoft Autodiscover (POST com corpo XML
/// Request/Response, resposta &lt;Autodiscover&gt;&lt;Response&gt;&lt;Account&gt;...).
///
/// Mesmas regras do parser do Thunderbird: público, sem I/O e TOLERANTE. O
/// Autodiscover é o passo mais barulhento da cadeia — responde HTML de portal
/// cativo, responde 200 com XML vazio, responde um erro SOAP — então nada aqui
/// pode lançar.
/// </summary>
public static class MicrosoftAutodiscoverParser
{
    /// <summary>
    /// Extrai o servidor SMTP da resposta.
    ///
    /// Ordem de preferência entre os protocolos anunciados:
    /// <list type="number">
    /// <item><c>SMTP</c> — é envio, exatamente o que o módulo faz;</item>
    /// <item><c>EXCH</c> — Exchange, mas o host é bom e a porta cai em 587;</item>
    /// <item><c>IMAP</c> — só o HOST é aproveitado (porta de envio não se
    /// deriva de IMAP; 587 é o default da indústria), porque um provedor que
    /// anuncia IMAP mas não SMTP é comum em resposta parcial.</item>
    /// </list>
    /// Habilitar o protocolo é respeitado: <c>&lt;Type&gt;SMTP&lt;/Type&gt;</c> com
    /// <c>&lt;Enabled&gt;false&lt;/Enabled&gt;</c> é oferta desligada e é ignorada.
    /// </summary>
    /// <param name="xml">Corpo bruto da resposta HTTP.</param>
    /// <param name="providerLabel">Rótulo do provedor, quando a resposta traz um.</param>
    public static EmailSettings? Parse(string? xml, out string? providerLabel)
    {
        providerLabel = null;

        if (string.IsNullOrWhiteSpace(xml))
            return null;

        try
        {
            var readerSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            };

            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, readerSettings);
            var document = XDocument.Load(reader);

            // Comparação por NOME LOCAL: o namespace do Autodiscover varia entre
            // versões (".../autodiscover/responseschema/2006",
            // ".../microsoft.com/exchange/autodiscover/responseschema/2006", sem
            // namespace em resposta de proxy). Casar pelo nome qualificado
            // quebraria em produção.
            //
            // Duas formas convivem na prática e as duas são lidas:
            //  - básica (2006): <Protocol><Type>SMTP</Type><Server>...</Server></Protocol>
            //  - "Settings" (Outlook 2016+): <Settings><Server><Type>SMTP</Type>...
            //    <Server>...</Server></Server></Settings>
            // Antes de ler os campos, o bloco é NORMALIZADO para a forma básica
            // (um <Server> que carrega os filhos Type/Server/Port) — sem isso o
            // parser aceitaria só uma das formas e a outra voltaria null, que em
            // produção apareceria como "Autodiscover não respondeu".
            var candidates = document.Descendants()
                .Where(e => string.Equals(e.Name.LocalName, "Protocol", StringComparison.OrdinalIgnoreCase))
                .Select(ReadProtocolBlock)
                .Where(s => s is not null)
                .Select(s => s!)
                .ToList();

            if (candidates.Count == 0)
            {
                candidates = document.Descendants()
                    .Where(e => string.Equals(e.Name.LocalName, "Settings", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(e => e.Elements())
                    .Where(e => string.Equals(e.Name.LocalName, "Server", StringComparison.OrdinalIgnoreCase))
                    .Select(ReadSettingsBlock)
                    .Where(s => s is not null)
                    .Select(s => s!)
                    .ToList();
            }

            if (candidates.Count == 0)
                return null;

            // Provider: primeiro rótulo disponível. A resposta repete o mesmo
            // DisplayName em cada <Server>, então qualquer um serve.
            providerLabel = candidates
                .Select(c => c.Provider)
                .FirstOrDefault(p => !string.IsNullOrEmpty(p));

            var smtp = Pick(candidates, "SMTP")
                ?? Pick(candidates, "EXCH")
                ?? Pick(candidates, "IMAP");

            if (smtp is null)
                return null;

            // IMAP não define porta de SAÍDA: se o escolhido veio de um bloco
            // IMAP, a porta dele (143/993) não vale para envio e cai no default
            // do produto (587, submission).
            var port = smtp.IsSmtpLike && smtp.Port is > 0
                ? smtp.Port
                : EmailSettingsCatalog.DefaultPort;

            var host = EmailSettingsCatalog.NormalizeHost(smtp.Host);
            if (host is null)
                return null;

            return EmailSettingsCatalog.Normalize(new EmailSettings
            {
                Host = host,
                Port = port,
                // O Autodiscover não publica a segurança do SMTP. 465 → SSL
                // direto; o resto fica Auto para o MailKit decidir pela porta,
                // em vez de forçarmos STARTTLS num servidor legado.
                Security = port == EmailSettingsCatalog.SslOnConnectPort
                    ? EmailTransportSecurity.SslOnConnect
                    : EmailTransportSecurity.Auto,
            });
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Lê um bloco &lt;Protocol&gt; (forma básica de 2006), em que os campos são
    /// filhos diretos: Type, Server, Port, SSL, Enabled.
    /// </summary>
    private static AutodiscoverServer? ReadProtocolBlock(XElement protocol) =>
        Build(
            Value(protocol, "Type"),
            Value(protocol, "Server"),
            Value(protocol, "Port"),
            Value(protocol, "SSL"),
            Value(protocol, "Enabled"),
            Value(protocol, "DisplayName"),
            Value(protocol, "SPA"));

    /// <summary>
    /// Lê um bloco &lt;Server&gt; da forma "Settings" (Outlook 2016+), em que os
    /// campos são IRMÃOS dentro de &lt;Server&gt; — o host vem no elemento
    /// &lt;Server&gt; de dentro, não no atributo. Sem esta leitura a forma
    /// moderna voltaria null e a descoberta pareceria não ter resposta.
    /// </summary>
    private static AutodiscoverServer? ReadSettingsBlock(XElement server) =>
        Build(
            Value(server, "Type"),
            Value(server, "Server"),
            Value(server, "Port"),
            Value(server, "SSL"),
            Value(server, "Enabled"),
            Value(server, "DisplayName"),
            Value(server, "SPA"));

    /// <summary>Valida/normaliza os campos comuns às duas formas.</summary>
    private static AutodiscoverServer? Build(
        string? type,
        string? host,
        string? portText,
        string? ssl,
        string? enabled,
        string? displayName,
        string? spa)
    {
        if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(host))
            return null;

        // <Enabled>false</Enabled> é oferta desligada: usar esse host é chutar.
        if (string.Equals(enabled?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
            return null;

        // <SPA>on</SPA> = o servidor espera autenticação integrada do Windows
        // (NTLM/Negotiate). O produto NÃO faz NTLM: manter o candidato faria o
        // operador salvar um servidor contra o qual o envio nunca autentica, com
        // um erro de AUTH incompreensível. Descartar AQUI é o que transforma isso
        // em "não encontrei" honesto.
        if (string.Equals(spa?.Trim(), "on", StringComparison.OrdinalIgnoreCase))
            return null;

        _ = int.TryParse(portText?.Trim(), out var port);
        if (port < EmailSettingsCatalog.MinimumPort || port > EmailSettingsCatalog.MaximumPort)
            port = 0;

        return new AutodiscoverServer(
            type.Trim().ToUpperInvariant(),
            host.Trim(),
            port,
            string.Equals(ssl?.Trim(), "On", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ssl?.Trim(), "true", StringComparison.OrdinalIgnoreCase),
            displayName?.Trim());
    }

    private static AutodiscoverServer? Pick(List<AutodiscoverServer> candidates, string type) =>
        candidates.FirstOrDefault(c => string.Equals(c.Type, type, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Ação de redirecionamento pedida pela resposta POX, quando houver.
    ///
    /// Só <c>redirectUrl</c> é seguido, e apenas pelo SERVIÇO (que revalida o
    /// destino e limita a 2 saltos). <c>redirectAddr</c> é tratado como
    /// NÃO-seguível de propósito: ele manda reenviar a mesma requisição para
    /// OUTRO endereço de e-mail, e seguir isso transformaria a descoberta num
    /// amplificador — um domínio malicioso poderia fazer o RMM sondar terceiros
    /// em nome do operador. O contrato já proíbe seguir esse caso.
    /// </summary>
    public static string? ReadRedirectUrl(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return null;

        try
        {
            var readerSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            };

            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, readerSettings);
            var document = XDocument.Load(reader);

            var action = document.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Action", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();

            if (!string.Equals(action, "redirectUrl", StringComparison.OrdinalIgnoreCase))
                return null;

            var redirect = document.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "RedirectUrl", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();

            // Só http/https: um RedirectUrl com outro esquema (file://, ftp://) é
            // vetor clássico de SSRF e não é caso de uso do Autodiscover.
            return Uri.TryCreate(redirect, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                    ? redirect
                    : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? Value(XElement parent, string localName) =>
        parent.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))
            ?.Value;

    /// <summary>Bloco &lt;Server&gt; já interpretado (só o que interessa para envio).</summary>
    private sealed record AutodiscoverServer(string Type, string Host, int Port, bool Ssl, string? Provider)
    {
        /// <summary>SMTP/EXCH anunciam porta de ENVIO; IMAP não.</summary>
        public bool IsSmtpLike => Type is "SMTP" or "EXCH";
    }
}
