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
        if (os.Contains("windows", StringComparison.Ordinal) ||
            os.Contains("darwin", StringComparison.Ordinal) ||
            os.Contains("macos", StringComparison.Ordinal) ||
            os.Contains("mac os", StringComparison.Ordinal) ||
            os.Contains("solaris", StringComparison.Ordinal) ||
            os.Contains("sunos", StringComparison.Ordinal) ||
            os.Contains("freebsd", StringComparison.Ordinal) ||
            os.Contains("openbsd", StringComparison.Ordinal) ||
            os.Contains("netbsd", StringComparison.Ordinal))
            return false;

        if (os is "arch" or "void" or "mint" or "alma")
            return true;

        return os.Contains("linux", StringComparison.Ordinal) ||
               os.Contains("ubuntu", StringComparison.Ordinal) ||
               os.Contains("debian", StringComparison.Ordinal) ||
               os.Contains("fedora", StringComparison.Ordinal) ||
               os.Contains("centos", StringComparison.Ordinal) ||
               os.Contains("rhel", StringComparison.Ordinal) ||
               os.Contains("red hat", StringComparison.Ordinal) ||
               os.Contains("rocky", StringComparison.Ordinal) ||
               os.Contains("almalinux", StringComparison.Ordinal) ||
               os.Contains("suse", StringComparison.Ordinal) ||
               os.Contains("alpine", StringComparison.Ordinal) ||
               os.Contains("arch linux", StringComparison.Ordinal) ||
               os.Contains("oracle linux", StringComparison.Ordinal) ||
               os.Contains("zorin", StringComparison.Ordinal) ||
               os.Contains("pop!_os", StringComparison.Ordinal) ||
               os.Contains("pop_os", StringComparison.Ordinal) ||
               os.Contains("elementary", StringComparison.Ordinal) ||
               os.Contains("linux mint", StringComparison.Ordinal) ||
               os.Contains("manjaro", StringComparison.Ordinal) ||
               os.Contains("kali", StringComparison.Ordinal) ||
               os.Contains("nixos", StringComparison.Ordinal) ||
               os.Contains("gentoo", StringComparison.Ordinal) ||
               os.Contains("deepin", StringComparison.Ordinal) ||
               os.Contains("endeavouros", StringComparison.Ordinal) ||
               os.Contains("garuda", StringComparison.Ordinal) ||
               os.Contains("nobara", StringComparison.Ordinal) ||
               os.Contains("bazzite", StringComparison.Ordinal) ||
               os.Contains("cachyos", StringComparison.Ordinal) ||
               os.Contains("solus", StringComparison.Ordinal) ||
               os.Contains("void linux", StringComparison.Ordinal) ||
               os.Contains("raspbian", StringComparison.Ordinal) ||
               os.Contains("armbian", StringComparison.Ordinal) ||
               os.Contains("parrot", StringComparison.Ordinal) ||
               os.Contains("kde neon", StringComparison.Ordinal) ||
               os.Contains("slackware", StringComparison.Ordinal) ||
               os.Contains("mageia", StringComparison.Ordinal) ||
               os.Contains("proxmox", StringComparison.Ordinal);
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

    public static bool IsTargetOsCompatible(SensorTargetOs targetOs, bool isLinux)
        => targetOs switch
        {
            SensorTargetOs.All => true,
            SensorTargetOs.Windows => !isLinux,
            SensorTargetOs.Linux => isLinux,
            _ => true
        };

    public static bool IsSensorTypeCompatible(SensorType sensorType, bool isLinux)
    {
        if (!isLinux)
            return true;

        return sensorType is not (
            SensorType.ADConsistency
            or SensorType.DefenderStatus
            or SensorType.BitLocker
            or SensorType.WindowsUpdateStatus
            or SensorType.ScheduledTaskStatus
            or SensorType.EventLogRate);
    }

    public static bool IsScriptTypeCompatible(AutomationScriptType scriptType, bool isLinux)
        => isLinux
            ? scriptType is not (AutomationScriptType.PowerShell or AutomationScriptType.Batch)
            : scriptType is not AutomationScriptType.Shell;

    public static AutomationScriptType? TryParseInlineScriptType(string? shell)
    {
        if (string.IsNullOrWhiteSpace(shell))
            return null;

        return shell.Trim().ToLowerInvariant() switch
        {
            "powershell" or "ps" or "ps1" or "pwsh" => AutomationScriptType.PowerShell,
            "cmd" or "bat" or "batch" => AutomationScriptType.Batch,
            "sh" or "bash" or "shell" or "zsh" => AutomationScriptType.Shell,
            "python" or "python3" or "py" => AutomationScriptType.Python,
            _ => null
        };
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
