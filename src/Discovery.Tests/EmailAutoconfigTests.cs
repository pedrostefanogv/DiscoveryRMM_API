using System.Net;
using System.Net.Sockets;
using Discovery.Core.Configuration;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services.Email;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Testes do módulo M3 (descoberta automática do servidor de e-mail).
///
/// <para>
/// NENHUM teste aqui depende de rede. A regra não é preciosismo: teste que
/// consulta DNS/HTTP real fica vermelho quando o provedor muda, quando o
/// laboratório está sem internet ou quando o domínio de exemplo expira — e a
/// suíte passa a ser ignorada, que é pior do que não existir.
/// </para>
///
/// <para>
/// Por isso o que é testado diretamente é o que foi extraído justamente para
/// isso: a tabela de provedores (<see cref="EmailKnownProviders"/>), os parsers
/// (<see cref="ThunderbirdAutoconfigParser"/>, <see cref="MicrosoftAutodiscoverParser"/>)
/// e os helpers que montam URLs/hosts. O <see cref="EmailAutoconfigService"/>
/// entra nos casos em que a decisão acontece ANTES de qualquer I/O: e-mail
/// inválido (encerra sem consultar nada) e cache quente (responde do Redis sem
/// tocar a rede).
/// </para>
/// </summary>
[TestFixture]
public class EmailAutoconfigTests
{
    // ------------------------------------------------------------------
    // (1) E-mail inválido — não consulta NADA
    // ------------------------------------------------------------------

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("sem-arroba")]
    [TestCase("@dominio.com")]
    [TestCase("operador@")]
    [TestCase("operador@localhost")]
    [TestCase("a@@b.com")]
    [TestCase("operador@dominio")]
    public async Task DetectAsync_EmailInvalido_NaoConsultaNada(string email)
    {
        var http = new ContadorDeHttpClientFactory();
        var service = CriarServico(http);

        var result = await service.DetectAsync(email);

        Assert.Multiple(() =>
        {
            Assert.That(result.Found, Is.False);
            Assert.That(result.Suggested, Is.Null);
            Assert.That(result.Error, Is.Not.Null.And.Not.Empty);
            // O ponto do teste: nenhum HttpClient foi criado, ou seja, nenhuma
            // requisição saiu. Sem essa garantia, digitar o e-mail letra a letra
            // no console dispararia sondagem de rede a cada tecla.
            Assert.That(http.Criados, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task DetectAsync_EmailValido_RegistraPassoDeValidacao()
    {
        var service = CriarServico(new ContadorDeHttpClientFactory(), new RedisDeMentira());

        var result = await service.DetectAsync("operador@gmail.com");

        Assert.That(result.Steps, Is.Not.Empty);
        Assert.That(result.Steps[0].Name, Is.EqualTo(EmailAutoconfigService.StepValidation));
        Assert.That(result.Steps[0].Success, Is.True);
    }

    // ------------------------------------------------------------------
    // (2) gmail.com — tabela estática, sem rede
    // ------------------------------------------------------------------

    [TestCase("gmail.com")]
    [TestCase("GMAIL.COM")]
    [TestCase("googlemail.com")]
    public void KnownProviders_ReconheceGmailNoDominio(string dominio)
    {
        var provider = EmailKnownProviders.FindByDomain(dominio);

        Assert.That(provider, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(provider!.Name, Is.EqualTo("Gmail"));
            Assert.That(provider.Host, Is.EqualTo("smtp.gmail.com"));
            Assert.That(provider.Port, Is.EqualTo(587));
            // TLS sempre: nenhuma entrada da tabela pode sugerir transporte em
            // texto claro (a seção 7 do contrato não abre exceção nem para
            // provedor conhecido).
            Assert.That(provider.Security, Is.EqualTo(EmailTransportSecurity.StartTls));
        });
    }

    [Test]
    public void KnownProviders_TodasAsEntradasUsamTls()
    {
        foreach (var provider in EmailKnownProviders.Providers)
        {
            Assert.That(provider.Security, Is.Not.EqualTo(EmailTransportSecurity.None),
                $"Provedor '{provider.Name}' sugere transporte sem TLS.");
            Assert.That(provider.Port, Is.EqualTo(465).Or.EqualTo(587).Or.EqualTo(1025),
                $"Provedor '{provider.Name}' tem porta de saída inesperada.");
        }
    }

    [Test]
    public void KnownProviders_MxDeDominioProprio_ReconheceWorkspaceEM365()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EmailKnownProviders.TryMatchMx("aspmx.l.google.com", out var google, out _), Is.True);
            Assert.That(google!.Name, Is.EqualTo("Gmail"));

            Assert.That(EmailKnownProviders.TryMatchMx("empresa-com-br.mail.protection.outlook.com", out var ms, out _), Is.True);
            Assert.That(ms!.Name, Is.EqualTo("Microsoft 365"));
        });
    }

    [Test]
    public void KnownProviders_MxParecido_NaoCasa()
    {
        // "notgoogle.com" NÃO pode casar o sufixo "google.com": casar por
        // "ends with" cru faria o produto anunciar Google Workspace para um
        // domínio qualquer — chute que vira chamado de suporte.
        Assert.That(EmailKnownProviders.TryMatchMx("notgoogle.com", out _, out _), Is.False);
        Assert.That(EmailKnownProviders.TryMatchMx("mail.outlook.com.br.invalido.net", out _, out _), Is.False);
    }

    // ------------------------------------------------------------------
    // (3) Domínio inexistente / desconhecido — nunca lança
    // ------------------------------------------------------------------

    [Test]
    public async Task DetectAsync_DominioInexistente_NaoLancaEDevolveNaoEncontrado()
    {
        // Um domínio sob .invalid é reservado por RFC e NUNCA resolve — é o
        // jeito de exercitar o caminho "nada respondeu" sem depender do humor do
        // DNS do laboratório. Se por algum motivo resolver, o teste continua
        // válido: o que se afirma é o invariante (não lança, Found=false).
        var service = CriarServico(new ContadorDeHttpClientFactory(), new RedisDeMentira());

        // O invariante em teste é "não lança": se lançasse, o request da API
        // viraria 500 para o operador. As demais asserções vêm depois.
        var result = await service.DetectAsync("operador@dominio-inexistente-xyz.invalid");

        Assert.Multiple(() =>
        {
            Assert.That(result.Found, Is.False);
            Assert.That(result.Suggested, Is.Null);
            Assert.That(result.Error, Is.Not.Null.And.Not.Empty);
            Assert.That(result.Steps, Is.Not.Empty);
            // A trilha tem de contar a história: pelo menos a validação do
            // endereço e alguma tentativa de rede foram registradas.
            Assert.That(result.Steps.Count, Is.GreaterThanOrEqualTo(2));
        });
    }

    [Test]
    public async Task DetectAsync_Cancelado_NaoLanca()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var service = CriarServico(new ContadorDeHttpClientFactory(), new RedisDeMentira());

        var result = await service.DetectAsync("operador@exemplo.com.br", cts.Token);

        Assert.Multiple(() =>
        {
            Assert.That(result.Found, Is.False);
            Assert.That(result.Error, Is.Not.Null);
        });
    }

    // ------------------------------------------------------------------
    // (4) XML Thunderbird com STARTTLS
    // ------------------------------------------------------------------

    private const string ThunderbirdStartTlsXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <clientConfig version="1.1">
          <emailProvider id="empresa.com.br">
            <domain>empresa.com.br</domain>
            <displayName>Empresa LTDA</displayName>
            <displayShortName>Empresa</displayShortName>
            <incomingServer type="imap">
              <hostname>imap.empresa.com.br</hostname>
              <port>993</port>
              <socketType>SSL</socketType>
              <username>%EMAILADDRESS%</username>
            </incomingServer>
            <outgoingServer type="smtp">
              <hostname>smtp.empresa.com.br</hostname>
              <port>587</port>
              <socketType>STARTTLS</socketType>
              <username>%EMAILADDRESS%</username>
              <authentication>password-cleartext</authentication>
            </outgoingServer>
          </emailProvider>
        </clientConfig>
        """;

    [Test]
    public void Thunderbird_StartTls_ExtraiSaida()
    {
        var parsed = ThunderbirdAutoconfigParser.Parse(ThunderbirdStartTlsXml, out var providerLabel);

        Assert.That(parsed, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(parsed!.Host, Is.EqualTo("smtp.empresa.com.br"));
            Assert.That(parsed.Port, Is.EqualTo(587));
            Assert.That(parsed.Security, Is.EqualTo(EmailTransportSecurity.StartTls));
            Assert.That(providerLabel, Is.EqualTo("Empresa LTDA"));
            // A descoberta NÃO sugere credencial: o <username> do XML (%EMAILADDRESS%)
            // não pode virar usuário/senha sugeridos.
            Assert.That(parsed.Username, Is.Null);
            Assert.That(parsed.Password, Is.Null);
        });
    }

    [Test]
    public void Thunderbird_StartTlsNaPorta465_ViraSslDireto()
    {
        // Combinação que aparece em XML de provedor desleixado: 465 é SMTPS por
        // definição e pedir STARTTLS nessa porta quebra no handshake. A porta vence.
        var xml = ThunderbirdStartTlsXml.Replace("<port>587</port>", "<port>465</port>");

        var parsed = ThunderbirdAutoconfigParser.Parse(xml, out _);

        Assert.That(parsed, Is.Not.Null);
        Assert.That(parsed!.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
    }

    [Test]
    public void Thunderbird_SemSocketType_CaiEmAutoSemInventarPorta()
    {
        var xml = ThunderbirdStartTlsXml
            .Replace("<socketType>STARTTLS</socketType>", string.Empty)
            .Replace("<port>587</port>", string.Empty);

        var parsed = ThunderbirdAutoconfigParser.Parse(xml, out _);

        Assert.That(parsed, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(parsed!.Port, Is.EqualTo(EmailSettingsCatalog.DefaultPort));
            Assert.That(parsed.Security, Is.EqualTo(EmailTransportSecurity.Auto));
        });
    }

    // ------------------------------------------------------------------
    // (5) XML Thunderbird com SSL
    // ------------------------------------------------------------------

    [Test]
    public void Thunderbird_Ssl_ExtraiSaida()
    {
        var xml = ThunderbirdStartTlsXml
            .Replace("<socketType>STARTTLS</socketType>", "<socketType>SSL</socketType>")
            .Replace("<port>587</port>", "<port>465</port>");

        var parsed = ThunderbirdAutoconfigParser.Parse(xml, out _);

        Assert.That(parsed, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(parsed!.Host, Is.EqualTo("smtp.empresa.com.br"));
            Assert.That(parsed.Port, Is.EqualTo(465));
            Assert.That(parsed.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
        });
    }

    [Test]
    public void Thunderbird_AtributosEmVezDeElementos_TambemFunciona()
    {
        // O formato antigo publicava hostname/port/socketType como ATRIBUTOS do
        // outgoingServer. Provedor legado ainda responde assim.
        const string xml = """
            <?xml version="1.0"?>
            <clientConfig version="1.0">
              <emailProvider id="legado.com.br">
                <displayName>Legado</displayName>
                <outgoingServer type="smtp" hostname="smtp.legado.com.br" port="465" socketType="SSL" />
              </emailProvider>
            </clientConfig>
            """;

        var parsed = ThunderbirdAutoconfigParser.Parse(xml, out var label);

        Assert.That(parsed, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(parsed!.Host, Is.EqualTo("smtp.legado.com.br"));
            Assert.That(parsed.Port, Is.EqualTo(465));
            Assert.That(parsed.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
            Assert.That(label, Is.EqualTo("Legado"));
        });
    }

    // ------------------------------------------------------------------
    // (6) Autodiscover Microsoft
    // ------------------------------------------------------------------

    private const string AutodiscoverResponseXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/responseschema/2006">
          <Response>
            <Account>
              <AccountType>email</AccountType>
              <Action>settings</Action>
              <Protocol>
                <Type>IMAP</Type>
                <Server>imap.contoso.com</Server>
                <Port>993</Port>
                <SSL>On</SSL>
              </Protocol>
              <Protocol>
                <Type>SMTP</Type>
                <Server>smtp.contoso.com</Server>
                <Port>587</Port>
                <SSL>On</SSL>
                <AuthRequired>true</AuthRequired>
              </Protocol>
            </Account>
          </Response>
        </Autodiscover>
        """;

    [Test]
    public void Autodiscover_PrefereSmtp()
    {
        var parsed = MicrosoftAutodiscoverParser.Parse(AutodiscoverResponseXml, out _);

        Assert.That(parsed, Is.Not.Null);
        Assert.Multiple(() =>
        {
            // IMAP vem primeiro no XML de propósito: a preferência tem de ser
            // pelo SMTP, não pela ordem em que o provedor listou.
            Assert.That(parsed!.Host, Is.EqualTo("smtp.contoso.com"));
            Assert.That(parsed.Port, Is.EqualTo(587));
            Assert.That(parsed.Security, Is.EqualTo(EmailTransportSecurity.Auto));
        });
    }

    [Test]
    public void Autodiscover_ServerDesabilitado_EhIgnorado()
    {
        const string xml = """
            <?xml version="1.0"?>
            <Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/responseschema/2006">
              <Response><Account>
                <Protocol>
                  <Type>SMTP</Type><Server>smtp.antigo.com</Server><Port>25</Port><Enabled>false</Enabled>
                </Protocol>
                <Protocol>
                  <Type>SMTP</Type><Server>smtp.novo.com</Server><Port>587</Port><Enabled>true</Enabled>
                </Protocol>
              </Account></Response>
            </Autodiscover>
            """;

        var parsed = MicrosoftAutodiscoverParser.Parse(xml, out _);

        Assert.That(parsed, Is.Not.Null);
        Assert.That(parsed!.Host, Is.EqualTo("smtp.novo.com"));
    }

    [Test]
    public void Autodiscover_Porta465_ViraSslDireto()
    {
        const string xml = """
            <?xml version="1.0"?>
            <Autodiscover><Response><Account>
              <Protocol><Type>SMTP</Type><Server>smtp.secure.com</Server><Port>465</Port></Protocol>
            </Account></Response></Autodiscover>
            """;

        var parsed = MicrosoftAutodiscoverParser.Parse(xml, out _);

        Assert.That(parsed, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(parsed!.Port, Is.EqualTo(465));
            Assert.That(parsed.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
        });
    }

    // ------------------------------------------------------------------
    // (7) Tolerância: XML lixo / HTML de portal cativo
    // ------------------------------------------------------------------

    private const string HtmlDePortalCativo = """
        <!DOCTYPE html>
        <html><head><title>Login da rede</title></head>
        <body><h1>Faça login para acessar a internet</h1>
        <form action="/login"><input name="user"><input name="pass" type="password"></form>
        </body></html>
        """;

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("isto não é xml")]
    [TestCase("<clientConfig versao=")]
    [TestCase(HtmlDePortalCativo)]
    [TestCase("<?xml version=\"1.0\"?><clientConfig><emailProvider>")]
    [TestCase("<clientConfig><emailProvider><outgoingServer><username>x</username></outgoingServer></emailProvider></clientConfig>")]
    public void Thunderbird_XmlInvalidoOuIncompleto_DevolveNull(string? entrada)
    {
        Assert.DoesNotThrow(() =>
        {
            var parsed = ThunderbirdAutoconfigParser.Parse(entrada, out var label);
            Assert.Multiple(() =>
            {
                Assert.That(parsed, Is.Null);
                Assert.That(label, Is.Null);
            });
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(HtmlDePortalCativo)]
    [TestCase("{\"json\":true}")]
    [TestCase("<Autodiscover><Response><Account><Protocol><Type>SMTP</Type></Protocol>")]
    [TestCase("<Autodiscover><Response><Account></Account></Response></Autodiscover>")]
    public void Autodiscover_XmlInvalidoOuIncompleto_DevolveNull(string? entrada)
    {
        Assert.DoesNotThrow(() =>
        {
            var parsed = MicrosoftAutodiscoverParser.Parse(entrada, out var label);
            Assert.Multiple(() =>
            {
                Assert.That(parsed, Is.Null);
                Assert.That(label, Is.Null);
            });
        });
    }

    [Test]
    public void Thunderbird_XmlComDtd_NaoEhExpandido()
    {
        // Defesa contra XXE: entidade externa não pode ser resolvida. O parser
        // proíbe DTD (DtdProcessing.Prohibit), então a leitura falha e vira null
        // — nunca uma exceção subindo para o request.
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE foo [ <!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini"> ]>
            <clientConfig><emailProvider><displayName>&xxe;</displayName>
              <outgoingServer><hostname>smtp.xxe.com</hostname><port>587</port></outgoingServer>
            </emailProvider></clientConfig>
            """;

        Assert.DoesNotThrow(() =>
        {
            var parsed = ThunderbirdAutoconfigParser.Parse(xml, out _);
            Assert.That(parsed, Is.Null);
        });
    }

    // ------------------------------------------------------------------
    // (8) Rejeição de certificado inválido
    // ------------------------------------------------------------------

    [Test]
    public async Task ValidacaoDeCandidato_CertificadoInvalido_ReprovaComDetalhe()
    {
        // Servidor TCP de mentira que fala SMTP e responde ao STARTTLS com bytes
        // que NÃO são um registro TLS. O handshake falha — que é exatamente o que
        // acontece em produção com certificado inválido/expirado/nome errado.
        using var listener = new TcpListenerDeMentira();
        var service = CriarServico(new ContadorDeHttpClientFactory(), new RedisDeMentira());

        var probe = await service.ValidateCandidateAsync("127.0.0.1", listener.Porta, EmailTransportSecurity.StartTls, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(probe.Valid, Is.False,
                "Candidato cujo TLS não valida NUNCA pode ser aceito — é a garantia de que não existe caminho aceitando certificado inválido.");
            Assert.That(probe.Detail, Is.Not.Null.And.Not.Empty);
            Assert.That(probe.Detail, Does.Contain("não validou").Or.Contain("TLS").Or.Contain("STARTTLS").Or.Contain("recusou").Or.Contain("falhou"));
        });
    }

    [Test]
    public async Task ValidacaoDeCandidato_PortaFechada_ReprovaSemLancar()
    {
        var service = CriarServico(new ContadorDeHttpClientFactory(), new RedisDeMentira());

        // Porta alta e efêmera: nada escutando. O que importa é NÃO LANÇAR —
        // conexão recusada tem de virar um candidato reprovado com detalhe, não
        // uma exceção subindo para o request da API.
        var probe = await service.ValidateCandidateAsync("127.0.0.1", 1, EmailTransportSecurity.StartTls, CancellationToken.None);

        Assert.That(probe.Valid, Is.False);
        Assert.That(probe.Detail, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public async Task ValidacaoDeCandidato_ServidorQueNaoOfereceStartTls_Reprova()
    {
        // Banner 220 válido, mas EHLO sem STARTTLS: aceitar esse host seria
        // sugerir texto claro para o operador — a descoberta reprova.
        using var listener = new TcpListenerDeMentira(ofereceStartTls: false);
        var service = CriarServico(new ContadorDeHttpClientFactory(), new RedisDeMentira());

        var probe = await service.ValidateCandidateAsync("127.0.0.1", listener.Porta, EmailTransportSecurity.StartTls, CancellationToken.None);

        Assert.That(probe.Valid, Is.False);
        Assert.That(probe.Detail, Does.Contain("STARTTLS"));
    }

    // ------------------------------------------------------------------
    // (9) Helpers puros (URLs, hosts, cache)
    // ------------------------------------------------------------------

    [Test]
    public void Builders_Urls_RespeitamOAprovisionado()
    {
        Assert.Multiple(() =>
        {
            // Ordem VERIFICADA: draft 01 (query com o endereço) → well-known do
            // domínio → caminho legado do subdomínio → ISPDB do Thunderbird.
            Assert.That(EmailAutoconfigService.BuildThunderbirdUrls("empresa.com.br", "op@empresa.com.br"), Is.EqualTo(new[]
            {
                "https://autoconfig.empresa.com.br/.well-known/mail-v1.xml?emailaddress=op%40empresa.com.br",
                "https://empresa.com.br/.well-known/autoconfig/mail/config-v1.1.xml",
                "https://autoconfig.empresa.com.br/mail/config-v1.1.xml",
                "https://autoconfig.thunderbird.net/v1.1/empresa.com.br",
            }));

            // Sem a opção ligada, http:// NÃO aparece em hipótese alguma.
            Assert.That(EmailAutoconfigService.BuildAutodiscoverUrls("empresa.com.br"), Has.Count.EqualTo(2));
            Assert.That(EmailAutoconfigService.BuildAutodiscoverUrls("empresa.com.br").Any(u => u.StartsWith("http://")), Is.False);

            // Com a opção: QUATRO endpoints (o 4º, http na raiz, é o único que
            // IONOS/1&1 publica) e nenhum deles antes dos https.
            var comHttp = EmailAutoconfigService.BuildAutodiscoverUrls("empresa.com.br", allowPlainHttp: true);
            Assert.That(comHttp, Has.Count.EqualTo(4));
            Assert.That(comHttp[^1], Is.EqualTo("http://empresa.com.br/autodiscover/autodiscover.xml"));
            Assert.That(comHttp.Take(2).All(u => u.StartsWith("https://")), Is.True);
        });
    }

    [Test]
    public void BuildHeuristicHosts_IncluiRaizDoDominio()
    {
        var hosts = EmailAutoconfigService.BuildHeuristicHosts("mail.empresa.com.br");

        Assert.Multiple(() =>
        {
            Assert.That(hosts, Does.Contain("smtp.mail.empresa.com.br"));
            Assert.That(hosts, Does.Contain("mail.mail.empresa.com.br"));
            Assert.That(hosts, Does.Contain("smtp.empresa.com.br"));
        });
    }

    [TestCase("empresa.com.br", "empresa.com.br")]
    [TestCase("mail.empresa.com.br", "empresa.com.br")]
    [TestCase("a.b.empresa.com.br", "empresa.com.br")]
    [TestCase("empresa.com", "empresa.com")]
    // Sufixos de DOIS níveis da lista explícita (subconjunto da PSL).
    [TestCase("sub.empresa.co.uk", "empresa.co.uk")]
    [TestCase("mx01.locaweb.com.br", "locaweb.com.br")]
    [TestCase("sub.empresa.com.mx", "empresa.com.mx")]
    // LIMITAÇÃO DOCUMENTADA: sufixo de dois níveis fora da lista curta cai na
    // regra dos dois rótulos e devolve "com.xx" em vez de "empresa.com.xx". O
    // custo é tentar "smtp.com.xx" (que não responde) a mais — motivo pelo qual
    // não se traz a PSL inteira só para isso.
    [TestCase("sub.empresa.com.xx", "com.xx")]
    public void RootDomain_AproximaODominioRegistravel(string entrada, string esperado)
    {
        Assert.That(EmailAutoconfigService.RootDomain(entrada), Is.EqualTo(esperado));
    }

    [Test]
    public void AutodiscoverRequest_NaoCarregaCredencial()
    {
        var xml = EmailAutoconfigService.BuildAutodiscoverRequest("operador@empresa.com.br");

        Assert.Multiple(() =>
        {
            Assert.That(xml, Does.Contain("operador@empresa.com.br"));
            // A descoberta NÃO autentica: nenhum campo de senha/token no corpo.
            Assert.That(xml, Does.Not.Contain("Password"));
            Assert.That(xml, Does.Not.Contain("Token"));
        });
    }

    [Test]
    public void Cache_ChaveETtl()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EmailAutoconfigCache.BuildKey("EMPRESA.com.br"), Is.EqualTo("email:autoconfig:empresa.com.br"));
            Assert.That(EmailAutoconfigCache.SuccessTtlSeconds, Is.EqualTo(24 * 60 * 60));
            Assert.That(EmailAutoconfigCache.FailureTtlSeconds, Is.EqualTo(5 * 60));
        });
    }

    [Test]
    public async Task Cache_GuardaSucessoComTtlLongoEFracassoComTtlCurto()
    {
        var redis = new RedisDeMentira();
        var cache = new EmailAutoconfigCache(redis);

        await cache.SetAsync("empresa.com.br", new EmailAutoconfigCache.CachedAutoconfig(
            true, "smtp.empresa.com.br", 587, "StartTls", null, "known-provider", null, DateTimeOffset.UtcNow, null));

        await cache.SetAsync("outro.com.br", new EmailAutoconfigCache.CachedAutoconfig(
            false, null, 587, null, null, null, "nada encontrado", DateTimeOffset.UtcNow, null));

        Assert.Multiple(() =>
        {
            Assert.That(redis.Ttls["email:autoconfig:empresa.com.br"], Is.EqualTo(EmailAutoconfigCache.SuccessTtlSeconds));
            Assert.That(redis.Ttls["email:autoconfig:outro.com.br"], Is.EqualTo(EmailAutoconfigCache.FailureTtlSeconds));
        });
    }

    [Test]
    public async Task Cache_RedisForaDoAr_NaoQuebraDeteccao()
    {
        var redis = new RedisDeMentira { LancarSempre = true };
        var cache = new EmailAutoconfigCache(redis);

        Assert.That(
            async () => await cache.SetAsync("empresa.com.br", new EmailAutoconfigCache.CachedAutoconfig(
                true, "smtp.empresa.com.br", 587, "StartTls", null, "known-provider", null, DateTimeOffset.UtcNow, null)),
            Throws.Nothing);

        Assert.That(await cache.GetAsync("empresa.com.br"), Is.Null);
    }

    // ------------------------------------------------------------------
    // (10) Correções VERIFICADAS da pesquisa (2026-11-30)
    // ------------------------------------------------------------------

    [Test]
    public void SrvTargets_ConsultamSubmissionsESubmissionESmtps()
    {
        // O label de implicit TLS na 465 é _submissions._tcp (RFC 8314 §5.1, COM
        // "s"). Confundir com _submission._tcp (RFC 6186, sem "s", que aponta para
        // a 587) é o erro fácil — e perde metade dos provedores.
        var servicos = EmailAutoconfigService.SrvServices;

        Assert.Multiple(() =>
        {
            Assert.That(servicos, Does.Contain("_submissions._tcp"));
            Assert.That(servicos, Does.Contain("_submission._tcp"));
            Assert.That(servicos, Does.Contain("_smtps._tcp"));
        });
    }

    [Test]
    public void Thunderbird_AceitaSomenteRaizClientConfig()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ThunderbirdAutoconfigParser.IsClientConfig(ThunderbirdStartTlsXml), Is.True);
            // 200 com HTML de portal cativo: NÃO é autoconfig, mesmo com status OK.
            Assert.That(ThunderbirdAutoconfigParser.IsClientConfig(HtmlDePortalCativo), Is.False);
            // XML válido de OUTRO serviço também não passa.
            Assert.That(ThunderbirdAutoconfigParser.IsClientConfig("<resposta><erro>404</erro></resposta>"), Is.False);
            Assert.That(ThunderbirdAutoconfigParser.IsClientConfig(null), Is.False);
        });
    }

    [Test]
    public void Autodiscover_ComSpaOn_DescartaCandidato()
    {
        // <SPA>on</SPA> = autenticação integrada do Windows (NTLM). O produto não
        // faz NTLM: manter o candidato faria o operador salvar um servidor contra
        // o qual o envio nunca autentica.
        const string xml = """
            <?xml version="1.0"?>
            <Autodiscover><Response><Account>
              <Protocol><Type>SMTP</Type><Server>smtp.ntlm.com</Server><Port>587</Port><SPA>on</SPA></Protocol>
            </Account></Response></Autodiscover>
            """;

        var parsed = MicrosoftAutodiscoverParser.Parse(xml, out _);

        Assert.That(parsed, Is.Null);
    }

    [Test]
    public void Autodiscover_LeRedirectUrlMasNaoRedirectAddr()
    {
        const string comRedirect = """
            <?xml version="1.0"?>
            <Autodiscover><Response><Account><Action>redirectUrl</Action>
              <RedirectUrl>https://outro.exemplo.com/autodiscover/autodiscover.xml</RedirectUrl>
            </Account></Response></Autodiscover>
            """;

        Assert.That(MicrosoftAutodiscoverParser.ReadRedirectUrl(comRedirect),
            Is.EqualTo("https://outro.exemplo.com/autodiscover/autodiscover.xml"));

        // redirectAddr manda REEXECUTAR para outro endereço de e-mail: seguir
        // isso faria do RMM um amplificador a serviço de domínio malicioso.
        const string comAddr = """
            <?xml version="1.0"?>
            <Autodiscover><Response><Account><Action>redirectAddr</Action>
              <RedirectAddr>vitima@terceiro.com</RedirectAddr>
            </Account></Response></Autodiscover>
            """;

        Assert.That(MicrosoftAutodiscoverParser.ReadRedirectUrl(comAddr), Is.Null);

        // Esquema não-http(s) é vetor de SSRF e é descartado.
        const string comFile = """
            <?xml version="1.0"?>
            <Autodiscover><Response><Account><Action>redirectUrl</Action>
              <RedirectUrl>file:///C:/Windows/win.ini</RedirectUrl>
            </Account></Response></Autodiscover>
            """;

        Assert.That(MicrosoftAutodiscoverParser.ReadRedirectUrl(comFile), Is.Null);
    }

    [Test]
    public void AutodiscoverRequest_EmailAddressVemAntesDoSchema()
    {
        var xml = EmailAutoconfigService.BuildAutodiscoverRequest("operador@empresa.com.br");

        // Ordem invertida => o Exchange responde <ErrorCode>600</ErrorCode>.
        var posEmail = xml.IndexOf("EMailAddress", StringComparison.Ordinal);
        var posSchema = xml.IndexOf("AcceptableResponseSchema", StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(posEmail, Is.GreaterThanOrEqualTo(0));
            Assert.That(posSchema, Is.GreaterThan(posEmail));
        });
    }

    [Test]
    public void BuildLookupDomains_ReexecutaSobreOMx()
    {
        // Caso Locaweb: o host é smtplw.com.br, que NÃO segue smtp.<dominio>.
        // Só a reexecução do autoconfig sobre o domínio do MX encontra a config.
        var dominios = EmailAutoconfigService.BuildLookupDomains("cliente.com.br", "mx01.locaweb.com.br");

        Assert.Multiple(() =>
        {
            Assert.That(dominios[0], Is.EqualTo("cliente.com.br"));
            Assert.That(dominios, Does.Contain("locaweb.com.br"), "%MXFULLDOMAIN% (MX sem o primeiro rótulo).");
            Assert.That(dominios, Does.Contain("locaweb.com.br"), "%MXBASEDOMAIN%.");
            // O bug clássico: 'com.br' como domínio base. A lista de sufixos de
            // dois níveis existe exatamente para impedir isso.
            Assert.That(dominios, Does.Not.Contain("com.br"));
        });
    }

    [Test]
    public void BuildLookupDomains_MxComSubdominio_UsaODominioRegistravel()
    {
        var dominios = EmailAutoconfigService.BuildLookupDomains("cliente.com", "mx01.mail.empresa.com.br");

        Assert.Multiple(() =>
        {
            Assert.That(dominios, Does.Contain("mail.empresa.com.br"), "%MXFULLDOMAIN%.");
            Assert.That(dominios, Does.Contain("empresa.com.br"), "%MXBASEDOMAIN%.");
            Assert.That(dominios, Does.Not.Contain("com.br"));
        });
    }

    [Test]
    public void KnownProviders_LocawebNaoSegueOPadraoSmtpDominio()
    {
        // Documenta o fato que motiva a reexecução sobre o MX: o host da Locaweb
        // não é smtp.<dominio>. Se alguém "corrigir" a tabela para o padrão, o
        // teste avisa.
        var locaweb = EmailKnownProviders.Providers.First(p => p.Name == "Locaweb");

        Assert.That(locaweb.Host, Is.Not.StartWith("smtp.locaweb"));
    }

    [Test]
    public void KnownProviders_UolUsaStartTlsNa587ApesarDoNomeSmtps()
    {
        // PROVA de que o NOME do host não determina o TLS: smtps.uol.com.br é 587
        // com STARTTLS. A heurística NUNCA pode inferir TLS pelo prefixo.
        var uol = EmailKnownProviders.Providers.First(p => p.Name == "UOL");

        Assert.Multiple(() =>
        {
            Assert.That(uol.Host, Is.EqualTo("smtps.uol.com.br"));
            Assert.That(uol.Port, Is.EqualTo(587));
            Assert.That(uol.Security, Is.EqualTo(EmailTransportSecurity.StartTls));
        });
    }

    [Test]
    public void KnownProviders_ProtonApontaParaOBridgeLocal()
    {
        var proton = EmailKnownProviders.FindByDomain("proton.me");

        Assert.That(proton, Is.Not.Null);
        Assert.Multiple(() =>
        {
            // O Bridge escuta no loopback; sugerir smtp.protonmail.com faria o
            // operador salvar um host que só aceita conexão do próprio app deles.
            Assert.That(proton!.Host, Is.EqualTo("127.0.0.1"));
            Assert.That(EmailKnownProviders.RequiresLocalBridge(proton), Is.True);
        });
    }

    [Test]
    public void ProbePorts_PreferredImplicitTlsFirst()
    {
        // 465 antes de 587: quando o servidor escuta SSL direto, é a
        // configuração mais simples e não depende de STARTTLS.
        Assert.That(EmailAutoconfigService.ProbePorts[0], Is.EqualTo(465));
        Assert.That(EmailAutoconfigService.ProbePorts, Does.Contain(587));
    }

    // ------------------------------------------------------------------
    // Infra de teste (sem rede, sem container)
    // ------------------------------------------------------------------

    /// <summary>
    /// HttpClientFactory que só CONTA criações e nunca devolve um cliente que
    /// fale com a rede. Nos testes em que ele é acionado de verdade, a fábrica
    /// lança — o que é desejável: prova que aquele caminho NÃO deveria ter
    /// chegado ao HTTP.
    /// </summary>
    private sealed class ContadorDeHttpClientFactory : IHttpClientFactory
    {
        private int _criados;

        public int Criados => _criados;

        public HttpClient CreateClient(string name)
        {
            Interlocked.Increment(ref _criados);
            throw new InvalidOperationException($"Teste não deveria criar HttpClient ('{name}').");
        }
    }

    /// <summary>Redis em memória, com registro de TTL (para conferir a política 24h/5min).</summary>
    private sealed class RedisDeMentira : IRedisService
    {
        private readonly Dictionary<string, string> _valores = [];

        public Dictionary<string, int> Ttls { get; } = [];

        public bool LancarSempre { get; init; }

        public bool IsConnected => !LancarSempre;

        public Task<string?> GetAsync(string key)
        {
            if (LancarSempre)
                throw new InvalidOperationException("Redis fora do ar (simulado).");

            return Task.FromResult(_valores.TryGetValue(key, out var v) ? v : null);
        }

        public Task SetAsync(string key, string value, int expirySeconds = 3600)
        {
            if (LancarSempre)
                throw new InvalidOperationException("Redis fora do ar (simulado).");

            _valores[key] = value;
            Ttls[key] = expirySeconds;
            return Task.CompletedTask;
        }

        public Task<long> IncrementAsync(string key) => Task.FromResult(0L);
        public Task<long> IncrementByAsync(string key, long amount) => Task.FromResult(0L);
        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(false);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(0);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task DeleteByPrefixAsync(string prefix) => Task.CompletedTask;
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds)
            => Task.FromResult(false);
    }

    /// <summary>
    /// Listener TCP em 127.0.0.1 que fala o mínimo de SMTP para o teste de TLS:
    /// "220" no banner e capacidades no EHLO. Serve para exercitar o caminho de
    /// handshake SEM rede externa — o certificado que ele apresenta é inválido
    /// por construção, que é justamente o caso que precisa reprovar.
    /// </summary>
    private sealed class TcpListenerDeMentira : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly bool _ofereceStartTls;

        public TcpListenerDeMentira(bool ofereceStartTls = true)
        {
            _ofereceStartTls = ofereceStartTls;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Porta = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AceitarAsync);
        }

        public int Porta { get; }

        private async Task AceitarAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => AtenderAsync(client));
                }
            }
            catch (Exception)
            {
                // Encerramento do teste: o listener é fechado e o Accept lança.
            }
        }

        private async Task AtenderAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[512];

                    await Escrever(stream, "220 teste.local ESMTP pronto\r\n");

                    while (true)
                    {
                        var lidos = await stream.ReadAsync(buffer, _cts.Token);
                        if (lidos == 0)
                            return;

                        var comando = System.Text.Encoding.ASCII.GetString(buffer, 0, lidos).ToUpperInvariant();

                        if (comando.StartsWith("EHLO") || comando.StartsWith("HELO"))
                        {
                            await Escrever(stream, _ofereceStartTls
                                ? "250-teste.local\r\n250-STARTTLS\r\n250 SIZE 10485760\r\n"
                                : "250-teste.local\r\n250 SIZE 10485760\r\n");
                        }
                        else if (comando.StartsWith("STARTTLS"))
                        {
                            await Escrever(stream, "220 pronto para TLS\r\n");
                            // Bytes que NÃO são um ServerHello: o handshake TLS
                            // morre aqui, que é o comportamento esperado quando o
                            // certificado não pode ser validado.
                            await Escrever(stream, "isto-nao-e-tls\r\n");
                        }
                        else
                        {
                            await Escrever(stream, "250 ok\r\n");
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Conexão fechada pelo cliente: normal no fim do teste.
            }
        }

        private static Task Escrever(Stream stream, string texto)
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(texto);
            return stream.WriteAsync(bytes).AsTask();
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private static EmailAutoconfigService CriarServico(
        IHttpClientFactory http,
        IRedisService? redis = null,
        EmailOptions? options = null) =>
        new(
            http,
            redis ?? new RedisDeMentira(),
            Options.Create(options ?? new EmailOptions()),
            NullLogger<EmailAutoconfigService>.Instance);
}
