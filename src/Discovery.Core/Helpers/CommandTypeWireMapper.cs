using Discovery.Core.Enums;

namespace Discovery.Core.Helpers;

public static class CommandTypeWireMapper
{
    public static string ToWireValue(CommandType commandType)
    {
        return commandType switch
        {
            CommandType.Shell => "shell",
            CommandType.PowerShell => "powershell",
            CommandType.Script => "script",
            CommandType.FileTransfer => "filetransfer",
            CommandType.SystemInfo => "systeminfo",
            CommandType.Restart => "restart",
            CommandType.Shutdown => "shutdown",
            CommandType.Update => "update",
            CommandType.RemoteDebug => "remotedebug",
            CommandType.ShowPsadtAlert => "showpsadtalert",
            CommandType.Notification => "notification",
            CommandType.WakeOnLan => "wakeonlan",
            CommandType.RemoteSessionStart => "remotesessionstart",
            CommandType.RemoteSessionStop => "remotesessionstop",
            CommandType.RemoteSessionQuality => "remotesessionquality",
            CommandType.RecordingStart => "recordingstart",
            CommandType.RecordingStop => "recordingstop",
            CommandType.P2pPreload => "p2ppreload",
            CommandType.StartupItem => "startupitem",
            CommandType.ScheduledTask => "scheduledtask",
            CommandType.SoftwareUpdate => "softwareupdate",
            CommandType.SoftwareUninstall => "softwareuninstall",
            CommandType.DecommissionAgent => "decommissionagent",
            CommandType.TicketChatInvite => "ticketchatinvite",
            CommandType.WindowsUpdate => "windowsupdate",
            CommandType.SoftwareInstall => "softwareinstall",
            CommandType.RunSensors => "runsensors",
            CommandType.PowerAction => "poweraction",
            // Explícito de propósito: o fallback abaixo produziria "recovery"
            // por acidente, mas acoplaria o contrato de wire ao NOME do
            // identificador C# (um rename viraria mudança de protocolo
            // silenciosa). Todo membro tem mapeamento explícito.
            CommandType.Recovery => "recovery",
            CommandType.NetworkProbeDiscover => "netprobe.discover",
            _ => commandType.ToString().ToLowerInvariant()
        };
    }

    public static bool IsSpecialCommand(CommandType commandType)
    {
        return commandType is CommandType.RemoteDebug
            or CommandType.ShowPsadtAlert
            or CommandType.Notification
            or CommandType.Update
            or CommandType.Restart
            or CommandType.Shutdown
            or CommandType.WakeOnLan
            or CommandType.RemoteSessionStart
            or CommandType.RemoteSessionStop
            or CommandType.RemoteSessionQuality
            or CommandType.RecordingStart
            or CommandType.RecordingStop
            or CommandType.P2pPreload
            or CommandType.StartupItem
            or CommandType.ScheduledTask
            or CommandType.SoftwareUpdate
            or CommandType.SoftwareUninstall
            or CommandType.DecommissionAgent
            or CommandType.TicketChatInvite
            or CommandType.WindowsUpdate
            or CommandType.SoftwareInstall
            or CommandType.RunSensors
            or CommandType.PowerAction
            or CommandType.Recovery;
    }
}