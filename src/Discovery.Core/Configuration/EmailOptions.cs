namespace Discovery.Core.Configuration;

/// <summary>
/// Opções do subsistema de envio de e-mail lidas de <c>appsettings.json</c>
/// (seção "Email"). São o PADRÃO DE PROCESSO, não a configuração de produto:
/// o que o operador edita no console vive no banco (server/client/site) e
/// sobrescreve estes valores via resolvedor de configuração.
///
/// Estão aqui (e não no banco) justamente o que é infraestrutura do host:
/// timeouts da descoberta automática e o diretório da caixa de saída em arquivo.
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>
    /// Permite o Autodiscover por HTTP simples (porta 80) durante a descoberta.
    /// Default false (fail-closed): o endpoint tradicional responde em http, mas
    /// aceitar texto claro por padrão exporia o endereço do operador a um
    /// observador de rede. Quem tem ambiente legado liga de propósito.
    /// </summary>
    public bool AllowPlainHttpAutodiscover { get; set; } = false;

    /// <summary>Orçamento TOTAL da descoberta automática (segundos).</summary>
    public int AutoconfigTotalTimeoutSeconds { get; set; } = 12;

    /// <summary>
    /// Orçamento de CADA etapa da descoberta (DNS MX, SRV, autoconfig, ...).
    /// Menor que o total porque uma etapa travada não pode consumir o orçamento
    /// das outras — sem isso, um único servidor lento mataria a detecção inteira.
    /// </summary>
    public int AutoconfigStepTimeoutSeconds { get; set; } = 4;

    /// <summary>
    /// Raiz de conteúdo da aplicação (IWebHostEnvironment.ContentRootPath),
    /// preenchida por quem registra o Options. Fica aqui — e não num serviço
    /// separado — porque é só o que falta para <see cref="ResolveDropDirectory"/>
    /// transformar um caminho relativo do appsettings num caminho absoluto.
    /// Null (fora do host, ex.: testes) cai no diretório atual do processo.
    /// </summary>
    public string? ContentRoot { get; set; }

    /// <summary>
    /// Diretório da caixa de saída em arquivo (.eml): todo envio também é gravado
    /// ali para inspeção — é o "ver o que saiu" sem precisar de servidor SMTP.
    ///
    /// Aceita caminho ABSOLUTO ou RELATIVO (relativo resolve contra
    /// <see cref="ContentRoot"/>). Como a caixa de saída é sempre útil em
    /// desenvolvimento, null/vazio NÃO desliga o recurso: cai no default
    /// <c>&lt;ContentRoot&gt;/App_Data/email-drop</c>. Quem quer desligar zera
    /// <see cref="MaxDropFiles"/>.
    /// </summary>
    public string? DropDirectory { get; set; } = null;

    /// <summary>
    /// Teto de arquivos .eml mantidos no diretório de caixa de saída. Existe para
    /// o diretório não crescer sem limite num servidor que roda por meses com o
    /// modo de teste ligado (o default do produto); os mais antigos são removidos
    /// primeiro. <b>0 desliga a gravação</b> por completo.
    /// </summary>
    public int MaxDropFiles { get; set; } = 500;

    /// <summary>
    /// Resolve o diretório EFETIVO da caixa de saída em caminho absoluto.
    ///
    /// O default (<c>App_Data/email-drop</c>) existe porque a caixa de saída é o
    /// mecanismo de inspeção do modo de teste — que nasce LIGADO no produto. Se
    /// ela dependesse de alguém preencher uma configuração, o operador veria
    /// "e-mail enviado" sem ter para onde olhar.
    /// </summary>
    public string ResolveDropDirectory()
    {
        var configured = DropDirectory?.Trim();
        if (!string.IsNullOrEmpty(configured))
        {
            // Caminho já absoluto é usado como veio (não faz sentido combinar).
            if (Path.IsPathRooted(configured))
                return configured;

            // Relativo: resolve contra a raiz de conteúdo. Sem ela (testes),
            // contra o diretório atual — que no ASP.NET Core É a raiz de conteúdo
            // por padrão, então o fallback não muda o comportamento do host.
            var root = string.IsNullOrWhiteSpace(ContentRoot)
                ? Directory.GetCurrentDirectory()
                : ContentRoot!;
            return Path.GetFullPath(Path.Combine(root, configured));
        }

        return Path.Combine(
            string.IsNullOrWhiteSpace(ContentRoot) ? Directory.GetCurrentDirectory() : ContentRoot!,
            "App_Data",
            "email-drop");
    }

    /// <summary>Timeout de conexão TCP com o servidor SMTP (segundos).</summary>
    public int SmtpConnectTimeoutSeconds { get; set; } = 30;
}
