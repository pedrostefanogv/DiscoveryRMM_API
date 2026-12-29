using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Infrastructure.Services;

namespace Discovery.Tests;

public class SensorPhase1And2Tests
{
    [Test]
    public void ParseChannels_PreservesMetadataFlags()
    {
        const string json = """
        [
          {
            "key": "pasta_ok",
            "label": "Pasta acessível",
            "unit": "Boolean",
            "isPrimary": true,
            "thresholdable": true,
            "defaultComparison": "LowerIsWorse",
            "dataType": "Boolean",
            "store": true,
            "rollup": true
          },
          {
            "key": "caminho",
            "label": "Caminho",
            "unit": "Count",
            "dataType": "String",
            "store": false,
            "rollup": false
          }
        ]
        """;

        var parsed = SensorJson.ParseChannels(json);
        Assert.That(parsed, Has.Count.EqualTo(2));

        var first = parsed[0];
        Assert.That(first.Thresholdable, Is.True);
        Assert.That(first.DefaultComparison, Is.EqualTo(SensorComparison.LowerIsWorse));
        Assert.That(first.DataType, Is.EqualTo(SensorFieldDataType.Boolean));
        Assert.That(first.Store, Is.True);
        Assert.That(first.Rollup, Is.True);

        var second = parsed[1];
        Assert.That(second.DataType, Is.EqualTo(SensorFieldDataType.String));
        Assert.That(second.Store, Is.False);
        Assert.That(second.Rollup, Is.False);
    }

    [Test]
    public void ScriptResolver_ProjectsPerOsTargetArgsAndEnvVars()
    {
        var definition = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Pasta de rede",
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            Target = "global-fallback",
            OptionsJson = """
            {
              "windowsTarget": "\\\\srv\\pasta",
              "linuxTarget": "/mnt/pasta",
              "windowsArguments": ["-WinFlag"],
              "linuxArguments": ["--linux-flag"],
              "windowsEnvVars": ["SIDE=win"],
              "linuxEnvVars": ["SIDE=linux"],
              "windowsInlineContent": "Write-Output ok",
              "windowsInlineShell": "powershell",
              "linuxInlineContent": "echo ok",
              "linuxInlineShell": "bash"
            }
            """
        };

        Assert.That(SensorScriptResolver.ResolveEffectiveTarget(definition, isLinux: false), Is.EqualTo(@"\\srv\pasta"));
        Assert.That(SensorScriptResolver.ResolveEffectiveTarget(definition, isLinux: true), Is.EqualTo("/mnt/pasta"));

        var winOpts = SensorScriptResolver.ResolveEffectiveOptionsJson(definition, isLinux: false)!;
        var linOpts = SensorScriptResolver.ResolveEffectiveOptionsJson(definition, isLinux: true)!;

        Assert.That(winOpts, Does.Contain("\"arguments\":[\"-WinFlag\"]"));
        Assert.That(winOpts, Does.Contain("\"envVars\":[\"SIDE=win\"]"));
        Assert.That(winOpts, Does.Contain("\"inlineContent\":\"Write-Output ok\""));
        Assert.That(winOpts, Does.Not.Contain("linuxTarget"));
        Assert.That(winOpts, Does.Not.Contain("linuxInlineContent"));

        Assert.That(linOpts, Does.Contain("\"arguments\":[\"--linux-flag\"]"));
        Assert.That(linOpts, Does.Contain("\"envVars\":[\"SIDE=linux\"]"));
        Assert.That(linOpts, Does.Contain("\"inlineContent\":\"echo ok\""));
        Assert.That(linOpts, Does.Not.Contain("windowsTarget"));
        Assert.That(linOpts, Does.Not.Contain("windowsInlineContent"));
    }

    [Test]
    public void ScriptResolver_BlocksIncompatibleWindowsScriptFallbackOnLinux()
    {
        var winScriptId = Guid.NewGuid();
        var definition = new SensorDefinition
        {
            Id = Guid.NewGuid(),
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            ScriptId = winScriptId
        };

        var scripts = new Dictionary<Guid, AutomationScriptDefinition>
        {
            [winScriptId] = new AutomationScriptDefinition
            {
                Id = winScriptId,
                ScriptType = AutomationScriptType.PowerShell,
                IsActive = true
            }
        };

        Assert.That(SensorScriptResolver.ResolveEffectiveScriptId(definition, isLinux: false, scripts), Is.EqualTo(winScriptId));
        Assert.That(SensorScriptResolver.ResolveEffectiveScriptId(definition, isLinux: true, scripts), Is.Null);
    }

    [Test]
    public void DeriveChannels_AppliesStrictAllowlistForScriptAndBuiltIn()
    {
        var scriptDef = new SensorDefinition
        {
            SensorType = SensorType.Script,
            ChannelsJson = """
            [
              {"key":"pasta_ok","unit":"Boolean","dataType":"Boolean","store":true,"isPrimary":true},
              {"key":"ignorado","unit":"Count","dataType":"Number","store":false},
              {"key":"texto","unit":"Count","dataType":"String","store":true}
            ]
            """
        };

        var scriptChannels = SensorEvaluator.DeriveChannels(
            scriptDef,
            new AgentSensorMeasureDto(),
            new Dictionary<string, double>
            {
                ["pasta_ok"] = 1,
                ["ignorado"] = 99,
                ["texto"] = 5,
                ["nao_declarado"] = 123
            });

        Assert.That(scriptChannels, Has.Count.EqualTo(1));
        Assert.That(scriptChannels["pasta_ok"], Is.EqualTo(1));

        var diskDef = new SensorDefinition
        {
            SensorType = SensorType.DiskSpace,
            ChannelsJson = """[{"key":"total_bytes","unit":"Bytes","store":false}]"""
        };

        var diskChannels = SensorEvaluator.DeriveChannels(
            diskDef,
            new AgentSensorMeasureDto { FreePercent = 40, TotalBytes = 1000, FreeBytes = 400 },
            null);

        Assert.That(diskChannels.ContainsKey("free_percent"), Is.True);
        Assert.That(diskChannels.ContainsKey("total_bytes"), Is.False);
    }

    [Test]
    public void CaptureOutputMode_DefaultsToOnFailureAndParsesValidModes()
    {
        Assert.That(SensorScriptResolver.ResolveCaptureOutputMode(null), Is.EqualTo("onfailure"));
        Assert.That(SensorScriptResolver.ResolveCaptureOutputMode("{}"), Is.EqualTo("onfailure"));
        Assert.That(SensorScriptResolver.ResolveCaptureOutputMode("{\"captureOutput\":\"none\"}"), Is.EqualTo("none"));
        Assert.That(SensorScriptResolver.ResolveCaptureOutputMode("{\"captureOutput\":\"always\"}"), Is.EqualTo("always"));
        Assert.That(SensorScriptResolver.ResolveCaptureOutputMode("{\"captureOutput\":\"invalid\"}"), Is.EqualTo("onfailure"));
    }

    [Test]
    public void Fingerprint_ChangesWhenPerOsTargetChanges()
    {
        var id = Guid.NewGuid();
        var stamp = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        var baseDef = new SensorDefinition
        {
            Id = id,
            LastUpdatedAt = stamp,
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            OptionsJson = "{\"linuxTarget\":\"/mnt/a\"}"
        };
        var updatedDef = new SensorDefinition
        {
            Id = id,
            LastUpdatedAt = stamp,
            SensorType = SensorType.Script,
            TargetOs = SensorTargetOs.All,
            OptionsJson = "{\"linuxTarget\":\"/mnt/b\"}"
        };

        var fpWin1 = SensorFingerprint.Compute([baseDef], new Dictionary<Guid, AutomationScriptDefinition>(), isLinux: false);
        var fpWin2 = SensorFingerprint.Compute([updatedDef], new Dictionary<Guid, AutomationScriptDefinition>(), isLinux: false);
        var fpLin1 = SensorFingerprint.Compute([baseDef], new Dictionary<Guid, AutomationScriptDefinition>(), isLinux: true);
        var fpLin2 = SensorFingerprint.Compute([updatedDef], new Dictionary<Guid, AutomationScriptDefinition>(), isLinux: true);

        Assert.That(fpWin1, Is.EqualTo(fpWin2));
        Assert.That(fpLin1, Is.Not.EqualTo(fpLin2));
    }
}
