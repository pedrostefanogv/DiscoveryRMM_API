namespace Discovery.Core.Enums;

/// <summary>
/// Tipo de dado lógico de um campo coletado por um sensor.
/// Number e Boolean são armazenados em channels_json (numérico) e podem gerar rollups.
/// String, DateTime e Enum são armazenados em agent_sensor_states.meta_json (sem rollup).
/// </summary>
public enum SensorFieldDataType
{
    Number = 0,
    Boolean = 1,
    String = 2,
    DateTime = 3,
    Enum = 4
}
