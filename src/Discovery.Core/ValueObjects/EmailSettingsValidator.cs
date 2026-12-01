using System.Net;
using System.Net.Sockets;

namespace Discovery.Core.ValueObjects;

/// <summary>
/// Validação do BLOB de e-mail antes de gravar/tentar enviar. Devolve TODOS os
/// problemas de uma vez (em vez de parar no primeiro) para a tela mostrar tudo
/// que falta numa única passada.
///
/// As regras "não negociáveis" vêm da seção 7 do contrato: TLS sempre validado
/// pelo repositório do sistema e <c>Security=None</c> só com liberação explícita
/// E host local/loopback. O resto é sanidade de formato/faixa.
/// </summary>
public static class EmailSettingsValidator
{
    /// <summary>
    /// Valida o BLOB EFETIVO (já mesclado). <c>IsValid=false</c> sempre vem
    /// acompanhado de pelo menos uma mensagem em <c>Errors</c>, pronta para exibir.
    /// </summary>
    public static (bool IsValid, string[] Errors) Validate(EmailSettings? settings)
    {
        var errors = new List<string>();

        if (settings is null)
        {
            // Nulo é "não configurado", não "inválido": o console ainda não tem
            // nada a apontar. Quem decide se e-mail está ligado é Enabled.
            return (true, []);
        }

        // Host é obrigatório sempre que o envio está ligado. Sem ele não há para
        // onde conectar, e o modo de teste também precisa de um servidor real.
        if (settings.Enabled && string.IsNullOrWhiteSpace(settings.Host))
            errors.Add("Informe o servidor SMTP (host) para habilitar o envio de e-mail.");

        if (settings.Port < EmailSettingsCatalog.MinimumPort || settings.Port > EmailSettingsCatalog.MaximumPort)
        {
            errors.Add(
                $"Porta SMTP inválida: {settings.Port}. Use um valor entre " +
                $"{EmailSettingsCatalog.MinimumPort} e {EmailSettingsCatalog.MaximumPort}.");
        }

        // Usuário sem senha é quase sempre campo preenchido pela metade — o
        // servidor vai recusar o AUTH e o erro chega como "falha de autenticação"
        // genérica, que é bem mais difícil de diagnosticar depois.
        if (!string.IsNullOrWhiteSpace(settings.Username) && string.IsNullOrWhiteSpace(settings.Password)
            && string.IsNullOrWhiteSpace(settings.ApiToken))
        {
            errors.Add("O usuário SMTP foi informado sem a senha (ou token de API). Preencha a senha ou remova o usuário.");
        }

        ValidateSecurity(settings, errors);

        // FromAddress é opcional, mas quando informado precisa ser um e-mail de
        // verdade: o SMTP aceita qualquer coisa e a rejeição só aparece no
        // destinatário, muito depois de salvar.
        if (!string.IsNullOrWhiteSpace(settings.FromAddress) && !EmailSettingsCatalog.IsValidAddress(settings.FromAddress))
            errors.Add($"Endereço de remetente (from) inválido: '{settings.FromAddress?.Trim()}'.");

        if (!string.IsNullOrWhiteSpace(settings.ReplyTo) && !EmailSettingsCatalog.IsValidAddress(settings.ReplyTo))
            errors.Add($"Endereço de resposta (reply-to) inválido: '{settings.ReplyTo?.Trim()}'.");

        if (settings.TimeoutSeconds < EmailSettingsCatalog.MinimumTimeoutSeconds
            || settings.TimeoutSeconds > EmailSettingsCatalog.MaximumTimeoutSeconds)
        {
            errors.Add(
                $"Timeout de envio fora da faixa: {settings.TimeoutSeconds}s. Use entre " +
                $"{EmailSettingsCatalog.MinimumTimeoutSeconds} e {EmailSettingsCatalog.MaximumTimeoutSeconds} segundos.");
        }

        return (errors.Count == 0, [.. errors]);
    }

    /// <summary>
    /// Avisos (não erros): configurações que funcionam mas provavelmente não são
    /// o que o operador queria. Ficam separados porque bloquear o salvamento por
    /// causa delas travaria casos legítimos (servidor interno com SSL direto).
    /// </summary>
    public static IReadOnlyList<string> Warnings(EmailSettings? settings)
    {
        if (settings is null)
            return [];

        var warnings = new List<string>();

        // 587 é a porta de submission: nasce em texto claro e sobe por STARTTLS.
        // Com SslOnConnect o handshake TLS acontece antes do hello e a maioria
        // dos servidores derruba a conexão — daí aviso, e não erro.
        if (settings.Port == 587 && settings.Security == EmailTransportSecurity.SslOnConnect)
        {
            warnings.Add(
                "A porta 587 costuma usar STARTTLS, não SSL direto. Se o servidor recusar a conexão, " +
                "troque a segurança para STARTTLS (ou use a porta 465 com SSL/TLS direto).");
        }

        if (settings.Security == EmailTransportSecurity.StartTlsWhenAvailable)
        {
            warnings.Add(
                "Com 'STARTTLS quando disponível' o envio cai para texto claro se o servidor não oferecer TLS. " +
                "Prefira 'STARTTLS obrigatório' em servidores públicos.");
        }

        if (!settings.Enabled && !string.IsNullOrWhiteSpace(settings.Host))
        {
            warnings.Add("O servidor SMTP está preenchido, mas o envio de e-mail está desligado (Enabled=false).");
        }

        return warnings;
    }

    /// <summary>
    /// Regra de segurança do contrato: transporte sem TLS exige liberação
    /// explícita E host da própria máquina/rede local. O motivo de existir: sem
    /// essa trava, um host público com None manda credenciais em texto claro pela
    /// internet — e o caminho "só para testar aqui no laboratório" viraria o
    /// caminho de produção de alguém.
    /// </summary>
    private static void ValidateSecurity(EmailSettings settings, List<string> errors)
    {
        // 465 é SSL direto por definição (SMTPS); pedir STARTTLS nessa porta faz o
        // cliente falar texto claro com um listener TLS e a conexão morre no
        // handshake, com um erro de protocolo ilegível para o operador.
        if (settings.Port == EmailSettingsCatalog.SslOnConnectPort && settings.Security == EmailTransportSecurity.StartTls)
        {
            errors.Add("A porta 465 usa SSL/TLS direto. Selecione 'SSL/TLS direto' ou troque para a porta 587 com STARTTLS.");
        }

        if (settings.Security != EmailTransportSecurity.None)
            return;

        if (!settings.AllowInsecureTransport)
        {
            errors.Add(
                "Transporte sem TLS (None) exige marcar 'Permitir transporte inseguro'. " +
                "Sem isso, use STARTTLS ou SSL/TLS direto.");
        }

        // Host vazio já é erro de "host obrigatório" quando Enabled; aqui só
        // avaliamos a localidade do que foi informado.
        if (!string.IsNullOrWhiteSpace(settings.Host) && !IsLocalOrPrivateHost(settings.Host))
        {
            errors.Add(
                $"Transporte sem TLS só é permitido para servidores locais da própria rede " +
                $"(localhost, 127.0.0.1, ::1, *.local ou IP privado). O host '{settings.Host.Trim()}' não é local.");
        }
    }

    /// <summary>
    /// Verdadeiro para loopback, sufixo <c>.local</c>, "localhost" e faixas de
    /// IP privadas/reservadas (RFC 1918 + link-local + CGNAT).
    /// </summary>
    public static bool IsLocalOrPrivateHost(string? host)
    {
        var value = EmailSettingsCatalog.NormalizeHost(host);
        if (value is null)
            return false;

        if (value is "localhost" or "localhost.localdomain" or "::1" or "[::1]")
            return true;

        if (value.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".lan", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IPAddress.TryParse(value.Trim('[', ']'), out var ip))
            return false;

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // fc00::/7 (unique local) e fe80::/10 (link-local).
            var bytes = ip.GetAddressBytes();
            return (bytes[0] & 0xFE) == 0xFC || (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80);
        }

        var octets = ip.GetAddressBytes();
        return octets[0] switch
        {
            10 => true,                             // 10.0.0.0/8
            127 => true,                            // loopback
            172 => octets[1] is >= 16 and <= 31,    // 172.16.0.0/12
            192 => octets[1] == 168,                // 192.168.0.0/16
            169 => octets[1] == 254,                // link-local 169.254.0.0/16
            100 => octets[1] is >= 64 and <= 127,   // CGNAT 100.64.0.0/10
            _ => false,
        };
    }
}
