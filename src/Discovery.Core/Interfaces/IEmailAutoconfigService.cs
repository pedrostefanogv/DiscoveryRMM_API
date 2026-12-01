using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Descoberta automática do servidor de e-mail a partir de um endereço.
///
/// Esta interface é o contrato CONGELADO do módulo M3 (seção 5 do
/// docs_planejamento/PLANO_EMAIL_SMTP_CONTRATO.md). Quem consome é a API (M5),
/// que expõe o resultado no console antes de o operador salvar a configuração.
///
/// Invariantes que qualquer implementação precisa respeitar:
/// <list type="bullet">
/// <item>NUNCA lança: falha de rede, DNS quebrado, XML inválido e até
/// cancelamento viram <see cref="EmailAutoconfigResult.Found"/>=false com o
/// motivo em <see cref="EmailAutoconfigResult.Error"/> e cada tentativa
/// registrada em <see cref="EmailAutoconfigResult.Steps"/>.</item>
/// <item>NUNCA envia credenciais para host nenhum — a descoberta só faz
/// consultas públicas (DNS/HTTP) e valida o certificado do candidato.</item>
/// <item>NUNCA devolve um <see cref="EmailSettings"/> cujo TLS não tenha sido
/// validado pelo repositório de certificados do sistema.</item>
/// </list>
/// </summary>
public interface IEmailAutoconfigService
{
    /// <summary>
    /// Tenta descobrir host/porta/segurança de SMTP para o endereço informado,
    /// na ordem do contrato: tabela estática de provedores → DNS MX → DNS SRV
    /// (RFC 6186/8314) → Thunderbird autoconfig → Microsoft Autodiscover →
    /// heurística smtp./mail. com validação TCP real.
    /// </summary>
    /// <param name="emailAddress">
    /// Endereço do operador. Só o DOMÍNIO é usado — a parte local nunca sai do
    /// processo nem aparece em log. Endereço inválido encerra sem consultar nada.
    /// </param>
    /// <param name="ct">
    /// Cancelamento propagado até socket/HTTP. Há também um orçamento total
    /// (EmailOptions.AutoconfigTotalTimeoutSeconds) além deste token: quem
    /// chama não deveria precisar cronometrar a descoberta.
    /// </param>
    Task<EmailAutoconfigResult> DetectAsync(string emailAddress, CancellationToken ct = default);
}

/// <summary>
/// Resultado da descoberta.
/// </summary>
/// <param name="Found">
/// true apenas quando <paramref name="Suggested"/> traz host e porta utilizáveis
/// E o TLS do candidato foi validado. Um candidato sem TLS válido não é
/// "encontrado": é uma tentativa reprovada que aparece em <paramref name="Steps"/>.
/// </param>
/// <param name="Suggested">
/// Configuração SUGERIDA (nunca persistida por esta camada). Vem com
/// Provider/DetectionSource/DetectedAtUtc preenchidos para a UI mostrar de onde
/// saiu a sugestão. Nunca contém senha nem token: a descoberta não autentica.
/// </param>
/// <param name="Steps">
/// Trilha completa do que foi tentado, na ORDEM em que foi tentado — é o que a
/// UI mostra para o operador entender por que a detecção falhou (ou demorou).
/// </param>
/// <param name="Provider">Rótulo do provedor reconhecido ("Gmail", "Microsoft 365", ...).</param>
/// <param name="Error">
/// Motivo legível quando <paramref name="Found"/> é false. Null no sucesso.
/// Mensagem em pt-BR, já sanitizada (sem eco de credenciais nem de resposta
/// bruta de servidor).
/// </param>
public sealed record EmailAutoconfigResult(
    bool Found,
    EmailSettings? Suggested,
    IReadOnlyList<EmailAutoconfigStep> Steps,
    string? Provider,
    string? Error)
{
    /// <summary>
    /// Resultado negativo com os passos já percorridos. Existe para os pontos de
    /// saída do serviço não repetirem a montagem do record (e não esquecerem o
    /// <c>Steps</c>, que é justamente o que a UI precisa mostrar).
    /// </summary>
    public static EmailAutoconfigResult NotFound(
        IReadOnlyList<EmailAutoconfigStep> steps,
        string error,
        string? provider = null) => new(false, null, steps, provider, error);
}

/// <summary>
/// Uma tentativa da descoberta, para exibição na UI.
/// </summary>
/// <param name="Name">
/// Identificador estável do passo em kebab-case ("known-provider", "dns-mx",
/// "dns-srv", "thunderbird-autoconfig", "microsoft-autodiscover",
/// "smtp-probe"). É rótulo, não texto de tela — o texto é o Detail.
/// </param>
/// <param name="Success">Se o passo produziu um candidato ACEITO.</param>
/// <param name="Detail">
/// Texto legível em pt-BR do que aconteceu, inclusive quando falhou ("nenhum
/// registro MX publicado", "certificado inválido para smtp.x.com: ...").
/// </param>
/// <param name="ElapsedMs">Duração do passo em milissegundos (para a UI mostrar o que custou tempo).</param>
public sealed record EmailAutoconfigStep(string Name, bool Success, string Detail, int ElapsedMs);
