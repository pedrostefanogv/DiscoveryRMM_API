using System.Reflection;
using Discovery.Core.Configuration;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services.Email;
using MailKit.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Discovery.Tests;

/// <summary>
/// Testes do módulo de ENVIO (M4). Cobrem o aceite: mapeamento de
/// SecureSocketOptions, sanitização de erro (sem vazar credencial), modo de
/// teste redirecionando destinatário, FileDrop gravando/relendo .eml e rate
/// limiter bloqueando acima do limite.
///
/// Nenhum teste abre socket: o mapeamento e a sanitização são funções puras e o
/// FileDrop usa diretório temporário.
/// </summary>
[TestFixture]
public sealed class EmailSenderTests
{
    // ---------------------------------------------------------------------
    // 1) Mapeamento EmailTransportSecurity -> SecureSocketOptions
    // ---------------------------------------------------------------------

    [TestCase(EmailTransportSecurity.Auto, SecureSocketOptions.Auto)]
    [TestCase(EmailTransportSecurity.StartTls, SecureSocketOptions.StartTls)]
    [TestCase(EmailTransportSecurity.StartTlsWhenAvailable, SecureSocketOptions.StartTlsWhenAvailable)]
    [TestCase(EmailTransportSecurity.SslOnConnect, SecureSocketOptions.SslOnConnect)]
    [TestCase(EmailTransportSecurity.None, SecureSocketOptions.None)]
    public void ToSecureSocketOptions_MapeiaCadaValorDoEnum(EmailTransportSecurity security, SecureSocketOptions expected)
    {
        Assert.That(SmtpEmailSender.ToSecureSocketOptions(security), Is.EqualTo(expected));
    }

    [Test]
    public void ToSecureSocketOptions_NaoTrocaOsValoresEntreSi()
    {
        // Garante que cada enum tem um destino DISTINTO: se alguém trocar duas
        // linhas do switch (ex.: StartTls <-> StartTlsWhenAvailable), este teste
        // falha mesmo que os valores individuais ainda existam.
        var mapeados = Enum.GetValues<EmailTransportSecurity>()
            .Select(s => SmtpEmailSender.ToSecureSocketOptions(s))
            .ToList();

        Assert.That(mapeados, Is.Unique, "Dois valores de EmailTransportSecurity mapearam para a mesma SecureSocketOptions.");
        Assert.That(mapeados, Has.Count.EqualTo(5));
    }

    [Test]
    public void ToSecureSocketOptions_AceitaPortaSemMudarODecisao()
    {
        // A porta é parâmetro de documentação/auditoria: não pode alterar o
        // mapeamento (senão "587" mudaria a decisão do operador pelas costas).
        foreach (var port in new[] { 25, 465, 587, 2525 })
        {
            Assert.That(
                SmtpEmailSender.ToSecureSocketOptions(EmailTransportSecurity.StartTls, port),
                Is.EqualTo(SecureSocketOptions.StartTls));
        }
    }

    [Test]
    public void ToSecureSocketOptions_ValorForaDoEnum_CaiEmAutoFailClosed()
    {
        // Valor corrompido no JSON não pode virar texto claro (None).
        var invalido = (EmailTransportSecurity)999;
        Assert.That(SmtpEmailSender.ToSecureSocketOptions(invalido), Is.EqualTo(SecureSocketOptions.Auto));
    }

    // ---------------------------------------------------------------------
    // 2) Sanitização de erro — não vazar credencial
    // ---------------------------------------------------------------------

    [Test]
    public void SanitizeServerMessage_RemoveEcoDeAuthLogin()
    {
        const string bruto = "535 5.7.8 Authentication failed: AUTH LOGIN dXNlcg== c2VuaGE=";
        var limpo = SmtpEmailSender.SanitizeServerMessage(bruto);

        Assert.That(limpo, Does.Not.Contain("AUTH LOGIN"));
        Assert.That(limpo, Does.Not.Contain("dXNlcg=="));
        Assert.That(limpo, Does.Not.Contain("c2VuaGE="));
    }

    [Test]
    public void SanitizeServerMessage_RemoveQualquerEcoDeAuth()
    {
        var limpo = SmtpEmailSender.SanitizeServerMessage("534 AUTH PLAIN AGEAdXNlcgBzZW5oYQ==");
        Assert.That(limpo, Does.Not.Contain("AUTH PLAIN"));
        Assert.That(limpo, Does.Not.Contain("AGEAdXNlcgBzZW5oYQ=="));
    }

    [Test]
    public void SanitizeServerMessage_RecortaTamanhoMaximo()
    {
        // A resposta do servidor pode trazer banner/hostname interno; recortar
        // limita a superfície de vazamento.
        var enorme = new string('x', 5000);
        var limpo = SmtpEmailSender.SanitizeServerMessage(enorme);

        Assert.That(limpo.Length, Is.LessThanOrEqualTo(310));
        Assert.That(limpo, Does.EndWith("..."));
    }

    [Test]
    public void SanitizeServerMessage_UsaSomenteAPrimeiraLinha()
    {
        var limpo = SmtpEmailSender.SanitizeServerMessage("550 caixa cheia\r\nAUTH LOGIN segredo\r\nmais lixo");
        Assert.That(limpo, Is.EqualTo("550 caixa cheia"));
        Assert.That(limpo, Does.Not.Contain("segredo"));
    }

    [Test]
    public void SanitizeServerMessage_VazioOuNulo_DevolveVazio()
    {
        Assert.That(SmtpEmailSender.SanitizeServerMessage(null), Is.Empty);
        Assert.That(SmtpEmailSender.SanitizeServerMessage("   "), Is.Empty);
    }

    [Test]
    public void SendAsync_FalhaDeConfiguracao_NaoExpoeSenhaNoResultado()
    {
        // Cenário de aceite: uma exceção cujo texto contém "AUTH LOGIN" não pode
        // vazar no resultado. Aqui forçamos o caminho de falha por configuração
        // inválida (sem socket) e conferimos que a senha nunca aparece.
        var sender = new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance);
        var settings = EmailSettings.Default with
        {
            Enabled = true,
            Host = "smtp.exemplo.invalid",
            Username = "operador",
            Password = "S3nh4SuperSecreta",
        };

        var message = new EmailMessage("dest@exemplo.com", "Assunto", "<p>oi</p>", "oi");

        // O host .invalid não resolve: o envio falha e precisa voltar como
        // resultado (nunca lançar) sem eco de credencial.
        var result = sender.SendAsync(message, settings, CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(result.Sent, Is.False, "Envio para host inexistente não pode ser reportado como sucesso.");
        Assert.That(result.Error, Is.Not.Null.And.Not.Empty, "Uma falha precisa trazer mensagem em pt-BR.");
        Assert.That(result.Error, Does.Not.Contain("S3nh4SuperSecreta"));
        Assert.That(result.Error, Does.Not.Contain("operador"));
        Assert.That(result.Error, Does.Not.Contain("AUTH"));
        Assert.That(result.Error, Does.Not.Contain("Exception"));
    }

    [Test]
    public void SendAsync_SemHost_NaoLancaENaoVazaSegredo()
    {
        var sender = new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance);
        var settings = EmailSettings.Default with { Enabled = true, Host = null, Password = "outraSenhaSecreta" };

        var result = sender.SendAsync(new EmailMessage("a@b.com", "s", null, "t"), settings, CancellationToken.None)
            .GetAwaiter().GetResult();

        Assert.That(result.Sent, Is.False);
        Assert.That(result.Error, Is.EqualTo("servidor SMTP não configurado"));
    }

    [Test]
    public void SendAsync_TransporteSemTlsSemPermissao_EhRecusado()
    {
        var sender = new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance);
        var settings = EmailSettings.Default with
        {
            Enabled = true,
            Host = "smtp.exemplo.com",
            Security = EmailTransportSecurity.None,
            AllowInsecureTransport = false,
        };

        var result = sender.SendAsync(new EmailMessage("a@b.com", "s", null, "t"), settings, CancellationToken.None)
            .GetAwaiter().GetResult();

        Assert.That(result.Sent, Is.False);
        Assert.That(result.Error, Does.Contain("TLS"));
    }

    // ---------------------------------------------------------------------
    // 3) Nenhum caminho pode aceitar certificado inválido
    // ---------------------------------------------------------------------

    [Test]
    public void SmtpEmailSender_NaoInstalaCallbackDeCertificado()
    {
        // Trava a intenção de segurança mais importante do módulo: se alguém no
        // futuro adicionar uma atribuição de ServerCertificateValidationCallback
        // (para "resolver" um TLS quebrado em homologação), este teste falha.
        // A validação de certificado TEM que ser a do repositório do sistema.
        var arquivos = new[] { "SmtpEmailSender.cs", "FileDropEmailSender.cs", "EmailSenderRouter.cs" };

        foreach (var arquivo in arquivos)
        {
            var caminho = Path.Combine(RepoRoot(), "src", "Discovery.Infrastructure", "Services", "Email", arquivo);
            Assert.That(File.Exists(caminho), Is.True, $"Arquivo esperado não encontrado: {caminho}");

            var codigo = File.ReadAllText(caminho);
            // Ignora linhas de comentário: a própria documentação cita o nome da
            // propriedade para explicar que ela é proibida.
            var codigoEfetivo = string.Join("\n", codigo
                .Split('\n')
                .Where(linha => !linha.TrimStart().StartsWith("//", StringComparison.Ordinal)));

            Assert.That(codigoEfetivo, Does.Not.Contain("ServerCertificateValidationCallback"),
                $"{arquivo} atribui/usou ServerCertificateValidationCallback — isso permite aceitar certificado inválido.");
            Assert.That(codigoEfetivo, Does.Not.Contain("SslPolicyErrors"),
                $"{arquivo} referencia SslPolicyErrors, indício de validação de certificado customizada.");
        }
    }

    [Test]
    public void SmtpEmailSender_SempreValidaCertificadoNaBiblioteca()
    {
        // Confirma o comportamento DEFAULT do MailKit que estamos confiando:
        // um SmtpClient novo não tem callback instalado.
        using var client = new MailKit.Net.Smtp.SmtpClient();
        Assert.That(client.ServerCertificateValidationCallback, Is.Null,
            "O MailKit precisa validar o certificado pelo repositório do sistema; callback nulo é o esperado.");
    }

    // ---------------------------------------------------------------------
    // 3b) Endurecimento pós-pesquisa de segurança
    // ---------------------------------------------------------------------

    [TestCase("atacante@x.com\r\nRCPT TO:<vitima@y.com>")]
    [TestCase("atacante@x.com\nRCPT TO:<vitima@y.com>")]
    [TestCase("\"aspas\"@x.com")]
    [TestCase("<a@b.com>")]
    [TestCase("a b@x.com")]
    [TestCase("sem-arroba.com")]
    [TestCase("a@@b.com")]
    [TestCase("")]
    public void IsSafeEnvelopeAddress_RecusaInjecaoDeCRLFEFormasSuspeitas(string endereco)
    {
        // CVE-2026-30227 (MimeKit <= 4.15.0): injeção de CRLF no local-part
        // permitia command injection em SMTP. Estamos em 5.0.0; esta é a
        // defesa em profundidade no ponto de uso.
        Assert.That(SmtpEmailSender.IsSafeEnvelopeAddress(endereco), Is.False, $"Deveria recusar: {endereco}");
    }

    [TestCase("operador@empresa.com")]
    [TestCase("nao-responda@sub.empresa.com.br")]
    [TestCase("a+b@empresa.com")]
    public void IsSafeEnvelopeAddress_AceitaEnderecosLegitimos(string endereco)
    {
        Assert.That(SmtpEmailSender.IsSafeEnvelopeAddress(endereco), Is.True, $"Deveria aceitar: {endereco}");
    }

    [Test]
    public void SendAsync_DestinatarioComCRLF_EhRecusadoAntesDeMontarOMime()
    {
        var sender = new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance);
        var settings = EmailSettings.Default with { Enabled = true, Host = "smtp.exemplo.com", FromAddress = "f@empresa.com" };

        var message = new EmailMessage("vitima@x.com\r\nBcc: espiao@atacante.com", "Assunto", null, "t");
        var result = sender.SendAsync(message, settings, CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(result.Sent, Is.False);
        Assert.That(result.Error, Does.Contain("destinatário"));
    }

    [Test]
    public void SendAsync_AnexoAcimaDoTetoLocal_EhRecusadoComMensagemClara()
    {
        var sender = new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance);
        var settings = EmailSettings.Default with { Enabled = true, Host = "smtp.exemplo.com", FromAddress = "f@empresa.com" };

        // MaxSize do SmtpClient é o SIZE anunciado pelo SERVIDOR, não um limite
        // nosso: sem teto próprio, isso estouraria a memória da API.
        var gigante = new byte[SmtpEmailSender.MaxMessageBytes + 1024];
        var message = new EmailMessage("a@b.com", "Grande", null, "t",
            Attachments: new[] { new EmailAttachment("big.bin", "application/octet-stream", gigante) });

        var result = sender.SendAsync(message, settings, CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(result.Sent, Is.False);
        Assert.That(result.Error, Does.Contain("grande demais"));
        Assert.That(result.Error, Does.Contain("MB"));
    }

    [Test]
    public void SendAsync_MensagemNormal_PassaPeloTetoDeTamanho()
    {
        Assert.That(SmtpEmailSender.ExceedsSizeLimit(
            new EmailMessage("a@b.com", "s", "<p>corpo</p>", "corpo")), Is.Null);
    }

    [Test]
    public void AllowsInsecureFallback_SoComLiberacaoExplicita()
    {
        // Regra pós-CVE-2026-41319: falha de TLS é ERRO, nunca "tenta sem TLS".
        Assert.That(SmtpEmailSender.AllowsInsecureFallback(EmailTransportSecurity.StartTls, true), Is.False,
            "StartTls estrito nunca pode cair para texto claro.");
        Assert.That(SmtpEmailSender.AllowsInsecureFallback(EmailTransportSecurity.SslOnConnect, true), Is.False);
        Assert.That(SmtpEmailSender.AllowsInsecureFallback(EmailTransportSecurity.Auto, true), Is.False,
            "Auto estava entre os afetados pelo CVE; não pode ter fallback confortável.");

        // Estes só passam com liberação explícita do operador.
        Assert.That(SmtpEmailSender.AllowsInsecureFallback(EmailTransportSecurity.None, false), Is.False);
        Assert.That(SmtpEmailSender.AllowsInsecureFallback(EmailTransportSecurity.None, true), Is.True);
        Assert.That(SmtpEmailSender.AllowsInsecureFallback(EmailTransportSecurity.StartTlsWhenAvailable, false), Is.False);
        Assert.That(SmtpEmailSender.AllowsInsecureFallback(EmailTransportSecurity.StartTlsWhenAvailable, true), Is.True);
    }

    [Test]
    public void EmailSender_NaoUsaProtocolLoggerNemListUnsubscribe()
    {
        // ProtocolLogger loga a sessão INCLUINDO a linha AUTH — ou seja, senha em
        // log. E List-Unsubscribe não pertence a e-mail transacional (reset/OTP).
        var caminho = Path.Combine(RepoRoot(), "src", "Discovery.Infrastructure", "Services", "Email", "SmtpEmailSender.cs");
        var codigo = File.ReadAllText(caminho);
        var efetivo = string.Join("\n", codigo
            .Split('\n')
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        Assert.That(efetivo, Does.Not.Contain("ProtocolLogger"),
            "ProtocolLogger sem redact:true loga a linha AUTH (senha em log).");
        Assert.That(efetivo, Does.Not.Contain("List-Unsubscribe"),
            "List-Unsubscribe não deve aparecer em e-mail transacional.");
    }

    [Test]
    public void SmtpClient_ConfiguradoComRevogacaoDeCertificado()
    {
        // CheckCertificateRevocation precisa estar ligado: certificado válido mas
        // REVOGADO não pode passar (RFC 8314).
        var caminho = Path.Combine(RepoRoot(), "src", "Discovery.Infrastructure", "Services", "Email", "SmtpEmailSender.cs");
        var codigo = File.ReadAllText(caminho);
        Assert.That(codigo, Does.Contain("CheckCertificateRevocation = true"));
    }

    // ---------------------------------------------------------------------
    // 4) Modo de teste
    // ---------------------------------------------------------------------

    private static EmailSenderRouter CriarRouter(IEmailDeliveryPolicy? policy = null)
    {
        var options = Options.Create(new EmailOptions { ContentRoot = Path.GetTempPath() });
        var logger = NullLogger<FileDropEmailSender>.Instance;
        var fileDrop = new FileDropEmailSender(options, logger);
        var smtp = new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance);
        var limiter = new EmailRateLimiter(new MemoryCache(new MemoryCacheOptions()),
            NullLogger<EmailRateLimiter>.Instance, redis: null);

        return new EmailSenderRouter(
            smtp, fileDrop, limiter,
            policy ?? EmailDeliveryPolicy.Unrestricted,
            NullLogger<EmailSenderRouter>.Instance);
    }

    [Test]
    public void ApplyTestMode_RedirecionaDestinatarioEPrefixaAssunto()
    {
        var policy = new EmailDeliveryPolicy(true, new[] { "qa@empresa.com" }, 30, "server");
        var router = CriarRouter(policy);

        var original = new EmailMessage("cliente-real@cliente.com", "Sua senha mudou", "<p>x</p>", "x");
        var efetiva = router.ApplyTestMode(original);

        Assert.That(efetiva.To, Is.EqualTo("qa@empresa.com"), "O test-mode precisa redirecionar TODO envio.");
        Assert.That(efetiva.To, Is.Not.EqualTo("cliente-real@cliente.com"));
        Assert.That(efetiva.Subject, Is.EqualTo("[TESTE] Sua senha mudou"));
    }

    [Test]
    public void ApplyTestMode_ComVariosDestinatarios_UsaCcParaOsDemais()
    {
        var policy = new EmailDeliveryPolicy(true, new[] { "qa1@empresa.com", "qa2@empresa.com" }, 30, "server");
        var router = CriarRouter(policy);

        var efetiva = router.ApplyTestMode(new EmailMessage("cliente@cliente.com", "Assunto", null, "t"));

        Assert.That(efetiva.To, Is.EqualTo("qa1@empresa.com"));
        Assert.That(efetiva.Headers, Is.Not.Null);
        Assert.That(efetiva.Headers!["Cc"], Is.EqualTo("qa2@empresa.com"));
    }

    [Test]
    public void ApplyTestMode_Desligado_NaoAlteraNada()
    {
        var router = CriarRouter(EmailDeliveryPolicy.Unrestricted);
        var original = new EmailMessage("cliente@cliente.com", "Assunto", "<p>x</p>", "x");

        var efetiva = router.ApplyTestMode(original);

        Assert.That(efetiva.To, Is.EqualTo("cliente@cliente.com"));
        Assert.That(efetiva.Subject, Is.EqualTo("Assunto"));
    }

    [Test]
    public void ApplyTestMode_NaoDuplicaPrefixoJaExistente()
    {
        var policy = new EmailDeliveryPolicy(true, new[] { "qa@empresa.com" }, 30, "server");
        var router = CriarRouter(policy);

        var efetiva = router.ApplyTestMode(new EmailMessage("c@c.com", "[TESTE] Já marcado", null, "t"));
        Assert.That(efetiva.Subject, Is.EqualTo("[TESTE] Já marcado"));
    }


    // ---------------------------------------------------------------------
    // 4.1) REGRESSÃO DE SEGURANÇA: modo de teste LIGADO sem destinatários
    //
    // O produto NASCE com test-mode ligado e lista de destinatários vazia. A
    // versão anterior tratava lista vazia como "último recurso" e enviava para o
    // destinatário ORIGINAL — ou seja, no estado default de fábrica todo reset de
    // senha e todo OTP sairia para o usuário real, contrariando a promessa do
    // modo de teste. Estes testes travam o comportamento seguro (abortar).
    // ---------------------------------------------------------------------

    [Test]
    public void SendAsync_TestModeLigadoSemDestinatarios_NAOEnviaParaODestinatarioReal()
    {
        // Default de fábrica: test-mode ligado, lista vazia.
        var policy = new EmailDeliveryPolicy(true, Array.Empty<string>(), 30, "server");
        var router = CriarRouter(policy);

        var result = router.SendAsync(
            new EmailMessage("cliente-real@cliente.com", "Redefinição de senha", "<p>x</p>", "x"),
            new EmailSettings { Enabled = true, Host = "smtp.exemplo.com", Port = 587, FromAddress = "nao-responda@empresa.com" },
            CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(result.Sent, Is.False, "Com test-mode ligado e lista vazia, NADA pode ser enviado.");
        Assert.That(result.Error, Does.Contain("modo de teste"), "O erro precisa explicar que é o modo de teste bloqueando.");
    }

    [Test]
    public void ApplyTestMode_ListaVazia_NaoDevolveODestinatarioOriginal()
    {
        var policy = new EmailDeliveryPolicy(true, Array.Empty<string>(), 30, "server");
        var router = CriarRouter(policy);

        var (efetiva, blocked) = router.TryApplyTestMode(
            new EmailMessage("cliente-real@cliente.com", "Assunto", null, "t"), out var reason);

        Assert.That(blocked, Is.True);
        Assert.That(efetiva, Is.Null, "Não pode existir mensagem efetiva quando o envio é bloqueado.");
        Assert.That(reason, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void ApplyTestMode_ListaComApenasEspacos_ContinuaBloqueando()
    {
        // "   " não é destinatário: a lista tem que ser tratada como vazia.
        var policy = new EmailDeliveryPolicy(true, new[] { "   ", "" }, 30, "server");
        var router = CriarRouter(policy);

        Assert.That(router.IsBlockedByTestMode, Is.True);
        var (efetiva, blocked) = router.TryApplyTestMode(
            new EmailMessage("cliente-real@cliente.com", "Assunto", null, "t"), out _);

        Assert.That(blocked, Is.True);
        Assert.That(efetiva, Is.Null);
    }

    [Test]
    public void IsBlockedByTestMode_Desligado_NaoBloqueia()
    {
        var router = CriarRouter(EmailDeliveryPolicy.Unrestricted);
        Assert.That(router.IsBlockedByTestMode, Is.False);
    }

    [Test]
    public void SendAsync_Desabilitado_UsaFileDropENaoSmtp()
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            var router = CriarRouterComDrop(temp.caminho);
            var settings = EmailSettings.Default with { Enabled = false, Host = "smtp.exemplo.com" };

            var result = router.SendAsync(
                new EmailMessage("cliente@cliente.com", "Assunto", "<p>corpo</p>", "corpo"),
                settings, CancellationToken.None).GetAwaiter().GetResult();

            Assert.That(result.Sent, Is.True);
            Assert.That(result.Transport, Is.EqualTo(FileDropEmailSender.TransportName));

            // O default documentado é <ContentRoot>/App_Data/email-drop: o sender
            // precisa CRIAR esse diretório sozinho, não gravar na raiz.
            var esperado = Path.Combine(temp.caminho, "App_Data", "email-drop");
            Assert.That(Directory.Exists(esperado), Is.True, "O diretório default da caixa de saída deve ser criado automaticamente.");
            Assert.That(Directory.GetFiles(esperado, "*.eml"), Has.Length.EqualTo(1));
            Assert.That(Directory.GetFiles(temp.caminho, "*.eml"), Is.Empty, "Nada pode ser gravado fora do diretório configurado.");
        }
        finally
        {
            temp.Limpar();
        }
    }

    // ---------------------------------------------------------------------
    // 5) FileDrop — gravar, reler, ordenar e path traversal
    // ---------------------------------------------------------------------

    private static (string caminho, Action Limpar) CriarDiretorioTemporario()
    {
        var caminho = Path.Combine(Path.GetTempPath(), "discovery-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(caminho);
        return (caminho, () =>
        {
            try { if (Directory.Exists(caminho)) Directory.Delete(caminho, recursive: true); }
            catch { /* limpeza best-effort */ }
        });
    }

    private static EmailSenderRouter CriarRouterComDrop(string dropDir, IEmailDeliveryPolicy? policy = null)
    {
        var options = Options.Create(new EmailOptions { ContentRoot = dropDir });
        return new EmailSenderRouter(
            new SmtpEmailSender(NullLogger<SmtpEmailSender>.Instance),
            new FileDropEmailSender(options, NullLogger<FileDropEmailSender>.Instance),
            new EmailRateLimiter(new MemoryCache(new MemoryCacheOptions()), NullLogger<EmailRateLimiter>.Instance),
            policy ?? EmailDeliveryPolicy.Unrestricted,
            NullLogger<EmailSenderRouter>.Instance);
    }

    private static FileDropEmailSender CriarFileDrop(string dropDir)
        => new(Options.Create(new EmailOptions { ContentRoot = dropDir }),
            NullLogger<FileDropEmailSender>.Instance);

    [Test]
    public void FileDrop_GravaReLeOsMetadadosEOsCorpos()
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            var sender = CriarFileDrop(temp.caminho);
            var settings = EmailSettings.Default with { FromAddress = "nao-responda@empresa.com", FromName = "Discovery RMM" };

            // O diretório default precisa existir: o sender cria.
            Assert.That(Directory.Exists(Path.Combine(temp.caminho, "App_Data", "email-drop")), Is.False);

            var result = sender.SendAsync(
                new EmailMessage("cliente@cliente.com", "Assunto de teste", "<p>corpo <b>html</b></p>", "corpo texto", ToDisplayName: "Cliente"),
                settings, CancellationToken.None).GetAwaiter().GetResult();

            Assert.That(result.Sent, Is.True);
            Assert.That(result.Transport, Is.EqualTo("filedrop"));
            Assert.That(result.MessageId, Is.Not.Null.And.Not.Empty);

            var lista = sender.ListRecentAsync(10).GetAwaiter().GetResult();
            Assert.That(lista, Has.Count.EqualTo(1));

            var meta = lista[0];
            Assert.That(meta.To, Is.EqualTo("cliente@cliente.com"));
            Assert.That(meta.From, Is.EqualTo("nao-responda@empresa.com"));
            Assert.That(meta.Subject, Is.EqualTo("Assunto de teste"));
            Assert.That(meta.Transport, Is.EqualTo("filedrop"));
            Assert.That(meta.SizeBytes, Is.GreaterThan(0));
            Assert.That(meta.HasAttachments, Is.False);

            var mensagem = sender.ReadAsync(meta.Id).GetAwaiter().GetResult();
            Assert.That(mensagem, Is.Not.Null);
            Assert.That(mensagem!.TextBody, Does.Contain("corpo texto"));
            Assert.That(mensagem.HtmlBody, Does.Contain("<b>html</b>"));
        }
        finally
        {
            temp.Limpar();
        }
    }

    [Test]
    public void FileDrop_GravaAnexo()
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            var dropDir = temp.caminho;
            var options = Options.Create(new EmailOptions { ContentRoot = dropDir });
            var sender = new FileDropEmailSender(options, NullLogger<FileDropEmailSender>.Instance);

            var anexo = new EmailAttachment("relatorio.txt", "text/plain", "conteúdo"u8.ToArray());
            var message = new EmailMessage("a@b.com", "Com anexo", "<p>x</p>", "x", Attachments: new[] { anexo });

            var result = sender.SendAsync(message, EmailSettings.Default with { FromAddress = "f@f.com" }, CancellationToken.None)
                .GetAwaiter().GetResult();
            Assert.That(result.Sent, Is.True);

            var meta = sender.ListRecentAsync(10).GetAwaiter().GetResult().Single();
            Assert.That(meta.HasAttachments, Is.True);

            var lida = sender.ReadAsync(meta.Id).GetAwaiter().GetResult();
            Assert.That(lida!.AttachmentNames, Does.Contain("relatorio.txt"));
        }
        finally
        {
            temp.Limpar();
        }
    }

    [Test]
    public void FileDrop_ListaDoMaisNovoParaOMaisAntigo()
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            var sender = CriarFileDrop(temp.caminho);
            var settings = EmailSettings.Default with { FromAddress = "f@f.com" };

            for (var i = 1; i <= 3; i++)
            {
                sender.SendAsync(new EmailMessage($"d{i}@x.com", $"Assunto {i}", null, $"texto {i}"), settings, CancellationToken.None)
                    .GetAwaiter().GetResult();
                // O nome carrega o timestamp com ms; sem essa pausa os três podem
                // cair no mesmo milissegundo e a ordem virar indeterminada.
                Thread.Sleep(5);
            }

            var lista = sender.ListRecentAsync(10).GetAwaiter().GetResult();
            Assert.That(lista, Has.Count.EqualTo(3));
            Assert.That(lista.Select(m => m.Subject), Is.EqualTo(new[] { "Assunto 3", "Assunto 2", "Assunto 1" }));
        }
        finally
        {
            temp.Limpar();
        }
    }

    [Test]
    public void FileDrop_ListRecentRespeitaOTake()
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            var sender = CriarFileDrop(temp.caminho);
            var settings = EmailSettings.Default with { FromAddress = "f@f.com" };

            for (var i = 0; i < 4; i++)
            {
                sender.SendAsync(new EmailMessage("d@x.com", $"A{i}", null, "t"), settings, CancellationToken.None).GetAwaiter().GetResult();
                Thread.Sleep(3);
            }

            Assert.That(sender.ListRecentAsync(2).GetAwaiter().GetResult(), Has.Count.EqualTo(2));
        }
        finally
        {
            temp.Limpar();
        }
    }

    [TestCase("../../../../etc/passwd")]
    [TestCase("..\\..\\appsettings.json")]
    [TestCase("outro.eml")]
    [TestCase("20260101-120000000-naoeheguid.eml")]
    [TestCase("")]
    [TestCase("   ")]
    public void FileDrop_ReadAsync_RejeitaIdsForaDoPadraoGerado(string idInvalido)
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            // Mesmo que um arquivo exista com esse nome, o id fora do padrão é recusado.
            File.WriteAllText(Path.Combine(temp.caminho, "outro.eml"), "From: a@b.com\r\n\r\ncorpo");

            var sender = CriarFileDrop(temp.caminho);
            Assert.That(sender.ReadAsync(idInvalido).GetAwaiter().GetResult(), Is.Null);
        }
        finally
        {
            temp.Limpar();
        }
    }

    [Test]
    public void FileDrop_ReadAsync_RejeitaIdInexistenteMasValido()
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            var sender = CriarFileDrop(temp.caminho);
            // Formato válido (casaria o regex) mas arquivo ausente => null, sem lançar.
            var idValido = $"20260101-120000000-{Guid.NewGuid():N}.eml";
            Assert.That(sender.ReadAsync(idValido).GetAwaiter().GetResult(), Is.Null);
        }
        finally
        {
            temp.Limpar();
        }
    }

    [Test]
    public void FileDrop_MaxDropFilesZero_RecusaGravacao()
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            var options = Options.Create(new EmailOptions { ContentRoot = temp.caminho, MaxDropFiles = 0 });
            var sender = new FileDropEmailSender(options, NullLogger<FileDropEmailSender>.Instance);

            var result = sender.SendAsync(new EmailMessage("a@b.com", "s", null, "t"),
                EmailSettings.Default with { FromAddress = "f@f.com" }, CancellationToken.None).GetAwaiter().GetResult();

            Assert.That(result.Sent, Is.False, "MaxDropFiles=0 desliga a caixa de saída; não pode reportar sucesso.");
        }
        finally
        {
            temp.Limpar();
        }
    }

    [Test]
    public void FileDrop_AplicaRetencao()
    {
        var temp = CriarDiretorioTemporario();
        try
        {
            var options = Options.Create(new EmailOptions { ContentRoot = temp.caminho, MaxDropFiles = 2 });
            var sender = new FileDropEmailSender(options, NullLogger<FileDropEmailSender>.Instance);

            for (var i = 0; i < 4; i++)
            {
                sender.SendAsync(new EmailMessage("a@b.com", $"A{i}", null, "t"),
                    EmailSettings.Default with { FromAddress = "f@f.com" }, CancellationToken.None).GetAwaiter().GetResult();
                Thread.Sleep(3);
            }

            var restantes = sender.ListRecentAsync(50).GetAwaiter().GetResult();
            Assert.That(restantes, Has.Count.EqualTo(2), "A retenção deve manter no máximo MaxDropFiles arquivos.");
            Assert.That(restantes.Select(m => m.Subject), Is.EqualTo(new[] { "A3", "A2" }));
        }
        finally
        {
            temp.Limpar();
        }
    }

    // ---------------------------------------------------------------------
    // 6) Rate limiter
    // ---------------------------------------------------------------------

    [Test]
    public void RateLimiter_BloqueiaAcimaDoLimite()
    {
        var limiter = new EmailRateLimiter(new MemoryCache(new MemoryCacheOptions()), NullLogger<EmailRateLimiter>.Instance);

        // Limite 3: as três primeiras passam, a quarta é negada.
        for (var i = 1; i <= 3; i++)
        {
            var ok = limiter.TryAcquireAsync("server", 3, CancellationToken.None).GetAwaiter().GetResult();
            Assert.That(ok.Allowed, Is.True, $"Envio {i} deveria passar (limite 3).");
        }

        var negado = limiter.TryAcquireAsync("server", 3, CancellationToken.None).GetAwaiter().GetResult();
        Assert.That(negado.Allowed, Is.False, "O quarto envio precisa ser bloqueado.");
        Assert.That(negado.Count, Is.EqualTo(4));
        Assert.That(negado.Backend, Is.EqualTo("memory"));
        Assert.That(negado.FailClosed, Is.False);
    }

    [Test]
    public void RateLimiter_EhPorEscopo()
    {
        var limiter = new EmailRateLimiter(new MemoryCache(new MemoryCacheOptions()), NullLogger<EmailRateLimiter>.Instance);

        Assert.That(limiter.TryAcquireAsync("client:a", 1, CancellationToken.None).GetAwaiter().GetResult().Allowed, Is.True);
        Assert.That(limiter.TryAcquireAsync("client:a", 1, CancellationToken.None).GetAwaiter().GetResult().Allowed, Is.False);
        // Outro escopo tem cota própria: a do cliente A não pode consumir a do B.
        Assert.That(limiter.TryAcquireAsync("client:b", 1, CancellationToken.None).GetAwaiter().GetResult().Allowed, Is.True);
    }

    [Test]
    public void RateLimiter_LimiteZeroOuNegativo_NaoLimita()
    {
        var limiter = new EmailRateLimiter(new MemoryCache(new MemoryCacheOptions()), NullLogger<EmailRateLimiter>.Instance);

        for (var i = 0; i < 50; i++)
        {
            var d = limiter.TryAcquireAsync("server", 0, CancellationToken.None).GetAwaiter().GetResult();
            Assert.That(d.Allowed, Is.True);
            Assert.That(d.Backend, Is.EqualTo("none"));
        }
    }

    [Test]
    public void RateLimiter_FalhaDoBackend_NegaEnvio_FailClosed()
    {
        // Fail-closed: se o contador não puder ser confirmado, NEGAMOS. Um rate
        // limit que abre quando o Redis cai é o mesmo que não ter rate limit.
        var limiter = new EmailRateLimiter(
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<EmailRateLimiter>.Instance,
            redis: new RedisQuebrado());

        var d = limiter.TryAcquireAsync("server", 30, CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(d.Allowed, Is.False);
        Assert.That(d.FailClosed, Is.True);
    }

    [Test]
    public void RateLimiter_UsaRedisQuandoDisponivel()
    {
        var limiter = new EmailRateLimiter(
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<EmailRateLimiter>.Instance,
            redis: new RedisFake());

        var d = limiter.TryAcquireAsync("server", 5, CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(d.Allowed, Is.True);
        Assert.That(d.Backend, Is.EqualTo("redis"));
    }

    [Test]
    public void RateLimiter_ChaveTemEscopoEMinuto()
    {
        var agora = new DateTimeOffset(2026, 11, 30, 14, 35, 0, TimeSpan.Zero);
        var chave = EmailRateLimiter.BuildKey("server", agora);

        Assert.That(chave, Is.EqualTo("email:rl:server:202611301435"));
        Assert.That(EmailRateLimiter.BuildKey(null, agora), Is.EqualTo("email:rl:global:202611301435"));
    }

    [Test]
    public void RateLimiter_RouterNegaEnvioAcimaDoLimite()
    {
        // Integração: o router precisa devolver EmailSendResult(false) quando o
        // rate limit estoura, sem tocar em SMTP.
        var temp = CriarDiretorioTemporario();
        try
        {
            var policy = new EmailDeliveryPolicy(false, Array.Empty<string>(), 1, "server");
            var router = CriarRouterComDrop(temp.caminho, policy);

            var settings = EmailSettings.Default with
            {
                Enabled = true,
                Host = "smtp.exemplo.invalid",
                FromAddress = "f@empresa.com",
            };
            var message = new EmailMessage("cliente@cliente.com", "Assunto", "<p>x</p>", "x");

            var primeiro = router.SendAsync(message, settings, CancellationToken.None).GetAwaiter().GetResult();
            // O primeiro consome a cota (e falha por host inexistente — o que importa
            // é que ele NÃO foi barrado pelo rate limit).
            Assert.That(primeiro.Error, Does.Not.Contain("limite"));

            var segundo = router.SendAsync(message, settings, CancellationToken.None).GetAwaiter().GetResult();
            Assert.That(segundo.Sent, Is.False);
            Assert.That(segundo.Error, Does.Contain("limite"));
        }
        finally
        {
            temp.Limpar();
        }
    }

    // ---------------------------------------------------------------------
    // 7) Renderer de template
    // ---------------------------------------------------------------------

    [Test]
    public void Renderer_EscapaHtmlDeTodoValorInterpolado()
    {
        var renderer = new EmailTemplateRenderer();
        var template = new EmailTemplate(
            "Olá {{nome}}",
            "<p>Nome: {{nome}}</p><p>Obs: {{obs}}</p>",
            "Nome: {{nome}}");

        var (html, text) = renderer.RenderAsync(template, new Dictionary<string, object?>
        {
            ["nome"] = "<script>alert('xss')</script>",
            ["obs"] = "5 < 10 & \"aspas\"",
        }, CancellationToken.None);

        // O valor perigoso não pode virar tag executável.
        Assert.That(html, Does.Not.Contain("<script>"));
        Assert.That(html, Does.Contain("&lt;script&gt;"));
        Assert.That(html, Does.Contain("5 &lt; 10 &amp;"));

        // A versão TEXTO PURO é a alternativa do multipart/alternative: ela NÃO
        // passa por HTML-encode (senão o leitor veria "&lt;script&gt;" literal).
        // O que importa ali é que o conteúdo chegue íntegro, sem escape duplo.
        Assert.That(text, Does.Contain("Nome: <script>alert('xss')</script>"));
        Assert.That(text, Does.Not.Contain("&lt;"));
    }

    [Test]
    public void Renderer_VariavelAusente_ViraVazio()
    {
        var renderer = new EmailTemplateRenderer();
        var template = new EmailTemplate("A {{x}}", "<p>{{ausente}}</p>", "{{ausente}}");

        var (html, text) = renderer.RenderAsync(template, new Dictionary<string, object?>(), CancellationToken.None);

        Assert.That(html, Does.Not.Contain("{{"));
        Assert.That(text, Does.Not.Contain("{{"));
    }

    [Test]
    public void Renderer_SemTextoTemplate_DerivaDoHtml()
    {
        var renderer = new EmailTemplateRenderer();
        var template = new EmailTemplate("A", "<p>Linha um</p><p>Linha dois</p>", string.Empty);

        var (_, text) = renderer.RenderAsync(template, new Dictionary<string, object?>(), CancellationToken.None);

        Assert.That(text, Does.Contain("Linha um"));
        Assert.That(text, Does.Contain("Linha dois"));
        Assert.That(text, Does.Not.Contain("<p>"));
    }

    [Test]
    public void Renderer_HtmlUsaTabelaEUtf8()
    {
        var renderer = new EmailTemplateRenderer();
        var (html, _) = renderer.RenderAsync(
            new EmailTemplate("Ação", "<p>Conteúdo</p>", "Conteúdo"),
            new Dictionary<string, object?>(), CancellationToken.None);

        // Compatibilidade com Outlook/Gmail: tabela, não flex/grid; e charset UTF-8.
        Assert.That(html, Does.Contain("<table"));
        Assert.That(html, Does.Contain("charset=\"utf-8\""));
        Assert.That(html, Does.Not.Contain("display:flex"));
        Assert.That(html, Does.Not.Contain("display:grid"));
        Assert.That(html, Does.Contain("Discovery RMM"));
    }

    [Test]
    public void Renderer_AssuntoNaoPermiteInjecaoDeHeader()
    {
        // Assunto é header MIME: CR/LF vindo de dado do usuário poderia injetar
        // um Bcc ou Content-Type no e-mail.
        var renderer = new EmailTemplateRenderer();
        var template = new EmailTemplate("Bom dia {{nome}}", "<p>x</p>", "x");

        var (_, _) = renderer.RenderAsync(template, new Dictionary<string, object?>
        {
            ["nome"] = "Fulano\r\nBcc: espiao@atacante.com",
        }, CancellationToken.None);

        var assunto = EmailTemplateRenderer.RenderSubject(template.Subject, new Dictionary<string, object?>
        {
            ["nome"] = "Fulano\r\nBcc: espiao@atacante.com",
        });

        Assert.That(assunto, Does.Not.Contain("\r"));
        Assert.That(assunto, Does.Not.Contain("\n"));
        Assert.That(assunto, Does.Contain("Fulano"));
    }

    [Test]
    public void Renderer_TemplateNulo_NaoLanca()
    {
        var renderer = new EmailTemplateRenderer();
        var (html, text) = renderer.RenderAsync(null!, new Dictionary<string, object?>(), CancellationToken.None);
        Assert.That(html, Is.Empty);
        Assert.That(text, Is.Empty);
    }

    [Test]
    public void Renderer_CancelamentoEhRespeitado()
    {
        var renderer = new EmailTemplateRenderer();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            renderer.RenderAsync(new EmailTemplate("a", "<p>b</p>", "b"), new Dictionary<string, object?>(), cts.Token));
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>Sobe a partir do diretório de teste até achar a raiz da API.</summary>
    private static string RepoRoot()
    {
        var dir = TestContext.CurrentContext.TestDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Discovery.slnx")))
            dir = Path.GetDirectoryName(dir);

        Assert.That(dir, Is.Not.Null, "Não foi possível localizar a raiz do repositório (Discovery.slnx).");
        return dir!;
    }

    /// <summary>Redis que sempre falha — prova o caminho fail-closed.</summary>
    private sealed class RedisQuebrado : IRedisService
    {
        public bool IsConnected => true;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);
        public Task<long> IncrementAsync(string key) => throw new InvalidOperationException("redis fora do ar");
        public Task<long> IncrementByAsync(string key, long amount) => throw new InvalidOperationException("redis fora do ar");
        public Task SetAsync(string key, string value, int expirySeconds = 3600) => Task.CompletedTask;
        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(true);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(-1);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task DeleteByPrefixAsync(string prefix) => Task.CompletedTask;
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds)
            => Task.FromResult(false);
    }

    /// <summary>Redis funcional em memória — prova que o backend é usado quando existe.</summary>
    private sealed class RedisFake : IRedisService
    {
        private readonly Dictionary<string, long> _contadores = new();

        public bool IsConnected => true;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);

        public Task<long> IncrementAsync(string key)
        {
            _contadores.TryGetValue(key, out var atual);
            _contadores[key] = ++atual;
            return Task.FromResult(atual);
        }

        public Task<long> IncrementByAsync(string key, long amount)
        {
            _contadores.TryGetValue(key, out var atual);
            _contadores[key] = atual + amount;
            return Task.FromResult(_contadores[key]);
        }

        public Task SetAsync(string key, string value, int expirySeconds = 3600) => Task.CompletedTask;
        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(true);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(-1);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task DeleteByPrefixAsync(string prefix) => Task.CompletedTask;
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds)
            => Task.FromResult(false);
    }
}
