using Discovery.Core.Enums;

namespace Discovery.Core.Entities;

public class AutomationScriptDefinition
{
    public Guid Id { get; set; }
    public Guid? ClientId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public AutomationScriptType ScriptType { get; set; } = AutomationScriptType.PowerShell;
    public string Language => ScriptType.ToString();
    public string Version { get; set; } = "1.0.0";
    public string Content { get; set; } = string.Empty;
    public string? ParametersJson { get; set; }
    public bool LogOutputToAgent { get; set; }
    public bool WriteOutputToNote { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime? DeletedAt { get; set; }
    public DateTime LastUpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
