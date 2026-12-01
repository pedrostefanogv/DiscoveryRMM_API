using Discovery.Core.Cqrs;
using Discovery.Core.DTOs;
using Discovery.Core.Enums;

namespace Discovery.Core.Cqrs.AutomationScripts.Commands;

public sealed record CreateAutomationScriptCommand(
    string Name,
    string Summary,
    AutomationScriptType ScriptType,
    string Version,
    string Content,
    bool IsActive,
    Guid? ClientId = null,
    IReadOnlyList<ScriptParameterDefinitionDto>? Parameters = null,
    bool LogOutputToAgent = false,
    bool WriteOutputToNote = false,
    string? ChangedBy = null,
    string? IpAddress = null,
    string? CorrelationId = null
) : ICommand<Result<AutomationScriptDetailDto>>;

public sealed record UpdateAutomationScriptCommand(
    Guid Id,
    string Name,
    string Summary,
    AutomationScriptType ScriptType,
    string Version,
    string Content,
    bool IsActive,
    IReadOnlyList<ScriptParameterDefinitionDto>? Parameters = null,
    bool LogOutputToAgent = false,
    bool WriteOutputToNote = false,
    string? Reason = null,
    string? ChangedBy = null,
    string? IpAddress = null,
    string? CorrelationId = null
) : ICommand<Result<AutomationScriptDetailDto>>;

public sealed record DeleteAutomationScriptCommand(
    Guid Id,
    string? Reason = null,
    string? ChangedBy = null,
    string? IpAddress = null,
    string? CorrelationId = null
) : ICommand<Result<VoidResult>>;

public sealed record TestAutomationScriptCommand(
    Guid AgentId,
    Guid? ScriptId,
    string? Name,
    AutomationScriptType ScriptType,
    string Content,
    IReadOnlyList<ScriptParameterDefinitionDto>? ParameterDefinitions,
    Dictionary<string, object?>? Parameters,
    bool DryRun = true,
    int? TimeoutSeconds = 120
) : ICommand<Result<TestAutomationScriptDispatchDto>>;
