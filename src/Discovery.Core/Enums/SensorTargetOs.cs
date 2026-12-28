namespace Discovery.Core.Enums;

/// <summary>
/// Sistema operacional alvo de uma definição de sensor.
/// Default All (0) preserva retrocompatibilidade com sensores cross-platform.
/// </summary>
public enum SensorTargetOs
{
    All = 0,
    Windows = 1,
    Linux = 2
}
