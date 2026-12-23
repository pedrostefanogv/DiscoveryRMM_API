using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Discovery.Core.DTOs;

namespace Discovery.Core.Helpers;

/// <summary>
/// Gera o script PowerShell 5.1 público (e a versão personalizada devolvida em
/// scriptContent), o one-liner de instalação e os artefatos do convite.
/// Nunca inclui segredo em URL: o enrollmentCode só aparece no corpo do comando,
/// no .dagent e no deep link — e NUNCA deve ser logado.
/// </summary>
public static class AgentInstallScript
{
    public const string DotAgentFileName = "discovery-agent.dagent";
    public const string InstallScriptPath = "/api/v1/agent-install/install.ps1";
    public const string DownloadInstallerPath = "/api/v1/deploy-tokens/download-installer";
    public const string GenericInstallerPath = "/api/v1/download/agent/generic";

    private static readonly Regex PlaceholderPattern = new(@"\{\{([A-Z_]+)\}\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string Template = """
#Requires -Version 5.1
<#
.SYNOPSIS
    Instala o agente Discovery RMM nesta maquina Windows.

.DESCRIPTION
    Script publico e autocontido (PowerShell 5.1+).
    Com -Enrollment (formato token@servidor), baixa o instalador do servidor
    indicado via POST /api/v1/deploy-tokens/download-installer (o token vai no
    corpo TLS, nunca em URL) e executa em modo silencioso.
    Sem -Enrollment, baixa o instalador generico zero-touch e executa com /S /AP=1.

.PARAMETER Enrollment
    Convite no formato token@servidor. Vazio = instalacao zero-touch generica.
.PARAMETER Channel
    online = instalador minimo (baixa os pacotes na instalacao)
    offline = pacote completo.
.PARAMETER InstallDir
    Pasta de instalacao (caminho absoluto). Vazio = pasta padrao do instalador.
.PARAMETER DownloadTimeoutSec
    Tempo maximo de cada download, em segundos (30..3600).
.PARAMETER InstallTimeoutSec
    Tempo maximo da instalacao, em segundos (60..7200).
.PARAMETER RetryCount
    Novas tentativas de download (0..20).
.PARAMETER RetryIntervalSec
    Espera entre tentativas de download, em segundos (1..300).
.PARAMETER VerboseLog
    Log detalhado (inclui hashes e URLs).
.PARAMETER UseDefaults
    Ignora os ajustes de settings e usa os padroes canonicos. Nao altera o Enrollment.
.PARAMETER ServerUrl
    Origem publica do servidor usada no ramo zero-touch (sem Enrollment).
.EXAMPLE
    .\install.ps1 -Enrollment 'SEU_CONVITE@https://rmm.exemplo.com'
#>
[CmdletBinding()]
param(
    [string]$Enrollment = '{{ENROLLMENT}}',
    [string]$Channel = '{{CHANNEL}}',
    [string]$InstallDir = '{{INSTALL_DIR}}',
    [int]$DownloadTimeoutSec = {{DOWNLOAD_TIMEOUT_SEC}},
    [int]$InstallTimeoutSec = {{INSTALL_TIMEOUT_SEC}},
    [int]$RetryCount = {{RETRY_COUNT}},
    [int]$RetryIntervalSec = {{RETRY_INTERVAL_SEC}},
    [switch]$VerboseLog,
    [switch]$UseDefaults,
    [string]$ServerUrl = '{{SERVER_URL}}'
)

$script:InstallScriptUrl = '{{SCRIPT_URL}}'

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# PowerShell 5.1 pode negociar TLS antigo por padrao em Windows sem atualizacao.
try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }

$script:VerboseDefault = {{VERBOSE_DEFAULT}}
$script:LogDirectory = Join-Path $env:ProgramData 'Discovery'
$script:LogPath = Join-Path $script:LogDirectory 'install.log'
$script:VerboseEnabled = $false

function Write-InstallLog {
    param(
        [Parameter(Mandatory = $true)][string]$Message,
        [string]$Level = 'INFO'
    )

    $line = '{0} [{1}] {2}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    try {
        if (-not (Test-Path -LiteralPath $script:LogDirectory)) {
            New-Item -ItemType Directory -Path $script:LogDirectory -Force | Out-Null
        }
        Add-Content -LiteralPath $script:LogPath -Value $line -Encoding UTF8 -ErrorAction SilentlyContinue
    } catch { }
}

function Write-DetailLog {
    param([Parameter(Mandatory = $true)][string]$Message)

    if ($script:VerboseEnabled) {
        Write-InstallLog -Message $Message -Level 'DEBUG'
    }
}

function Test-IsAdministrator {
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object Security.Principal.WindowsPrincipal($identity)
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch {
        return $false
    }
}

function Restart-InstallElevated {
    # O script pode ter sido chamado por irm|iex (sem arquivo em disco). Para
    # elevar sem colocar o token no argv do processo elevado, gravamos os
    # parametros num JSON temporario e elevamos apenas um runner que baixa o
    # script publico e o executa com esses parametros.
    $state = [ordered]@{
        Enrollment = [string]$Enrollment
        Channel = [string]$Channel
        InstallDir = [string]$InstallDir
        DownloadTimeoutSec = [int]$DownloadTimeoutSec
        InstallTimeoutSec = [int]$InstallTimeoutSec
        RetryCount = [int]$RetryCount
        RetryIntervalSec = [int]$RetryIntervalSec
        VerboseLog = [bool]$selectedVerboseLog
        UseDefaults = [bool]$UseDefaults
        ServerUrl = [string]$ServerUrl
    }
    $suffix = [Guid]::NewGuid().ToString('N')
    $argsPath = Join-Path $env:TEMP ('discovery-install-' + $suffix + '.json')
    $runnerPath = Join-Path $env:TEMP ('discovery-install-' + $suffix + '.ps1')
    $runner = @'
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }
$data = Get-Content -LiteralPath '__ARGS__' -Raw | ConvertFrom-Json
$params = @{
    Enrollment = [string]$data.Enrollment
    Channel = [string]$data.Channel
    InstallDir = [string]$data.InstallDir
    DownloadTimeoutSec = [int]$data.DownloadTimeoutSec
    InstallTimeoutSec = [int]$data.InstallTimeoutSec
    RetryCount = [int]$data.RetryCount
    RetryIntervalSec = [int]$data.RetryIntervalSec
    ServerUrl = [string]$data.ServerUrl
}
if ([bool]$data.VerboseLog) { $params.VerboseLog = $true }
if ([bool]$data.UseDefaults) { $params.UseDefaults = $true }
$content = (Invoke-WebRequest -UseBasicParsing '__SCRIPT_URL__').Content
& ([scriptblock]::Create($content)) @params
exit $LASTEXITCODE
'@
    $runner = $runner.Replace('__ARGS__', $argsPath.Replace("'", "''")).Replace('__SCRIPT_URL__', $script:InstallScriptUrl.Replace("'", "''"))
    try {
        $state | ConvertTo-Json -Compress | Set-Content -LiteralPath $argsPath -Encoding UTF8
        Set-Content -LiteralPath $runnerPath -Value $runner -Encoding UTF8
        try {
            $argumentLine = '-NoProfile -ExecutionPolicy Bypass -File "' + $runnerPath + '"'
            $process = Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList $argumentLine -Wait -PassThru -ErrorAction Stop
            return [int]$process.ExitCode
        } catch {
            Write-Host ('[ERRO] Nao foi possivel obter a elevacao UAC: ' + $_.Exception.Message)
            return 1
        }
    } finally {
        Remove-Item -LiteralPath $runnerPath -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $argsPath -Force -ErrorAction SilentlyContinue
    }
}

function Assert-IntInRange {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][int]$Value,
        [Parameter(Mandatory = $true)][int]$Min,
        [Parameter(Mandatory = $true)][int]$Max
    )

    if ($Value -lt $Min -or $Value -gt $Max) {
        throw ('{0} deve estar entre {1} e {2} (valor recebido: {3}).' -f $Name, $Min, $Max, $Value)
    }
}

function Resolve-ServerOrigin {
    param([Parameter(Mandatory = $true)][string]$Value)

    $text = ([string]$Value).Trim()
    if ($text.Length -eq 0) {
        throw 'URL do servidor nao informada.'
    }

    # O convite compacto traz so host[:porta]; o HTTPS e implicito (e o HTTP
    # continua explicito para nao perder o transporte inseguro consentido).
    if ($text -notmatch '^[a-zA-Z][a-zA-Z0-9+.-]*://') {
        $text = 'https://' + $text
    }

    $uri = $null
    if (-not [Uri]::TryCreate($text, [UriKind]::Absolute, [ref]$uri)) {
        throw ('URL do servidor invalida: {0}' -f $text)
    }
    if ($uri.Scheme -ne 'http' -and $uri.Scheme -ne 'https') {
        throw ('URL do servidor deve usar http ou https: {0}' -f $text)
    }
    if ([string]::IsNullOrWhiteSpace($uri.Host)) {
        throw ('URL do servidor sem host: {0}' -f $text)
    }
    if ($uri.UserInfo.Length -gt 0 -or $uri.Query.Length -gt 0 -or $uri.Fragment.Length -gt 0) {
        throw ('URL do servidor nao pode conter credenciais, query ou fragmento: {0}' -f $text)
    }

    return ($uri.Scheme + '://' + $uri.Authority)
}

function Get-DownloadErrorText {
    param($Record)

    try {
        $response = $Record.Exception.Response
        if ($null -ne $response) {
            $statusCode = 0
            try { $statusCode = [int]$response.StatusCode } catch { }
            $reader = New-Object System.IO.StreamReader($response.GetResponseStream())
            $responseBody = $reader.ReadToEnd()
            $reader.Dispose()
            if ($responseBody.Length -gt 400) { $responseBody = $responseBody.Substring(0, 400) }
            return ('HTTP ' + $statusCode + ': ' + $responseBody.Trim())
        }
    } catch { }

    return $Record.Exception.Message
}

function Invoke-Download {
    param(
        [Parameter(Mandatory = $true)][string]$Uri,
        [Parameter(Mandatory = $true)][string]$OutFile,
        [string]$Method = 'GET',
        [string]$Body = '',
        [int]$MaxAttempts = 1,
        [int]$TimeoutSec = 600,
        [int]$RetryIntervalSec = 10
    )

    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            if (Test-Path -LiteralPath $OutFile) {
                Remove-Item -LiteralPath $OutFile -Force -ErrorAction SilentlyContinue
            }

            $requestParams = @{
                UseBasicParsing = $true
                Uri = $Uri
                Method = $Method
                OutFile = $OutFile
                TimeoutSec = $TimeoutSec
                ErrorAction = 'Stop'
            }
            if ($Method -eq 'POST') {
                $requestParams['ContentType'] = 'application/json'
                $requestParams['Body'] = $Body
            }

            Write-DetailLog -Message ('Baixando (tentativa {0}/{1}): {2}' -f $attempt, $MaxAttempts, $Uri)
            Invoke-WebRequest @requestParams | Out-Null

            if (-not (Test-Path -LiteralPath $OutFile)) {
                throw 'O download nao gravou o arquivo esperado.'
            }
            $length = (Get-Item -LiteralPath $OutFile).Length
            if ($length -le 0) {
                throw 'O arquivo baixado esta vazio.'
            }

            Write-DetailLog -Message ('Download concluido: {0} bytes.' -f $length)
            return
        } catch {
            $message = Get-DownloadErrorText -Record $_
            Write-InstallLog -Message ('Falha no download (tentativa {0}/{1}): {2}' -f $attempt, $MaxAttempts, $message) -Level 'WARN'

            # 4xx (exceto timeout/rate-limit) e resposta definitiva do servidor:
            # repetir nao resolve e, no caso de 401, so repete uma tentativa inutil.
            $statusCode = 0
            try { $statusCode = [int]$_.Exception.Response.StatusCode } catch { }
            $permanentFailure = $statusCode -ge 400 -and $statusCode -lt 500 -and $statusCode -ne 408 -and $statusCode -ne 429

            if ($attempt -ge $MaxAttempts -or $permanentFailure) {
                throw ('Nao foi possivel baixar o instalador apos {0} tentativa(s): {1}' -f $attempt, $message)
            }

            Write-InstallLog -Message ('Aguardando {0}s antes da proxima tentativa...' -f $RetryIntervalSec) -Level 'WARN'
            Start-Sleep -Seconds $RetryIntervalSec
        }
    }
}

function Invoke-Installer {
    param(
        [Parameter(Mandatory = $true)][string]$ExePath,
        [Parameter(Mandatory = $true)][string]$Arguments,
        [Parameter(Mandatory = $true)][int]$TimeoutSec
    )

    Write-InstallLog -Message 'Executando o instalador em modo silencioso...'
    Write-DetailLog -Message ('Comando: "{0}" {1}' -f $ExePath, $Arguments)

    $process = Start-Process -FilePath $ExePath -ArgumentList $Arguments -PassThru
    if (-not $process.WaitForExit($TimeoutSec * 1000)) {
        try { $process.Kill() } catch { }
        throw ('A instalacao excedeu o tempo limite de {0} segundos.' -f $TimeoutSec)
    }

    $process.Refresh()
    if ($process.ExitCode -ne 0) {
        throw ('O instalador retornou o codigo de saida {0}.' -f $process.ExitCode)
    }

    Write-DetailLog -Message ('Instalador concluido com codigo {0}.' -f $process.ExitCode)
}

# ---------------------------------------------------------------- settings --
$selectedChannel = ([string]$Channel).Trim().ToLowerInvariant()
$selectedInstallDir = ([string]$InstallDir).Trim()
$selectedDownloadTimeoutSec = $DownloadTimeoutSec
$selectedInstallTimeoutSec = $InstallTimeoutSec
$selectedRetryCount = $RetryCount
$selectedRetryIntervalSec = $RetryIntervalSec
$selectedVerboseLog = [bool]$script:VerboseDefault
if ($PSBoundParameters.ContainsKey('VerboseLog')) {
    $selectedVerboseLog = [bool]$VerboseLog
}

if ($UseDefaults) {
    # -UseDefaults ignora ajustes locais de settings; nao altera o Enrollment.
    $selectedChannel = 'online'
    $selectedInstallDir = ''
    $selectedDownloadTimeoutSec = 600
    $selectedInstallTimeoutSec = 1800
    $selectedRetryCount = 3
    $selectedRetryIntervalSec = 10
    $selectedVerboseLog = $false
}
$script:VerboseEnabled = $selectedVerboseLog

if ($selectedChannel -ne 'online' -and $selectedChannel -ne 'offline') {
    throw ('Channel invalido: {0}. Use online ou offline.' -f $selectedChannel)
}
Assert-IntInRange -Name 'DownloadTimeoutSec' -Value $selectedDownloadTimeoutSec -Min 30 -Max 3600
Assert-IntInRange -Name 'InstallTimeoutSec' -Value $selectedInstallTimeoutSec -Min 60 -Max 7200
Assert-IntInRange -Name 'RetryCount' -Value $selectedRetryCount -Min 0 -Max 20
Assert-IntInRange -Name 'RetryIntervalSec' -Value $selectedRetryIntervalSec -Min 1 -Max 300

if ($selectedInstallDir.Length -gt 0) {
    if ($selectedInstallDir.Length -gt 260) {
        throw 'InstallDir deve ter no maximo 260 caracteres.'
    }
    if ([regex]::IsMatch($selectedInstallDir, '["<>|?*$`%;\x00-\x1f]')) {
        throw 'InstallDir contem caracteres invalidos.'
    }
    $driveAbsolute = [regex]::IsMatch($selectedInstallDir, '^[A-Za-z]:[\\/]')
    $uncAbsolute = [regex]::IsMatch($selectedInstallDir, '^\\\\[^\\/\s]+\\[^\\/\s]+')
    if (-not $driveAbsolute -and -not $uncAbsolute) {
        throw 'InstallDir deve ser um caminho absoluto do Windows (ex.: C:\Program Files\Discovery).'
    }
    if ([regex]::IsMatch($selectedInstallDir, '^[A-Za-z]:[\\/]?$')) {
        throw 'InstallDir deve ser uma pasta, nao a raiz de uma unidade.'
    }
    $selectedInstallDir = $selectedInstallDir.Replace('/', '\')
}

# --------------------------------------------------------------- enrollment --
$enrollmentText = ([string]$Enrollment).Trim()
$hasEnrollment = $enrollmentText.Length -gt 0
$rawToken = ''
$targetServerUrl = ''

if ($hasEnrollment) {
    $separatorIndex = $enrollmentText.IndexOf('@')
    if ($separatorIndex -le 0 -or $separatorIndex -ge ($enrollmentText.Length - 1)) {
        throw 'Convite invalido. Use o formato token@servidor.'
    }

    $rawToken = $enrollmentText.Substring(0, $separatorIndex).Trim()
    $urlPart = $enrollmentText.Substring($separatorIndex + 1).Trim()
    if ($rawToken.Length -eq 0 -or $urlPart.Length -eq 0) {
        throw 'Convite invalido. Use o formato token@servidor.'
    }

    $targetServerUrl = Resolve-ServerOrigin -Value $urlPart
} else {
    $targetServerUrl = Resolve-ServerOrigin -Value $ServerUrl
}

$tempInstaller = Join-Path $env:TEMP ('discovery-agent-install-' + [Guid]::NewGuid().ToString('N') + '.exe')
$exitCode = 0

try {
    Write-InstallLog -Message 'Iniciando a instalacao do agente Discovery RMM.'
    Write-DetailLog -Message ('Settings: Channel={0}; InstallDir={1}; DownloadTimeoutSec={2}; InstallTimeoutSec={3}; RetryCount={4}; RetryIntervalSec={5}; VerboseLog={6}' -f $selectedChannel, $selectedInstallDir, $selectedDownloadTimeoutSec, $selectedInstallTimeoutSec, $selectedRetryCount, $selectedRetryIntervalSec, $selectedVerboseLog)

    if (-not (Test-IsAdministrator)) {
        $elevationExitCode = Restart-InstallElevated
        exit $elevationExitCode
    }

    if ($hasEnrollment) {
        Write-InstallLog -Message ('Instalacao por convite (canal {0}). Servidor: {1}' -f $selectedChannel, $targetServerUrl)
        $payload = @{ rawToken = $rawToken; installerType = $selectedChannel } | ConvertTo-Json -Compress
        Invoke-Download -Uri ($targetServerUrl + '{{DOWNLOAD_INSTALLER_PATH}}') -OutFile $tempInstaller -Method 'POST' -Body $payload -MaxAttempts ($selectedRetryCount + 1) -TimeoutSec $selectedDownloadTimeoutSec -RetryIntervalSec $selectedRetryIntervalSec
    } else {
        Write-InstallLog -Message ('Instalacao zero-touch (sem convite). Servidor: {0}' -f $targetServerUrl)
        Invoke-Download -Uri ($targetServerUrl + '{{GENERIC_INSTALLER_PATH}}') -OutFile $tempInstaller -MaxAttempts ($selectedRetryCount + 1) -TimeoutSec $selectedDownloadTimeoutSec -RetryIntervalSec $selectedRetryIntervalSec
    }

    try {
        $downloadHash = (Get-FileHash -LiteralPath $tempInstaller -Algorithm SHA256).Hash
        Write-DetailLog -Message ('SHA-256 do instalador baixado: {0}' -f $downloadHash)
    } catch { }

    $installerArguments = '/S'
    if (-not $hasEnrollment) {
        # O instalador generico nao tem URL embutida; sem /URL ele nao sabe a
        # qual servidor se provisionar. /D continua sendo o ultimo argumento.
        $installerArguments += ' /AP=1 /URL="' + $targetServerUrl + '"'
    }
    if ($selectedInstallDir.Length -gt 0) {
        $installerArguments += ' /D=' + $selectedInstallDir
    }

    Invoke-Installer -ExePath $tempInstaller -Arguments $installerArguments -TimeoutSec $selectedInstallTimeoutSec

    Write-InstallLog -Message 'Instalacao concluida com sucesso.'
    $exitCode = 0
} catch {
    Write-InstallLog -Message ('Falha na instalacao: ' + $_.Exception.Message) -Level 'ERROR'
    $exitCode = 1
} finally {
    if (Test-Path -LiteralPath $tempInstaller) {
        Remove-Item -LiteralPath $tempInstaller -Force -ErrorAction SilentlyContinue
    }
}

exit $exitCode
""";

    /// <summary>
    /// Gera o script público (enrollmentCode nulo = zero-touch genérico) ou o script
    /// personalizado (enrollmentCode/settings embutidos como defaults dos parâmetros).
    /// </summary>
    public static string Build(string serverUrl, string? enrollmentCode, DeployScriptSettings settings)
    {
        var normalizedServerUrl = NormalizeServerUrl(serverUrl);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ENROLLMENT"] = EscapeSingleQuotes(enrollmentCode ?? string.Empty),
            ["CHANNEL"] = settings.Channel,
            ["INSTALL_DIR"] = EscapeSingleQuotes(settings.InstallDir),
            ["DOWNLOAD_TIMEOUT_SEC"] = settings.DownloadTimeoutSec.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["INSTALL_TIMEOUT_SEC"] = settings.InstallTimeoutSec.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["RETRY_COUNT"] = settings.RetryCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["RETRY_INTERVAL_SEC"] = settings.RetryIntervalSec.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["VERBOSE_DEFAULT"] = settings.VerboseLog ? "$true" : "$false",
            ["SERVER_URL"] = EscapeSingleQuotes(normalizedServerUrl),
            ["SCRIPT_URL"] = EscapeSingleQuotes(normalizedServerUrl + InstallScriptPath),
            ["DOWNLOAD_INSTALLER_PATH"] = EscapeSingleQuotes(DownloadInstallerPath),
            ["GENERIC_INSTALLER_PATH"] = EscapeSingleQuotes(GenericInstallerPath),
        };

        return PlaceholderPattern.Replace(Template, match =>
            values.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);
    }

    /// <summary>Script público genérico servido em GET /api/v1/agent-install/install.ps1 (sem segredo).</summary>
    public static string BuildPublic(string serverUrl) => Build(serverUrl, null, DeployScriptPolicy.Defaults);

    public static string BuildEnrollmentCode(string rawToken, string serverUrl)
    {
        var normalized = NormalizeServerUrl(serverUrl);
        // HTTPS e o padrao do parser do agente e do instalador. Omitir o esquema
        // deixa o convite mais curto; HTTP permanece explicito para nao trocar
        // silenciosamente o transporte de uma instalacao em rede local.
        var address = normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? normalized["https://".Length..]
            : normalized;
        return $"{rawToken}@{address}";
    }

    /// <summary>Deep link registrado pelo agente: discovery-agent://enroll?v=1&amp;code= (valor urlencoded do enrollmentCode).</summary>
    public static string BuildDeepLink(string enrollmentCode)
        => $"discovery-agent://enroll?v=1&code={Uri.EscapeDataString(enrollmentCode)}";

    /// <summary>
    /// One-liner para colar no PowerShell: baixa o script público (URL sem segredo)
    /// e o executa passando -Enrollment e, quando diferente do padrão, os settings.
    /// </summary>
    public static string BuildInstallCommand(string serverUrl, string enrollmentCode, DeployScriptSettings settings)
    {
        var scriptUrl = NormalizeServerUrl(serverUrl) + InstallScriptPath;
        var arguments = new StringBuilder();
        arguments.Append(" -Enrollment '").Append(EscapeSingleQuotes(enrollmentCode)).Append('\'');

        var defaults = DeployScriptPolicy.Defaults;
        if (settings == defaults)
        {
            arguments.Append(" -UseDefaults");
        }
        else
        {
            if (!string.Equals(settings.Channel, defaults.Channel, StringComparison.Ordinal))
                arguments.Append(" -Channel '").Append(settings.Channel).Append('\'');
            if (!string.IsNullOrEmpty(settings.InstallDir))
                arguments.Append(" -InstallDir '").Append(EscapeSingleQuotes(settings.InstallDir)).Append('\'');
            if (settings.DownloadTimeoutSec != defaults.DownloadTimeoutSec)
                arguments.Append(" -DownloadTimeoutSec ").Append(settings.DownloadTimeoutSec);
            if (settings.InstallTimeoutSec != defaults.InstallTimeoutSec)
                arguments.Append(" -InstallTimeoutSec ").Append(settings.InstallTimeoutSec);
            if (settings.RetryCount != defaults.RetryCount)
                arguments.Append(" -RetryCount ").Append(settings.RetryCount);
            if (settings.RetryIntervalSec != defaults.RetryIntervalSec)
                arguments.Append(" -RetryIntervalSec ").Append(settings.RetryIntervalSec);
            if (settings.VerboseLog)
                arguments.Append(" -VerboseLog");
        }

        return "powershell -NoProfile -ExecutionPolicy Bypass -Command \"[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; & ([scriptblock]::Create((Invoke-WebRequest -UseBasicParsing '"
            + scriptUrl + "').Content))" + arguments + "\"";
    }

    /// <summary>SHA-256 (hex minúsculo) do scriptContent, conforme UTF-8 sem BOM.</summary>
    public static string ComputeSha256(string content)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    /// <summary>Normaliza a origem pública: trim + sem barra final. Não inclui /api/.</summary>
    public static string NormalizeServerUrl(string serverUrl) => serverUrl.Trim().TrimEnd('/');

    private static string EscapeSingleQuotes(string value) => value.Replace("'", "''");
}
