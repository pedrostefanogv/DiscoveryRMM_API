namespace Discovery.Core.Configuration;

/// <summary>
/// Infraestrutura e tempos das chamadas de suporte. É independente da política
/// herdável de ativação e da política de WebRTC do acesso remoto: o segredo do
/// TURN daqui nunca é a chave de JWT do NATS nem uma senha estática de tela.
/// </summary>
public sealed class SupportCallMediaOptions
{
    public const string SectionName = "SupportCalls";

    public List<string> StunUrls { get; set; } = ["stun:stun.l.google.com:19302"];
    public List<string> TurnUrls { get; set; } = [];
    public string TurnSharedSecret { get; set; } = string.Empty;
    public int TurnCredentialTtlMinutes { get; set; } = 60;
    public int RingTimeoutSeconds { get; set; } = 45;
    public int InviteTtlMinutes { get; set; } = 30;
    public int JoinLeaseSeconds { get; set; } = 120;
    public int NatsCredentialTtlMinutes { get; set; } = 10;
    public int MaxParticipants { get; set; } = 4;
    public int MaxCollaboratorSeats { get; set; } = 2;

    public bool HasTurn => TurnUrls.Any(u => !string.IsNullOrWhiteSpace(u))
        && !string.IsNullOrWhiteSpace(TurnSharedSecret);

    /// <summary>Erros que impedem o boot (configuração ligada pela metade ou URL inválida).</summary>
    public IReadOnlyList<string> ValidateConfiguration()
    {
        var errors = new List<string>();
        if (StunUrls.Any(u => !u.Trim().StartsWith("stun:", StringComparison.OrdinalIgnoreCase)))
            errors.Add("SupportCalls:StunUrls aceita somente URLs stun:");
        if (TurnUrls.Any(u => !IsTurnUrl(u)))
            errors.Add("SupportCalls:TurnUrls aceita somente URLs turn: ou turns:");
        if (TurnUrls.Any(u => !string.IsNullOrWhiteSpace(u)) != !string.IsNullOrWhiteSpace(TurnSharedSecret))
            errors.Add("SupportCalls:TurnUrls e TurnSharedSecret precisam estar configurados juntos");
        if (TurnCredentialTtlMinutes is < 1 or > 1440) errors.Add("SupportCalls:TurnCredentialTtlMinutes deve estar entre 1 e 1440");
        if (RingTimeoutSeconds is < 10 or > 600) errors.Add("SupportCalls:RingTimeoutSeconds deve estar entre 10 e 600");
        if (InviteTtlMinutes is < 1 or > 1440) errors.Add("SupportCalls:InviteTtlMinutes deve estar entre 1 e 1440");
        if (JoinLeaseSeconds is < 15 or > 600) errors.Add("SupportCalls:JoinLeaseSeconds deve estar entre 15 e 600");
        if (MaxParticipants is < 2 or > 8) errors.Add("SupportCalls:MaxParticipants deve estar entre 2 e 8");
        return errors;
    }

    private static bool IsTurnUrl(string value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("turns:", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Sem TURN próprio não há chamada confiável; o código é estável para a API traduzir.</summary>
public sealed class SupportCallMediaUnavailableException(string code) : InvalidOperationException(code)
{
    public string Code { get; } = code;
}
