using System.Text.Json;
using System.Text.Json.Serialization;

namespace Discovery.Core.ValueObjects;

/// <summary>
/// Helpers do BLOB de e-mail: defaults, normalização, descrição do transporte
/// para a UI, validação de endereços, lista de destinatários de teste e a
/// serialização SEGURA para persistência.
///
/// Está num arquivo separado do merger de propósito: o merger cuida da herança
/// entre escopos e este catálogo cuida do formato/faixas — o M5 usa os dois.
/// </summary>
public static class EmailSettingsCatalog
{
    /// <summary>Faixa aceita para a porta SMTP.</summary>
    public const int MinimumPort = 1;
    public const int MaximumPort = 65535;

    /// <summary>Faixa aceita para o timeout de envio (segundos).</summary>
    public const int MinimumTimeoutSeconds = 5;
    public const int MaximumTimeoutSeconds = 120;

    /// <summary>Teto do rate limit de envio (mesmo teto do restante do produto).</summary>
    public const int MaximumRateLimitPerMinute = 600;

    /// <summary>Porta padrão do produto (submission com STARTTLS).</summary>
    public const int DefaultPort = 587;

    /// <summary>Porta do SSL direto — SslOnConnect só faz sentido aqui.</summary>
    public const int SslOnConnectPort = 465;

    /// <summary>Teto de destinatários de teste, para o campo não virar lista de spam.</summary>
    public const int MaximumTestRecipients = 20;

    /// <summary>Defaults do produto (Enabled=false, Port=587, Auto, 30s).</summary>
    public static EmailSettings Defaults => EmailSettings.Default;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Normaliza aparência e faixas: host/domínio do remetente aparados e em
    /// minúsculas (comparação de host na rede é case-insensitive e a UI exibe
    /// melhor), porta e timeout presos às faixas válidas. NÃO reprova nada —
    /// reprovar é papel do <see cref="EmailSettingsValidator"/>; aqui o objetivo
    /// é nunca devolver um objeto que quebre o envio por detalhe de formato.
    ///
    /// <c>Security=None</c> força <c>AllowInsecureTransport=true</c> apenas para
    /// o round-trip ficar coerente (a validação é quem reprova o uso indevido).
    /// </summary>
    public static EmailSettings Normalize(EmailSettings? settings)
    {
        if (settings is null)
            return EmailSettings.Default;

        var security = settings.Security is >= EmailTransportSecurity.Auto and <= EmailTransportSecurity.None
            ? settings.Security
            : EmailTransportSecurity.Auto;

        return settings with
        {
            Host = NormalizeHost(settings.Host),
            Port = Math.Clamp(settings.Port <= 0 ? DefaultPort : settings.Port, MinimumPort, MaximumPort),
            Security = security,
            AllowInsecureTransport = settings.AllowInsecureTransport
                || security == EmailTransportSecurity.None,
            Username = TrimOrNull(settings.Username),
            FromAddress = TrimOrNull(settings.FromAddress)?.ToLowerInvariant(),
            FromName = TrimOrNull(settings.FromName),
            ReplyTo = TrimOrNull(settings.ReplyTo),
            TimeoutSeconds = Math.Clamp(
                settings.TimeoutSeconds <= 0 ? EmailSettings.Default.TimeoutSeconds : settings.TimeoutSeconds,
                MinimumTimeoutSeconds,
                MaximumTimeoutSeconds),
            Provider = TrimOrNull(settings.Provider),
            DetectionSource = TrimOrNull(settings.DetectionSource),
        };
    }

    /// <summary>Host aparado e minúsculo (null/vazio continua null = "não informado").</summary>
    public static string? NormalizeHost(string? host)
    {
        var trimmed = TrimOrNull(host);
        if (trimmed is null)
            return null;

        // Remove o esquema caso tenham colado uma URL ("smtp://host"). Precisa vir
        // ANTES do corte de porta: sem isso o "smtp://host:587" seria cortado no
        // ':' do esquema.
        var scheme = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0)
            trimmed = trimmed[(scheme + 3)..];

        // Aceita host:porta colado (colagem comum do console) descartando a porta:
        // a porta tem coluna própria e duas fontes de verdade só geram divergência.
        //
        // Cuidado com IPv6: "::1" e "[::1]:587" também têm ':' — cortá-los no
        // último ':' transformaria o loopback em string vazia. Por isso o corte só
        // vale quando NÃO há colchete e quando existe exatamente um ':' (dois ou
        // mais ':' significam IPv6 sem colchetes, que fica como está).
        if (!trimmed.Contains('['))
        {
            var firstColon = trimmed.IndexOf(':');
            if (firstColon > 0 && firstColon == trimmed.LastIndexOf(':'))
                trimmed = trimmed[..firstColon];
        }

        return trimmed.Trim().TrimEnd('.').ToLowerInvariant() is { Length: > 0 } value ? value : null;
    }

    /// <summary>
    /// Texto humano do transporte, exibido no console junto do host:porta.
    /// Ex.: "STARTTLS obrigatório (587)", "SSL/TLS direto (465)".
    /// </summary>
    public static string DescribeTransport(EmailSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var port = settings.Port <= 0 ? DefaultPort : settings.Port;
        var security = settings.Security;

        // Auto é resolvido pela porta para o texto não dizer apenas "automático"
        // e deixar o operador sem saber o que vai acontecer de fato.
        if (security == EmailTransportSecurity.Auto)
        {
            return port switch
            {
                SslOnConnectPort => $"SSL/TLS direto ({port})",
                25 => $"Sem TLS (porta 25 — legado)",
                _ => $"Automático pelo servidor ({port})",
            };
        }

        return security switch
        {
            EmailTransportSecurity.StartTls => $"STARTTLS obrigatório ({port})",
            EmailTransportSecurity.StartTlsWhenAvailable => $"STARTTLS quando disponível ({port})",
            EmailTransportSecurity.SslOnConnect => $"SSL/TLS direto ({port})",
            EmailTransportSecurity.None => $"SEM TLS (inseguro, {port})",
            _ => $"Automático pelo servidor ({port})",
        };
    }

    /// <summary>
    /// Valida o e-mail do remetente. Diferente de um regex "correto", aqui
    /// basta o formato que o SMTP aceita como caixa: exatamente um '@', parte
    /// local não vazia, domínio com rótulos válidos e um TLD de 2+ letras.
    /// </summary>
    public static bool IsValidAddress(string? address) => IsValidSenderAddress(address);

    /// <summary>
    /// Alias pedido pela UI/M5: mesmo teste de <see cref="IsValidAddress"/>,
    /// com o nome que descreve o uso (remetente do FromAddress).
    /// </summary>
    public static bool IsValidSenderAddress(string? address)
    {
        var value = TrimOrNull(address);
        if (value is null || value.Length > 320)
            return false;

        var at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@') || at == value.Length - 1)
            return false;

        var local = value[..at];
        var domain = value[(at + 1)..];

        if (local.Length > 64 || local.StartsWith('.') || local.EndsWith('.') || local.Contains(".."))
            return false;
        if (local.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or '<' or '>' or ',' or ';' or ':' or '\\' or '"'))
            return false;

        var labels = domain.Split('.');
        if (labels.Length < 2)
            return false;
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-'))
                return false;
            if (!label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                return false;
        }

        // TLD só de letras e com 2+ caracteres ("user@host.1" não é e-mail).
        var tld = labels[^1];
        return tld.Length >= 2 && tld.All(char.IsAsciiLetter);
    }

    /// <summary>
    /// Converte o CSV de destinatários de teste em lista limpa: separa por
    /// vírgula/ponto-e-vírgula/quebra de linha, apara, remove vazios, remove
    /// duplicados (case-insensitive) e descarta o que não for e-mail válido.
    ///
    /// Descartar em silêncio é proposital: o campo é "melhor esforço" do
    /// operador e uma entrada inválida não pode impedir o redirecionamento dos
    /// OUTROS destinatários — mas o console deve mostrar a lista efetiva (é o
    /// que esta função devolve) para ele ver o que foi ignorado.
    /// </summary>
    public static IReadOnlyList<string> TestRecipients(string? csv) =>
        NormalizeRecipients(csv);

    /// <summary>Mesma coisa que <see cref="TestRecipients"/>, com o nome do contrato do M2.</summary>
    public static IReadOnlyList<string> NormalizeRecipients(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (var raw in csv.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = TrimOrNull(raw);
            if (candidate is null || !IsValidAddress(candidate))
                continue;
            if (seen.Add(candidate))
                result.Add(candidate);
            if (result.Count >= MaximumTestRecipients)
                break;
        }

        return result;
    }

    /// <summary>Lista de destinatários de teste em CSV (para gravar na coluna varchar).</summary>
    public static string JoinRecipients(string? csv) => string.Join(",", NormalizeRecipients(csv));

    /// <summary>
    /// Normaliza o rate limit de envio por minuto: qualquer valor &lt;= 0 vira 0,
    /// que significa <b>sem limite</b> (decisão explícita do operador; o teto
    /// efetivo continua sendo o do próprio SMTP). Valores acima do teto são
    /// aparados em vez de descartados.
    /// </summary>
    public static int NormalizeRateLimit(int perMinute)
    {
        if (perMinute <= 0)
            return 0;

        return Math.Min(perMinute, MaximumRateLimitPerMinute);
    }

    /// <summary>
    /// Serializa o BLOB para PERSISTÊNCIA já sem segredos.
    ///
    /// Por que a limpeza vive aqui e não em quem chama: o GET de configuração do
    /// servidor projeta a ENTIDADE inteira para o browser e o export/import copia
    /// o blob como está. Se a senha entrasse no JSONB, ela vazaria por esses dois
    /// caminhos (e em qualquer log de blob). Os segredos moram nas colunas
    /// <c>email_password_encrypted</c>/<c>email_api_token_encrypted</c>, cifradas.
    /// Centralizar a regra num único helper evita depender de memória do chamador.
    /// </summary>
    public static string ToPersistedJson(EmailSettings? settings) =>
        JsonSerializer.Serialize((settings ?? EmailSettings.Default) with { Password = null, ApiToken = null }, SerializerOptions);

    /// <summary>
    /// Lê o BLOB persistido. JSON nulo/vazio/corrompido devolve os defaults em
    /// vez de estourar: um blob malformado no banco não pode derrubar a
    /// resolução de configuração inteira (o validador é quem aponta o problema).
    /// </summary>
    public static EmailSettings FromPersistedJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return EmailSettings.Default;

        try
        {
            return JsonSerializer.Deserialize<EmailSettings>(json, SerializerOptions) ?? EmailSettings.Default;
        }
        catch (JsonException)
        {
            return EmailSettings.Default;
        }
    }

    /// <summary>
    /// Converte o texto persistido em <see cref="EmailSettingsOverride"/> (o
    /// blob de Cliente/Site só traz o que foi sobrescrito). JSON inválido
    /// devolve null = herda tudo.
    /// </summary>
    public static EmailSettingsOverride? OverrideFromPersistedJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<EmailSettingsOverride>(json, SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Serializa o override de Cliente/Site (também sem segredos).</summary>
    public static string ToPersistedJson(EmailSettingsOverride? settings) =>
        JsonSerializer.Serialize((settings ?? new EmailSettingsOverride()) with { Password = null, ApiToken = null }, SerializerOptions);

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
