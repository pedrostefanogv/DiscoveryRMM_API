namespace Discovery.Core.Configuration;

/// <summary>
/// Tempos e limites das chamadas de suporte. ICE/TURN NÃO vivem aqui: a fonte
/// única é a política RemoteAccessWebRtc (servidor → cliente → site), a mesma
/// usada pelo acesso remoto. Este objeto só controla toque, convite, lease e
/// credencial de sinalização NATS.
/// </summary>
public sealed class SupportCallMediaOptions
{
    public const string SectionName = "SupportCalls";
    public int RingTimeoutSeconds { get; set; } = 45;
    public int InviteTtlMinutes { get; set; } = 30;
    public int JoinLeaseSeconds { get; set; } = 120;
    public int NatsCredentialTtlMinutes { get; set; } = 10;
    public int MaxParticipants { get; set; } = 4;
    public int MaxCollaboratorSeats { get; set; } = 2;

    /// <summary>Validação de boot dos tempos/limites; TURN é validado na política WebRTC.</summary>
    public IReadOnlyList<string> ValidateConfiguration()
    {
        var errors = new List<string>();
        if (RingTimeoutSeconds is < 10 or > 600) errors.Add("SupportCalls:RingTimeoutSeconds deve estar entre 10 e 600");
        if (InviteTtlMinutes is < 1 or > 1440) errors.Add("SupportCalls:InviteTtlMinutes deve estar entre 1 e 1440");
        if (JoinLeaseSeconds is < 15 or > 600) errors.Add("SupportCalls:JoinLeaseSeconds deve estar entre 15 e 600");
        if (NatsCredentialTtlMinutes is < 1 or > 1440) errors.Add("SupportCalls:NatsCredentialTtlMinutes deve estar entre 1 e 1440");
        if (MaxParticipants is < 2 or > 8) errors.Add("SupportCalls:MaxParticipants deve estar entre 2 e 8");
        return errors;
    }
}
