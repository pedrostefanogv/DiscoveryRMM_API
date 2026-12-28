using System.Text.Json;
using Discovery.Api.Validators;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Agents.QueryHandlers;
using Discovery.Infrastructure.Services;
using NUnit.Framework;

namespace Discovery.Tests;

[TestFixture]
public class LinuxAgentSupportTests
{
    [Test]
    public void DiskInfoValidator_ShouldAcceptPosixMountPointsUpTo255Chars()
    {
        var validator = new DiskInfoValidator();
        var result = validator.Validate(new DiskInfo
        {
            DriveLetter = "/var/lib/docker/overlay2/mount",
            FileSystem = "ext4",
            Label = "/dev/sda1",
            MediaType = "SSD"
        });

        Assert.That(result.IsValid, Is.True);
    }

    [Test]
    public void AgentInstallScriptLinux_ShouldPlaceOnFailureInUnitSectionAndEnforceSha256()
    {
        var script = AgentInstallScriptLinux.Build("https://rmm.example.com");

        var unitIdx = script.IndexOf("[Unit]", StringComparison.Ordinal);
        var serviceIdx = script.IndexOf("[Service]", StringComparison.Ordinal);
        var onFailureIdx = script.IndexOf("OnFailure=discovery-agent-rollback.service", StringComparison.Ordinal);
        var enrollIdx = script.IndexOf("ENROLL_FILE=\"${CONFIG_DIR}/enroll.json\"", StringComparison.Ordinal);
        var packageInstallIdx = script.IndexOf("apt-get install -y", StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(unitIdx, Is.GreaterThanOrEqualTo(0));
            Assert.That(serviceIdx, Is.GreaterThan(unitIdx));
            Assert.That(onFailureIdx, Is.GreaterThan(unitIdx).And.LessThan(serviceIdx), "OnFailure deve estar na seção [Unit]");
            Assert.That(script, Does.Contain("^[0-9a-f]{64}$"));
            Assert.That(script, Does.Contain("DEBIAN_FRONTEND=noninteractive"));
            Assert.That(script, Does.Contain("wget"));
            Assert.That(script, Does.Contain("json_escape"));

            // P0 #2: enroll.json written BEFORE .deb/.rpm install, and service restarted explicitly
            Assert.That(enrollIdx, Is.GreaterThan(0));
            Assert.That(packageInstallIdx, Is.GreaterThan(enrollIdx), "enroll.json deve ser gravado antes da instalação de .deb/.rpm");
            Assert.That(script, Does.Contain("systemctl daemon-reload && systemctl enable discovery-agent && systemctl restart discovery-agent"));
            Assert.That(script, Does.Not.Contain("systemctl enable --now discovery-agent"));

            // P1 #8: fail-closed ELF magic validation & _apt readable .deb + 0700 secret subdir
            Assert.That(script, Does.Contain("7f454c46"));
            Assert.That(script, Does.Contain("formato de artefato nao reconhecido"));
            Assert.That(script, Does.Contain("chmod 0755 \"${TMP_DIR}\""));
            Assert.That(script, Does.Contain("chmod 0700 \"${SECRET_TMP_DIR}\""));
            Assert.That(script, Does.Contain("chmod 0644 \"${TMP_DIR}/discovery-agent.deb\""));

            // P2: json_escape control chars & systemd directory directives
            Assert.That(script, Does.Contain("s=\"${s//$'\\t'/\\\\t}\""));
            Assert.That(script, Does.Contain("tr -d '\\000-\\037'"));
            Assert.That(script, Does.Contain("ConfigurationDirectory=discovery-rmm"));
            Assert.That(script, Does.Contain("StateDirectory=discovery-rmm"));
            Assert.That(script, Does.Contain("RuntimeDirectory=discovery-rmm"));
        });
    }

    [Test]
    public void AgentInstallScriptLinux_ShouldRejectInvalidServerUrl()
    {
        Assert.Throws<InvalidOperationException>(() => AgentInstallScriptLinux.Build("https://evil.com\"; rm -rf /"));
        Assert.Throws<InvalidOperationException>(() => AgentInstallScriptLinux.Build("ftp://rmm.example.com"));
    }

    [TestCase(AutomationScriptType.PowerShell, "Ubuntu 24.04.1 LTS", false)]
    [TestCase(AutomationScriptType.Batch, "Rocky Linux 9.4", false)]
    [TestCase(AutomationScriptType.Shell, "Ubuntu 24.04.1 LTS", true)]
    [TestCase(AutomationScriptType.Python, "Debian GNU/Linux 12", true)]
    [TestCase(AutomationScriptType.PowerShell, "Windows Server 2022", true)]
    public void AutomationOsGuard_ShouldEnforceOsCompatibility(AutomationScriptType type, string os, bool expected)
    {
        var (compatible, _) = AutomationOsGuard.Evaluate(type, os);
        Assert.That(compatible, Is.EqualTo(expected));
    }

    [TestCase(AutomationTaskActionType.InstallPackage, null, AppInstallationType.Winget, "Ubuntu 24.04 LTS", false)]
    [TestCase(AutomationTaskActionType.UpdatePackage, null, AppInstallationType.Chocolatey, "Debian GNU/Linux 12", false)]
    [TestCase(AutomationTaskActionType.RemovePackage, null, AppInstallationType.Winget, "Rocky Linux 9", false)]
    [TestCase(AutomationTaskActionType.UpdateOrInstallPackage, null, AppInstallationType.Winget, "AlmaLinux 9", false)]
    [TestCase(AutomationTaskActionType.CustomCommand, null, null, "Ubuntu 24.04 LTS", false)]
    [TestCase(AutomationTaskActionType.RunScript, AutomationScriptType.PowerShell, null, "Ubuntu 24.04 LTS", false)]
    [TestCase(AutomationTaskActionType.RunScript, AutomationScriptType.Batch, null, "Ubuntu 24.04 LTS", false)]
    [TestCase(AutomationTaskActionType.RunScript, AutomationScriptType.Shell, null, "Ubuntu 24.04 LTS", true)]
    [TestCase(AutomationTaskActionType.InstallPackage, null, AppInstallationType.Winget, "Windows 11 Pro", true)]
    [TestCase(AutomationTaskActionType.CustomCommand, null, null, "Windows Server 2022", true)]
    public void AutomationOsGuard_EvaluateTask_ShouldBlockWindowsActionsOnLinux(
        AutomationTaskActionType actionType,
        AutomationScriptType? scriptType,
        AppInstallationType? installationType,
        string os,
        bool expected)
    {
        var (compatible, _) = AutomationOsGuard.EvaluateTask(actionType, scriptType, installationType, os);
        Assert.That(compatible, Is.EqualTo(expected));
    }

    [TestCase(null, "")]
    [TestCase("", "")]
    [TestCase("   ", "")]
    [TestCase("macOS 14.5", "darwin")]
    [TestCase("Darwin 23.6.0", "darwin")]
    [TestCase("Ubuntu 24.04.1 LTS", "linux")]
    [TestCase("Debian GNU/Linux 12", "linux")]
    [TestCase("Rocky Linux 9.4", "linux")]
    [TestCase("Windows 11 Pro", "windows")]
    [TestCase("Microsoft Windows Server 2022", "windows")]
    [TestCase("FreeBSD 14.1", "")]
    public void AgentAutoLabelingService_ClassifyPlatform_ShouldNotMisclassifyEmptyOrMacOsAsWindows(string? os, string expected)
    {
        Assert.That(AgentAutoLabelingService.ClassifyPlatform(os), Is.EqualTo(expected));
    }

    [Test]
    public void AgentHeartbeat_ShouldDeserializeAndMapLoadAndSwapMetrics()
    {
        var agentId = Guid.NewGuid();
        var json = $$"""
        {
          "agentId": "{{agentId}}",
          "cpuPercent": 23.5,
          "memoryPercent": 48.2,
          "load1m": 1.25,
          "load5m": 0.95,
          "load15m": 0.72,
          "swapUsedPercent": 12.4
        }
        """;

        var hb = JsonSerializer.Deserialize<AgentHeartbeat>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.That(hb, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(hb!.Load1m, Is.EqualTo(1.25));
            Assert.That(hb.Load5m, Is.EqualTo(0.95));
            Assert.That(hb.Load15m, Is.EqualTo(0.72));
            Assert.That(hb.SwapUsedPercent, Is.EqualTo(12.4));
        });

        var entry = new HeartbeatCacheEntry
        {
            AgentId = agentId,
            LastHeartbeatAt = DateTime.UtcNow,
            Load1m = hb!.Load1m,
            Load5m = hb.Load5m,
            Load15m = hb.Load15m,
            SwapUsedPercent = hb.SwapUsedPercent
        };
        var dto = AgentQueryHelper.MapToDto(new Agent
        {
            Id = agentId,
            SiteId = Guid.NewGuid(),
            Hostname = "lnx-01",
            OperatingSystem = "Ubuntu 24.04 LTS",
            Status = AgentStatus.Online
        }, entry);

        Assert.That(dto.HeartbeatMetrics, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(dto.HeartbeatMetrics!.Load1m, Is.EqualTo(1.25));
            Assert.That(dto.HeartbeatMetrics.Load5m, Is.EqualTo(0.95));
            Assert.That(dto.HeartbeatMetrics.Load15m, Is.EqualTo(0.72));
            Assert.That(dto.HeartbeatMetrics.SwapUsedPercent, Is.EqualTo(12.4));
        });
    }
}
