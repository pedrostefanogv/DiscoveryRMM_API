namespace Discovery.Core.ValueObjects;

/// <summary>
/// Segurança do transporte SMTP.
/// </summary>
public enum EmailTransportSecurity
{
    /// <summary>Deixa o MailKit decidir pela porta (587→STARTTLS, 465→SSL direto).</summary>
    Auto = 0,
    /// <summary>Exige STARTTLS; aborta se o servidor não oferecer.</summary>
    StartTls = 1,
    /// <summary>Usa STARTTLS se oferecido; aceita texto claro se não (só com AllowInsecureTransport).</summary>
    StartTlsWhenAvailable = 2,
    /// <summary>SSL/TLS desde a conexão (porta 465).</summary>
    SslOnConnect = 3,
    /// <summary>Sem TLS. Exige AllowInsecureTransport = true.</summary>
    None = 4,
}

/// <summary>
/// Configuração de envio de e-mail. É um BLOB herdável: no nível Cliente/Site
/// todo campo é opcional e o vazio/nulo herda o nível acima (merge campo a
/// campo, ver <see cref="EmailSettingsMerger"/>).
/// NUNCA serializar com Password/ApiToken preenchidos para o browser.
///
/// Os SEGREDOS (Password/ApiToken) existem aqui porque este é o objeto de
/// domínio em memória, mas eles NÃO moram dentro do JSONB: em repouso ficam em
/// colunas próprias e cifradas (email_password_encrypted / email_api_token_encrypted).
/// Quem serializa para o banco deve usar <see cref="EmailSettingsCatalog.ToPersistedJson"/>,
/// que limpa os segredos — ver o comentário lá para o porquê.
/// </summary>
public sealed record EmailSettings
{
    public bool Enabled { get; init; }
    public string? Host { get; init; }
    public int Port { get; init; } = 587;
    public EmailTransportSecurity Security { get; init; } = EmailTransportSecurity.Auto;

    /// <summary>Permite explicitamente transporte sem TLS. Default false (fail-closed).</summary>
    public bool AllowInsecureTransport { get; init; }

    public string? Username { get; init; }

    /// <summary>Segredo. Em repouso fica em coluna separada e cifrada.</summary>
    public string? Password { get; init; }

    /// <summary>OAuth2/XOAUTH2 (opcional, futuro). Segredo, mesmo tratamento da senha.</summary>
    public string? ApiToken { get; init; }

    public string? FromAddress { get; init; }
    public string? FromName { get; init; }
    public string? ReplyTo { get; init; }
    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>Rótulo do provedor detectado ("Gmail", "Microsoft 365", ...).</summary>
    public string? Provider { get; init; }

    /// <summary>Como foi descoberto ("known-provider", "mx", "srv", "thunderbird-autoconfig", ...).</summary>
    public string? DetectionSource { get; init; }

    public DateTimeOffset? DetectedAtUtc { get; init; }

    /// <summary>Instância com todos os defaults do produto (Enabled=false, Port=587, Auto, 30s).</summary>
    public static EmailSettings Default => new();
}
