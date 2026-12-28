using System.Reflection;
using System.Text.Json;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.AgentAuth.Automation;
using Discovery.Core.Cqrs.AgentAuth.Configuration;
using Discovery.Core.Cqrs.AgentAuth.Misc;
using Discovery.Core.Cqrs.Agents.P2p.Commands;
using Discovery.Core.Cqrs.Agents.Software.Commands;
using Discovery.Core.Cqrs.Patches;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Exceptions;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Cqrs.AgentAuth.Handlers;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;
using Discovery.Infrastructure.Cqrs.Patches;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

[TestFixture]
public class LinuxSensorsAndPoliciesTests
{
    [Test]
    public void AutomationOsGuard_TargetOsAndSensorTypeAndScriptType()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AutomationOsGuard.IsTargetOsCompatible(SensorTargetOs.All, isLinux: false), Is.True);
            Assert.That(AutomationOsGuard.IsTargetOsCompatible(SensorTargetOs.All, isLinux: true), Is.True);
            Assert.That(AutomationOsGuard.IsTargetOsCompatible(SensorTargetOs.Windows, isLinux: false), Is.True);
            Assert.That(AutomationOsGuard.IsTargetOsCompatible(SensorTargetOs.Windows, isLinux: true), Is.False);
            Assert.That(AutomationOsGuard.IsTargetOsCompatible(SensorTargetOs.Linux, isLinux: false), Is.False);
            Assert.That(AutomationOsGuard.IsTargetOsCompatible(SensorTargetOs.Linux, isLinux: true), Is.True);

            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.ADConsistency, isLinux: true), Is.False);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.DefenderStatus, isLinux: true), Is.False);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.BitLocker, isLinux: true), Is.False);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.WindowsUpdateStatus, isLinux: true), Is.False);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.ScheduledTaskStatus, isLinux: true), Is.False);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.EventLogRate, isLinux: true), Is.False);

            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.Cpu, isLinux: true), Is.True);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.Memory, isLinux: true), Is.True);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.DiskSpace, isLinux: true), Is.True);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.Ping, isLinux: true), Is.True);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.Service, isLinux: true), Is.True);
            Assert.That(AutomationOsGuard.IsSensorTypeCompatible(SensorType.Script, isLinux: true), Is.True);

            Assert.That(AutomationOsGuard.IsScriptTypeCompatible(AutomationScriptType.PowerShell, isLinux: true), Is.False);
            Assert.That(AutomationOsGuard.IsScriptTypeCompatible(AutomationScriptType.Batch, isLinux: true), Is.False);
            Assert.That(AutomationOsGuard.IsScriptTypeCompatible(AutomationScriptType.Shell, isLinux: true), Is.True);
            Assert.That(AutomationOsGuard.IsScriptTypeCompatible(AutomationScriptType.Python, isLinux: true), Is.True);
            Assert.That(AutomationOsGuard.IsScriptTypeCompatible(AutomationScriptType.Shell, isLinux: false), Is.False);
            Assert.That(AutomationOsGuard.IsScriptTypeCompatible(AutomationScriptType.PowerShell, isLinux: false), Is.True);
            Assert.That(AutomationOsGuard.IsScriptTypeCompatible(AutomationScriptType.Python, isLinux: false), Is.True);
        });
    }

    [Test]
    public void SensorScriptResolver_AndFingerprint_ResolvePerOs()
    {
        var winScript = new AutomationScriptDefinition
        {
            Id = Guid.NewGuid(),
            Name = "win-check",
            Version = "1.0.0",
            ScriptType = AutomationScriptType.PowerShell,
            Content = "Write-Output 'MDZ_METRIC val=1'",
            IsActive = true
        };
        var linScript = new AutomationScriptDefinition
        {
            Id = Guid.NewGuid(),
            Name = "lin-check",
            Version = "1.0.0",
            ScriptType = AutomationScriptType.Shell,
            Content = "echo 'MDZ_METRIC val=2'",
            IsActive = true
        };
        var scripts = new Dictionary<Guid, AutomationScriptDefinition>
        {
            [winScript.Id] = winScript,
            [linScript.Id] = linScript
        };

        var def = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Multi-OS Script",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScriptId = winScript.Id,
            LinuxScriptId = linScript.Id,
            ChannelsJson = "[{\"key\":\"val\"}]",
            OptionsJson = "{\"windowsInlineContent\":\"\",\"linuxInlineContent\":\"\"}",
            LastUpdatedAt = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        Assert.That(SensorScriptResolver.ResolveEffectiveScriptId(def, isLinux: false), Is.EqualTo(winScript.Id));
        Assert.That(SensorScriptResolver.ResolveEffectiveScriptId(def, isLinux: true), Is.EqualTo(linScript.Id));

        var winFp = SensorFingerprint.Compute([def], scripts, isLinux: false);
        var linFp = SensorFingerprint.Compute([def], scripts, isLinux: true);
        Assert.That(linFp, Is.Not.EqualTo(winFp));

        var inlineDef = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Inline Multi-OS",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            OptionsJson = "{\"windowsInlineContent\":\"Write-Host 1\",\"windowsInlineShell\":\"powershell\",\"linuxInlineContent\":\"echo 2\",\"linuxInlineShell\":\"bash\",\"timeout\":30}"
        };

        using var winDoc = JsonDocument.Parse(SensorScriptResolver.ResolveEffectiveOptionsJson(inlineDef, isLinux: false)!);
        using var linDoc = JsonDocument.Parse(SensorScriptResolver.ResolveEffectiveOptionsJson(inlineDef, isLinux: true)!);

        Assert.Multiple(() =>
        {
            Assert.That(winDoc.RootElement.GetProperty("inlineContent").GetString(), Is.EqualTo("Write-Host 1"));
            Assert.That(winDoc.RootElement.GetProperty("inlineShell").GetString(), Is.EqualTo("powershell"));
            Assert.That(winDoc.RootElement.TryGetProperty("linuxInlineContent", out _), Is.False);
            Assert.That(winDoc.RootElement.GetProperty("timeout").GetInt32(), Is.EqualTo(30));

            Assert.That(linDoc.RootElement.GetProperty("inlineContent").GetString(), Is.EqualTo("echo 2"));
            Assert.That(linDoc.RootElement.GetProperty("inlineShell").GetString(), Is.EqualTo("bash"));
            Assert.That(linDoc.RootElement.TryGetProperty("windowsInlineContent", out _), Is.False);
        });
    }

    [Test]
    public async Task SensorDefinitionService_ValidatesScriptsPerTargetOs_AndFiltersApplicable()
    {
        await using var fx = await CreateSensorFixtureAsync();

        var channel = new List<SensorChannelDto> { new() { Key = "val", Label = "Valor", Unit = SensorChannelUnit.Count, IsPrimary = true } };

        // All with only PowerShell script should fail
        Assert.That(async () => await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Missing Linux",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScopeType = AppApprovalScopeType.Global,
            ScriptId = fx.PsScript.Id,
            Channels = channel
        }, "test"), Throws.TypeOf<SensorValidationException>());

        // Linux with PowerShell script should fail
        Assert.That(async () => await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "PS on Linux",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.Linux,
            ScopeType = AppApprovalScopeType.Global,
            ScriptId = fx.PsScript.Id,
            Channels = channel
        }, "test"), Throws.TypeOf<SensorValidationException>());

        // All with both PowerShell + Shell scripts should succeed
        var bothCatalog = await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Both Catalog",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScopeType = AppApprovalScopeType.Global,
            ScriptId = fx.PsScript.Id,
            LinuxScriptId = fx.ShScript.Id,
            Channels = channel
        }, "test");
        Assert.That(bothCatalog.TargetOs, Is.EqualTo(SensorTargetOs.All));
        Assert.That(bothCatalog.LinuxScriptId, Is.EqualTo(fx.ShScript.Id));
        Assert.That(bothCatalog.LinuxScriptName, Does.Contain(fx.ShScript.Name));

        // All with inline Windows + Linux should succeed
        var bothInline = await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Both Inline",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScopeType = AppApprovalScopeType.Global,
            OptionsJson = "{\"windowsInlineContent\":\"Write-Output 1\",\"windowsInlineShell\":\"powershell\",\"linuxInlineContent\":\"echo 2\",\"linuxInlineShell\":\"sh\"}",
            Channels = channel
        }, "test");
        Assert.That(bothInline.Id, Is.Not.EqualTo(Guid.Empty));

        // All with single Python script should succeed
        var bothPy = await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Both Python",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScopeType = AppApprovalScopeType.Global,
            ScriptId = fx.PyScript.Id,
            Channels = channel
        }, "test");
        Assert.That(bothPy.ScriptId, Is.EqualTo(fx.PyScript.Id));

        // Add Windows-only DefenderStatus sensor and Linux-only Shell sensor
        var winOnly = await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Defender",
            SensorType = SensorType.DefenderStatus,
            TargetOs = SensorTargetOs.All, // even if All, DefenderStatus is blocked on Linux
            ScopeType = AppApprovalScopeType.Global
        }, "test");
        var linuxOnly = await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Linux Shell",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.Linux,
            ScopeType = AppApprovalScopeType.Global,
            LinuxScriptId = fx.ShScript.Id,
            Channels = channel
        }, "test");

        var forLinux = await fx.Service.ResolveApplicableAsync(fx.LinuxAgent.Id);
        var forWindows = await fx.Service.ResolveApplicableAsync(fx.WindowsAgent.Id);

        Assert.Multiple(() =>
        {
            Assert.That(forLinux.Select(s => s.Id), Does.Contain(bothCatalog.Id));
            Assert.That(forLinux.Select(s => s.Id), Does.Contain(bothInline.Id));
            Assert.That(forLinux.Select(s => s.Id), Does.Contain(bothPy.Id));
            Assert.That(forLinux.Select(s => s.Id), Does.Contain(linuxOnly.Id));
            Assert.That(forLinux.Select(s => s.Id), Does.Not.Contain(winOnly.Id));

            Assert.That(forWindows.Select(s => s.Id), Does.Contain(bothCatalog.Id));
            Assert.That(forWindows.Select(s => s.Id), Does.Contain(winOnly.Id));
            Assert.That(forWindows.Select(s => s.Id), Does.Not.Contain(linuxOnly.Id));
        });

        // ListAsync filter by targetOs
        var onlyLinuxPage = await fx.Service.ListAsync(null, null, null, null, false, targetOs: SensorTargetOs.Linux);
        Assert.That(onlyLinuxPage.Items.Select(i => i.Id), Is.EquivalentTo(new[] { linuxOnly.Id }));
    }

    [Test]
    public async Task AgentConfigAndAppStoreEffective_ForceDisabledForLinux()
    {
        var siteId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var linuxAgent = new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "lnx-01", OperatingSystem = "Ubuntu 24.04 LTS" };
        var site = new Site { Id = siteId, ClientId = clientId, Name = "Main" };

        var agentRepo = FakeAgentRepo(linuxAgent);
        var siteRepo = FakeSiteRepo(site);
        var configService = FakeConfigService(new ServerConfiguration
        {
            AppStorePolicy = AppStorePolicyType.All,
            WindowsUpdateEnabled = true
        });

        var configHandler = new GetAgentConfigurationHandler(
            agentRepo,
            siteRepo,
            configService,
            FakeTlsProbe(),
            FakeMcpPolicyRepo(),
            FakePatchRepo(),
            NullLogger<GetAgentConfigurationHandler>.Instance);

        var configResult = await configHandler.Handle(new GetAgentConfigurationQuery(linuxAgent.Id), CancellationToken.None);
        Assert.That(configResult.IsSuccess, Is.True);
        var dict = (Dictionary<string, object?>)configResult.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(dict["appStoreEnabled"], Is.EqualTo(false));
            Assert.That(dict["appStorePolicy"], Is.EqualTo("Disabled"));
            Assert.That(dict["windowsUpdateEnabled"], Is.EqualTo(false));
            Assert.That(dict["windowsUpdateThirdPartyEnabled"], Is.EqualTo(false));
        });

        var appStoreHandler = new GetAppStoreEffectiveHandler(
            agentRepo,
            configService,
            siteRepo,
            FakeThrowingAppStoreService());

        var storeResult = await appStoreHandler.Handle(new GetAppStoreEffectiveQuery(linuxAgent.Id, "Winget", false, 0, null), CancellationToken.None);
        Assert.That(storeResult.IsSuccess, Is.True);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(storeResult.Value));
        Assert.Multiple(() =>
        {
            Assert.That(json.RootElement.GetProperty("enabled").GetBoolean(), Is.False);
            Assert.That(json.RootElement.GetProperty("policy").GetString(), Is.EqualTo("Disabled"));
            Assert.That(json.RootElement.GetProperty("items").GetArrayLength(), Is.EqualTo(0));
        });
    }

    [Test]
    public async Task SoftwareAndPatchOsPolicyHandlers_RejectLinuxAgentsWithValidationError()
    {
        var siteId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var linuxAgent = new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "lnx-01", OperatingSystem = "Debian GNU/Linux 12" };
        var site = new Site { Id = siteId, ClientId = clientId, Name = "Main" };

        var agentRepo = FakeAgentRepo(linuxAgent);
        var siteRepo = FakeSiteRepo(site);
        var scopeContext = FakeAllowAllScopeContext();

        var installHandler = new InstallAgentSoftwareCommandHandler(agentRepo, siteRepo, FakeThrowingAppStoreService(), null!, null!, scopeContext);
        var installRes = await installHandler.Handle(new InstallAgentSoftwareCommand(linuxAgent.Id, "Git.Git", AppInstallationType.Winget, false), CancellationToken.None);
        Assert.That(installRes.IsSuccess, Is.False);
        Assert.That(installRes.Errors[0].Code, Is.EqualTo("Validation"));

        var updateHandler = new UpdateAgentSoftwareCommandHandler(agentRepo, siteRepo, null!, FakeThrowingAppStoreService(), null!, null!, scopeContext);
        var updateRes = await updateHandler.Handle(new UpdateAgentSoftwareCommand(linuxAgent.Id, Guid.NewGuid(), false), CancellationToken.None);
        Assert.That(updateRes.IsSuccess, Is.False);
        Assert.That(updateRes.Errors[0].Code, Is.EqualTo("Validation"));

        var uninstallHandler = new UninstallAgentSoftwareCommandHandler(agentRepo, siteRepo, scopeContext, FakeThrowingSoftwareRepo(), null!, null!);
        var uninstallRes = await uninstallHandler.Handle(new UninstallAgentSoftwareCommand(linuxAgent.Id, Guid.NewGuid()), CancellationToken.None);
        Assert.That(uninstallRes.IsSuccess, Is.False);
        Assert.That(uninstallRes.Errors[0].Code, Is.EqualTo("Validation"));

        var applyPatchPolicy = new ApplyAgentPatchOsPolicyCommandHandler(agentRepo, siteRepo, FakePatchRepo(), null!, null!);
        var applyRes = await applyPatchPolicy.Handle(new ApplyAgentPatchOsPolicyCommand(linuxAgent.Id, true, "admin", null), CancellationToken.None);
        Assert.That(applyRes.IsSuccess, Is.False);
        Assert.That(applyRes.Errors[0].Code, Is.EqualTo("Validation"));

        var rollbackPatchPolicy = new RollbackAgentPatchOsPolicyCommandHandler(FakePatchRepo(), null!, null!, agentRepo);
        var rollbackRes = await rollbackPatchPolicy.Handle(new RollbackAgentPatchOsPolicyCommand(linuxAgent.Id, "admin"), CancellationToken.None);
        Assert.That(rollbackRes.IsSuccess, Is.False);
        Assert.That(rollbackRes.Errors[0].Code, Is.EqualTo("Validation"));

        var scanWu = new ScanAgentWindowsUpdatesCommandHandler(agentRepo, null!, null!);
        var scanRes = await scanWu.Handle(new ScanAgentWindowsUpdatesCommand(linuxAgent.Id, null), CancellationToken.None);
        Assert.That(scanRes.IsSuccess, Is.False);
        Assert.That(scanRes.Errors[0].Code, Is.EqualTo("Validation"));

        var installWu = new InstallAgentWindowsUpdateCommandHandler(agentRepo, siteRepo, FakePatchRepo(), null!, null!);
        var installWuRes = await installWu.Handle(new InstallAgentWindowsUpdateCommand(linuxAgent.Id, "kb:500", false, null, null, null, null, null), CancellationToken.None);
        Assert.That(installWuRes.IsSuccess, Is.False);
        Assert.That(installWuRes.Errors[0].Code, Is.EqualTo("Validation"));

        var installApprovedWu = new InstallAgentApprovedWindowsUpdatesCommandHandler(agentRepo, FakePatchRepo(), null!, null!);
        var installApprovedRes = await installApprovedWu.Handle(new InstallAgentApprovedWindowsUpdatesCommand(linuxAgent.Id, null, true, null), CancellationToken.None);
        Assert.That(installApprovedRes.IsSuccess, Is.False);
        Assert.That(installApprovedRes.Errors[0].Code, Is.EqualTo("Validation"));

        var bulkWu = new BulkAgentWindowsUpdateCommandHandler(agentRepo, siteRepo, FakePatchRepo(), null!, null!, null!, null!);
        var bulkWuRes = await bulkWu.Handle(new BulkAgentWindowsUpdateCommand(linuxAgent.Id, "install", ["kb:500"], null, null, null, null), CancellationToken.None);
        Assert.That(bulkWuRes.IsSuccess, Is.False);
        Assert.That(bulkWuRes.Errors[0].Code, Is.EqualTo("Validation"));

        var p2pHandler = new RequestP2pPreloadCommandHandler(agentRepo, null!, siteRepo, scopeContext);
        var p2pRes = await p2pHandler.Handle(new RequestP2pPreloadCommand(linuxAgent.Id, [new PreloadPackageRequest("Git.Git", "install", "winget", null, false, false, false)], "preload"), CancellationToken.None);
        Assert.That(p2pRes.IsSuccess, Is.False);
        Assert.That(p2pRes.Errors[0].Code, Is.EqualTo("Validation"));
    }

    [Test]
    public void SensorScriptResolver_MixedCatalogAndInline_DoesNotLeakAcrossOs()
    {
        var winScriptId = Guid.NewGuid();
        var linScriptId = Guid.NewGuid();

        // Case 1: Windows catalog + Linux inline -> Linux must resolve null ScriptId (not Windows ScriptId)
        var winCatLinInline = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "WinCat + LinInline",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScriptId = winScriptId,
            LinuxScriptId = null,
            OptionsJson = "{\"linuxInlineContent\":\"echo 42\",\"linuxInlineShell\":\"bash\",\"timeout\":20}"
        };

        Assert.Multiple(() =>
        {
            Assert.That(SensorScriptResolver.ResolveEffectiveScriptId(winCatLinInline, isLinux: false), Is.EqualTo(winScriptId));
            Assert.That(SensorScriptResolver.ResolveEffectiveScriptId(winCatLinInline, isLinux: true), Is.Null);
        });

        using (var winDoc = JsonDocument.Parse(SensorScriptResolver.ResolveEffectiveOptionsJson(winCatLinInline, isLinux: false)!))
        using (var linDoc = JsonDocument.Parse(SensorScriptResolver.ResolveEffectiveOptionsJson(winCatLinInline, isLinux: true)!))
        {
            Assert.Multiple(() =>
            {
                Assert.That(winDoc.RootElement.TryGetProperty("inlineContent", out _), Is.False);
                Assert.That(winDoc.RootElement.TryGetProperty("linuxInlineContent", out _), Is.False);
                Assert.That(winDoc.RootElement.GetProperty("timeout").GetInt32(), Is.EqualTo(20));

                Assert.That(linDoc.RootElement.GetProperty("inlineContent").GetString(), Is.EqualTo("echo 42"));
                Assert.That(linDoc.RootElement.GetProperty("inlineShell").GetString(), Is.EqualTo("bash"));
                Assert.That(linDoc.RootElement.TryGetProperty("linuxInlineContent", out _), Is.False);
            });
        }

        // Case 2: Legacy Windows inline + Linux catalog -> Linux must strip legacy inlineContent/inlineShell
        var legacyInlineLinCat = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "LegacyWinInline + LinCat",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScriptId = null,
            LinuxScriptId = linScriptId,
            OptionsJson = "{\"inlineContent\":\"Write-Output 1\",\"inlineShell\":\"powershell\",\"timeout\":15}"
        };

        Assert.Multiple(() =>
        {
            Assert.That(SensorScriptResolver.ResolveEffectiveScriptId(legacyInlineLinCat, isLinux: false), Is.Null);
            Assert.That(SensorScriptResolver.ResolveEffectiveScriptId(legacyInlineLinCat, isLinux: true), Is.EqualTo(linScriptId));
        });

        using (var linDoc = JsonDocument.Parse(SensorScriptResolver.ResolveEffectiveOptionsJson(legacyInlineLinCat, isLinux: true)!))
        using (var winDoc = JsonDocument.Parse(SensorScriptResolver.ResolveEffectiveOptionsJson(legacyInlineLinCat, isLinux: false)!))
        {
            Assert.Multiple(() =>
            {
                Assert.That(linDoc.RootElement.TryGetProperty("inlineContent", out _), Is.False);
                Assert.That(linDoc.RootElement.TryGetProperty("inlineShell", out _), Is.False);
                Assert.That(linDoc.RootElement.GetProperty("timeout").GetInt32(), Is.EqualTo(15));

                Assert.That(winDoc.RootElement.GetProperty("inlineContent").GetString(), Is.EqualTo("Write-Output 1"));
                Assert.That(winDoc.RootElement.GetProperty("inlineShell").GetString(), Is.EqualTo("powershell"));
            });
        }
    }

    [Test]
    public async Task SensorDefinitionService_RejectsWindowsOnlySensorOnLinux_NormalizesScripts_AndBlocksLegacyInlinePsOnLinux()
    {
        await using var fx = await CreateSensorFixtureAsync();
        var channel = new List<SensorChannelDto> { new() { Key = "val", Label = "Valor", Unit = SensorChannelUnit.Count, IsPrimary = true } };

        // Dead Windows-only sensor with TargetOs = Linux must be rejected
        Assert.That(async () => await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Defender on Linux",
            SensorType = SensorType.DefenderStatus,
            TargetOs = SensorTargetOs.Linux,
            ScopeType = AppApprovalScopeType.Global
        }, "test"), Throws.TypeOf<SensorValidationException>());

        // Windows target clears stray LinuxScriptId
        var winNormalized = await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Win Normalized",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.Windows,
            ScopeType = AppApprovalScopeType.Global,
            ScriptId = fx.PsScript.Id,
            LinuxScriptId = fx.ShScript.Id,
            Channels = channel
        }, "test");
        Assert.Multiple(() =>
        {
            Assert.That(winNormalized.ScriptId, Is.EqualTo(fx.PsScript.Id));
            Assert.That(winNormalized.LinuxScriptId, Is.Null);
        });

        // Linux target normalizes ScriptId -> LinuxScriptId and clears ScriptId
        var linNormalized = await fx.Service.CreateAsync(new SensorUpsertRequest
        {
            Name = "Lin Normalized",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.Linux,
            ScopeType = AppApprovalScopeType.Global,
            ScriptId = fx.ShScript.Id,
            Channels = channel
        }, "test");
        Assert.Multiple(() =>
        {
            Assert.That(linNormalized.ScriptId, Is.Null);
            Assert.That(linNormalized.LinuxScriptId, Is.EqualTo(fx.ShScript.Id));
        });

        // Legacy DB rows (bypassing validation): TargetOs = All with legacy inline PS (null shell or powershell) or PS catalog must NOT leak to Linux
        var legacyNullShell = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Legacy Inline Null Shell",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScopeType = AppApprovalScopeType.Global,
            OptionsJson = "{\"inlineContent\":\"Get-Process\"}",
            ChannelsJson = "[{\"key\":\"val\"}]",
            IsActive = true
        };
        var legacyPsShell = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Legacy Inline PS Shell",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScopeType = AppApprovalScopeType.Global,
            OptionsJson = "{\"inlineContent\":\"Get-Process\",\"inlineShell\":\"powershell\"}",
            ChannelsJson = "[{\"key\":\"val\"}]",
            IsActive = true
        };
        var legacyPsCatalog = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Legacy Catalog PS",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScopeType = AppApprovalScopeType.Global,
            ScriptId = fx.PsScript.Id,
            ChannelsJson = "[{\"key\":\"val\"}]",
            IsActive = true
        };
        fx.Db.SensorDefinitions.AddRange(legacyNullShell, legacyPsShell, legacyPsCatalog);
        await fx.Db.SaveChangesAsync();

        var forLinux = await fx.Service.ResolveApplicableAsync(fx.LinuxAgent.Id);
        var forWindows = await fx.Service.ResolveApplicableAsync(fx.WindowsAgent.Id);

        Assert.Multiple(() =>
        {
            Assert.That(forLinux.Select(s => s.Id), Does.Not.Contain(legacyNullShell.Id));
            Assert.That(forLinux.Select(s => s.Id), Does.Not.Contain(legacyPsShell.Id));
            Assert.That(forLinux.Select(s => s.Id), Does.Not.Contain(legacyPsCatalog.Id));

            Assert.That(forWindows.Select(s => s.Id), Does.Contain(legacyNullShell.Id));
            Assert.That(forWindows.Select(s => s.Id), Does.Contain(legacyPsShell.Id));
            Assert.That(forWindows.Select(s => s.Id), Does.Contain(legacyPsCatalog.Id));
        });
    }

    [Test]
    public async Task GetAgentCommandsHandler_InactivePowerShellScript_DoesNotFailOpenOnLinux()
    {
        var siteId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var linuxAgent = new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "lnx-cmd", OperatingSystem = "Ubuntu 24.04 LTS" };
        var site = new Site { Id = siteId, ClientId = clientId, Name = "Main" };

        var inactivePsId = Guid.NewGuid();
        var activeShId = Guid.NewGuid();

        var psTask = new AutomationTaskDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Inactive PS Task",
            ActionType = AutomationTaskActionType.RunScript,
            ScriptId = inactivePsId,
            IsActive = true
        };
        var shTask = new AutomationTaskDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Active SH Task",
            ActionType = AutomationTaskActionType.RunScript,
            ScriptId = activeShId,
            IsActive = true
        };

        var taskRepo = StubProxy<IAutomationTaskRepository>.Create((m, _) =>
            m.Name == "GetActiveTasksForAgentAsync"
                ? Task.FromResult<IReadOnlyList<AutomationTaskDefinition>>([psTask, shTask])
                : throw new NotSupportedException(m.Name));

        var batchCalled = false;
        var scriptRepo = StubProxy<IAutomationScriptRepository>.Create((m, args) =>
        {
            if (m.Name == "GetByIdsAsync")
            {
                batchCalled = true;
                var includeInactive = (bool)args![1]!;
                Assert.That(includeInactive, Is.True);
                IReadOnlyDictionary<Guid, AutomationScriptDefinition> dict = new Dictionary<Guid, AutomationScriptDefinition>
                {
                    [inactivePsId] = new() { Id = inactivePsId, Name = "Old PS", ScriptType = AutomationScriptType.PowerShell, IsActive = false },
                    [activeShId] = new() { Id = activeShId, Name = "SH", ScriptType = AutomationScriptType.Shell, IsActive = true }
                };
                return Task.FromResult(dict);
            }
            throw new NotSupportedException($"Unexpected call {m.Name}");
        });

        var handler = new GetAgentCommandsHandler(taskRepo, FakeAgentRepo(linuxAgent), FakeSiteRepo(site), scriptRepo);
        var result = await handler.Handle(new GetAgentCommandsQuery(linuxAgent.Id, 50), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(batchCalled, Is.True);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var commands = doc.RootElement.GetProperty("commands");
        Assert.That(commands.GetArrayLength(), Is.EqualTo(1));
        Assert.That(commands[0].GetProperty("Id").GetGuid(), Is.EqualTo(shTask.Id));
    }

    [Test]
    public async Task GetAgentSyncManifestHandler_OmitsAppStoreForLinuxOnly()
    {
        var siteId = Guid.NewGuid();
        var linuxAgent = new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "lnx-m", OperatingSystem = "Rocky Linux 9" };
        var winAgent = new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "win-m", OperatingSystem = "Windows 11 Pro" };

        var handler = new GetAgentSyncManifestHandler(FakeAgentRepo(linuxAgent, winAgent));

        var linRes = await handler.Handle(new GetAgentSyncManifestQuery(linuxAgent.Id), CancellationToken.None);
        var winRes = await handler.Handle(new GetAgentSyncManifestQuery(winAgent.Id), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(linRes.IsSuccess, Is.True);
            Assert.That(((AgentSyncManifestDto)linRes.Value!).Resources.Select(r => r.Resource), Does.Not.Contain(SyncResourceType.AppStore));
            Assert.That(winRes.IsSuccess, Is.True);
            Assert.That(((AgentSyncManifestDto)winRes.Value!).Resources.Select(r => r.Resource), Does.Contain(SyncResourceType.AppStore));
        });
    }

    private sealed class SensorFixture : IAsyncDisposable
    {
        public required DiscoveryDbContext Db { get; init; }
        public required SensorDefinitionService Service { get; init; }
        public required Agent WindowsAgent { get; init; }
        public required Agent LinuxAgent { get; init; }
        public required AutomationScriptDefinition PsScript { get; init; }
        public required AutomationScriptDefinition ShScript { get; init; }
        public required AutomationScriptDefinition PyScript { get; init; }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<SensorFixture> CreateSensorFixtureAsync()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"linux-sensors-{Guid.NewGuid():N}")
            .Options;
        var db = new TestDiscoveryDbContext(options);

        var client = new Client { Id = Guid.NewGuid(), Name = "ACME" };
        var site = new Site { Id = Guid.NewGuid(), ClientId = client.Id, Name = "HQ" };
        var winAgent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "WIN-01", OperatingSystem = "Windows Server 2022" };
        var lnxAgent = new Agent { Id = Guid.NewGuid(), SiteId = site.Id, Hostname = "LNX-01", OperatingSystem = "Ubuntu 24.04 LTS" };

        var ps = new AutomationScriptDefinition { Id = Guid.NewGuid(), Name = "PS Check", Version = "1.0.0", ScriptType = AutomationScriptType.PowerShell, Content = "Write-Output 1", IsActive = true };
        var sh = new AutomationScriptDefinition { Id = Guid.NewGuid(), Name = "SH Check", Version = "1.0.0", ScriptType = AutomationScriptType.Shell, Content = "echo 1", IsActive = true };
        var py = new AutomationScriptDefinition { Id = Guid.NewGuid(), Name = "PY Check", Version = "1.0.0", ScriptType = AutomationScriptType.Python, Content = "print(1)", IsActive = true };

        db.Clients.Add(client);
        db.Sites.Add(site);
        db.Agents.AddRange(winAgent, lnxAgent);
        db.AutomationScriptDefinitions.AddRange(ps, sh, py);
        await db.SaveChangesAsync();

        var service = new SensorDefinitionService(db, FakeEmptyLabelRepo(), FakeAgentRepo(winAgent, lnxAgent), FakeSiteRepo(site));
        return new SensorFixture
        {
            Db = db,
            Service = service,
            WindowsAgent = winAgent,
            LinuxAgent = lnxAgent,
            PsScript = ps,
            ShScript = sh,
            PyScript = py
        };
    }

    private static IAgentLabelRepository FakeEmptyLabelRepo() => StubProxy<IAgentLabelRepository>.Create((m, _) =>
        m.Name == "GetByAgentIdAsync"
            ? Task.FromResult<IReadOnlyList<AgentLabel>>([])
            : throw new NotSupportedException(m.Name));

    private static IAgentRepository FakeAgentRepo(params Agent[] agents)
    {
        var map = agents.ToDictionary(a => a.Id);
        return StubProxy<IAgentRepository>.Create((m, args) => m.Name switch
        {
            "GetByIdAsync" => Task.FromResult(map.GetValueOrDefault((Guid)args![0]!)),
            "GetByIdsAsync" => Task.FromResult<IReadOnlyList<Agent>>(
                ((IReadOnlyCollection<Guid>)args![0]!).Where(map.ContainsKey).Select(id => map[id]).ToList()),
            "ExistsAsync" => Task.FromResult(map.ContainsKey((Guid)args![0]!)),
            _ => throw new NotSupportedException(m.Name)
        });
    }

    private static ISiteRepository FakeSiteRepo(params Site[] sites)
    {
        var map = sites.ToDictionary(s => s.Id);
        return StubProxy<ISiteRepository>.Create((m, args) => m.Name switch
        {
            "GetByIdAsync" => Task.FromResult(map.GetValueOrDefault((Guid)args![0]!)),
            "GetByIdsAsync" => Task.FromResult<IReadOnlyList<Site>>(
                ((IReadOnlyCollection<Guid>)args![0]!).Where(map.ContainsKey).Select(id => map[id]).ToList()),
            _ => throw new NotSupportedException(m.Name)
        });
    }

    private static IConfigurationService FakeConfigService(ServerConfiguration serverConfig)
        => StubProxy<IConfigurationService>.Create((m, _) => m.Name switch
        {
            "GetServerConfigAsync" => Task.FromResult(serverConfig),
            "GetClientConfigAsync" => Task.FromResult<ClientConfiguration?>(null),
            "GetSiteConfigAsync" => Task.FromResult<SiteConfiguration?>(null),
            _ => throw new NotSupportedException(m.Name)
        });

    private static IAgentTlsCertificateProbe FakeTlsProbe()
        => StubProxy<IAgentTlsCertificateProbe>.Create((_, _) => Task.FromResult<string?>(null));

    private static IMcpToolPolicyRepository FakeMcpPolicyRepo()
        => StubProxy<IMcpToolPolicyRepository>.Create((m, _) =>
            m.Name == "GetEffectivePoliciesAsync"
                ? Task.FromResult<IReadOnlyList<McpToolPolicy>>([])
                : throw new NotSupportedException(m.Name));

    private static IPatchRepository FakePatchRepo()
        => StubProxy<IPatchRepository>.Create((m, _) =>
            m.Name == "GetApplicablePoliciesForAgentAsync"
                ? Task.FromResult<IReadOnlyList<PatchPolicy>>([])
                : throw new NotSupportedException(m.Name));

    private static IAppStoreService FakeThrowingAppStoreService()
        => StubProxy<IAppStoreService>.Create((m, _) =>
            throw new AssertionException($"AppStoreService.{m.Name} must not be called for Linux agents."));

    private static IAgentSoftwareRepository FakeThrowingSoftwareRepo()
        => StubProxy<IAgentSoftwareRepository>.Create((m, _) =>
            throw new AssertionException($"AgentSoftwareRepository.{m.Name} must not be called for Linux agents."));

    private static IScopeContext FakeAllowAllScopeContext()
        => StubProxy<IScopeContext>.Create((m, _) => m.Name switch
        {
            "GetAccessAsync" => Task.FromResult(new UserScopeAccess { HasGlobalAccess = true }),
            "HasGlobalAccessAsync" => Task.FromResult(true),
            _ => throw new NotSupportedException(m.Name)
        });

    private class StubProxy<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> _handler = null!;

        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            var proxy = Create<T, StubProxy<T>>();
            ((StubProxy<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => _handler(targetMethod!, args);
    }

    private sealed class TestDiscoveryDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowedTypes = new HashSet<Type>
            {
                typeof(Client),
                typeof(Site),
                typeof(Agent),
                typeof(AutomationScriptDefinition),
                typeof(SensorDefinition),
                typeof(AgentSensorState)
            };

            foreach (var entityType in typeof(Client).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null && type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(type => !allowedTypes.Contains(type)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<Client>().HasKey(e => e.Id);
            modelBuilder.Entity<Site>().HasKey(e => e.Id);
            modelBuilder.Entity<Agent>().HasKey(e => e.Id);
            modelBuilder.Entity<AutomationScriptDefinition>().HasKey(e => e.Id);
            modelBuilder.Entity<SensorDefinition>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.HasOne(e => e.LinuxScript).WithMany().HasForeignKey(e => e.LinuxScriptId).OnDelete(DeleteBehavior.SetNull);
            });
            modelBuilder.Entity<AgentSensorState>().HasKey(e => e.Id);
        }
    }
}
