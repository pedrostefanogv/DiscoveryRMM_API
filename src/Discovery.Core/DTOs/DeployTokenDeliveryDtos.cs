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
