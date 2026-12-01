using System.Text;
using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Despacha notificações para canais externos cadastrados (webhook HTTP e e-mail SMTP).
/// Best-effort: falha de um canal nunca interrompe o fluxo que publicou a notificação.
///
/// O envio de e-mail usa o <see cref="IEmailSender"/> do subsistema de e-mail
/// (MailKit), no lugar do <c>System.Net.Mail.SmtpClient</c> obsoleto. Motivo: o
/// SmtpClient está marcado como obsoleto pela própria Microsoft (SYSLIB0014) e
/// exigia um <c>#pragma</c> para compilar sem aviso, além de não validar TLS de
/// forma configurável nem oferecer timeout por operação. Com o roteador, o canal
/// ganha de graça o modo de teste, o rate limit e a caixa de saída em arquivo.
///
/// COMPATIBILIDADE: o JSON do canal é lido como sempre foi. Um canal que traz
/// host/porta/credenciais PRÓPRIAS continua enviando por elas (o operador
/// configurou um servidor dedicado para as notificações); um canal SEM host cai
/// na configuração herdável do escopo, resolvida pelo <see cref="IEmailSettingsResolver"/>.
/// </summary>
public class NotificationChannelDispatcher(
    DiscoveryDbContext db,
    IHttpClientFactory httpClientFactory,
    IEmailSender emailSender,
    IEmailSettingsResolver emailSettingsResolver,
    ILogger<NotificationChannelDispatcher> logger) : INotificationChannelDispatcher
{
    public async Task DispatchAsync(NotificationPublishRequest request, CancellationToken ct = default)
    {
        List<NotificationChannel> channels;
        try
        {
            channels = await db.NotificationChannels.AsNoTracking()
                .Where(c => c.IsActive)
                .ToListAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao carregar canais de notificação");
            return;
        }

        foreach (var channel in channels)
        {
            if (!Matches(channel.EventsJson, request.EventType))
                continue;
            try
            {
                if (channel.Type == NotificationChannelType.Webhook)
                    await SendWebhookAsync(channel, request, ct);
                else if (channel.Type == NotificationChannelType.Email)
                    await SendEmailAsync(channel, request, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha ao despachar notificação pelo canal {ChannelId} ({Type})", channel.Id, channel.Type);
            }
        }
    }

    private static bool Matches(string eventsJson, string eventType)
    {
        if (string.IsNullOrWhiteSpace(eventsJson)) return false;
        try
        {
            var events = JsonSerializer.Deserialize<string[]>(eventsJson) ?? [];
            return events.Any(e => e == "*" || string.Equals(e, eventType, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private async Task SendWebhookAsync(NotificationChannel channel, NotificationPublishRequest request, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(channel.ConfigJson);
        var root = doc.RootElement;
        var url = root.TryGetProperty("url", out var u) ? u.GetString() : null;
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogWarning("Canal webhook {ChannelId} sem url configurada", channel.Id);
            return;
        }

        var body = JsonSerializer.Serialize(new
        {
            eventType = request.EventType,
            topic = request.Topic,
            title = request.Title,
            message = request.Message,
            severity = request.Severity.ToString(),
            payload = request.Payload,
            timestampUtc = DateTime.UtcNow
        });

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var client = httpClientFactory.CreateClient();
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        if (root.TryGetProperty("secret", out var secret) && !string.IsNullOrWhiteSpace(secret.GetString()))
            httpRequest.Headers.TryAddWithoutValidation("X-Discovery-Secret", secret.GetString());

        client.Timeout = TimeSpan.FromSeconds(15);
        using var response = await client.SendAsync(httpRequest, ct);
        if (!response.IsSuccessStatusCode)
            logger.LogWarning("Webhook {ChannelId} retornou HTTP {Status}", channel.Id, (int)response.StatusCode);
    }

    private async Task SendEmailAsync(NotificationChannel channel, NotificationPublishRequest request, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(channel.ConfigJson);
        var root = doc.RootElement;
        var host = root.TryGetProperty("host", out var h) ? h.GetString() : null;
        var from = root.TryGetProperty("from", out var f) ? f.GetString() : null;

        var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) ? pv : 587;
        var useSsl = !root.TryGetProperty("useSsl", out var ssl) || ssl.ValueKind != JsonValueKind.False;
        var username = root.TryGetProperty("username", out var un) ? un.GetString() : null;
        var password = root.TryGetProperty("password", out var pw) ? pw.GetString() : null;
        var recipients = ReadRecipients(root);
        if (request.RecipientUserId.HasValue)
        {
            var userEmail = await db.Users
                .AsNoTracking()
                .Where(u => u.Id == request.RecipientUserId.Value && u.IsActive)
                .Select(u => u.Email)
                .FirstOrDefaultAsync(ct);

            if (!string.IsNullOrWhiteSpace(userEmail)
                && !recipients.Contains(userEmail.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                recipients.Add(userEmail.Trim());
            }
        }

        if (recipients.Count == 0)
        {
            logger.LogWarning("Canal de e-mail {ChannelId} sem destinatários", channel.Id);
            return;
        }

        // Canal SEM host próprio (o caso comum depois desta entrega): usa a
        // configuração herdável do escopo do destinatário. Antes isso era erro
        // ("sem host/from configurado") e o canal ficava mudo; agora o operador
        // configura o e-mail UMA vez no servidor e o canal de notificação passa a
        // funcionar sem repetir credenciais num JSON por canal.
        var inherited = string.IsNullOrWhiteSpace(host)
            ? await ResolveInheritedSettingsAsync(ct)
            : null;

        if (inherited is not null)
        {
            // Sem "from" no canal, o remetente vem do from padrão do escopo —
            // quando nenhum dos dois existe, o validador do roteador reprova e a
            // mensagem vai para a caixa de saída em arquivo (observável).
            var inheritedMessage = new EmailMessage(
                To: recipients[0],
                Subject: request.Title ?? string.Empty,
                HtmlBody: null,
                TextBody: request.Message ?? string.Empty,
                FromAddress: !string.IsNullOrWhiteSpace(from) ? from : inherited.FromAddress);

            foreach (var recipient in recipients)
            {
                var result = await emailSender.SendAsync(
                    inheritedMessage with { To = recipient }, inherited, ct);

                if (!result.Sent)
                {
                    logger.LogWarning(
                        "Canal de e-mail {ChannelId} não entregou para {Recipient}: {Error}",
                        channel.Id, recipient, result.Error ?? "motivo não informado");
                }
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(from))
        {
            logger.LogWarning("Canal de e-mail {ChannelId} sem host/from configurado", channel.Id);
            return;
        }

        // O canal declara host/porta próprios: é um servidor dedicado às
        // notificações e suas credenciais vencem a configuração herdável.
        var channelSettings = new EmailSettings
        {
            Enabled = true,
            Host = EmailSettingsCatalog.NormalizeHost(host),
            Port = port,
            // "useSsl" do canal é binário (herdado do SmtpClient): ligado = a
            // conexão é criptografada desde o início. Sem ele, o transporte vai
            // sem TLS — e por isso a flag de liberação explícita é obrigatória,
            // senão o roteador recusaria a configuração (fail-closed do contrato).
            Security = useSsl ? EmailTransportSecurity.SslOnConnect : EmailTransportSecurity.None,
            AllowInsecureTransport = !useSsl,
            Username = username,
            Password = password,
            FromAddress = from,
            TimeoutSeconds = EmailSettings.Default.TimeoutSeconds,
        };

        // Envio um por destinatário: o EmailMessage carrega um único "To" e a
        // expansão para Cc só existe no modo de teste. Manter um send por
        // destinatário preserva o comportamento anterior (cada um recebia o seu)
        // e isola a falha de um endereço inválido das entregas válidas.
        foreach (var recipient in recipients)
        {
            var message = new EmailMessage(
                To: recipient,
                Subject: request.Title ?? string.Empty,
                HtmlBody: null,
                TextBody: request.Message ?? string.Empty,
                FromAddress: from);

            var result = await emailSender.SendAsync(message, channelSettings, ct);
            if (!result.Sent)
            {
                // Best-effort: o canal não derruba o fluxo que publicou a
                // notificação, mas o motivo fica registrado para diagnóstico.
                logger.LogWarning(
                    "Canal de e-mail {ChannelId} não entregou para {Recipient}: {Error}",
                    channel.Id, recipient, result.Error ?? "motivo não informado");
            }
        }
    }

    /// <summary>
    /// Configuração de e-mail herdável usada quando o canal NÃO traz host próprio.
    ///
    /// Escopo SERVIDOR: o usuário do produto não carrega cliente/site (o vínculo
    /// de escopo é por permissão, não por coluna na tabela de usuários), e uma
    /// notificação de plataforma é da instalação como um todo. Usar o escopo
    /// servidor é o denominador comum correto e evita adivinhar um tenant a partir
    /// do destinatário — o que poderia mandar a notificação pelo SMTP de outra
    /// empresa. Sem isso, um canal sem host ficaria silenciosamente mudo, que é o
    /// pior desfecho possível para uma notificação.
    /// </summary>
    private Task<EmailSettings> ResolveInheritedSettingsAsync(CancellationToken ct)
        => emailSettingsResolver.ResolveServerAsync(ct);

    private static List<string> ReadRecipients(JsonElement root)
    {
        var result = new List<string>();
        if (!root.TryGetProperty("to", out var to))
            return result;
        if (to.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in to.EnumerateArray())
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value)) result.Add(value);
            }
        }
        else if (to.ValueKind == JsonValueKind.String)
        {
            var value = to.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                result.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        return result;
    }
}
