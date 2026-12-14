using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Contrato de envio de e-mail transacional da API (outbound only).
/// Implementações NUNCA devem lançar: qualquer falha de rede/autenticação/
/// configuração precisa virar um <see cref="EmailSendResult"/> com Sent=false e
/// uma mensagem em pt-BR já sanitizada (sem eco de credenciais).
/// Envelope e corpo são decididos pela implementação; a API só monta a mensagem.
/// </summary>
public interface IEmailSender
{
    /// <summary>
    /// Envia a mensagem usando a configuração efetiva informada.
    /// </summary>
    /// <param name="message">Mensagem já renderizada (HTML e/ou texto).</param>
    /// <param name="settings">
    /// Configuração EFETIVA (herança já resolvida e segredos descriptografados).
    /// Quando <see cref="EmailSettings.Enabled"/> é false, o envio real não acontece
    /// e o transporte observável (file drop) assume.
    /// </param>
    /// <param name="ct">Cancelamento propagado até o socket.</param>
    Task<EmailSendResult> SendAsync(EmailMessage message, EmailSettings settings, CancellationToken ct = default);
}

/// <summary>
/// Mensagem pronta para envio. Os corpos são opcionais porque nem todo caso
/// (ex.: um alerta simples) precisa dos dois formatos; quando ambos vêm
/// preenchidos o envio monta multipart/alternative (HTML + texto).
/// </summary>
public sealed record EmailMessage(
    string To,
    string Subject,
    string? HtmlBody,
    string? TextBody,
    string? FromAddress = null,
    string? FromName = null,
    string? ReplyTo = null,
    string? ToDisplayName = null,
    IReadOnlyList<EmailAttachment>? Attachments = null,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>Anexo em memória. O conteúdo já vem decodificado (não é caminho de arquivo).</summary>
public sealed record EmailAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>
/// Resultado do envio. <see cref="Retryable"/> distingue falha temporária
/// (timeout, 4xx do servidor) de falha definitiva (5xx, credencial recusada),
/// para a fila de retry não insistir no que nunca vai passar.
/// </summary>
public sealed record EmailSendResult(bool Sent, string? Transport, string? MessageId, string? Error, bool Retryable, string? FallbackReason = null);
