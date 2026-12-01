using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Tabela ESTÁTICA de provedores conhecidos — o passo (a) da descoberta.
///
/// Por que existe: a imensa maioria dos endereços do mundo está em meia dúzia
/// de provedores cuja configuração de saída é pública e estável. Resolver isso
/// por tabela evita consulta de rede (rápido, funciona offline e não depende do
/// humor do DNS do cliente) e é o caminho mais confiável para Gmail/Outlook.
///
/// É classe <b>pura, sem I/O</b>, separada do serviço, exatamente para os testes
/// poderem cobrir a tabela inteira sem tocar a rede.
///
/// Regras de manutenção: só entra aqui provedor cuja configuração seja
/// DOCUMENTADA e estável. Configuração de provedor regional que muda sem aviso
/// entra pela cadeia (MX/SRV/autoconfig), que se adapta sozinha.
/// </summary>
public static class EmailKnownProviders
{
    /// <summary>Fonte de detecção usada nos passos vindos desta tabela.</summary>
    public const string DetectionSource = "known-provider";

    /// <summary>Fonte de detecção quando a tabela foi acionada por um registro MX.</summary>
    public const string MxDetectionSource = "mx";

    /// <summary>
    /// Um provedor conhecido: domínios que o identificam e a configuração de
    /// saída que deve ser sugerida.
    /// </summary>
    /// <param name="Name">Rótulo exibido ("Gmail", "Microsoft 365", ...).</param>
    /// <param name="Domains">Domínios exatos (parte após o '@'), em minúsculas.</param>
    /// <param name="Host">Host SMTP de saída.</param>
    /// <param name="Port">Porta de saída sugerida.</param>
    /// <param name="Security">Segurança sugerida (sempre TLS: nada aqui é texto claro).</param>
    /// <param name="MxSuffixes">
    /// Sufixos de registro MX que identificam o provedor em domínio PRÓPRIO
    /// (empresa que usa Google Workspace ou Microsoft 365 com o próprio nome).
    /// Casa por sufixo de rótulo, não por "ends with" cru — ver
    /// <see cref="MatchesMx"/>.
    /// </param>
    public sealed record KnownProvider(
        string Name,
        IReadOnlyList<string> Domains,
        string Host,
        int Port,
        EmailTransportSecurity Security,
        IReadOnlyList<string> MxSuffixes);

    /// <summary>
    /// Tabela propriamente dita. A ordem não importa (a busca é exata por
    /// domínio e por sufixo de MX), mas manter agrupado por família ajuda a
    /// revisão.
    /// </summary>
    public static IReadOnlyList<KnownProvider> Providers { get; } =
    [
        new("Gmail", ["gmail.com", "googlemail.com", "google.com"],
            "smtp.gmail.com", 587, EmailTransportSecurity.StartTls, ["google.com", "googlemail.com"]),

        new("Microsoft 365", ["outlook.com", "hotmail.com", "live.com", "msn.com", "outlook.com.br", "hotmail.com.br"],
            "smtp.office365.com", 587, EmailTransportSecurity.StartTls, ["outlook.com", "protection.outlook.com", "office365.com"]),

        new("Yahoo", ["yahoo.com", "yahoo.com.br", "ymail.com", "rocketmail.com", "yahoo.co.uk", "yahoo.es", "yahoo.com.mx", "yahoo.com.ar"],
            "smtp.mail.yahoo.com", 465, EmailTransportSecurity.SslOnConnect, ["yahoodns.net", "yahoo.com"]),

        // iCloud não publica MX próprio em todos os domínios (@icloud.com usa
        // mx01.mail.icloud.com); por isso a detecção por domínio é o caminho.
        new("iCloud", ["icloud.com", "me.com", "mac.com"],
            "smtp.mail.me.com", 587, EmailTransportSecurity.StartTls, ["mail.icloud.com", "icloud.com"]),

        new("Zoho", ["zoho.com", "zohomail.com", "zoho.com.br", "zohomail.com.br"],
            "smtp.zoho.com", 465, EmailTransportSecurity.SslOnConnect, ["zoho.com", "zoho.eu", "zohomail.com"]),

        // Proton Mail exige "Proton Mail Bridge" local (a senha do bridge é
        // gerada no app). Sugerimos o endereço convencional do bridge e o
        // Remark de <see cref="RequiresLocalBridge"/> avisa a UI.
        new("Proton Mail", ["proton.me", "protonmail.com", "pm.me"],
            "127.0.0.1", 1025, EmailTransportSecurity.StartTls, ["protonmail.ch", "proton.me", "protonmail.com"]),

        // UOL: smtps.uol.com.br na 587 com STARTTLS. É o exemplo de referência de
        // que o NOME do host (o "smtps" aqui) NÃO determina o TLS — quem manda é
        // a porta/atributo. A heurística do passo (f) nunca infere TLS pelo
        // prefixo por causa exatamente deste caso.
        new("UOL", ["uol.com.br", "uol.com", "bol.com.br", "bol.uol.com.br"],
            "smtps.uol.com.br", 587, EmailTransportSecurity.StartTls, ["uol.com.br"]),

        new("Terra", ["terra.com.br", "terra.com"],
            "smtp.terra.com.br", 587, EmailTransportSecurity.StartTls, ["terra.com.br"]),

        new("Globo Mail", ["globomail.com", "globo.com", "globomail.com.br"],
            "smtp.globo.com", 587, EmailTransportSecurity.StartTls, ["globo.com"]),

        new("KingHost", ["kinghost.net", "kinghost.com.br"],
            "smtp.kinghost.net", 587, EmailTransportSecurity.StartTls, ["kinghost.net"]),

        // Locaweb: 587 com STARTTLS é o padrão atual do painel deles. A 25 legada
        // fica de fora de propósito (porta bloqueada em quase toda rede).
        new("Locaweb", ["locaweb.com.br", "locaweb.net"],
            "email-ssl.com.br", 587, EmailTransportSecurity.StartTls, ["locaweb.com.br"]),

        new("Hostinger", ["hostinger.com", "hostinger.com.br"],
            "smtp.hostinger.com", 465, EmailTransportSecurity.SslOnConnect, ["hostinger.com"]),

        new("GoDaddy", ["godaddy.com", "secureserver.net"],
            "smtpout.secureserver.net", 465, EmailTransportSecurity.SslOnConnect, ["secureserver.net"]),

        // Registro.br é o registro de domínios .br, mas opera caixa de e-mail
        // própria (email.registro.br) — entra na tabela pelo mesmo motivo dos
        // outros: configuração documentada e estável.
        new("Registro.br", ["registro.br"],
            "smtp.registro.br", 587, EmailTransportSecurity.StartTls, []),
    ];

    /// <summary>
    /// Provedores que exigem software local para falar SMTP. Hoje só o Proton
    /// (Bridge). Fica marcado para a UI poder explicar por que o host sugerido é
    /// 127.0.0.1 — sem isso o operador leria a sugestão como erro de detecção.
    /// </summary>
    public static bool RequiresLocalBridge(KnownProvider provider) =>
        provider.Name == "Proton Mail";

    /// <summary>
    /// Procura o provedor pelo domínio EXATO do endereço (passo a).
    /// Devolve null quando o domínio não é de provedor conhecido — o serviço
    /// então segue para MX/SRV/autoconfig.
    /// </summary>
    public static KnownProvider? FindByDomain(string? domain)
    {
        var normalized = EmailSettingsCatalog.NormalizeHost(domain);
        if (normalized is null)
            return null;

        foreach (var provider in Providers)
        {
            foreach (var candidate in provider.Domains)
            {
                if (string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
                    return provider;
            }
        }

        return null;
    }

    /// <summary>
    /// Procura o provedor pelo registro MX (passo b): é assim que um domínio
    /// PRÓPRIO que usa Google Workspace/Microsoft 365 é reconhecido.
    /// </summary>
    /// <param name="mxHost">Host de um registro MX (ex.: "aspmx.l.google.com").</param>
    /// <param name="provider">Provedor casado, quando houver.</param>
    /// <param name="matchedSuffix">Sufixo que casou (para o detalhe legível do passo).</param>
    public static bool TryMatchMx(string? mxHost, out KnownProvider? provider, out string? matchedSuffix)
    {
        provider = null;
        matchedSuffix = null;

        var normalized = EmailSettingsCatalog.NormalizeHost(mxHost);
        if (normalized is null)
            return false;

        foreach (var candidate in Providers)
        {
            foreach (var suffix in candidate.MxSuffixes)
            {
                if (!MatchesMx(normalized, suffix))
                    continue;

                provider = candidate;
                matchedSuffix = suffix;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Casa host de MX com sufixo por RÓTULO, não por "ends with" cru.
    /// Sem isso, "notgoogle.com" casaria o sufixo "google.com" e um domínio
    /// qualquer seria anunciado como Google Workspace — chute que vira chamado
    /// de suporte ("o sistema detectou Google e é Outlook").
    /// </summary>
    public static bool MatchesMx(string mxHost, string suffix) =>
        mxHost.Equals(suffix, StringComparison.OrdinalIgnoreCase)
        || mxHost.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Monta o EmailSettings sugerido a partir do provedor conhecido.
    ///
    /// <paramref name="fromAddress"/> é reaproveitado como remetente sugerido
    /// (é o endereço que o operador acabou de digitar — o FromAddress quase
    /// sempre é o mesmo). NUNCA preenche usuário/senha: a descoberta não
    /// autentica e credencial sugerida viraria credencial errada salva.
    /// </summary>
    public static EmailSettings BuildSuggested(KnownProvider provider, string? fromAddress, string detectionSource)
    {
        ArgumentNullException.ThrowIfNull(provider);

        return EmailSettingsCatalog.Normalize(new EmailSettings
        {
            Host = provider.Host,
            Port = provider.Port,
            Security = provider.Security,
            FromAddress = fromAddress,
            Provider = provider.Name,
            DetectionSource = detectionSource,
            DetectedAtUtc = DateTimeOffset.UtcNow,
        });
    }
}
