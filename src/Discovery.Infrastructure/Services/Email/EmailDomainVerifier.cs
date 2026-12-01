using DnsClient;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Verifica a configuração de DNS do domínio remetente: SPF, DKIM e DMARC.
///
/// Isto é DIAGNÓSTICO de entregabilidade, não pré-requisito de envio: o SMTP
/// entrega sem nenhum desses registros (só cai em spam). Por isso o resultado é
/// sempre 200 com achados + avisos, nunca um erro que bloqueie a tela.
///
/// Consulta apenas TXT públicos — nenhuma credencial sai daqui, e o domínio
/// consultado é o do REMETENTE (informação que o operador já digita na tela).
/// </summary>
public static class EmailDomainVerifier
{
    /// <summary>Seletores DKIM procurados quando o operador não informa um.</summary>
    private static readonly string[] DefaultSelectors = ["mail", "default", "smtp", "dkim", "google", "selector1", "selector2"];

    /// <summary>Achado de um registro, com o valor bruto para a tela exibir.</summary>
    public sealed record DnsFinding(bool Found, string? Value, string Detail);

    /// <summary>Resultado consolidado da verificação.</summary>
    public sealed record DomainVerificationResult(
        DnsFinding Spf,
        DnsFinding Dkim,
        DnsFinding Dmarc,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// Consulta SPF, DKIM e DMARC do domínio. Nunca lança: falha de DNS vira um
    /// achado não-encontrado com o motivo em <see cref="DnsFinding.Detail"/>.
    /// </summary>
    public static async Task<DomainVerificationResult> VerifyAsync(
        string? domain,
        string? selector,
        CancellationToken ct = default)
    {
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(domain))
        {
            var missing = new DnsFinding(false, null, "domínio não informado.");
            return new DomainVerificationResult(missing, missing, missing, warnings);
        }

        var normalized = domain.Trim().TrimEnd('.').ToLowerInvariant();

        // Timeout curto: a tela faz esta chamada de forma interativa e um resolvedor
        // lento deixaria o botão "Verificando..." por dezenas de segundos.
        var options = new LookupClientOptions
        {
            Timeout = TimeSpan.FromSeconds(4),
            Retries = 1,
            UseCache = true,
        };
        var client = new LookupClient(options);

        var spf = await LookupSpfAsync(client, normalized, ct).ConfigureAwait(false);
        var dmarc = await LookupDmarcAsync(client, normalized, ct).ConfigureAwait(false);
        var dkim = await LookupDkimAsync(client, normalized, selector, ct).ConfigureAwait(false);

        // Avisos de coerência: o registro existe mas tem defeito comum. Sem eles a
        // tela mostraria "encontrado" e o operador acharia que está tudo certo.
        if (spf.Found && spf.Value is not null)
        {
            var lookups = CountMechanisms(spf.Value);
            if (lookups > 10)
            {
                warnings.Add(
                    $"O SPF tem {lookups} consultas DNS; o limite do RFC 7208 é 10. " +
                    "Acima disso o SPF falha como 'permerror' e o e-mail vai para spam.");
            }

            if (spf.Value.Contains("+all", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("O SPF termina em '+all', que autoriza QUALQUER servidor a enviar pelo domínio. Use '~all' ou '-all'.");
            }
            else if (!spf.Value.Contains("all", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("O SPF não termina com 'all'; sem um mecanismo final o resultado é indefinido.");
            }
        }

        if (!spf.Found)
            warnings.Add("Sem registro SPF: muitos provedores classificam o e-mail como suspeito.");
        if (!dmarc.Found)
            warnings.Add("Sem registro DMARC: sem política, o provedor não sabe o que fazer quando o SPF/DKIM falha.");
        if (!dkim.Found)
            warnings.Add("Nenhum registro DKIM encontrado nos seletores comuns: a mensagem não será assinada.");

        return new DomainVerificationResult(spf, dkim, dmarc, warnings);
    }

    private static async Task<DnsFinding> LookupSpfAsync(LookupClient client, string domain, CancellationToken ct)
    {
        var txt = await SafeTxtLookupAsync(client, domain, ct).ConfigureAwait(false);
        var spf = txt.FirstOrDefault(record => record.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase));

        return spf is null
            ? new DnsFinding(false, null, $"nenhum registro SPF (TXT 'v=spf1') publicado em {domain}.")
            : new DnsFinding(true, spf, $"SPF encontrado em {domain}.");
    }

    private static async Task<DnsFinding> LookupDmarcAsync(LookupClient client, string domain, CancellationToken ct)
    {
        var dmarcDomain = $"_dmarc.{domain}";
        var txt = await SafeTxtLookupAsync(client, dmarcDomain, ct).ConfigureAwait(false);
        var dmarc = txt.FirstOrDefault(record => record.StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase));

        return dmarc is null
            ? new DnsFinding(false, null, $"nenhum registro DMARC publicado em {dmarcDomain}.")
            : new DnsFinding(true, dmarc, $"DMARC encontrado em {dmarcDomain}.");
    }

    /// <summary>
    /// Procura o registro DKIM. O seletor é a metade do nome que o operador
    /// escolhe no provedor dele — por isso tentamos o informado (ou os comuns) e
    /// paramos no primeiro que responde, em vez de exigir que ele descubra sozinho.
    /// </summary>
    private static async Task<DnsFinding> LookupDkimAsync(
        LookupClient client, string domain, string? selector, CancellationToken ct)
    {
        var candidates = string.IsNullOrWhiteSpace(selector)
            ? DefaultSelectors
            : [selector.Trim().ToLowerInvariant(), .. DefaultSelectors];

        var tried = new List<string>();

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = $"{candidate}._domainkey.{domain}";
            tried.Add(candidate);

            var txt = await SafeTxtLookupAsync(client, name, ct).ConfigureAwait(false);
            var dkim = txt.FirstOrDefault(record =>
                record.Contains("v=DKIM1", StringComparison.OrdinalIgnoreCase)
                || record.Contains("k=rsa", StringComparison.OrdinalIgnoreCase)
                || record.Contains("p=", StringComparison.OrdinalIgnoreCase));

            if (dkim is not null)
                return new DnsFinding(true, dkim, $"DKIM encontrado no seletor '{candidate}' ({name}).");
        }

        return new DnsFinding(
            false, null,
            $"nenhum registro DKIM nos seletores testados ({string.Join(", ", tried.Distinct())}). "
            + "Informe o seletor usado pelo seu provedor.");
    }

    /// <summary>
    /// TXT tolerante: NXDOMAIN, SERVFAIL e timeout devolvem lista vazia em vez de
    /// exceção. Um domínio sem registro é o caso NORMAL aqui (é justamente o que
    /// estamos verificando), não uma falha.
    /// </summary>
    private static async Task<IReadOnlyList<string>> SafeTxtLookupAsync(
        LookupClient client, string name, CancellationToken ct)
    {
        try
        {
            var response = await client.QueryAsync(name, QueryType.TXT, cancellationToken: ct).ConfigureAwait(false);

            return response.Answers.TxtRecords()
                .Select(record => string.Concat(record.Text))
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Conta as consultas DNS que o SPF exige (mecanismos com domínio + include).
    /// É a causa mais comum de SPF inválido em quem acumulou provedores.
    /// </summary>
    private static int CountMechanisms(string spf)
    {
        var count = 0;
        foreach (var token in spf.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var mechanism = token.TrimStart('+', '-', '~', '?');
            if (mechanism.StartsWith("include:", StringComparison.OrdinalIgnoreCase)
                || mechanism.StartsWith("a:", StringComparison.OrdinalIgnoreCase)
                || mechanism.StartsWith("mx:", StringComparison.OrdinalIgnoreCase)
                || mechanism.StartsWith("ptr:", StringComparison.OrdinalIgnoreCase)
                || mechanism.StartsWith("exists:", StringComparison.OrdinalIgnoreCase)
                || mechanism.StartsWith("redirect=", StringComparison.OrdinalIgnoreCase))
            {
                count++;
                continue;
            }

            // "a" e "mx" SEM argumento também consultam o domínio atual.
            if (mechanism.Equals("a", StringComparison.OrdinalIgnoreCase)
                || mechanism.Equals("mx", StringComparison.OrdinalIgnoreCase)
                || mechanism.Equals("ptr", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }
}
