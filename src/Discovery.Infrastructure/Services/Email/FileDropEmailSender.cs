using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Discovery.Core.Configuration;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Utils;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>Metadados de uma mensagem na caixa de saída em arquivo (índice da UI).</summary>
/// <param name="Id">Nome do arquivo .eml (é também a chave usada em ReadAsync).</param>
/// <param name="To">Destinatário(s) como saíram no header.</param>
/// <param name="From">Remetente como saiu no header.</param>
/// <param name="Subject">Assunto (já decodificado do MIME).</param>
/// <param name="Date">Data da mensagem.</param>
/// <param name="Transport">Transporte que gerou o arquivo (sempre "filedrop" aqui).</param>
/// <param name="SizeBytes">Tamanho do .eml em bytes.</param>
/// <param name="HasAttachments">Indica anexos, para a UI mostrar o clipe sem precisar ler o corpo.</param>
public sealed record EmailDropMetadata(
    string Id,
    string To,
    string From,
    string Subject,
    DateTimeOffset Date,
    string Transport,
    long SizeBytes,
    bool HasAttachments);

/// <summary>Mensagem da caixa de saída já lida, com o corpo decodificado.</summary>
/// <param name="Metadata">Metadados (mesmos de ListRecentAsync).</param>
/// <param name="HtmlBody">Corpo HTML decodificado, quando existir.</param>
/// <param name="TextBody">Corpo texto decodificado (sempre que houver).</param>
/// <param name="AttachmentNames">Nomes dos anexos, para exibição.</param>
public sealed record EmailDropMessage(
    EmailDropMetadata Metadata,
    string? HtmlBody,
    string? TextBody,
    IReadOnlyList<string> AttachmentNames);

/// <summary>
/// Transporte de "caixa de saída em arquivo": grava a mensagem como .eml no disco
/// em vez de enviar. É o que mantém o sistema OBSERVÁVEL quando o envio real está
/// desligado (EmailEnabled=false) ou a configuração é inválida — o operador vê
/// exatamente o que teria saído, sem risco de mandar para cliente de verdade.
///
/// Também serve de índice para a UI (endpoint outbox do M5): ListRecentAsync devolve
/// os metadados ordenados do mais novo para o mais antigo e ReadAsync devolve a
/// mensagem completa.
/// </summary>
public sealed class FileDropEmailSender : IEmailSender
{
    /// <summary>Transporte reportado nos resultados vindos deste sender.</summary>
    public const string TransportName = "filedrop";

    /// <summary>
    /// Padrão EXATO do nome de arquivo que geramos:
    /// <c>yyyyMMdd-HHmmssfff-&lt;guid N&gt;.eml</c>. Serve para duas coisas:
    /// 1) ordenar por nome (timestamp no começo, formato ordenável);
    /// 2) validar o "id" que chega da UI antes de tocar no disco — é a defesa
    ///    contra path traversal (nada de "../", separador ou nome arbitrário).
    /// </summary>
    private static readonly Regex DropFileIdPattern = new(
        @"^\d{8}-\d{6}\d{3}-[0-9a-fA-F]{32}\.eml$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly EmailOptions _options;
    private readonly ILogger<FileDropEmailSender> _logger;

    public FileDropEmailSender(IOptions<EmailOptions> options, ILogger<FileDropEmailSender> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task<EmailSendResult> SendAsync(EmailMessage message, EmailSettings settings, CancellationToken ct = default)
    {
        try
        {
            if (message is null)
                return Failure("mensagem de e-mail não informada");

            if (string.IsNullOrWhiteSpace(message.To))
                return Failure("destinatário não informado");

            // Contrato do EmailOptions: MaxDropFiles=0 DESLIGA a caixa de saída.
            // Nesse caso não há para onde gravar, então isto é falha explícita —
            // silenciar aqui faria o operador achar que o e-mail "saiu".
            if (_options.MaxDropFiles <= 0)
                return Failure("caixa de saída em arquivo está desabilitada (MaxDropFiles=0)");

            var directory = _options.ResolveDropDirectory();
            Directory.CreateDirectory(directory);

            // Timestamp local com precisão de ms: ordena cronologicamente e o guid
            // evita colisão quando dois envios caem no mesmo milissegundo.
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
            var fileName = $"{stamp}-{Guid.NewGuid():N}.eml";
            var fullPath = Path.Combine(directory, fileName);

            var mime = BuildMessage(message, settings);
            mime.MessageId ??= MimeUtils.GenerateMessageId(ResolveDomain(settings));

            // Escrita atômica: grava em .tmp e move. Sem isso, a UI pode ler um
            // .eml pela metade enquanto ele ainda está sendo escrito.
            var tempPath = fullPath + ".tmp";
            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await mime.WriteToAsync(stream, ct).ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite: true);

            ApplyRetention(directory);

            _logger.LogInformation(
                "E-mail gravado na caixa de saída em arquivo ({File}) para {To} — envio real não estava habilitado.",
                fileName, message.To);

            return new EmailSendResult(true, TransportName, mime.MessageId, null, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Failure("gravação cancelada");
        }
        catch (Exception ex)
        {
            // Mesma regra do SMTP: não lança. Falha de disco é erro do servidor,
            // mas o chamador recebe mensagem em pt-BR e sem stack trace.
            _logger.LogError(ex, "Falha ao gravar e-mail na caixa de saída em arquivo para {To}.", message?.To);
            return Failure("não foi possível gravar o e-mail na caixa de saída em arquivo");
        }
    }

    /// <summary>
    /// Lista as mensagens mais recentes, da mais nova para a mais antiga.
    /// Lê no máximo <see cref="EmailOptions.MaxDropFiles"/> arquivos e ignora
    /// .eml corrompido/ilegível em vez de derrubar a listagem inteira.
    /// </summary>
    public async Task<IReadOnlyList<EmailDropMetadata>> ListRecentAsync(int take)
    {
        var directory = _options.ResolveDropDirectory();
        if (!Directory.Exists(directory))
            return Array.Empty<EmailDropMetadata>();

        var limit = take <= 0 ? 50 : take;
        var maxScan = _options.MaxDropFiles <= 0 ? 500 : _options.MaxDropFiles;
        // Não adianta escanear mais do que o teto configurado.
        if (limit > maxScan) limit = maxScan;

        // Ordena pelo NOME (timestamp no prefixo) em vez de por LastWriteTime:
        // é estável, não depende do relógio do sistema de arquivos e não muda
        // se alguém tocar no arquivo.
        var files = Directory.EnumerateFiles(directory, "*.eml", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => name is not null && DropFileIdPattern.IsMatch(name))
            .OrderByDescending(name => name, StringComparer.Ordinal)
            .Take(limit);

        var result = new List<EmailDropMetadata>();
        foreach (var file in files)
        {
            var metadata = await TryReadMetadataAsync(directory, file!).ConfigureAwait(false);
            if (metadata is not null)
                result.Add(metadata);
        }

        return result;
    }

    /// <summary>
    /// Lê uma mensagem específica pelo id (nome do arquivo).
    /// Id que não casa EXATAMENTE com o padrão gerado é rejeitado — é a proteção
    /// contra path traversal (o endpoint do M5 recebe isso da query string).
    /// </summary>
    public async Task<EmailDropMessage?> ReadAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !DropFileIdPattern.IsMatch(id))
        {
            _logger.LogWarning("Id inválido solicitado na caixa de saída em arquivo (rejeitado).");
            return null;
        }

        var directory = _options.ResolveDropDirectory();
        var fullPath = Path.Combine(directory, id);

        // Defesa em profundidade: mesmo com o regex, confirma que o caminho
        // resolvido continua DENTRO do diretório configurado.
        var resolvedDirectory = Path.GetFullPath(directory);
        var resolvedFile = Path.GetFullPath(fullPath);
        if (!resolvedFile.StartsWith(resolvedDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Tentativa de leitura fora do diretório da caixa de saída (rejeitada).");
            return null;
        }

        if (!File.Exists(resolvedFile))
            return null;

        try
        {
            await using var stream = new FileStream(resolvedFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var mime = await MimeMessage.LoadAsync(stream).ConfigureAwait(false);
            var size = new FileInfo(resolvedFile).Length;
            return BuildDropMessage(id, mime, size);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao ler a mensagem {Id} da caixa de saída em arquivo.", id);
            return null;
        }
    }

    private async Task<EmailDropMetadata?> TryReadMetadataAsync(string directory, string fileName)
    {
        var fullPath = Path.Combine(directory, fileName);
        try
        {
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var mime = await MimeMessage.LoadAsync(stream).ConfigureAwait(false);
            var size = new FileInfo(fullPath).Length;
            return BuildDropMessage(fileName, mime, size).Metadata;
        }
        catch (Exception ex)
        {
            // Um arquivo corrompido não pode esconder os outros da UI.
            _logger.LogWarning(ex, "Mensagem {File} da caixa de saída em arquivo está ilegível; ignorada na listagem.", fileName);
            return null;
        }
    }

    private static EmailDropMessage BuildDropMessage(string id, MimeMessage mime, long size)
    {
        var html = mime.HtmlBody;
        var text = mime.TextBody;

        var attachmentNames = mime.Attachments
            .OfType<MimePart>()
            .Select(part => part.FileName ?? "anexo")
            .ToList();

        var metadata = new EmailDropMetadata(
            id,
            string.Join(", ", mime.To.Mailboxes.Select(m => m.Address)),
            string.Join(", ", mime.From.Mailboxes.Select(m => m.Address)),
            mime.Subject ?? string.Empty,
            mime.Date,
            TransportName,
            size,
            attachmentNames.Count > 0);

        return new EmailDropMessage(metadata, html, text, attachmentNames);
    }

    /// <summary>Remove todos os arquivos .eml válidos da caixa de saída.</summary>
    public Task<int> ClearAllAsync(CancellationToken ct = default)
    {
        var directory = _options.ResolveDropDirectory();
        if (!Directory.Exists(directory))
            return Task.FromResult(0);

        var deleted = 0;
        foreach (var filePath in Directory.EnumerateFiles(directory, "*.eml", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(filePath);
            if (name is null || !DropFileIdPattern.IsMatch(name))
                continue;

            try
            {
                File.Delete(filePath);
                deleted++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Não foi possível remover o .eml {File} da caixa de saída.", name);
            }
        }

        return Task.FromResult(deleted);
    }

    /// <summary>Remove um arquivo .eml específico da caixa de saída (validando o padrão do ID).</summary>
    public Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(id) || !DropFileIdPattern.IsMatch(id))
            return Task.FromResult(false);

        var fullPath = Path.Combine(_options.ResolveDropDirectory(), id);
        if (!File.Exists(fullPath))
            return Task.FromResult(false);

        File.Delete(fullPath);
        return Task.FromResult(true);
    }

    /// <summary>
    /// Retenção: mantém no máximo <see cref="EmailOptions.MaxDropFiles"/> arquivos.
    /// Roda a cada gravação para o diretório não crescer sem limite (é um diretório
    /// de diagnóstico, não um arquivo morto).
    /// </summary>
    private void ApplyRetention(string directory)
    {
        var max = _options.MaxDropFiles <= 0 ? 500 : _options.MaxDropFiles;
        try
        {
            var files = Directory.EnumerateFiles(directory, "*.eml", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(name => name is not null && DropFileIdPattern.IsMatch(name))
                .OrderByDescending(name => name, StringComparer.Ordinal)
                .Skip(max)
                .ToList();

            foreach (var file in files)
            {
                try
                {
                    File.Delete(Path.Combine(directory, file!));
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Não foi possível remover o .eml antigo {File} da caixa de saída.", file);
                }
            }
        }
        catch (Exception ex)
        {
            // Retenção é higiene: falhar aqui não pode invalidar um envio gravado.
            _logger.LogDebug(ex, "Falha ao aplicar retenção na caixa de saída em arquivo.");
        }
    }

    /// <summary>Monta a MimeMessage para gravação (mesma forma que o envio real).</summary>
    internal static MimeMessage BuildMessage(EmailMessage message, EmailSettings settings)
    {
        var mime = new MimeMessage();

        var fromAddress = FirstNonEmpty(message.FromAddress, settings.FromAddress) ?? "nao-configurado@discovery.local";
        var fromName = FirstNonEmpty(message.FromName, settings.FromName);
        mime.From.Add(string.IsNullOrWhiteSpace(fromName)
            ? new MailboxAddress(string.Empty, fromAddress)
            : new MailboxAddress(fromName, fromAddress));

        mime.To.Add(new MailboxAddress(message.ToDisplayName ?? string.Empty, message.To));

        var replyTo = FirstNonEmpty(message.ReplyTo, settings.ReplyTo);
        if (!string.IsNullOrWhiteSpace(replyTo))
            mime.ReplyTo.Add(new MailboxAddress(string.Empty, replyTo));

        mime.Subject = message.Subject ?? string.Empty;
        mime.Date = DateTimeOffset.Now;

        var builder = new BodyBuilder();
        if (!string.IsNullOrWhiteSpace(message.TextBody))
            builder.TextBody = message.TextBody;
        if (!string.IsNullOrWhiteSpace(message.HtmlBody))
            builder.HtmlBody = message.HtmlBody;
        if (string.IsNullOrWhiteSpace(message.HtmlBody) && string.IsNullOrWhiteSpace(message.TextBody))
            builder.TextBody = string.Empty;

        if (message.Attachments is { Count: > 0 })
        {
            foreach (var attachment in message.Attachments)
            {
                if (attachment?.Content is null)
                    continue;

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

    private static string ResolveDomain(EmailSettings settings)
    {
        var candidate = FirstNonEmpty(settings.FromAddress, settings.Host);
        if (string.IsNullOrWhiteSpace(candidate))
            return "discovery.local";

        var at = candidate.LastIndexOf('@');
        return at >= 0 && at < candidate.Length - 1 ? candidate[(at + 1)..].Trim() : candidate.Trim();
    }

    private static EmailSendResult Failure(string error)
        => new(false, TransportName, null, error, false);

    private static string? FirstNonEmpty(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) ? a : (string.IsNullOrWhiteSpace(b) ? null : b);
}
