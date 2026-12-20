namespace Discovery.Core.Helpers;

/// <summary>
/// Subjects core efêmeros de sinalização da chamada. Não pertencem ao stream de
/// supportchat (JetStream): SDP/ICE são descartáveis e nunca podem ser repostos
/// pelo histórico. Cada participante publica somente no próprio .out e assina
/// o curinga de saída de todos (o remetente é o ID no subject, não o payload).
/// </summary>
public static class SupportCallNatsSubjects
{
    public static string CallPrefix(Guid clientId, Guid siteId, Guid agentId, Guid callId)
        => $"{NatsSubjectBuilder.AgentBase(clientId, siteId, agentId)}.supportcall.{callId:N}";

    public static string ParticipantOutbound(Guid clientId, Guid siteId, Guid agentId, Guid callId, Guid participantId)
        => $"{CallPrefix(clientId, siteId, agentId, callId)}.{participantId:N}.out";

    public static string CallOutboundWildcard(Guid clientId, Guid siteId, Guid agentId, Guid callId)
        => $"{CallPrefix(clientId, siteId, agentId, callId)}.*.out";
}
