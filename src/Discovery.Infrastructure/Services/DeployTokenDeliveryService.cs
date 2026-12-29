using System.Text;
using Discovery.Core.Cqrs;
using Discovery.Core.DTOs;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services.Email;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Monta a entrega do convite de deploy token (código, .dagent, deep link, comando
/// e script) e o envio do convite por e-mail sem consumir o token e sem gravar
/// segredo em log ou banco de dados.
/// </summary>
public sealed class DeployTokenDeliveryService(
    IDeployTokenService deployTokenService,
    IDeployTokenRepository deployTokenRepository,
    IServerConfigurationRepository serverConfigurationRepository,
    IConfiguration configuration,
    ILogger<DeployTokenDeliveryService> logger,
    IEmailSender? emailSender = null,
    IEmailSettingsResolver? emailSettingsResolver = null,
    IEmailTemplateRenderer? emailTemplateRenderer = null,
    IEmailOutboxService? emailOutboxService = null,
    IConfigurationResolver? configurationResolver = null,
    IClientRepository? clientRepository = null,
    ISiteRepository? siteRepository = null) : IDeployTokenDeliveryService
{
    public const int MaxRecipientsPerRequest = 10;
    private const int MaxRecipientNameLength = 120;
    private const int MaxCustomMessageLength = 1000;

    public async Task<Result<DeployTokenDeliveryDto>> DeliverAsync(
        Guid tokenId,
        string? rawToken,
        DeployTokenDeliverySettings? settings,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return Result<DeployTokenDeliveryDto>.Failure(
                Error.Unauthorized("Convite inválido, expirado ou revogado."));

        var normalizedRawToken = rawToken.Trim();
        var token = await deployTokenService.GetValidatedByIdAsync(tokenId, normalizedRawToken);
        if (token is null)
        {
            // Distingue id inexistente (404) de token inválido/expirado/revogado (401).
            var existing = await deployTokenRepository.GetByIdAsync(tokenId);
            return existing is null
                ? Result<DeployTokenDeliveryDto>.Failure(Error.NotFound("Convite não encontrado."))
                : Result<DeployTokenDeliveryDto>.Failure(
                    Error.Unauthorized("Convite inválido, expirado, revogado ou sem usos disponíveis."));
        }

        var resolved = DeployScriptPolicy.Resolve(settings);
        if (resolved.IsFailure)
            return Result<DeployTokenDeliveryDto>.Failure(resolved.Errors);

        var effective = resolved.Value!;
        var serverUrl = DeployPublicUrl.ResolveServerUrl(configuration);
        var serverConfiguration = await serverConfigurationRepository.GetOrCreateDefaultAsync();

        var enrollmentCode = AgentInstallScript.BuildEnrollmentCode(normalizedRawToken, serverUrl);
        var scriptContent = AgentInstallScript.Build(serverUrl, enrollmentCode, effective);

        var dto = new DeployTokenDeliveryDto(
            TokenId: tokenId,
            ServerUrl: serverUrl,
            InstanceId: serverConfiguration.Id,
            EnrollmentCode: enrollmentCode,
            FileContent: enrollmentCode,
            FileName: AgentInstallScript.DotAgentFileName,
            DeepLink: AgentInstallScript.BuildDeepLink(enrollmentCode),
            InstallCommand: AgentInstallScript.BuildInstallCommand(serverUrl, enrollmentCode, effective),
            ScriptContent: scriptContent,
            ScriptSha256: AgentInstallScript.ComputeSha256(scriptContent),
            Defaults: DeployScriptPolicy.Defaults,
            Limits: DeployScriptPolicy.BuildLimits());

        // Nunca logar rawToken, enrollmentCode ou os conteúdos gerados.
        logger.LogInformation(
            "Deploy token delivery generated: tokenId={TokenId}, prefix={TokenPrefix}, channel={Channel}, instanceId={InstanceId}",
            tokenId, token.TokenPrefix, effective.Channel, serverConfiguration.Id);

        return Result<DeployTokenDeliveryDto>.Success(dto);
    }

    public async Task<Result<SendDeployTokenEmailResponseDto>> SendInviteEmailAsync(
        Guid tokenId,
        SendDeployTokenEmailRequestDto request,
        CancellationToken ct = default)
    {
        if (emailSender is null || emailSettingsResolver is null)
            return Result<SendDeployTokenEmailResponseDto>.Failure(
                Error.Internal("Serviço de envio de e-mail indisponível nesta instância."));

        if (request is null || string.IsNullOrWhiteSpace(request.RawToken))
            return Result<SendDeployTokenEmailResponseDto>.Failure(
                Error.Unauthorized("Convite inválido, expirado ou revogado."));

        var normalizedRawToken = request.RawToken.Trim();
        var token = await deployTokenService.GetValidatedByIdAsync(tokenId, normalizedRawToken);
        if (token is null)
        {
            var existing = await deployTokenRepository.GetByIdAsync(tokenId);
            return existing is null
                ? Result<SendDeployTokenEmailResponseDto>.Failure(Error.NotFound("Convite não encontrado."))
                : Result<SendDeployTokenEmailResponseDto>.Failure(
                    Error.Unauthorized("Convite inválido, expirado, revogado ou sem usos disponíveis."));
        }

        var validationErrors = new List<Error>();

        var recipients = NormalizeRecipients(request);
        if (recipients.Count == 0)
        {
            validationErrors.Add(Error.Validation("recipients", "Informe ao menos um endereço de e-mail."));
        }
        else
        {
            var isMultiUse = !token.MaxUses.HasValue || token.MaxUses.Value > 1;
            if (recipients.Count > 1 && !isMultiUse)
            {
                validationErrors.Add(Error.Validation(
                    "recipients",
                    "Convites de uso único permitem enviar para apenas 1 destinatário por vez."));
            }

            if (recipients.Count > MaxRecipientsPerRequest)
            {
                validationErrors.Add(Error.Validation(
                    "recipients",
                    $"Informe no máximo {MaxRecipientsPerRequest} destinatários por envio."));
            }

            foreach (var recipient in recipients)
            {
                if (recipient.Length > 320 || !SmtpEmailSender.IsSafeEnvelopeAddress(recipient))
                {
                    validationErrors.Add(Error.Validation(
                        "recipients",
                        $"Endereço de e-mail inválido: {recipient}"));
                }
            }
        }

        var recipientName = string.IsNullOrWhiteSpace(request.RecipientName)
            ? null
            : request.RecipientName.Replace("\r", " ").Replace("\n", " ").Trim();
        if (recipientName is not null && recipientName.Length > MaxRecipientNameLength)
        {
            validationErrors.Add(Error.Validation(
                "recipientName",
                $"O nome do destinatário deve ter no máximo {MaxRecipientNameLength} caracteres."));
        }

        var customMessage = string.IsNullOrWhiteSpace(request.CustomMessage)
            ? null
            : request.CustomMessage.Trim();
        if (customMessage is not null && customMessage.Length > MaxCustomMessageLength)
        {
            validationErrors.Add(Error.Validation(
                "customMessage",
                $"A mensagem adicional deve ter no máximo {MaxCustomMessageLength} caracteres."));
        }

        if (!request.AttachDagentFile && !request.IncludeDeepLink && !request.IncludeInstallCommand)
        {
            validationErrors.Add(Error.Validation(
                "options",
                "Selecione ao menos uma forma de registro (arquivo .dagent, link/código de registro ou comando PowerShell/Bash)."));
        }

        DeployScriptSettings? effectiveSettings = null;
        if (request.IncludeInstallCommand)
        {
            var resolvedSettings = DeployScriptPolicy.Resolve(request.Settings);
            if (resolvedSettings.IsFailure)
                validationErrors.AddRange(resolvedSettings.Errors);
            else
                effectiveSettings = resolvedSettings.Value!;
        }

        if (validationErrors.Count > 0)
            return Result<SendDeployTokenEmailResponseDto>.Failure(validationErrors);

        var serverUrl = DeployPublicUrl.ResolveServerUrl(configuration);
        var installerDownloadUrl = serverUrl + AgentInstallScript.GenericInstallerPath;
        var enrollmentCode = AgentInstallScript.BuildEnrollmentCode(normalizedRawToken, serverUrl);
        var deepLink = AgentInstallScript.BuildDeepLink(enrollmentCode);
        var installCommand = request.IncludeInstallCommand
            ? AgentInstallScript.BuildInstallCommand(serverUrl, enrollmentCode, effectiveSettings!)
            : null;
        var linuxInstallCommand = request.IncludeInstallCommand
            ? $"curl -fsSL {serverUrl}/api/v1/agent-install/install.sh | bash -s -- --enrollment='{enrollmentCode.Replace("'", "'\\''")}'"
            : null;

        var clientName = token.ClientId.HasValue && clientRepository is not null
            ? (await clientRepository.GetByIdAsync(token.ClientId.Value))?.Name
            : null;
        var siteName = token.SiteId.HasValue && siteRepository is not null
            ? (await siteRepository.GetByIdAsync(token.SiteId.Value))?.Name
            : null;

        var scopeLabel = FormatScopeLabel(clientName, siteName);
        var branding = configurationResolver is not null
            ? await configurationResolver.GetBrandingSettingsAsync()
            : null;

        var emailSettings = token.SiteId.HasValue
            ? await emailSettingsResolver.ResolveForSiteAsync(token.SiteId.Value, ct)
            : token.ClientId.HasValue
                ? await emailSettingsResolver.ResolveForClientAsync(token.ClientId.Value, ct)
                : await emailSettingsResolver.ResolveServerAsync(ct);

        var attachments = request.AttachDagentFile
            ? new[]
            {
                new EmailAttachment(
                    FileName: AgentInstallScript.DotAgentFileName,
                    ContentType: "application/octet-stream",
                    Content: Encoding.UTF8.GetBytes(enrollmentCode))
            }
            : null;

        var subjectTemplate = string.IsNullOrWhiteSpace(scopeLabel)
            ? "Convite de instalação do agente — {{brand.applicationName}}"
            : "Convite de instalação do agente ({{scope.label}}) — {{brand.applicationName}}";

        var greetingName = recipients.Count == 1 ? recipientName : null;
        var (htmlTemplate, textTemplate) = BuildInviteEmailTemplates(
            hasGreetingName: !string.IsNullOrWhiteSpace(greetingName),
            hasScopeLabel: !string.IsNullOrWhiteSpace(scopeLabel),
            hasCustomMessage: !string.IsNullOrWhiteSpace(customMessage),
            attachDagentFile: request.AttachDagentFile,
            includeDeepLink: request.IncludeDeepLink,
            includeInstallCommand: request.IncludeInstallCommand);

        var expiresUtc = token.ExpiresAt.Kind == DateTimeKind.Local
            ? token.ExpiresAt.ToUniversalTime()
            : DateTime.SpecifyKind(token.ExpiresAt, DateTimeKind.Utc);
        var expiresLabel = token.ExpiresAt == default
            ? "Sem expiração"
            : expiresUtc.ToString("dd/MM/yyyy HH:mm") + " UTC";

        var brandName = FirstNonEmpty(branding?.ApplicationName, branding?.CompanyName, "Discovery RMM");
        var templateData = new Dictionary<string, object?>
        {
            ["recipient.name"] = greetingName ?? string.Empty,
            ["scope.label"] = scopeLabel ?? string.Empty,
            ["customMessage"] = customMessage ?? string.Empty,
            ["installer.downloadUrl"] = installerDownloadUrl,
            ["invite.fileName"] = AgentInstallScript.DotAgentFileName,
            ["invite.deepLink"] = request.IncludeDeepLink ? deepLink : string.Empty,
            ["invite.enrollmentCode"] = request.IncludeDeepLink ? enrollmentCode : string.Empty,
            ["invite.installCommand"] = installCommand ?? string.Empty,
            ["invite.linuxInstallCommand"] = linuxInstallCommand ?? string.Empty,
            ["invite.expiresAt"] = expiresLabel,
            ["invite.usageMode"] = !token.MaxUses.HasValue || token.MaxUses.Value > 1 ? "Multiuso" : "Uso único",
            ["server.url"] = serverUrl,
            ["brand.applicationName"] = brandName,
        };

        var renderedSubject = EmailTemplateRenderer.RenderSubject(subjectTemplate, templateData);
        var (htmlBody, textBody) = emailTemplateRenderer is not null
            ? emailTemplateRenderer.RenderAsync(
                new EmailTemplate(renderedSubject, htmlTemplate, textTemplate),
                templateData,
                branding,
                ct)
            : (string.Empty, EmailTemplateRenderer.SubstitutePlain(textTemplate, templateData));

        var results = new List<SendDeployTokenEmailItemResultDto>(recipients.Count);
        var sentCount = 0;
        var filedropCount = 0;
        var failedCount = 0;

        foreach (var recipient in recipients)
        {
            ct.ThrowIfCancellationRequested();

            var emailMessage = new EmailMessage(
                To: recipient,
                Subject: renderedSubject,
                HtmlBody: string.IsNullOrWhiteSpace(htmlBody) ? null : htmlBody,
                TextBody: textBody,
                FromAddress: emailSettings.FromAddress,
                FromName: emailSettings.FromName,
                ReplyTo: emailSettings.ReplyTo,
                ToDisplayName: greetingName,
                Attachments: attachments);

            var sendResult = await emailSender.SendAsync(emailMessage, emailSettings, ct);

            // Auditoria no histórico de e-mails SEM persistir segredos (rawToken/enrollmentCode/deepLink/.dagent).
            if (emailOutboxService is not null)
            {
                var redactedBody = BuildRedactedAuditBody(scopeLabel, token.TokenPrefix, request.AttachDagentFile, request.IncludeDeepLink, request.IncludeInstallCommand);
                var redactedMessage = new EmailMessage(
                    To: recipient,
                    Subject: renderedSubject,
                    HtmlBody: null,
                    TextBody: redactedBody,
                    FromAddress: emailSettings.FromAddress,
                    FromName: emailSettings.FromName,
                    ReplyTo: emailSettings.ReplyTo,
                    ToDisplayName: greetingName);

                try
                {
                    await emailOutboxService.RecordImmediateResultAsync(
                        redactedMessage,
                        sendResult,
                        token.ClientId,
                        token.SiteId,
                        source: "deploy-invite",
                        ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Falha ao gravar auditoria redigida do envio de convite: tokenId={TokenId}, prefix={TokenPrefix}",
                        tokenId, token.TokenPrefix);
                }
            }

            var isFileDrop = sendResult.Sent &&
                string.Equals(sendResult.Transport, FileDropEmailSender.TransportName, StringComparison.OrdinalIgnoreCase);

            string itemMessage;
            if (isFileDrop)
            {
                filedropCount++;
                itemMessage = $"Convite gravado na caixa de saída em arquivo para {recipient} (SMTP desabilitado ou configuração incompleta).";
            }
            else if (sendResult.Sent)
            {
                sentCount++;
                itemMessage = $"Convite enviado por e-mail para {recipient}.";
            }
            else
            {
                failedCount++;
                itemMessage = sendResult.Error ?? $"Falha ao enviar convite para {recipient}.";
            }

            results.Add(new SendDeployTokenEmailItemResultDto(
                RecipientEmail: recipient,
                Sent: sendResult.Sent,
                Transport: sendResult.Transport,
                MessageId: sendResult.MessageId,
                FallbackReason: sendResult.FallbackReason,
                Error: sendResult.Error,
                Message: itemMessage));

            // Nunca logar rawToken, enrollmentCode, deepLink ou conteúdo do anexo.
            logger.LogInformation(
                "Deploy token invite email processed: tokenId={TokenId}, prefix={TokenPrefix}, recipient={Recipient}, sent={Sent}, transport={Transport}, attachDagent={AttachDagent}",
                tokenId, token.TokenPrefix, recipient, sendResult.Sent, sendResult.Transport ?? "none", request.AttachDagentFile);
        }

        var summaryMessage = BuildSummaryMessage(recipients.Count, sentCount, filedropCount, failedCount, results);

        return Result<SendDeployTokenEmailResponseDto>.Success(new SendDeployTokenEmailResponseDto(
            TotalRequested: recipients.Count,
            SentCount: sentCount,
            FiledropCount: filedropCount,
            FailedCount: failedCount,
            AllSucceeded: failedCount == 0 && recipients.Count > 0,
            Message: summaryMessage,
            Results: results));
    }

    public string BuildPublicInstallScript()
    {
        var serverUrl = DeployPublicUrl.ResolveServerUrl(configuration);
        return AgentInstallScript.BuildPublic(serverUrl);
    }

    private static List<string> NormalizeRecipients(SendDeployTokenEmailRequestDto request)
    {
        var rawList = new List<string>();
        if (request.Recipients is { Count: > 0 })
            rawList.AddRange(request.Recipients);
        if (!string.IsNullOrWhiteSpace(request.RecipientEmail))
            rawList.Add(request.RecipientEmail);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<string>();
        foreach (var entry in rawList)
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;
            var trimmed = entry.Trim();
            if (seen.Add(trimmed))
                normalized.Add(trimmed);
        }

        return normalized;
    }

    private static string? FormatScopeLabel(string? clientName, string? siteName)
    {
        var hasClient = !string.IsNullOrWhiteSpace(clientName);
        var hasSite = !string.IsNullOrWhiteSpace(siteName);
        if (hasClient && hasSite) return $"{clientName!.Trim()} / {siteName!.Trim()}";
        if (hasClient) return clientName!.Trim();
        if (hasSite) return siteName!.Trim();
        return null;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return "Discovery RMM";
    }

    private static string BuildRedactedAuditBody(
        string? scopeLabel,
        string tokenPrefix,
        bool attachDagentFile,
        bool includeDeepLink,
        bool includeInstallCommand)
    {
        var parts = new List<string>();
        if (attachDagentFile) parts.Add("anexo .dagent");
        if (includeDeepLink) parts.Add("link/código de registro");
        if (includeInstallCommand) parts.Add("comandos PowerShell/Bash");

        var scopeText = string.IsNullOrWhiteSpace(scopeLabel) ? "escopo do token" : scopeLabel;
        return $"[Conteúdo sensível omitido por segurança] Convite de provisionamento de agente ({scopeText}, prefixo {tokenPrefix}, artefatos: {string.Join(", ", parts)}).";
    }

    private static string BuildSummaryMessage(
        int total,
        int sentCount,
        int filedropCount,
        int failedCount,
        IReadOnlyList<SendDeployTokenEmailItemResultDto> results)
    {
        if (total == 1 && results.Count == 1)
            return results[0].Message;

        if (failedCount == 0 && filedropCount == 0)
            return $"Convite enviado por e-mail para {sentCount} destinatário(s).";

        if (failedCount == 0 && sentCount == 0)
            return $"Convite gravado na caixa de saída em arquivo para {filedropCount} destinatário(s) (SMTP desabilitado ou configuração incompleta).";

        if (failedCount == total)
            return $"Não foi possível enviar o convite para nenhum dos {total} destinatário(s).";

        return $"Envio concluído parcialmente: {sentCount + filedropCount} entregue(s) e {failedCount} com falha.";
    }

    private static (string HtmlTemplate, string TextTemplate) BuildInviteEmailTemplates(
        bool hasGreetingName,
        bool hasScopeLabel,
        bool hasCustomMessage,
        bool attachDagentFile,
        bool includeDeepLink,
        bool includeInstallCommand)
    {
        var html = new StringBuilder();
        var text = new StringBuilder();

        html.Append(hasGreetingName ? "<p>Olá <strong>{{recipient.name}}</strong>,</p>" : "<p>Olá,</p>");
        text.AppendLine(hasGreetingName ? "Olá {{recipient.name}}," : "Olá,");

        if (hasScopeLabel)
        {
            html.Append("<p>Você recebeu um convite para instalar e registrar o agente <strong>{{brand.applicationName}}</strong> no ambiente <strong>{{scope.label}}</strong>.</p>");
            text.AppendLine("Você recebeu um convite para instalar e registrar o agente {{brand.applicationName}} no ambiente {{scope.label}}.");
        }
        else
        {
            html.Append("<p>Você recebeu um convite para instalar e registrar o agente <strong>{{brand.applicationName}}</strong>.</p>");
            text.AppendLine("Você recebeu um convite para instalar e registrar o agente {{brand.applicationName}}.");
        }

        if (hasCustomMessage)
        {
            html.Append("<div style=\"margin:16px 0;padding:12px 14px;background:#f6f8fa;border-left:3px solid {{brand.primaryColor}};border-radius:4px;white-space:pre-line;\">{{customMessage}}</div>");
            text.AppendLine();
            text.AppendLine("Mensagem do administrador:");
            text.AppendLine("{{customMessage}}");
        }

        // Passo 1: Download do instalador
        html.Append("<h3 style=\"margin:20px 0 8px 0;font-size:15px;\">1. Baixe e instale o agente</h3>");
        html.Append("<p style=\"margin:0 0 12px 0;\">Caso o agente ainda não esteja instalado nesta máquina, baixe o instalador oficial pelo botão abaixo e execute-o:</p>");
        html.Append("<p style=\"margin:0 0 10px 0;\"><a href=\"{{installer.downloadUrl}}\" style=\"display:inline-block;padding:10px 18px;background:{{brand.primaryColor}};color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;\">Baixar instalador do agente</a></p>");
        html.Append("<p style=\"font-size:12px;color:#59636e;word-break:break-all;margin:0 0 16px 0;\">Ou copie e cole no navegador: {{installer.downloadUrl}}</p>");

        text.AppendLine();
        text.AppendLine("1. Baixe e instale o agente:");
        text.AppendLine("   {{installer.downloadUrl}}");

        // Passo 2: Registro do agente
        html.Append("<h3 style=\"margin:20px 0 8px 0;font-size:15px;\">2. Registre o agente com este convite</h3>");
        text.AppendLine();
        text.AppendLine("2. Registre o agente com este convite:");

        if (attachDagentFile)
        {
            html.Append("<p style=\"margin:0 0 10px 0;\"><strong>Opção recomendada (arquivo anexo):</strong> salve e dê um duplo clique no arquivo <code>{{invite.fileName}}</code> anexado a este e-mail. O agente será registrado automaticamente.</p>");
            text.AppendLine("- Opção recomendada: salve e abra o arquivo anexo {{invite.fileName}}.");
        }

        if (includeDeepLink)
        {
            html.Append("<p style=\"margin:0 0 8px 0;\"><strong>Link de registro direto:</strong></p>");
            html.Append("<p style=\"margin:0 0 8px 0;\"><a href=\"{{invite.deepLink}}\" style=\"display:inline-block;padding:8px 14px;background:#ffffff;color:{{brand.primaryColor}};border:1px solid {{brand.primaryColor}};text-decoration:none;border-radius:6px;font-weight:600;\">Abrir registro no agente</a></p>");
            html.Append("<p style=\"font-size:12px;color:#59636e;margin:0 0 6px 0;\">Se o seu cliente de e-mail bloquear o link acima, copie o endereço de registro ou o código abaixo:</p>");
            html.Append("<pre style=\"margin:0 0 10px 0;padding:10px;background:#f6f8fa;border:1px solid #d1d9e0;border-radius:6px;font-family:Consolas,Menlo,monospace;font-size:12px;white-space:pre-wrap;word-break:break-all;\">{{invite.deepLink}}</pre>");
            html.Append("<p style=\"font-size:12px;color:#59636e;margin:0 0 4px 0;\"><strong>Chave de inscrição (token@servidor):</strong></p>");
            html.Append("<pre style=\"margin:0 0 12px 0;padding:10px;background:#f6f8fa;border:1px solid #d1d9e0;border-radius:6px;font-family:Consolas,Menlo,monospace;font-size:12px;white-space:pre-wrap;word-break:break-all;\">{{invite.enrollmentCode}}</pre>");

            text.AppendLine("- Link de registro: {{invite.deepLink}}");
            text.AppendLine("- Chave de inscrição: {{invite.enrollmentCode}}");
        }

        if (includeInstallCommand)
        {
            html.Append("<p style=\"margin:12px 0 6px 0;\"><strong>Instalação automática via PowerShell (Windows — Administrador):</strong></p>");
            html.Append("<pre style=\"margin:0 0 12px 0;padding:10px;background:#f6f8fa;border:1px solid #d1d9e0;border-radius:6px;font-family:Consolas,Menlo,monospace;font-size:11px;white-space:pre-wrap;word-break:break-all;\">{{invite.installCommand}}</pre>");
            html.Append("<p style=\"margin:12px 0 6px 0;\"><strong>Instalação automática via Bash (Linux — root ou prefixe com <code>sudo</code>):</strong></p>");
            html.Append("<pre style=\"margin:0 0 12px 0;padding:10px;background:#f6f8fa;border:1px solid #d1d9e0;border-radius:6px;font-family:Consolas,Menlo,monospace;font-size:11px;white-space:pre-wrap;word-break:break-all;\">{{invite.linuxInstallCommand}}</pre>");

            text.AppendLine("- Comando PowerShell (Windows — Administrador):");
            text.AppendLine("  {{invite.installCommand}}");
            text.AppendLine("- Comando Bash (Linux — root ou prefixe com sudo):");
            text.AppendLine("  {{invite.linuxInstallCommand}}");
        }

        html.Append("<p style=\"font-size:12px;color:#59636e;margin-top:16px;padding-top:12px;border-top:1px solid #d1d9e0;\"><strong>Tipo:</strong> {{invite.usageMode}} &middot; <strong>Válido até:</strong> {{invite.expiresAt}}<br />Guarde este convite em segurança: qualquer pessoa com acesso a ele poderá vincular uma máquina enquanto estiver válido.</p>");

        text.AppendLine();
        text.AppendLine("Tipo: {{invite.usageMode}} | Válido até: {{invite.expiresAt}}");
        text.AppendLine("Guarde este convite em segurança: qualquer pessoa com acesso a ele poderá vincular uma máquina enquanto estiver válido.");

        return (html.ToString(), text.ToString());
    }
}
