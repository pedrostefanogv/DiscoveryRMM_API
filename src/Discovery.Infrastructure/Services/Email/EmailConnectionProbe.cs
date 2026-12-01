using System.Net.Sockets;
using Discovery.Core.ValueObjects;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Testa a conexão SMTP SEM enviar mensagem: conecta, faz EHLO, negocia
/// STARTTLS/SSL e (quando há credencial) autentica.
///
/// Vive separado do <see cref="SmtpEmailSender"/> de propósito: o sender é o
/// caminho de PRODUÇÃO e por isso é conservador (falha por rate limit, por
/// configuração inválida, etc.). Este é o caminho de DIAGNÓSTICO — o operador
/// precisa saber em QUE ETAPA falhou ("não conectou", "TLS recusado", "senha
/// recusada"), informação que o envio real não deve expor com esse detalhe.
///
/// NUNCA autentica sem TLS. O <see cref="EmailSettingsValidator"/> já barra
/// Security=None fora de host local, mas aqui há uma segunda trava: um teste de
/// credencial em texto claro entregaria a senha a quem estivesse na rede.
/// </summary>
public static class EmailConnectionProbe
{
    /// <summary>Resultado do teste. <see cref="Error"/> vem em pt-BR e sanitizado.</summary>
    public sealed record ProbeResult(bool Ok, bool ServerOk, bool AuthOk, string? Error);

    /// <summary>
    /// Executa o teste. Nunca lança: qualquer falha vira um resultado com
    /// <see cref="ProbeResult.Ok"/>=false e o motivo legível.
    /// </summary>
    public static async Task<ProbeResult> ProbeAsync(EmailSettings settings, CancellationToken ct = default)
    {
        if (settings is null)
            return new ProbeResult(false, false, false, "configuração de e-mail não informada.");

        if (string.IsNullOrWhiteSpace(settings.Host))
            return new ProbeResult(false, false, false, "informe o servidor SMTP (host).");

        if (settings.Security == EmailTransportSecurity.None && !settings.AllowInsecureTransport)
            return new ProbeResult(false, false, false, "transporte sem TLS não permitido (habilite AllowInsecureTransport).");

        var timeout = TimeSpan.FromSeconds(
            Math.Clamp(settings.TimeoutSeconds <= 0 ? 30 : settings.TimeoutSeconds, 5, 120));

        using var client = new SmtpClient
        {
            Timeout = (int)timeout.TotalMilliseconds,
        };

        // A validação de certificado do MailKit fica no padrão (repositório do
        // sistema). NÃO sobrescrever o callback: aceitar certificado inválido num
        // teste "só para ver se conecta" é como o hábito de desligar TLS entra em
        // produção — e a senha vai junto.
        var exigeStartTlsEstrito = settings.Security == EmailTransportSecurity.StartTlsWhenAvailable
            && !settings.AllowInsecureTransport;
        var options = exigeStartTlsEstrito
            ? SecureSocketOptions.StartTls
            : SmtpEmailSender.ToSecureSocketOptions(settings.Security, settings.Port);

        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, options, ct).ConfigureAwait(false);

            if (settings.Security != EmailTransportSecurity.None
                && !settings.AllowInsecureTransport
                && !client.IsSecure)
            {
                await client.DisconnectAsync(true, ct).ConfigureAwait(false);
                return new ProbeResult(
                    false, true, false,
                    "o servidor aceitou a conexão mas NÃO ofereceu TLS; conexão bloqueada por segurança.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProbeResult(false, false, false, "teste cancelado.");
        }
        catch (SslHandshakeException ex)
        {
            return new ProbeResult(false, false, false, $"certificado/TLS inválido para {settings.Host}:{settings.Port}: {SmtpEmailSender.SanitizeServerMessage(ex.Message)}");
        }
        catch (AuthenticationException ex)
        {
            return new ProbeResult(false, false, false, $"TLS exigido pelo servidor e recusado: {SmtpEmailSender.SanitizeServerMessage(ex.Message)}");
        }
        catch (SocketException)
        {
            return new ProbeResult(false, false, false, $"não foi possível conectar em {settings.Host}:{settings.Port}. Verifique host, porta e firewall.");
        }
        catch (Exception ex) when (ex is SmtpCommandException or SmtpProtocolException or IOException or TimeoutException)
        {
            return new ProbeResult(false, false, false, $"o servidor recusou a conexão: {SmtpEmailSender.SanitizeServerMessage(ex.Message)}");
        }

        // Conectou: a partir daqui o servidor está de pé e o TLS (quando pedido)
        // passou. Falha no AUTH não invalida o "servidor ok".
        try
        {
            var hasApiToken = !string.IsNullOrWhiteSpace(settings.ApiToken);
            var hasUserPass = !string.IsNullOrWhiteSpace(settings.Username) && !string.IsNullOrWhiteSpace(settings.Password);
            var hasCredential = hasApiToken || hasUserPass;

            if (!hasCredential)
            {
                await client.DisconnectAsync(true, ct).ConfigureAwait(false);
                return new ProbeResult(true, true, false, null);
            }

            // Trava de segurança: nunca mandar credencial em canal sem TLS.
            if (!client.IsSecure)
            {
                await client.DisconnectAsync(true, ct).ConfigureAwait(false);
                return new ProbeResult(
                    false, true, false,
                    "o servidor aceitou a conexão mas NÃO ofereceu TLS; a credencial não foi enviada. "
                    + "Use STARTTLS obrigatório ou SSL/TLS direto.");
            }

            var token = hasApiToken ? settings.ApiToken : null;
            if (token is not null)
            {
                // XOAUTH2: o token é a credencial. O MailKit usa SASL mecanismo
                // próprio; sem suporte do servidor o resultado é auth recusada.
                var authUser = !string.IsNullOrWhiteSpace(settings.Username)
                    ? settings.Username
                    : (!string.IsNullOrWhiteSpace(settings.FromAddress) ? settings.FromAddress : "user");
                var sasl = new MailKit.Security.SaslMechanismOAuth2(authUser, token);
                await client.AuthenticateAsync(sasl, ct).ConfigureAwait(false);
            }
            else
            {
                // O if acima já garantiu ambos não-vazios; o "!" é para o
                // compilador (o null-check foi feito sobre uma expressão composta).
                await client.AuthenticateAsync(settings.Username!, settings.Password!, ct).ConfigureAwait(false);
            }

            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
            return new ProbeResult(true, true, true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProbeResult(false, true, false, "teste cancelado.");
        }
        catch (AuthenticationException)
        {
            return new ProbeResult(false, true, false, "usuário/senha recusados pelo servidor SMTP.");
        }
        catch (SmtpCommandException ex) when (ex.StatusCode == SmtpStatusCode.AuthenticationInvalidCredentials)
        {
            return new ProbeResult(false, true, false, "usuário/senha recusados pelo servidor SMTP.");
        }
        catch (Exception ex)
        {
            return new ProbeResult(false, true, false, $"falha na autenticação: {SmtpEmailSender.SanitizeServerMessage(ex.Message)}");
        }
        finally
        {
            if (client.IsConnected)
            {
                try { await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false); }
                catch { /* melhor esforço: o resultado já foi decidido */ }
            }
        }
    }
}
