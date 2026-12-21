using System.Text.RegularExpressions;
using Discovery.Core.Cqrs;
using Discovery.Core.DTOs;

namespace Discovery.Core.Helpers;

/// <summary>
/// Catálogo único dos defaults e limites do script de instalação. É a fonte de verdade
/// para a validação do endpoint de delivery e para os valores embutidos no template
/// PowerShell (AgenteInstallScript).
/// </summary>
public static class DeployScriptPolicy
{
    public const string ChannelOnline = "online";
    public const string ChannelOffline = "offline";

    public const int DownloadTimeoutSecMin = 30;
    public const int DownloadTimeoutSecMax = 3600;
    public const int InstallTimeoutSecMin = 60;
    public const int InstallTimeoutSecMax = 7200;
    public const int RetryCountMin = 0;
    public const int RetryCountMax = 20;
    public const int RetryIntervalSecMin = 1;
    public const int RetryIntervalSecMax = 300;
    public const int InstallDirMaxLength = 260;

    private static readonly string[] Channels = [ChannelOnline, ChannelOffline];

    /// <summary>Default canônico do script (também usado como `defaults` no DTO).</summary>
    public static DeployScriptSettings Defaults { get; } = new(
        ChannelOnline,
        string.Empty,
        DownloadTimeoutSec: 600,
        InstallTimeoutSec: 1800,
        RetryCount: 3,
        RetryIntervalSec: 10,
        VerboseLog: false);

    public static DeployScriptLimitsDto BuildLimits() => new(
        new DeployScriptChannelLimitDto(Channels),
        new DeployScriptNumericLimitDto(DownloadTimeoutSecMin, DownloadTimeoutSecMax),
        new DeployScriptNumericLimitDto(InstallTimeoutSecMin, InstallTimeoutSecMax),
        new DeployScriptNumericLimitDto(RetryCountMin, RetryCountMax),
        new DeployScriptNumericLimitDto(RetryIntervalSecMin, RetryIntervalSecMax));

    /// <summary>
    /// Resolve os settings recebidos sobre os defaults canônicos, validando os limites.
    /// Em caso de falha devolve uma lista de erros de validação (um por campo inválido).
    /// </summary>
    public static Result<DeployScriptSettings> Resolve(DeployTokenDeliverySettings? input)
    {
        var errors = new List<Error>();

        var channel = Defaults.Channel;
        if (input?.Channel is not null)
        {
            var normalized = input.Channel.Trim().ToLowerInvariant();
            if (!Channels.Contains(normalized))
                errors.Add(Error.Validation("settings.channel", "Canal inválido. Use 'online' ou 'offline'."));
            else
                channel = normalized;
        }

        var downloadTimeoutSec = ResolveInt(input?.DownloadTimeoutSec, Defaults.DownloadTimeoutSec,
            DownloadTimeoutSecMin, DownloadTimeoutSecMax, "settings.downloadTimeoutSec", errors);
        var installTimeoutSec = ResolveInt(input?.InstallTimeoutSec, Defaults.InstallTimeoutSec,
            InstallTimeoutSecMin, InstallTimeoutSecMax, "settings.installTimeoutSec", errors);
        var retryCount = ResolveInt(input?.RetryCount, Defaults.RetryCount,
            RetryCountMin, RetryCountMax, "settings.retryCount", errors);
        var retryIntervalSec = ResolveInt(input?.RetryIntervalSec, Defaults.RetryIntervalSec,
            RetryIntervalSecMin, RetryIntervalSecMax, "settings.retryIntervalSec", errors);

        var installDir = Defaults.InstallDir;
        if (input?.InstallDir is not null)
        {
            var trimmed = input.InstallDir.Trim();
            if (trimmed.Length > 0)
            {
                var dirError = ValidateInstallDir(trimmed);
                if (dirError is not null)
                    errors.Add(Error.Validation("settings.installDir", dirError));
                else
                    installDir = trimmed.Replace('/', '\\');
            }
        }

        if (errors.Count > 0)
            return Result<DeployScriptSettings>.Failure(errors);

        return Result<DeployScriptSettings>.Success(new DeployScriptSettings(
            channel, installDir, downloadTimeoutSec, installTimeoutSec, retryCount, retryIntervalSec,
            input?.VerboseLog ?? Defaults.VerboseLog));
    }

    private static int ResolveInt(int? value, int fallback, int min, int max, string field, List<Error> errors)
    {
        if (value is null)
            return fallback;

        if (value.Value < min || value.Value > max)
        {
            errors.Add(Error.Validation(field, $"O campo {field.Replace("settings.", string.Empty)} deve estar entre {min} e {max}."));
            return fallback;
        }

        return value.Value;
    }

    /// <summary>Valida InstallDir segundo as mesmas regras do painel do Site (caminho absoluto Windows).</summary>
    public static string? ValidateInstallDir(string value)
    {
        if (value.Length > InstallDirMaxLength)
            return $"A pasta de instalação deve ter no máximo {InstallDirMaxLength} caracteres.";

        if (value.Any(c => c < 0x20 || c is '"' or '<' or '>' or '|' or '?' or '*' or '$' or '`' or '%' or ';'))
            return "A pasta de instalação contém caracteres inválidos.";

        var driveAbsolute = Regex.IsMatch(value, @"^[A-Za-z]:[\\/]");
        var uncAbsolute = Regex.IsMatch(value, @"^\\\\[^\\/\s]+\\[^\\/\s]+");
        if (!driveAbsolute && !uncAbsolute)
            return "Informe um caminho absoluto do Windows (ex.: C:\\Program Files\\Discovery).";

        if (Regex.IsMatch(value, @"^[A-Za-z]:[\\/]?$"))
            return "Informe uma pasta, não a raiz de uma unidade.";

        return null;
    }
}
