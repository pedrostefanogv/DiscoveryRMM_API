namespace Discovery.Core.ValueObjects;

/// <summary>
/// Campos de <see cref="EmailSettings"/> que podem ser sobrescritos em nível de
/// Cliente ou Site. Semântica: null = herdar do nível acima; valor explícito =
/// sobrescrever — o mesmo padrão de <c>AIIntegrationSettingsOverride</c> e
/// <c>BackgroundProcessingSettingsOverride</c>.
///
/// Diferente daqueles, o BLOB de e-mail é FLAT (sem objetos aninhados), então
/// todo campo aqui é anulável — inclusive os numéricos e o enum. É isso que
/// permite distinguir "não informou porta" (herda 587 do servidor) de
/// "informou porta 465".
///
/// Os SEGREDOS (Password/ApiToken) também aparecem aqui porque quem edita o
/// blob no console pode querer trocá-los, mas eles são extraídos e cifrados em
/// colunas próprias antes de persistir — nunca entram no JSONB.
/// </summary>
public sealed record EmailSettingsOverride
{
    /// <summary>null = herda (o "desligado em cima sobrepõe ligado embaixo" só vale com valor explícito).</summary>
    public bool? Enabled { get; init; }

    public string? Host { get; init; }

    public int? Port { get; init; }

    public EmailTransportSecurity? Security { get; init; }

    public bool? AllowInsecureTransport { get; init; }

    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? ApiToken { get; init; }
    public string? FromAddress { get; init; }
    public string? FromName { get; init; }
    public string? ReplyTo { get; init; }

    public int? TimeoutSeconds { get; init; }

    public string? Provider { get; init; }
    public string? DetectionSource { get; init; }
    public DateTimeOffset? DetectedAtUtc { get; init; }
}
