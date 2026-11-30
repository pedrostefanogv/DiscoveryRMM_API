using System.Text.Json.Serialization;
using Discovery.Core.Cqrs;

namespace Discovery.Core.Cqrs.Agents.Recovery.Commands;

/// <summary>
/// Recuperação de fábrica do agente (CommandType.Recovery).
///
/// O agente apaga toda a configuração local (ProgramData/Discovery), limpa o
/// cache de artefatos P2P (Windows/Temp/Discovery) e reinicia o próprio
/// serviço, PRESERVANDO apenas o token de comunicação com a API e o endereço
/// do servidor. O core recarrega do zero: recria o banco, refaz o enrollment
/// mTLS e rebusca a configuração do servidor.
///
/// Todos os campos são opcionais: a omissão é o caminho mais seguro (limpar
/// tudo e reiniciar). "requestedBy"/"reason" são auditoria.
/// </summary>
/// <param name="IncludeTempCache">
/// Limpa também o cache de artefatos P2P e o staging temporário. Default true.
/// </param>
/// <param name="RestartService">
/// Reinicia o serviço DiscoveryAgent ao final para recarregar tudo. Default
/// true. Quando false, o operador precisa reiniciar o serviço manualmente.
/// </param>
public sealed record RecoveryAgentCommand(
    Guid AgentId,
    [property: JsonPropertyName("requestedBy")] string? RequestedBy = null,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("includeTempCache")] bool IncludeTempCache = true,
    [property: JsonPropertyName("restartService")] bool RestartService = true
) : ICommand<Result<AgentRecoveryDispatchDto>>;

/// <summary>
/// Desfecho do despacho do Recovery, no mesmo contrato do descomissionamento:
/// <c>Sent</c> = publicado no transporte AGORA; <c>Queued</c> = persistido como
/// Pending e entregue quando o agente reconectar. A UI precisa distinguir os
/// dois para não prometer uma recuperação que ainda não começou.
/// </summary>
public sealed record AgentRecoveryDispatchDto(bool Sent, bool Queued, string Message);
