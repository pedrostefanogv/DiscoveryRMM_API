namespace Discovery.Core.DTOs;

/// <summary>
/// Settings opcionais de POST /api/v1/deploy-tokens/{id}/delivery.
/// Campos omitidos/null usam os defaults canônicos de <see cref="Discovery.Core.Helpers.DeployScriptPolicy"/>.
/// </summary>
public sealed class DeployTokenDeliverySettings
{
    public string? Channel { get; set; }
    public string? InstallDir { get; set; }
    public int? DownloadTimeoutSec { get; set; }
    public int? InstallTimeoutSec { get; set; }
    public int? RetryCount { get; set; }
    public int? RetryIntervalSec { get; set; }
    public bool? VerboseLog { get; set; }
}

/// <summary>Conjunto efetivo (resolvido) de settings do script de instalação.</summary>
public sealed record DeployScriptSettings(
    string Channel,
    string InstallDir,
    int DownloadTimeoutSec,
    int InstallTimeoutSec,
    int RetryCount,
    int RetryIntervalSec,
    bool VerboseLog);

public sealed record DeployScriptNumericLimitDto(int Min, int Max);

public sealed record DeployScriptChannelLimitDto(IReadOnlyList<string> Values);

/// <summary>Limites aceitos pelo script, devolvidos no DTO de delivery.</summary>
public sealed record DeployScriptLimitsDto(
    DeployScriptChannelLimitDto Channel,
    DeployScriptNumericLimitDto DownloadTimeoutSec,
    DeployScriptNumericLimitDto InstallTimeoutSec,
    DeployScriptNumericLimitDto RetryCount,
    DeployScriptNumericLimitDto RetryIntervalSec);

/// <summary>
/// Resposta de POST /api/v1/deploy-tokens/{id}/delivery. Contém o convite em texto
/// (enrollmentCode = rawToken@serverUrl), os artefatos prontos e os padrões/limites do script.
/// O conteúdo é sensível: nunca deve ser logado nem persistido.
/// </summary>
public sealed record DeployTokenDeliveryDto(
    Guid TokenId,
    string ServerUrl,
    Guid InstanceId,
    string EnrollmentCode,
    string FileContent,
    string FileName,
    string DeepLink,
    string InstallCommand,
    string ScriptContent,
    string ScriptSha256,
    DeployScriptSettings Defaults,
    DeployScriptLimitsDto Limits);

/// <summary>
/// Requisição de POST /api/v1/deploy-tokens/{id}/send-email.
/// Permite enviar o convite de provisionamento (URL do instalador + anexo .dagent
/// e/ou link/código de registro e/ou comando PowerShell) usando a configuração SMTP
/// efetiva do escopo do token. Suporta múltiplos destinatários quando o token é multiuso.
/// </summary>
public sealed class SendDeployTokenEmailRequestDto
{
    public string? RawToken { get; set; }
    public string? RecipientEmail { get; set; }
    public IReadOnlyList<string>? Recipients { get; set; }
    public string? RecipientName { get; set; }
    public string? CustomMessage { get; set; }
    public bool AttachDagentFile { get; set; } = true;
    public bool IncludeDeepLink { get; set; } = true;
    public bool IncludeInstallCommand { get; set; } = false;
    public DeployTokenDeliverySettings? Settings { get; set; }
}

/// <summary>Resultado individual de envio de convite para um destinatário.</summary>
public sealed record SendDeployTokenEmailItemResultDto(
    string RecipientEmail,
    bool Sent,
    string? Transport,
    string? MessageId,
    string? FallbackReason,
    string? Error,
    string Message);

/// <summary>Resultado consolidado do envio de convite por e-mail.</summary>
public sealed record SendDeployTokenEmailResponseDto(
    int TotalRequested,
    int SentCount,
    int FiledropCount,
    int FailedCount,
    bool AllSucceeded,
    string Message,
    IReadOnlyList<SendDeployTokenEmailItemResultDto> Results);
