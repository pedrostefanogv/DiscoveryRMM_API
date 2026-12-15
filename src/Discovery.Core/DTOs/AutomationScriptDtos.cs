using Discovery.Core.Enums;

namespace Discovery.Core.DTOs;

public class ScriptParameterDefinitionDto
{
    public string Name { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Type { get; set; } = "string";
    public bool Required { get; set; }
    public string? DefaultValue { get; set; }
    public string? Description { get; set; }
    public List<string>? Options { get; set; }
}

public class AutomationScriptSummaryDto
{
    public Guid Id { get; set; }
    public Guid? ClientId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public AutomationScriptType ScriptType { get; set; }
    public string Version { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public int ParameterCount { get; set; }
    public bool LogOutputToAgent { get; set; }
    public bool WriteOutputToNote { get; set; }
    public DateTime LastUpdatedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class AutomationScriptDetailDto : AutomationScriptSummaryDto
{
    public string Content { get; set; } = string.Empty;
    public string ContentHashSha256 { get; set; } = string.Empty;
    public IReadOnlyList<ScriptParameterDefinitionDto> Parameters { get; set; } = [];
    public DateTime UpdatedAt { get; set; }
}

public class AutomationScriptConsumeDto
{
    public Guid ScriptId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public AutomationScriptType ScriptType { get; set; }
    public string Summary { get; set; } = string.Empty;
    public DateTime LastUpdatedAt { get; set; }
    public string Content { get; set; } = string.Empty;
    public string ContentHashSha256 { get; set; } = string.Empty;
    public IReadOnlyList<ScriptParameterDefinitionDto> Parameters { get; set; } = [];
    public bool LogOutputToAgent { get; set; }
    public bool WriteOutputToNote { get; set; }
}

public class AutomationScriptPageDto
{
    [Obsolete("Substituído por CursorPageDto<AutomationScriptSummaryDto>. Remover na v2.")]
    public IReadOnlyList<AutomationScriptSummaryDto> Items { get; set; } = [];
    public int Count { get; set; }
    public int Total { get; set; }
    public int Limit { get; set; }
    public int Offset { get; set; }
    public string? Cursor { get; set; }
    public string? NextCursor { get; set; }
    public bool HasMore { get; set; }
}

public class AutomationScriptAuditDto
{
    public Guid Id { get; set; }
    public Guid ScriptId { get; set; }
    public string ChangeType { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string? OldValueJson { get; set; }
    public string? NewValueJson { get; set; }
    public string? ChangedBy { get; set; }
    public string? ChangedByName { get; set; }
    public string? ChangedByLogin { get; set; }
    public string? ChangedByEmail { get; set; }
    public string? IpAddress { get; set; }
    public string? CorrelationId { get; set; }
    public DateTime ChangedAt { get; set; }
}

public class CreateAutomationScriptRequest
{
    public Guid? ClientId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public AutomationScriptType ScriptType { get; set; } = AutomationScriptType.PowerShell;
    public string Version { get; set; } = "1.0.0";
    public string Content { get; set; } = string.Empty;
    public IReadOnlyList<ScriptParameterDefinitionDto>? Parameters { get; set; }
    public bool LogOutputToAgent { get; set; }
    public bool WriteOutputToNote { get; set; }
    public bool IsActive { get; set; } = true;
}

public class UpdateAutomationScriptRequest
{
    public string Name { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public AutomationScriptType ScriptType { get; set; } = AutomationScriptType.PowerShell;
    public string Version { get; set; } = "1.0.0";
    public string Content { get; set; } = string.Empty;
    public IReadOnlyList<ScriptParameterDefinitionDto>? Parameters { get; set; }
    public bool LogOutputToAgent { get; set; }
    public bool WriteOutputToNote { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Reason { get; set; }
}

public class RunAutomationScriptRequest
{
    public Dictionary<string, object?>? Parameters { get; set; }
}

public class TestAutomationScriptRequest
{
    public Guid AgentId { get; set; }
    public Guid? ScriptId { get; set; }
    public string? Name { get; set; }
    public AutomationScriptType ScriptType { get; set; } = AutomationScriptType.PowerShell;
    public string Content { get; set; } = string.Empty;
    public IReadOnlyList<ScriptParameterDefinitionDto>? ParameterDefinitions { get; set; }
    public Dictionary<string, object?>? Parameters { get; set; }
    public bool DryRun { get; set; } = true;
    public int? TimeoutSeconds { get; set; } = 120;
}

public class TestAutomationScriptDispatchDto
{
    public Guid CommandId { get; set; }
    public Guid AgentId { get; set; }
    public bool DryRun { get; set; }
    public DateTime DispatchedAt { get; set; }
}

public class ScriptTestFieldWritePreviewDto
{
    public string FieldName { get; set; } = string.Empty;
    public string? FieldLabel { get; set; }
    public Guid? DefinitionId { get; set; }
    public string? DataType { get; set; }
    public object? CurrentValue { get; set; }
    public object? ProposedValue { get; set; }
    public bool Applied { get; set; }
    public string Status { get; set; } = "simulated";
    public string? Reason { get; set; }
}

public class TestAutomationScriptResultDto
{
    public Guid CommandId { get; set; }
    public Guid AgentId { get; set; }
    public string Status { get; set; } = string.Empty;
    public bool IsCompleted { get; set; }
    public int? ExitCode { get; set; }
    public long? DurationMs { get; set; }
    public string? Stdout { get; set; }
    public string? ErrorMessage { get; set; }
    public Dictionary<string, object?>? CustomFieldsRead { get; set; }
    public IReadOnlyList<ScriptTestFieldWritePreviewDto> FieldWrites { get; set; } = [];
    public IReadOnlyList<string> ParameterNamesSent { get; set; } = [];
    public bool DryRun { get; set; }
}

public class AvailableScriptCustomFieldDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? Description { get; set; }
    public CustomFieldScopeType ScopeType { get; set; }
    public CustomFieldDataType DataType { get; set; }
    public bool IsSecret { get; set; }
    public bool AllowRuntimeRead { get; set; }
    public bool AllowAgentWrite { get; set; }
    public CustomFieldRuntimeAccessMode RuntimeAccessMode { get; set; }
    public bool IsBoundToScript { get; set; }
    public bool BoundCanRead { get; set; }
    public bool BoundCanWrite { get; set; }
}

public class ScriptExecutionHistoryItemDto
{
    public Guid Id { get; set; }
    public Guid? CommandId { get; set; }
    public Guid AgentId { get; set; }
    public string? AgentHostname { get; set; }
    public Guid? TaskId { get; set; }
    public Guid? ScriptId { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? CorrelationId { get; set; }
    public string? ResultMetadataJson { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public DateTime? ResultReceivedAt { get; set; }
    public int? ExitCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; set; }
}
