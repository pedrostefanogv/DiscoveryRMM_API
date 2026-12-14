using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Ponto ÚNICO de entrada para envio de e-mail. Decide o transporte REAL:
///
///  (a) settings.Enabled=false OU configuração inválida  -> FileDrop (observável,
///      não envia). É o caminho do "não quero mandar e-mail agora" e também o de
///      "configurei errado": em vez de engolir a mensagem, ela fica em .eml.
///  (b) habilitado + test-mode ligado -> reescreve o destinatário para os
///      EmailTestRecipients e prefixa "[TESTE] " no assunto, depois SMTP.
///  (c) habilitado + test-mode desligado -> SMTP direto.
///
/// Fica aqui (e não no dispatcher) porque a decisão precisa valer para TODO
/// consumidor de IEmailSender — recuperação de senha, OTP, alertas futuros — sem
/// cada um ter que repetir a regra e correr o risco de esquecer o test-mode.
///
/// NÃO lança: qualquer falha vira EmailSendResult, igual aos senders de baixo.
/// </summary>
public sealed class EmailSenderRouter : IEmailSender
{
    /// <summary>Prefixo obrigatório do assunto no modo de teste (contrato seção 3).</summary>
    public const string TestSubjectPrefix = "[TESTE] ";

    private readonly SmtpEmailSender _smtp;
    private readonly FileDropEmailSender _fileDrop;
    private readonly EmailRateLimiter _rateLimiter;
    private readonly IEmailDeliveryPolicy _policy;
    private readonly EmailDeliveryPolicyResolver? _policyResolver;
    private readonly ILogger<EmailSenderRouter> _logger;

    public EmailSenderRouter(
        SmtpEmailSender smtp,
        FileDropEmailSender fileDrop,
        EmailRateLimiter rateLimiter,
        IEmailDeliveryPolicy policy,
        ILogger<EmailSenderRouter> logger)
    {
        _smtp = smtp;
        _fileDrop = fileDrop;
        _rateLimiter = rateLimiter;
        _policy = policy;
        // Quando a política vem do DI, ela é PREGUIÇOSA e precisa ser aguardada
        // antes da primeira leitura (o roteador é o caminho assíncrono que faz
        // isso). Em teste, a política é um record pronto e o cast falha — daí o
        // nullable: nada a aguardar.
        _policyResolver = policy as EmailDeliveryPolicyResolver;
        _logger = logger;
    }

    public async Task<EmailSendResult> SendAsync(EmailMessage message, EmailSettings settings, CancellationToken ct = default)
    {
        if (message is null)
            return new EmailSendResult(false, null, null, "mensagem de e-mail não informada", false);

        try
        {
            // (a) Desligado ou inválido => caixa de saída em arquivo.
            var (isValid, errors) = EmailSettingsValidator.Validate(settings);
            if (settings is null || !settings.Enabled || !isValid)
            {
                var reason = settings is null
                    ? "configuração de e-mail ausente"
                    : !settings.Enabled
                        ? "envio de e-mail desabilitado"
                        : $"configuração de e-mail inválida: {string.Join("; ", errors)}";

                _logger.LogInformation(
                    "Envio de e-mail via caixa de saída em arquivo ({Reason}). Destinatário original: {To}.",
                    reason, message.To);

                var dropResult = await _fileDrop.SendAsync(message, settings ?? EmailSettings.Default, ct).ConfigureAwait(false);
                return dropResult with { FallbackReason = reason };
            }

            // Política de entrega (test-mode/rate-limit) garantidamente carregada
            // ANTES de decidir: é por await, no caminho assíncrono — nunca por
            // bloqueio de thread (ver EmailDeliveryPolicyResolver).
            await EnsurePolicyResolvedAsync(ct).ConfigureAwait(false);

            // Rate limit ANTES de qualquer trabalho de SMTP. A mensagem que cai no
            // rate limit NÃO vai para o file drop de propósito: a caixa de saída é
            // diagnóstico do que "sairia", e despejar ali o que foi bloqueado por
            // cota encheria o diretório e confundiria a leitura da UI.
            var decision = await _rateLimiter
                .TryAcquireAsync(_policy.ScopeKey, _policy.RateLimitPerMinute, ct)
                .ConfigureAwait(false);

            if (!decision.Allowed)
            {
                var error = decision.FailClosed
                    ? "não foi possível confirmar o limite de envio; envio negado por precaução"
                    : $"limite de {decision.Limit} envio(s) por minuto atingido para este escopo";

                return new EmailSendResult(false, null, null, error, decision.FailClosed);
            }

            // (b) Modo de teste: redireciona o destinatário e marca o assunto.
            // Sem destinatários configurados o envio é ABORTADO (não cai para o
            // destinatário real — ver TryApplyTestMode para o porquê).
            var (effective, blocked) = TryApplyTestMode(message, out var blockReason);
            if (blocked || effective is null)
                return new EmailSendResult(false, null, null, blockReason, false);

            // (c) SMTP.
            return await _smtp.SendAsync(effective, settings, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new EmailSendResult(false, null, null, "envio cancelado", false);
        }
        catch (Exception ex)
        {
            // Última barreira: o roteador também não pode lançar.
            _logger.LogError(ex, "Falha inesperada ao rotear o envio de e-mail para {To}.", message.To);
            return new EmailSendResult(false, null, null, "falha inesperada no envio de e-mail", true);
        }
    }

    /// <summary>
    /// Aplica o modo de teste: manda para TODOS os destinatários de teste e marca
    /// o assunto. Público para ser testável sem tocar em SMTP e para deixar
    /// explícita a regra de redirecionamento.
    ///
    /// Quando o test-mode está ligado mas a lista de destinatários está VAZIA, o
    /// envio é ABORTADO (ver <see cref="TryApplyTestMode"/>) — nunca segue para o
    /// destinatário real. Este era o furo mais grave possível: o produto nasce com
    /// test-mode LIGADO e lista VAZIA, então "último recurso" significava enviar
    /// e-mail de verdade para o usuário final — exatamente o oposto da intenção de
    /// existir um modo de teste. Ligar o modo de teste é uma promessa de que nada
    /// sai para o mundo; uma lista não configurada é configuração INCOMPLETA, não
    /// permissão para furar a promessa.
    /// </summary>
    public EmailMessage ApplyTestMode(EmailMessage message)
    {
        var (effective, _) = TryApplyTestMode(message, out _);
        return effective ?? message;
    }

    /// <summary>
    /// True quando o modo de teste está ligado e NÃO há destinatários de teste:
    /// o envio precisa ser abortado (nada pode sair para o destinatário real).
    /// </summary>
    public bool IsBlockedByTestMode => _policy.TestModeEnabled
        && (_policy.TestRecipients is null || _policy.TestRecipients.All(string.IsNullOrWhiteSpace));

    /// <summary>
    /// Carrega a política de entrega quando ela é preguiçosa (caminho do DI).
    /// Público para que consumidores que não passam por <see cref="SendAsync"/>
    /// possam garantir a carga antes de ler as propriedades.
    /// </summary>
    public Task EnsurePolicyResolvedAsync(CancellationToken ct = default) =>
        _policyResolver is null ? Task.CompletedTask : _policyResolver.EnsureResolvedAsync(ct);

    /// <summary>
    /// Versão que também informa se o envio deve ser BLOQUEADO. Devolve
    /// <c>Effective = null</c> quando o modo de teste está ligado sem destinatários
    /// configurados: nesse caso o chamador NÃO pode enviar nada.
    /// </summary>
    public (EmailMessage? Effective, bool Blocked) TryApplyTestMode(EmailMessage message, out string? blockReason)
    {
        blockReason = null;

        if (!_policy.TestModeEnabled)
            return (message, false);

        // A partir daqui o modo de teste está LIGADO: nada pode sair para o
        // destinatário original, em nenhum caminho.

        var recipients = _policy.TestRecipients?
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<string>();

        if (recipients.Count == 0)
        {
            blockReason =
                "o modo de teste de e-mail está ligado e não há destinatários de teste configurados. " +
                "Configure a lista de destinatários de teste ou desligue o modo de teste para enviar de verdade.";
            _logger.LogWarning(
                "Envio de e-mail BLOQUEADO: modo de teste ligado sem destinatários configurados (destinatário original {To} NÃO recebeu nada).",
                message.To);
            return (null, true);
        }

        // Um único destinatário de teste continua sendo 1 e-mail normal.
        if (recipients.Count == 1)
        {
            return (message with
            {
                To = recipients[0],
                ToDisplayName = null,
                Subject = PrefixSubject(message.Subject),
            }, false);
        }

        // Vários destinatários de teste: mantém o primeiro no header To e põe o
        // resto em Cc, para que todos recebam sem virar N cópias independentes
        // (o que multiplicaria o consumo do rate limit).
        var originalHeaders = message.Headers is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(message.Headers, StringComparer.OrdinalIgnoreCase);
        originalHeaders["Cc"] = string.Join(", ", recipients.Skip(1));

        return (message with
        {
            To = recipients[0],
            ToDisplayName = null,
            Subject = PrefixSubject(message.Subject),
            Headers = originalHeaders,
        }, false);
    }

    private static string PrefixSubject(string? subject)
    {
        var current = subject ?? string.Empty;
        // Não duplica o prefixo se o assunto já veio marcado.
        return current.StartsWith(TestSubjectPrefix, StringComparison.Ordinal)
            ? current
            : TestSubjectPrefix + current;
    }
}
