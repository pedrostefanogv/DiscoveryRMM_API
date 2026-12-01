using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Services;
using NUnit.Framework;
using LogLevel = Discovery.Core.Enums.LogLevel;

namespace Discovery.Tests;

[TestFixture]
public class ScriptParametersAndWorkbenchTests
{
    [Test]
    public void ScriptParameterValidator_ValidatesAndCoercesTypes()
    {
        var defs = ScriptParameterValidator.NormalizeAndValidate(
        [
            new ScriptParameterDefinitionDto { Name = "target_dir", Label = "Pasta", Type = "string", Required = true },
            new ScriptParameterDefinitionDto { Name = "retries", Label = "Tentativas", Type = "number", DefaultValue = "3" },
            new ScriptParameterDefinitionDto { Name = "dry", Label = "Simular", Type = "boolean", DefaultValue = "true" },
            new ScriptParameterDefinitionDto { Name = "mode", Label = "Modo", Type = "select", Options = ["fast", "full"], DefaultValue = "fast" },
            new ScriptParameterDefinitionDto { Name = "api_key", Label = "Chave", Type = "secret", Required = false }
        ]);

        Assert.That(defs, Has.Count.EqualTo(5));

        var resolved = ScriptParameterValidator.ResolveExecutionParameters(defs, new Dictionary<string, object?>
        {
            ["target_dir"] = @"C:\Logs",
            ["api_key"] = "segredo-123"
        });

        Assert.That(resolved.Values["target_dir"], Is.EqualTo(@"C:\Logs"));
        Assert.That(resolved.Values["retries"], Is.EqualTo(3m));
        Assert.That(resolved.Values["dry"], Is.EqualTo(true));
        Assert.That(resolved.Values["mode"], Is.EqualTo("fast"));
        Assert.That(resolved.SecretParameterNames, Is.EquivalentTo(new[] { "api_key" }));
    }

    [Test]
    public void ScriptParameterValidator_RejectsMissingRequiredOrInvalidName()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ScriptParameterValidator.NormalizeAndValidate(
            [
                new ScriptParameterDefinitionDto { Name = "123invalid", Type = "string" }
            ]));

        var defs = ScriptParameterValidator.NormalizeAndValidate(
        [
            new ScriptParameterDefinitionDto { Name = "required_param", Label = "Obrigatório", Type = "string", Required = true }
        ]);

        Assert.Throws<InvalidOperationException>(() =>
            ScriptParameterValidator.ResolveExecutionParameters(defs, new Dictionary<string, object?>()));
    }

    [Test]
    public void ScriptCommandPayloadBuilder_ProducesStructuredJson()
    {
        var scriptId = Guid.NewGuid();
        var json = ScriptCommandPayloadBuilder.Build(
            scriptId,
            "Coleta",
            AutomationScriptType.PowerShell,
            "Write-Output 'hi'",
            contentHashSha256: null,
            new Dictionary<string, object?> { ["retries"] = 2 },
            ["api_key"],
            writeOutputToNote: true,
            logOutputToAgent: true,
            dryRun: true,
            structuredResult: true,
            timeoutSeconds: 90);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.That(root.GetProperty("scriptId").GetGuid(), Is.EqualTo(scriptId));
        Assert.That(root.GetProperty("scriptType").GetString(), Is.EqualTo("PowerShell"));
        Assert.That(root.GetProperty("dryRun").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("structuredResult").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("writeOutputToNote").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("logOutputToAgent").GetBoolean(), Is.True);
        Assert.That(root.GetProperty("timeoutSeconds").GetInt32(), Is.EqualTo(90));
        Assert.That(root.GetProperty("parameters").GetProperty("retries").GetInt32(), Is.EqualTo(2));
    }

    [Test]
    public async Task ScriptExecutionLogHelper_LogsOnlyWhenEnabledOnScript()
    {
        var scriptId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        var logger = new CapturingLoggingService();
        var scriptSvc = new StubScriptService(new AutomationScriptDetailDto
        {
            Id = scriptId,
            Name = "Script Auditado",
            Version = "1.2.0",
            LogOutputToAgent = true
        });

        await ScriptExecutionLogHelper.TryLogAgentExecutionAsync(
            agentId, scriptId, Guid.NewGuid(), Guid.NewGuid(),
            success: true, exitCode: 0, outputOrMetadata: "linha 1\nlinha 2", errorMessage: null,
            scriptSvc, logger, agentRepo: null, siteRepo: null);

        Assert.That(logger.Entries, Has.Count.EqualTo(1));
        Assert.That(logger.Entries[0].Type, Is.EqualTo(LogType.Automation));
        Assert.That(logger.Entries[0].Source, Is.EqualTo(LogSource.Agent));
        Assert.That(logger.Entries[0].Level, Is.EqualTo(LogLevel.Info));
        Assert.That(logger.Entries[0].AgentId, Is.EqualTo(agentId.ToString()));

        var disabledSvc = new StubScriptService(new AutomationScriptDetailDto
        {
            Id = scriptId,
            Name = "Script Sem Log",
            LogOutputToAgent = false
        });
        await ScriptExecutionLogHelper.TryLogAgentExecutionAsync(
            agentId, scriptId, Guid.NewGuid(), Guid.NewGuid(),
            success: false, exitCode: 1, outputOrMetadata: "erro", errorMessage: "falha",
            disabledSvc, logger, agentRepo: null, siteRepo: null);

        Assert.That(logger.Entries, Has.Count.EqualTo(1));
    }

    private sealed class CapturingLoggingService : ILoggingService
    {
        public List<(LogLevel Level, LogType Type, LogSource Source, string Message, string? AgentId, string? ClientId)> Entries { get; } = [];

        public Task LogAsync(LogLevel level, LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
        {
            Entries.Add((level, type, source, message, agentId, clientId));
            return Task.CompletedTask;
        }

        public Task LogInfoAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
            => LogAsync(LogLevel.Info, type, source, message, dataJson, agentId, siteId, clientId, cancellationToken);
        public Task LogDebugAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
            => LogAsync(LogLevel.Debug, type, source, message, dataJson, agentId, siteId, clientId, cancellationToken);
        public Task LogWarningAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
            => LogAsync(LogLevel.Warn, type, source, message, dataJson, agentId, siteId, clientId, cancellationToken);
        public Task LogErrorAsync(LogType type, LogSource source, string message, Exception? exception = null, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
            => LogAsync(LogLevel.Error, type, source, message, dataJson, agentId, siteId, clientId, cancellationToken);
        public Task LogErrorAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
            => LogAsync(LogLevel.Error, type, source, message, dataJson, agentId, siteId, clientId, cancellationToken);
        public Task LogCriticalAsync(LogType type, LogSource source, string message, Exception? exception = null, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
            => LogAsync(LogLevel.Fatal, type, source, message, dataJson, agentId, siteId, clientId, cancellationToken);
        public Task LogFatalAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
            => LogAsync(LogLevel.Fatal, type, source, message, dataJson, agentId, siteId, clientId, cancellationToken);
        public Task LogExceptionAsync(Exception exception, LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default)
            => LogAsync(LogLevel.Error, type, source, message, dataJson, agentId, siteId, clientId, cancellationToken);
        public Task<LogEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<LogEntry?>(null);
        public Task<IReadOnlyList<LogEntry>> GetLogsAsync(Guid? clientId = null, Guid? siteId = null, Guid? agentId = null, LogType? type = null, LogLevel? level = null, LogSource? source = null, DateTime? startDate = null, DateTime? endDate = null, string? searchTerm = null, int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LogEntry>>([]);
        public Task<CursorPageDto<LogEntry>> GetLogsPageAsync(Guid? clientId = null, Guid? siteId = null, Guid? agentId = null, LogType? type = null, LogLevel? level = null, LogSource? source = null, DateTime? startDate = null, DateTime? endDate = null, string? searchTerm = null, string? cursor = null, int limit = 100, CancellationToken cancellationToken = default)
            => Task.FromResult(new CursorPageDto<LogEntry>([], 0, null, null, false, limit));
        public Task<int> DeleteOldLogsAsync(DateTime olderThan, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class StubScriptService(AutomationScriptDetailDto detail) : IAutomationScriptService
    {
        public Task<AutomationScriptDetailDto?> GetByIdAsync(Guid id, bool includeInactive = false, CancellationToken cancellationToken = default)
            => Task.FromResult<AutomationScriptDetailDto?>(detail.Id == id ? detail : null);
        public Task<CursorPageDto<AutomationScriptSummaryDto>> GetListPageAsync(Guid? clientId, bool activeOnly, string? cursor, int limit, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<AutomationScriptDetailDto> CreateAsync(CreateAutomationScriptRequest request, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<AutomationScriptDetailDto?> UpdateAsync(Guid id, UpdateAutomationScriptRequest request, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<bool> DeleteAsync(Guid id, string? changedBy, string? ipAddress, string correlationId, string? reason, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<AutomationScriptAuditDto>> GetAuditAsync(Guid id, int limit = 100, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<AutomationScriptConsumeDto?> GetConsumePayloadAsync(Guid id, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}
