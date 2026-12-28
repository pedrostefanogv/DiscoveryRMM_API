using Discovery.Core.Enums;

namespace Discovery.Core.Helpers;

/// <summary>
/// Guard de compatibilidade SO × tipo de script de automação.
/// Evita despachar scripts PowerShell/Batch para hosts Linux ou Shell para Windows.
/// </summary>
public static class AutomationOsGuard
{
    public static bool IsLinuxOperatingSystem(string? operatingSystem)
    {
        if (string.IsNullOrWhiteSpace(operatingSystem))
            return false;

        var os = operatingSystem.Trim().ToLowerInvariant();
        if (os.Contains("windows", StringComparison.Ordinal))
            return false;

        return os.Contains("linux", StringComparison.Ordinal) ||
               os.Contains("ubuntu", StringComparison.Ordinal) ||
               os.Contains("debian", StringComparison.Ordinal) ||
               os.Contains("fedora", StringComparison.Ordinal) ||
               os.Contains("centos", StringComparison.Ordinal) ||
               os.Contains("rhel", StringComparison.Ordinal) ||
               os.Contains("red hat", StringComparison.Ordinal) ||
               os.Contains("rocky", StringComparison.Ordinal) ||
               os.Contains("alma", StringComparison.Ordinal) ||
               os.Contains("suse", StringComparison.Ordinal) ||
               os.Contains("alpine", StringComparison.Ordinal) ||
               os.Contains("arch", StringComparison.Ordinal) ||
               os.Contains("oracle", StringComparison.Ordinal);
    }

    public static (bool Compatible, string? Reason) Evaluate(AutomationScriptType scriptType, string? operatingSystem)
    {
        var isLinux = IsLinuxOperatingSystem(operatingSystem);

        if (isLinux)
        {
            if (scriptType is AutomationScriptType.PowerShell or AutomationScriptType.Batch)
                return (false, $"Script do tipo {scriptType} não é compatível com agentes Linux ({operatingSystem}).");
            return (true, null);
        }

        // Windows (default)
        return (true, null);
    }

    public static (bool Compatible, string? Reason) EvaluateTask(
        AutomationTaskActionType actionType,
        AutomationScriptType? scriptType,
        AppInstallationType? installationType,
        string? operatingSystem)
    {
        if (!IsLinuxOperatingSystem(operatingSystem))
            return (true, null);

        return actionType switch
        {
            AutomationTaskActionType.RunScript => scriptType.HasValue
                ? Evaluate(scriptType.Value, operatingSystem)
                : (true, null),

            AutomationTaskActionType.InstallPackage
                or AutomationTaskActionType.UpdatePackage
                or AutomationTaskActionType.RemovePackage
                or AutomationTaskActionType.UpdateOrInstallPackage =>
                (false, $"Ação de pacote {actionType} ({installationType?.ToString() ?? "Windows"}) não é compatível com agentes Linux ({operatingSystem})."),

            AutomationTaskActionType.CustomCommand =>
                (false, $"Comando customizado (PowerShell) não é compatível com agentes Linux ({operatingSystem})."),

            _ => (true, null)
        };
    }
}
