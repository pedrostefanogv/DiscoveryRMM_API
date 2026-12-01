using System.Net.Sockets;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
// using MailKit é OBRIGATÓRIO: no MailKit 5 as sobrecargas "familiares" de
// Send/SendAsync(MimeMessage, ...) viraram extension methods nesse namespace.
// Sem este using o código não compila ("no overload takes 2 arguments").
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Envio real por SMTP usando MailKit.
///
/// Dois invariantes deste arquivo, em ordem de importância:
/// 1) SEGURANÇA/TLS: a validação do certificado do servidor é feita pelo
///    repositório de confiança do sistema e NÃO é sobrescrita em nenhuma
///    hipótese. Não existe aqui (nem pode passar a existir) atribuição de
///    <c>ServerCertificateValidationCallback</c> — aceitar certificado inválido
///    seria uma porta para MITM com roubo de credencial SMTP.
/// 2) NUNCA LANÇAR: toda exceção é traduzida para <see cref="EmailSendResult"/>
///    com mensagem em pt-BR e sanitizada. Quem chama (dispatcher, fila) decide
///    o que fazer com Retryable; nenhum stack trace de rede sobe para a API.
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    /// <summary>Transporte reportado nos resultados vindos deste sender.</summary>
    public const string TransportName = "smtp";

    /// <summary>
    /// Tamanho máximo do trecho de resposta do servidor que pode ser ecoado ao
    /// usuário. A resposta SMTP pode conter banner, hostname interno e eco do
    /// comando AUTH; recortar limita a superfície de vazamento.
    /// </summary>
    private const int MaxServerMessageLength = 300;

    /// <summary>
    /// Teto LOCAL de tamanho da mensagem montada (25 MB somando anexos).
    ///
    /// Por que um teto próprio: <c>SmtpClient.MaxSize</c> é apenas o SIZE que o
    /// SERVIDOR anunciou no EHLO — não é limite nosso, pode vir ausente e não
    /// considera o custo de montar/codificar o MIME em memória. Sem esta trava,
    /// um anexo grande estoura memória no servidor da API antes de o SMTP
    /// reclamar. Configurável depois via EmailOptions se o produto precisar.
    /// </summary>
    internal const long MaxMessageBytes = 25L * 1024 * 1024;

    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(ILogger<SmtpEmailSender> logger) => _logger = logger;

    /// <summary>
    /// Mapeia a segurança configurada para a opção do MailKit.
    ///
    /// É pública e sem I/O de propósito: é o ponto mais fácil de errar (trocar
    /// StartTls por StartTlsWhenAvailable rebaixaria a garantia de TLS sem
    /// ninguém perceber) e por isso é testada diretamente, sem abrir socket.
    ///
    /// <paramref name="port"/> existe só para documentar/validar a combinação
    /// esperada (465→SSL direto, 587→STARTTLS) e NÃO altera o mapeamento: quem
    /// decide continua sendo o enum escolhido pelo operador/autoconfig. O
    /// contrário (derivar segurança da porta) reintroduziria o bug clássico de
    /// assumir 587 e cair em texto claro num servidor que só aceita SSL.
    /// </summary>
    public static SecureSocketOptions ToSecureSocketOptions(EmailTransportSecurity security, int port = 0) => security switch
    {
        EmailTransportSecurity.Auto => SecureSocketOptions.Auto,
        EmailTransportSecurity.StartTls => SecureSocketOptions.StartTls,
        EmailTransportSecurity.StartTlsWhenAvailable => SecureSocketOptions.StartTlsWhenAvailable,
        EmailTransportSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        EmailTransportSecurity.None => SecureSocketOptions.None,
        // Default fail-closed: um valor fora do enum (JSON corrompido, versão
        // futura) nunca pode cair em texto claro. Auto deixa o MailKit escolher
        // pelo que o servidor oferece.
        _ => SecureSocketOptions.Auto,
    };

    /// <summary>
    /// Compatibilidade: mesma função sem a porta. Mantida porque o nome curto
    /// já era usado e não vale quebrar chamador por causa de um parâmetro que
    /// não participa da decisão.
    /// </summary>
    public static SecureSocketOptions MapSecurity(EmailTransportSecurity security)
        => ToSecureSocketOptions(security);

    /// <summary>
    /// Garante que o TLS NUNCA é abandonado silenciosamente.
    ///
    /// Contexto: CVE-2026-41319 / GHSA-9j88-vvj5-vhgr ("STARTTLS response
    /// injection", MailKit &lt; 4.16.0) permitia a um MitM injetar um EHLO
    /// pré-TLS e forçar DOWNGRADE de SASL. Estamos em MailKit 5.0.0 (corrigido),
    /// mas o incidente fixa a regra de produto: falha de TLS é ERRO, nunca
    /// "tenta de novo sem TLS". Este método existe para tornar essa decisão
    /// explícita e testável — não há caminho de fallback para texto claro.
    /// </summary>
    public static bool AllowsInsecureFallback(EmailTransportSecurity security, bool allowInsecureTransport)
    {
        // Único caso em que texto claro é aceitável: o operador PEDIU None e
        // liberou explicitamente (e o validator do M2 restringe a host local).
        if (security == EmailTransportSecurity.None)
            return allowInsecureTransport;

        // StartTlsWhenAvailable aceita seguir em claro SE o servidor não oferecer
        // TLS — só é tolerável com a liberação explícita. É exatamente o valor que
        // o aviso do EmailSettingsValidator desaconselha em servidor público.
        if (security == EmailTransportSecurity.StartTlsWhenAvailable)
            return allowInsecureTransport;

        // StartTls / SslOnConnect / Auto: sem fallback. Se o TLS não subir, o
        // envio falha.
        return false;
    }

    /// <summary>
    /// Sanitiza a mensagem de erro vinda de baixo para exibição.
    /// Além de recortar o tamanho, remove qualquer coisa com cara de credencial:
    /// o servidor às vezes devolve o comando AUTH ou o usuário no texto, e isso
    /// não pode chegar ao operador nem a um log de auditoria.
    /// </summary>
    public static string SanitizeServerMessage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        // Fica só com a primeira linha: o restante costuma ser banner/trace.
        var firstLine = raw.Replace("\r\n", "\n").Split('\n')[0].Trim();

        // Remove o eco de comandos de autenticação (AUTH LOGIN, AUTH PLAIN, base64 solto...).
        foreach (var marker in new[] { "AUTH LOGIN", "AUTH PLAIN", "AUTH XOAUTH2", "AUTH " })
        {
            var idx = firstLine.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                firstLine = firstLine[..idx].Trim();
                break;
            }
        }

        if (firstLine.Length > MaxServerMessageLength)
            firstLine = firstLine[..MaxServerMessageLength] + "...";

        return firstLine.Trim();
    }

    public async Task<EmailSendResult> SendAsync(EmailMessage message, EmailSettings settings, CancellationToken ct = default)
    {
        try
        {
            if (message is null)
                return Failure("mensagem de e-mail não informada", retryable: false);

            if (string.IsNullOrWhiteSpace(message.To))
                return Failure("destinatário não informado", retryable: false);

            if (string.IsNullOrWhiteSpace(settings?.Host))
                return Failure("servidor SMTP não configurado", retryable: false);

            // Fail-closed do contrato (seção 7): transporte sem TLS só passa com
            // AllowInsecureTransport ligado E apenas para host local/loopback.
            // A validação "oficial" é do M2; aqui é a última barreira antes do socket.
            if (settings.Security == EmailTransportSecurity.None && !settings.AllowInsecureTransport)
                return Failure("transporte sem TLS não permitido (habilite AllowInsecureTransport)", retryable: false);

            // Reforço antifallback: com StartTlsWhenAvailable sem liberação
            // explícita, o MailKit aceitaria seguir em texto claro caso o servidor
            // não oferecesse TLS. Como o produto não admite downgrade silencioso
            // (ver AllowsInsecureFallback), exigimos TLS de verdade nesse caso.
            var exigeStartTlsEstrito = settings.Security == EmailTransportSecurity.StartTlsWhenAvailable
                && !settings.AllowInsecureTransport;

            var timeoutMs = ResolveTimeoutMs(settings.TimeoutSeconds);

            // Defesa em profundidade contra injeção de comando SMTP (CRLF no
            // endereço): o validator do M2 confere o FORMATO, mas a checagem no
            // ponto de uso é barata e é aqui que o endereço entra no envelope.
            var enderecoInvalido = ValidateEnvelopeAddresses(message, settings);
            if (enderecoInvalido is not null)
                return Failure(enderecoInvalido, retryable: false);

            var mime = BuildMessage(message, settings);

            // (5) Teto local de tamanho ANTES de serializar/codificar.
            var excesso = ExceedsSizeLimit(message);
            if (excesso is not null)
                return Failure(excesso, retryable: false);

            using var client = new SmtpClient
            {
                // Timeout de conexão/saudação derivado do TimeoutSeconds. O
                // MailKit separa os dois; usamos o mesmo valor para os dois para
                // que um servidor que aceita TCP mas não cumprimenta não fique
                // pendurado além do que o operador configurou.
                Timeout = timeoutMs,

                // Checa revogação do certificado (OCSP/CRL). A RFC 8314 pede TLS
                // moderno para submission; um certificado válido porém REVOGADO
                // não pode passar. O MailKit já valida a cadeia pelo repositório
                // do sistema — isto apenas endurece a checagem.
                CheckCertificateRevocation = true,

                // SslProtocols NÃO é fixado de propósito: deixamos o SO negociar
                // (None). Fixar uma versão aqui é o caminho clássico para proibir
                // TLS 1.3 sem ninguém notar, ou para aceitar uma versão obsoleta.
            };

            // Com fallback não permitido, rebaixamos a garantia para StartTls
            // (obrigatório): a diferença prática é que um servidor sem TLS faz o
            // envio FALHAR em vez de seguir em claro — que é o comportamento certo.
            var options = exigeStartTlsEstrito
                ? SecureSocketOptions.StartTls
                : ToSecureSocketOptions(settings.Security, settings.Port);

            await client.ConnectAsync(settings.Host!, settings.Port, options, ct).ConfigureAwait(false);

            // Fail-closed: em Auto (ou qualquer modo que exija TLS), nunca seguir em claro
            // se o servidor não negociou TLS.
            if (settings.Security != EmailTransportSecurity.None
                && !settings.AllowInsecureTransport
                && !client.IsSecure)
            {
                await client.DisconnectAsync(true, ct).ConfigureAwait(false);
                return Failure("o servidor SMTP não negociou TLS; envio bloqueado por segurança", retryable: false);
            }

            // OAuth2 (XOAUTH2) tem precedência quando há ApiToken; senão usuário/senha.
            // Servidor que aceita relay anônimo (sem usuário) é permitido de propósito:
            // é o caso de alguns relays internos de laboratório.
            if (!string.IsNullOrWhiteSpace(settings.ApiToken))
            {
                var oauth = new SaslMechanismOAuth2(settings.Username ?? settings.FromAddress ?? "user", settings.ApiToken);
                await client.AuthenticateAsync(oauth, ct).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(settings.Username))
            {
                await client.AuthenticateAsync(settings.Username, settings.Password ?? string.Empty, ct).ConfigureAwait(false);
            }

            // MailKit 5 mudou a API: SendAsync devolve SendResult (AcceptedRecipients/
            // RejectedRecipients/ResponseText) e NÃO devolve mais o Message-ID como
            // string. Por isso geramos o Message-ID nós mesmos, atribuímos à mensagem
            // (o MimeKit serializa esse header no DATA) e usamos esse mesmo valor no
            // EmailSendResult — assim o id que devolvemos é o que realmente saiu.
            var messageId = MimeUtils.GenerateMessageId(ResolveMessageIdDomain(settings));
            mime.MessageId = messageId;

            var sendResult = await client.SendAsync(mime, ct).ConfigureAwait(false);

            // Destinatário recusado individualmente (ex.: RCPT TO 550) conta como
            // falha mesmo com o comando tendo sido aceito para os demais.
            if (sendResult.RejectedRecipients.Count > 0 && sendResult.AcceptedRecipients.Count == 0)
            {
                var detail = SanitizeServerMessage(sendResult.ResponseText);
                _logger.LogWarning(
                    "SMTP recusou todos os destinatários de {To} em {Host}: {Detail}",
                    message.To, settings.Host, detail);

                return Failure(
                    string.IsNullOrEmpty(detail)
                        ? "servidor de e-mail recusou os destinatários"
                        : $"servidor de e-mail recusou os destinatários: {detail}",
                    retryable: false);
            }

            // QUIT gracioso. Se o servidor já caiu, isso não invalida o envio:
            // o 250 do DATA é a confirmação que importa.
            if (client.IsConnected)
            {
                try
                {
                    await client.DisconnectAsync(true, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Falha ao desconectar do SMTP {Host} após envio bem-sucedido (ignorada).", settings.Host);
                }
            }

            _logger.LogInformation(
                "E-mail enviado via SMTP para {To} (host={Host}, porta={Port}, segurança={Security}, id={MessageId}).",
                message.To, settings.Host, settings.Port, settings.Security, messageId);

            return new EmailSendResult(true, TransportName, messageId, null, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelamento do chamador não é falha do servidor: propaga como
            // resultado não-retentável para não gerar retry de algo que o
            // próprio sistema interrompeu.
            _logger.LogInformation("Envio SMTP para {To} cancelado pelo chamador.", message?.To);
            return Failure("envio cancelado", retryable: false);
        }
        catch (AuthenticationException ex)
        {
            _logger.LogWarning("Falha de autenticação SMTP em {Host}: {Message}", settings?.Host, ex.Message);
            return Failure("usuário/senha recusados pelo servidor de e-mail", retryable: false);
        }
        catch (SslHandshakeException ex)
        {
            _logger.LogWarning("Falha de TLS/handshake em {Host}:{Port}: {Message}", settings?.Host, settings?.Port, ex.Message);
            return Failure("certificado/TLS inválido: não foi possível estabelecer conexão segura", retryable: false);
        }
        catch (SmtpCommandException ex)
        {
            var detail = SanitizeServerMessage(ex.Message);
            var retryable = (int)ex.StatusCode >= 500 ? false : true;

            _logger.LogWarning(
                "SMTP recusou o envio para {To} em {Host}: status={Status} detalhe={Detail}",
                message?.To, settings?.Host, ex.StatusCode, detail);

            var prefix = retryable
                ? "servidor de e-mail recusou temporariamente o envio"
                : "servidor de e-mail recusou o envio";

            return Failure(string.IsNullOrEmpty(detail) ? prefix : $"{prefix}: {detail}", retryable);
        }
        catch (SmtpProtocolException ex)
        {
            _logger.LogWarning("Protocolo SMTP inválido em {Host}: {Message}", settings?.Host, ex.Message);
            return Failure("resposta inválida do servidor de e-mail (protocolo SMTP)", retryable: true);
        }
        catch (SocketException ex)
        {
            _logger.LogWarning("Falha de socket ao conectar em {Host}:{Port}: {Message}", settings?.Host, settings?.Port, ex.Message);
            return Failure("não foi possível conectar ao servidor de e-mail", retryable: true);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning("Timeout ao falar com {Host}:{Port}: {Message}", settings?.Host, settings?.Port, ex.Message);
            return Failure("não foi possível conectar ao servidor de e-mail (tempo esgotado)", retryable: true);
        }
        catch (FormatException)
        {
            return Failure("endereço de e-mail inválido", retryable: false);
        }
        catch (Exception ex)
        {
            // Rede de segurança: nada escapa. A mensagem NÃO é ecoada ao usuário
            // (pode conter host/usuário); só vai para o log do servidor.
            _logger.LogError(ex, "Erro inesperado no envio SMTP para {To} em {Host}.", message?.To, settings?.Host);
            return Failure("falha inesperada no envio de e-mail", retryable: true);
        }
    }

    /// <summary>
    /// Valida defensivamente TODOS os endereços que entram no envelope.
    ///
    /// Motivo (defesa em profundidade): MimeKit &lt;= 4.15.0 tinha injeção de CRLF
    /// no local-part entre aspas (CVE-2026-30227, command injection em SMTP).
    /// Estamos em MimeKit.Core 5.0.0, mas um endereço com CR/LF, aspas, '&lt;'/'>'
    /// ou espaço no local-part é sempre suspeito e não deve nem virar MimeMessage.
    /// Devolve a mensagem de erro, ou null se estiver tudo certo.
    /// </summary>
    internal static string? ValidateEnvelopeAddresses(EmailMessage message, EmailSettings settings)
    {
        var from = FirstNonEmpty(message.FromAddress, settings.FromAddress);
        if (!string.IsNullOrWhiteSpace(from) && !IsSafeEnvelopeAddress(from))
            return "endereço de remetente inválido (contém caractere não permitido)";

        if (!IsSafeEnvelopeAddress(message.To))
            return "endereço de destinatário inválido (contém caractere não permitido)";

        var replyTo = FirstNonEmpty(message.ReplyTo, settings.ReplyTo);
        if (!string.IsNullOrWhiteSpace(replyTo) && !IsSafeEnvelopeAddress(replyTo))
            return "endereço de resposta (reply-to) inválido (contém caractere não permitido)";

        return null;
    }

    /// <summary>
    /// Um endereço seguro para o envelope: sem CR/LF (injeção de comando SMTP),
    /// sem aspas/cruzeta (permitiriam forma entre aspas ou quebra do header) e
    /// com exatamente um '@' separando local-part e domínio.
    /// </summary>
    internal static bool IsSafeEnvelopeAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;

        // CR/LF é o vetor de injeção: recusa imediata.
        if (address.Contains('\r') || address.Contains('\n'))
            return false;

        // Aspas e cruzetas não aparecem em endereço transacional legítimo.
        if (address.Contains('"') || address.Contains('<') || address.Contains('>'))
            return false;

        // Espaço em branco não é aceito: local-part com espaço só existe na forma
        // entre aspas, que já recusamos acima.
        if (address.Any(char.IsWhiteSpace))
            return false;

        var partes = address.Split('@');
        if (partes.Length != 2)
            return false;

        var local = partes[0];
        var dominio = partes[1];

        return local.Length > 0 && dominio.Length > 0 && dominio.Contains('.');
    }

    /// <summary>
    /// Verifica o teto LOCAL de tamanho somando corpos e anexos.
    /// Devolve a mensagem de erro, ou null se couber.
    /// </summary>
    internal static string? ExceedsSizeLimit(EmailMessage message)
    {
        long total = 0;

        if (!string.IsNullOrEmpty(message.HtmlBody))
            total += System.Text.Encoding.UTF8.GetByteCount(message.HtmlBody);
        if (!string.IsNullOrEmpty(message.TextBody))
            total += System.Text.Encoding.UTF8.GetByteCount(message.TextBody);
        if (message.Attachments is { Count: > 0 })
        {
            foreach (var anexo in message.Attachments)
                total += anexo?.Content?.LongLength ?? 0;
        }

        if (total <= MaxMessageBytes)
            return null;

        // Mensagem clara em MB: o operador precisa saber o quanto passou, não só
        // que "falhou".
        var limiteMb = MaxMessageBytes / (1024 * 1024);
        var totalMb = Math.Round(total / (1024d * 1024d), 1);
        return $"mensagem de e-mail grande demais ({totalMb} MB); o limite é {limiteMb} MB";
    }

    /// <summary>
    /// Domínio usado na geração do Message-ID. Preferimos o do remetente; se o
    /// endereço não tiver domínio (config quebrada) caímos no host SMTP e, em
    /// último caso, em "discovery.local" — GenerateMessageId exige algo não vazio.
    /// </summary>
    internal static string ResolveMessageIdDomain(EmailSettings settings)
    {
        foreach (var candidate in new[] { settings.FromAddress, settings.Username, settings.Host })
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var at = candidate.LastIndexOf('@');
            if (at >= 0 && at < candidate.Length - 1)
                return candidate[(at + 1)..].Trim();

            // Não é e-mail: se parece um hostname, ainda serve para o id.
            if (candidate.Contains('.') && !candidate.Contains(' '))
                return candidate.Trim();
        }

        return "discovery.local";
    }

    /// <summary>Converte TimeoutSeconds em ms com piso/teto defensivos.</summary>
    internal static int ResolveTimeoutMs(int timeoutSeconds)
    {
        // Default 30s do contrato; piso de 5s evita timeout absurdo por config
        // errada; teto de 300s evita thread presa indefinidamente.
        var seconds = timeoutSeconds <= 0 ? 30 : timeoutSeconds;
        if (seconds < 5) seconds = 5;
        if (seconds > 300) seconds = 300;
        return seconds * 1000;
    }

    private static EmailSendResult Failure(string error, bool retryable)
        => new(false, TransportName, null, error, retryable);

    /// <summary>
    /// Monta a MimeMessage. HTML + texto viram multipart/alternative (clientes
    /// escolhem o melhor); anexos entram como Multipart/mixed por cima disso.
    /// </summary>
    internal static MimeMessage BuildMessage(EmailMessage message, EmailSettings settings)
    {
        var mime = new MimeMessage();

        var fromAddress = FirstNonEmpty(message.FromAddress, settings.FromAddress);
        if (string.IsNullOrWhiteSpace(fromAddress))
            throw new FormatException("FromAddress não configurado.");

        var fromName = FirstNonEmpty(message.FromName, settings.FromName);
        mime.From.Add(string.IsNullOrWhiteSpace(fromName)
            ? new MailboxAddress(string.Empty, fromAddress)
            : new MailboxAddress(fromName, fromAddress));

        mime.To.Add(new MailboxAddress(message.ToDisplayName ?? string.Empty, message.To));

        var replyTo = FirstNonEmpty(message.ReplyTo, settings.ReplyTo);
        if (!string.IsNullOrWhiteSpace(replyTo))
            mime.ReplyTo.Add(new MailboxAddress(string.Empty, replyTo));

        mime.Subject = message.Subject ?? string.Empty;

        // Corpo: BodyBuilder cuida do multipart/alternative e dos anexos.
        var builder = new BodyBuilder();
        if (!string.IsNullOrWhiteSpace(message.TextBody))
            builder.TextBody = message.TextBody;
        if (!string.IsNullOrWhiteSpace(message.HtmlBody))
            builder.HtmlBody = message.HtmlBody;

        // Se só veio texto, não deixa o HTML vazio implícito confundir o MailKit.
        if (string.IsNullOrWhiteSpace(message.HtmlBody) && string.IsNullOrWhiteSpace(message.TextBody))
            builder.TextBody = string.Empty;

        if (message.Attachments is { Count: > 0 })
        {
            foreach (var attachment in message.Attachments)
            {
                if (attachment is null || attachment.Content is null)
                    continue;

                // ContentType pode vir vazio de um caller descuidado; cai para
                // application/octet-stream para não derrubar o envio inteiro.
                var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
                    ? "application/octet-stream"
                    : attachment.ContentType;
                var fileName = string.IsNullOrWhiteSpace(attachment.FileName) ? "anexo" : attachment.FileName;

                builder.Attachments.Add(fileName, attachment.Content, ContentType.Parse(contentType));
            }
        }

        mime.Body = builder.ToMessageBody();

        if (message.Headers is { Count: > 0 })
        {
            foreach (var (key, value) in message.Headers)
            {
                if (string.IsNullOrWhiteSpace(key) || value is null)
                    continue;
                mime.Headers.Replace(key, value);
            }
        }

        return mime;
    }

    private static string? FirstNonEmpty(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) ? a : (string.IsNullOrWhiteSpace(b) ? null : b);
}
