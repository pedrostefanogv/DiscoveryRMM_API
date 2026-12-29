using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Discovery.Core.DTOs;
using Discovery.Core.Helpers;

namespace Discovery.Tests;

public class AgentInstallScriptTests
{
    private const string ServerUrl = "https://rmm.example.com:8443";
    private const string Enrollment = "mdz_deploy_abc@rmm.example.com:8443";

    [Test]
    public void BuildPublic_IsValidWindowsPowerShell51Syntax()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("Windows PowerShell 5.1 indisponivel neste SO.");

        var script = AgentInstallScript.BuildPublic(ServerUrl);
        var id = Guid.NewGuid().ToString("N");
        var scriptPath = Path.Combine(Path.GetTempPath(), "discovery-install-" + id + ".ps1");
        var checkPath = Path.Combine(Path.GetTempPath(), "discovery-install-check-" + id + ".ps1");
        try
        {
            File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
            var escapedPath = scriptPath.Replace("'", "''");
            File.WriteAllText(checkPath,
                "$ErrorActionPreference = 'Stop'; $null = [scriptblock]::Create([IO.File]::ReadAllText('" + escapedPath + "'))",
                new UTF8Encoding(true));

            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(checkPath);

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe nao iniciou");
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(30000);
            Assert.That(process.HasExited, Is.True, "validacao PowerShell 5.1 excedeu 30s");
            Assert.That(process.ExitCode, Is.Zero, stderr);
        }
        finally
        {
            File.Delete(scriptPath);
            File.Delete(checkPath);
        }
    }

    [Test]
    public void BuildPublic_IsGeneric_AndHasCanonicalDefaults()
    {
        var script = AgentInstallScript.BuildPublic(ServerUrl);

        Assert.Multiple(() =>
        {
            Assert.That(script, Does.Not.Contain("mdz_deploy"));
            Assert.That(script, Does.Not.Contain("{{"));
            Assert.That(script, Does.Contain("[string]$Enrollment = ''"));
            Assert.That(script, Does.Contain("[string]$Channel = 'online'"));
            Assert.That(script, Does.Contain("[string]$InstallDir = ''"));
            Assert.That(script, Does.Contain("[int]$DownloadTimeoutSec = 600"));
            Assert.That(script, Does.Contain("[int]$InstallTimeoutSec = 1800"));
            Assert.That(script, Does.Contain("[int]$RetryCount = 3"));
            Assert.That(script, Does.Contain("[int]$RetryIntervalSec = 10"));
            Assert.That(script, Does.Contain("[switch]$VerboseLog"));
            Assert.That(script, Does.Contain("[switch]$UseDefaults"));
            Assert.That(script, Does.Contain($"[string]$ServerUrl = '{ServerUrl}'"));
            Assert.That(script, Does.Contain("/api/v1/deploy-tokens/download-installer"));
            Assert.That(script, Does.Contain("/api/v1/download/agent/generic"));
            Assert.That(script, Does.Contain("/AP=1 /URL=\""));
            Assert.That(script, Does.Contain("$script:VerboseDefault = $false"));
            // PS 5.1 precisa de TLS 1.2 explicito preservando TLS 1.3 (-bor) e nao deve repetir 4xx definitivo.
            Assert.That(script, Does.Contain("[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12"));
            Assert.That(script, Does.Contain("$permanentFailure"));
            // Sem admin o script se eleva via runner temporario, sem reenviar o token em argv.
            Assert.That(script, Does.Contain("function Restart-InstallElevated"));
            Assert.That(script, Does.Contain("-Verb RunAs"));
            Assert.That(script, Does.Contain($"$script:InstallScriptUrl = '{ServerUrl}/api/v1/agent-install/install.ps1'"));
            Assert.That(script, Does.Contain("VerboseLog = [bool]$selectedVerboseLog"));
            // O PowerShell elevado e um novo processo: precisa repetir TLS 1.2 com -bor.
            Assert.That(Regex.Matches(script, Regex.Escape("[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12")).Count, Is.GreaterThanOrEqualTo(2));
            Assert.That(AgentInstallScript.BuildInstallCommand(ServerUrl, Enrollment, DeployScriptPolicy.Defaults),
                Does.Contain("[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072;"));
        });
    }

    [Test]
    public void Build_Personalized_EmbedsEnrollmentAndSettingsAsDefaults()
    {
        var settings = new DeployScriptSettings("offline", @"D:\Apps\Discovery", 900, 3600, 5, 15, true);

        var script = AgentInstallScript.Build(ServerUrl, Enrollment, settings);

        Assert.Multiple(() =>
        {
            Assert.That(script, Does.Contain($"[string]$Enrollment = '{Enrollment}'"));
            Assert.That(script, Does.Contain("[string]$Channel = 'offline'"));
            Assert.That(script, Does.Contain(@"[string]$InstallDir = 'D:\Apps\Discovery'"));
            Assert.That(script, Does.Contain("[int]$DownloadTimeoutSec = 900"));
            Assert.That(script, Does.Contain("[int]$InstallTimeoutSec = 3600"));
            Assert.That(script, Does.Contain("[int]$RetryCount = 5"));
            Assert.That(script, Does.Contain("[int]$RetryIntervalSec = 15"));
            Assert.That(script, Does.Contain("$script:VerboseDefault = $true"));
            Assert.That(script, Does.Not.Contain("{{"));
        });
    }

    [Test]
    public void Build_Personalized_EscapesSingleQuotesInInstallDir()
    {
        var settings = new DeployScriptSettings("online", @"D:\Bob's\Discovery", 600, 1800, 3, 10, false);

        var script = AgentInstallScript.Build(ServerUrl, Enrollment, settings);

        Assert.That(script, Does.Contain(@"[string]$InstallDir = 'D:\Bob''s\Discovery'"));
    }

    [Test]
    public void BuildInstallCommand_Defaults_UsesUseDefaults_AndKeepsSecretOutOfScriptUrl()
    {
        var command = AgentInstallScript.BuildInstallCommand(ServerUrl, Enrollment, DeployScriptPolicy.Defaults);

        var match = Regex.Match(command, "UseBasicParsing '([^']+)'");
        Assert.That(match.Success, Is.True, command);
        var scriptUrl = match.Groups[1].Value;

        Assert.Multiple(() =>
        {
            Assert.That(scriptUrl, Is.EqualTo($"{ServerUrl}/api/v1/agent-install/install.ps1"));
            Assert.That(scriptUrl, Does.Not.Contain("mdz_deploy"));
            Assert.That(scriptUrl, Does.Not.Contain("%40"));
            Assert.That(command, Does.Contain($"-Enrollment '{Enrollment}'"));
            Assert.That(command, Does.Contain("-UseDefaults"));
            Assert.That(command, Does.Not.Contain("-Channel '"));
            Assert.That(command, Does.StartWith("powershell -NoProfile -ExecutionPolicy Bypass -Command \""));
            Assert.That(command, Does.EndWith("\""));
        });
    }

    [Test]
    public void BuildInstallCommand_CustomSettings_ReflectsEveryNonDefaultFlag()
    {
        var settings = new DeployScriptSettings("offline", @"D:\Apps\Discovery", 900, 3600, 5, 15, true);

        var command = AgentInstallScript.BuildInstallCommand(ServerUrl, Enrollment, settings);

        Assert.Multiple(() =>
        {
            Assert.That(command, Does.Contain($"-Enrollment '{Enrollment}'"));
            Assert.That(command, Does.Contain("-Channel 'offline'"));
            Assert.That(command, Does.Contain(@"-InstallDir 'D:\Apps\Discovery'"));
            Assert.That(command, Does.Contain("-DownloadTimeoutSec 900"));
            Assert.That(command, Does.Contain("-InstallTimeoutSec 3600"));
            Assert.That(command, Does.Contain("-RetryCount 5"));
            Assert.That(command, Does.Contain("-RetryIntervalSec 15"));
            Assert.That(command, Does.Contain("-VerboseLog"));
            Assert.That(command, Does.Not.Contain("-UseDefaults"));
        });
    }

    [Test]
    public void BuildInstallCommand_EscapesSingleQuotesInInstallDir()
    {
        var settings = new DeployScriptSettings("online", @"D:\Bob's\Discovery", 600, 1800, 3, 10, false);

        var command = AgentInstallScript.BuildInstallCommand(ServerUrl, Enrollment, settings);

        Assert.That(command, Does.Contain(@"-InstallDir 'D:\Bob''s\Discovery'"));
    }

    [Test]
    public void ComputeSha256_MatchesUtf8Bytes()
    {
        // SHA-256 de "abc" (FIPS 180-4).
        Assert.That(AgentInstallScript.ComputeSha256("abc"),
            Is.EqualTo("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));

        var script = AgentInstallScript.BuildPublic(ServerUrl);
        var hash = AgentInstallScript.ComputeSha256(script);
        Assert.That(hash, Has.Length.EqualTo(64));
        Assert.That(hash, Is.EqualTo(hash.ToLowerInvariant()));
    }

    [Test]
    public void EnrollmentCode_AndDeepLink_FollowTheAgentContract()
    {
        const string rawToken = "mdz_deploy_abc";
        var code = AgentInstallScript.BuildEnrollmentCode(rawToken, ServerUrl);

        Assert.Multiple(() =>
        {
            Assert.That(code, Is.EqualTo("mdz_deploy_abc@rmm.example.com:8443"));
            Assert.That(code.IndexOf('@'), Is.EqualTo(rawToken.Length));
            Assert.That(AgentInstallScript.BuildDeepLink(code),
                Is.EqualTo("discovery-agent://enroll?v=1&code=mdz_deploy_abc%40rmm.example.com%3A8443"));
            Assert.That(AgentInstallScript.DotAgentFileName, Is.EqualTo("discovery-agent.dagent"));
        });
    }

    [Test]
    public void EnrollmentCode_KeepsExplicitHttpSchemeForLocalNetwork()
    {
        var code = AgentInstallScript.BuildEnrollmentCode("mdz_deploy_abc", "http://10.0.0.5:8080");

        Assert.That(code, Is.EqualTo("mdz_deploy_abc@http://10.0.0.5:8080"));
    }

    [Test]
    public void DeepLink_UsesOnlyTheVersionedCodeQueryParameter()
    {
        var link = AgentInstallScript.BuildDeepLink("mdz_deploy_x@http://localhost:5288");

        Assert.That(link, Does.StartWith("discovery-agent://enroll?v=1&code="));
        Assert.That(Uri.UnescapeDataString(link.Substring(link.IndexOf("code=", StringComparison.Ordinal) + 5)),
            Is.EqualTo("mdz_deploy_x@http://localhost:5288"));
    }

    [Test]
    public void Build_NormalizesTrailingSlashOnServerUrl()
    {
        var script = AgentInstallScript.Build(ServerUrl + "/", Enrollment, DeployScriptPolicy.Defaults);

        Assert.That(script, Does.Contain($"[string]$ServerUrl = '{ServerUrl}'"));
        Assert.That(script, Does.Not.Contain($"{ServerUrl}//api"));
    }

    [Test]
    public void Build_ResolvesPublicTokenRoutesFromConstants()
    {
        var script = AgentInstallScript.BuildPublic(ServerUrl);
        var source = File.ReadAllText(AgentInstallScriptSourcePath());

        Assert.Multiple(() =>
        {
            Assert.That(script, Does.Contain("$targetServerUrl + '" + AgentInstallScript.DownloadInstallerPath + "'"));
            Assert.That(script, Does.Contain("$targetServerUrl + '" + AgentInstallScript.GenericInstallerPath + "'"));
            Assert.That(script, Does.Not.Contain("{{"));
            // O template privado não pode voltar a duplicar a rota em literal:
            // os placeholders garantem que os constants sejam a fonte única.
            Assert.That(source, Does.Contain("'{{DOWNLOAD_INSTALLER_PATH}}'"));
            Assert.That(source, Does.Contain("'{{GENERIC_INSTALLER_PATH}}'"));
            Assert.That(source, Does.Not.Contain("$targetServerUrl + '/api/v1/deploy-tokens/download-installer'"));
            Assert.That(source, Does.Not.Contain("$targetServerUrl + '/api/v1/download/agent/generic'"));
        });
    }

    [Test]
    public void BuildLinux_IncludesWithDesktopFlagAndDesktopEntries()
    {
        var script = AgentInstallScriptLinux.Build(ServerUrl);

        Assert.Multiple(() =>
        {
            Assert.That(script, Does.Contain("--with-desktop)"));
            Assert.That(script, Does.Contain("artifact=desktop"));
            Assert.That(script, Does.Contain("/usr/bin/discovery-agent-desktop"));
            Assert.That(script, Does.Contain("/etc/xdg/autostart/discovery-agent-desktop.desktop"));
            Assert.That(script, Does.Contain("Exec=/usr/bin/discovery-agent-desktop --startup-minimized"));
            Assert.That(script, Does.Contain("/usr/share/applications/discovery-agent.desktop"));
            Assert.That(script, Does.Contain("Exec=/usr/bin/discovery-agent-desktop --open"));
            Assert.That(script, Does.Not.Contain("/usr/share/icons/hicolor/128x128/apps"));
            Assert.That(script, Does.Contain("if [[ -f /usr/share/icons/hicolor/32x32/apps/discovery-agent.png ]]"));
            Assert.That(script, Does.Contain("desktop_icon=\"applications-system\""));
            Assert.That(script, Does.Contain("Icon=${desktop_icon}"));
            Assert.That(script, Does.Contain("O servico headless discovery-agent ja esta instalado e em execucao."));
            Assert.That(script, Does.Contain("gtk-update-icon-cache"));
            Assert.That(script, Does.Contain("update-desktop-database"));
            Assert.That(script, Does.Contain("| bash -s -- --enrollment="));
            Assert.That(script, Does.Contain("bash como root ou sudo bash"));
            Assert.That(script, Does.Not.Contain("\r\n"));
        });
    }

    private static string AgentInstallScriptSourcePath([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "Discovery.Core", "Helpers", "AgentInstallScript.cs"));
}
