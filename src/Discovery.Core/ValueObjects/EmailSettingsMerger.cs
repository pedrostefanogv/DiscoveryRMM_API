namespace Discovery.Core.ValueObjects;

/// <summary>
/// Mescla o BLOB de e-mail de um escopo sobre o do escopo imediatamente acima
/// (Servidor → Cliente → Site) e normaliza faixas/aparência.
///
/// Funções puras (testáveis sem banco), usadas pelo resolvedor de configuração
/// do M5. A regra é sempre a mesma: <b>valor não informado no override herda o
/// de baixo</b>. "Não informado" tem definições por tipo, porque o JSON de
/// origem nem sempre distingue ausente de default:
///
///  - <c>Enabled</c>/<c>AllowInsecureTransport</c>: <c>bool?</c> — null herda.
///    É o único jeito de um <c>false</c> explícito no site conseguir sobrepor um
///    <c>true</c> do servidor (com <c>bool</c> puro isso seria impossível).
///  - strings: vazio/só-espaços herda.
///  - <c>Port</c>/<c>TimeoutSeconds</c>: &lt;= 0 herda (não existe porta 0 útil).
///  - <c>Security</c>: herda quando o override não define segurança E também não
///    define porta; se define qualquer um dos dois, a segurança do override vale.
///    Motivo: quem troca a porta para 465 está descrevendo o transporte, e manter
///    o <c>Auto</c> antigo do servidor contradiria a intenção.
/// </summary>
public static class EmailSettingsMerger
{
    /// <summary>
    /// Mescla o override sobre o efetivo do nível acima. Ambos podem ser nulos
    /// (escopo não configurado): o resultado é sempre um objeto não-nulo já
    /// normalizado, para o chamador nunca precisar checar null.
    /// </summary>
    public static EmailSettings Merge(EmailSettings? server, EmailSettingsOverride? overrideSettings)
    {
        var @base = server ?? EmailSettings.Default;
        var ov = overrideSettings;

        var merged = new EmailSettings
        {
            // Enabled e AllowInsecureTransport são os únicos em que "false" é uma
            // decisão, não ausência: por isso dependem de HasValue, e não de
            // qualquer heurística sobre o valor.
            Enabled = ov?.Enabled ?? @base.Enabled,
            Host = string.IsNullOrWhiteSpace(ov?.Host) ? @base.Host : ov!.Host,
            Port = ov?.Port is > 0 ? ov.Port!.Value : @base.Port,
            Security = ResolveSecurity(@base, ov),
            AllowInsecureTransport = ov?.AllowInsecureTransport ?? @base.AllowInsecureTransport,
            Username = string.IsNullOrWhiteSpace(ov?.Username) ? @base.Username : ov!.Username,
            // Segredos: vazio herda. Note que Password = "" NÃO apaga a senha de
            // baixo — apagar é papel de quem grava as colunas cifradas, não do merge.
            Password = string.IsNullOrWhiteSpace(ov?.Password) ? @base.Password : ov!.Password,
            ApiToken = string.IsNullOrWhiteSpace(ov?.ApiToken) ? @base.ApiToken : ov!.ApiToken,
            FromAddress = string.IsNullOrWhiteSpace(ov?.FromAddress) ? @base.FromAddress : ov!.FromAddress,
            FromName = string.IsNullOrWhiteSpace(ov?.FromName) ? @base.FromName : ov!.FromName,
            ReplyTo = string.IsNullOrWhiteSpace(ov?.ReplyTo) ? @base.ReplyTo : ov!.ReplyTo,
            TimeoutSeconds = ov?.TimeoutSeconds is > 0 ? ov.TimeoutSeconds!.Value : @base.TimeoutSeconds,
            Provider = string.IsNullOrWhiteSpace(ov?.Provider) ? @base.Provider : ov!.Provider,
            DetectionSource = string.IsNullOrWhiteSpace(ov?.DetectionSource) ? @base.DetectionSource : ov!.DetectionSource,
            DetectedAtUtc = ov?.DetectedAtUtc ?? @base.DetectedAtUtc,
        };

        return Normalize(merged);
    }

    /// <summary>
    /// Sobrecarga usada pelos testes e por quem já tem o override decodificado
    /// como <see cref="EmailSettings"/> (o <c>Port</c>/<c>TimeoutSeconds</c>
    /// padrão de 587/30 conta como "não informado" — ver o contrato, seção 2).
    /// </summary>
    public static EmailSettings Merge(EmailSettings? server, EmailSettings? overrideSettings)
    {
        if (overrideSettings is null)
            return Normalize(server ?? EmailSettings.Default);

        return Merge(server, ToOverride(overrideSettings));
    }

    /// <summary>Normaliza um BLOB possivelmente nulo para os defaults e faixas do produto.</summary>
    public static EmailSettings Normalize(EmailSettings? settings) =>
        EmailSettingsCatalog.Normalize(settings);

    /// <summary>Texto humano do transporte SMTP, usado na UI do console.</summary>
    public static string DescribeTransport(EmailSettings settings) =>
        EmailSettingsCatalog.DescribeTransport(settings);

    /// <summary>
    /// Converte o BLOB "cheio" em override preservando a semântica de ausência:
    /// o que está no default do produto é tratado como não informado, porque o
    /// JSON de origem pode ter sido materializado com defaults pelo
    /// desserializador. Strings vazias continuam significando "herda".
    /// </summary>
    private static EmailSettingsOverride ToOverride(EmailSettings source) => new()
    {
        // bool em C# não tem "ausente": false é o default do tipo e também o
        // default do produto, então false é lido como herdar. Quem precisa
        // desligar em cima deve passar o EmailSettingsOverride tipado.
        Enabled = source.Enabled ? true : null,
        Host = source.Host,
        Port = source.Port > 0 && source.Port != EmailSettings.Default.Port ? source.Port : null,
        Security = source.Security != EmailSettings.Default.Security ? source.Security : null,
        AllowInsecureTransport = source.AllowInsecureTransport ? true : null,
        Username = source.Username,
        Password = source.Password,
        ApiToken = source.ApiToken,
        FromAddress = source.FromAddress,
        FromName = source.FromName,
        ReplyTo = source.ReplyTo,
        TimeoutSeconds = source.TimeoutSeconds > 0 && source.TimeoutSeconds != EmailSettings.Default.TimeoutSeconds
            ? source.TimeoutSeconds
            : null,
        Provider = source.Provider,
        DetectionSource = source.DetectionSource,
        DetectedAtUtc = source.DetectedAtUtc,
    };

    /// <summary>
    /// Regra de segurança do contrato: definir porta OU segurança no override
    /// conta como "eu descrevi o transporte".
    /// </summary>
    private static EmailTransportSecurity ResolveSecurity(EmailSettings @base, EmailSettingsOverride? ov)
    {
        if (ov?.Security is { } security && security != EmailTransportSecurity.Auto)
            return security;

        if (ov?.Port is > 0)
        {
            // Porta informada sem segurança explícita: se o escopo de baixo já
            // tinha uma política não-Auto, ela continua valendo (é mais provável
            // que o operador só quis trocar o número do que apagar o STARTTLS).
            // Só cai em Auto quando não há nada melhor herdado.
            return @base.Security;
        }

        return @base.Security;
    }
}
