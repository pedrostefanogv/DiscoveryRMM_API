using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Implementação de <see cref="IEmailDeliveryPolicy"/> que resolve a política do
/// escopo a partir da configuração herdável (EmailTestModeEnabled,
/// EmailTestRecipients, EmailRateLimitPerMinute).
///
/// Por que existe: o <see cref="EmailSenderRouter"/> precisa saber se redireciona
/// (modo de teste) e qual o teto de envios por minuto, mas não pode ler
/// configuração diretamente — assim ele continua testável sem banco. Esta classe
/// é a ponte: resolve o escopo via <see cref="IEmailSettingsResolver"/> e entrega
/// a política pronta.
///
/// ESCOPO SERVIDOR por padrão. É deliberado: o envio transacional da API
/// (recuperação de senha, OTP, alertas de plataforma) não tem tenant — quem
/// envia é o servidor, em nome da instalação. Consumidores que enviam POR escopo
/// (ex.: notificação de um cliente específico) devem resolver explicitamente por
/// <see cref="ForScopeAsync"/>, que devolve um objeto NOVO (não muta a instância
/// compartilhada do container — mutar aqui contaminaria o próximo consumidor do
/// mesmo escopo de DI).
///
/// A carga é PREGUIÇOSA e ASSÍNCRONA (<see cref="EnsureResolvedAsync"/>): a fábrica
/// do DI não faz I/O nenhum. Isso é deliberado — resolver "por baixo" com
/// GetAwaiter().GetResult() no thread do request arrisca deadlock, e mover a
/// resolução para dentro de um Task.Run arrisca algo pior: o provedor SCOPED é
/// capturado pela lambda e o DbContext (não thread-safe) passaria a ser usado em
/// outro thread. O roteador chama EnsureResolvedAsync no seu caminho assíncrono.
/// </summary>
public sealed class EmailDeliveryPolicyResolver : IEmailDeliveryPolicy
{
    private readonly Func<Task<ServerConfiguration>>? _loader;
    private readonly EmailDeliveryPolicy? _fixedPolicy;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private EmailDeliveryPolicy? _policy;

    /// <summary>
    /// Cria o resolvedor PREGUIÇOSO usado pelo DI: nenhum I/O acontece no
    /// construtor (e portanto nenhum bloqueio de thread no request). A primeira
    /// leitura de uma propriedade é que carrega a configuração — e como o
    /// roteador chama <see cref="EnsureResolvedAsync"/> no caminho assíncrono,
    /// na prática a carga acontece por await, uma única vez por request.
    /// </summary>
    public EmailDeliveryPolicyResolver(Func<Task<ServerConfiguration>> loader)
    {
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
    }

    /// <summary>Política de um escopo (cliente/site) já resolvida pela fábrica.</summary>
    public static EmailDeliveryPolicyResolver FromPolicy(EmailDeliveryPolicy policy) =>
        new(policy ?? throw new ArgumentNullException(nameof(policy)));

    /// <summary>Construtor de política já pronta (sem I/O). Não é o caminho do DI.</summary>
    private EmailDeliveryPolicyResolver(EmailDeliveryPolicy policy)
    {
        _fixedPolicy = policy;
        _policy = policy;
    }

    /// <summary>
    /// Garante que a política está carregada. IDEMPOTENTE e thread-safe (um
    /// request pode ter várias leituras; a chave só é lida uma vez).
    /// Nunca lança: configuração ilegível vira política de FALHA (test-mode
    /// ligado, lista vazia) — o roteador então BLOQUEIA o envio, que é o
    /// comportamento seguro quando não dá para saber a política.
    /// </summary>
    public async Task EnsureResolvedAsync(CancellationToken ct = default)
    {
        if (_policy is not null)
            return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_policy is not null)
                return;

            if (_loader is null || _fixedPolicy is not null)
            {
                _policy = _fixedPolicy ?? FailSafe("server");
                return;
            }

            try
            {
                var server = await _loader().ConfigureAwait(false);
                _policy = Build(server, null, null, "server");
            }
            catch
            {
                // Sem configuração confiável: FALHA FECHADO.
                _policy = FailSafe("server");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private EmailDeliveryPolicy Effective => _policy ?? FailSafe("server");

    public bool TestModeEnabled => Effective.TestModeEnabled;

    public IReadOnlyList<string> TestRecipients => Effective.TestRecipients;

    public int RateLimitPerMinute => Effective.RateLimitPerMinute;

    public string ScopeKey => Effective.ScopeKey;

    /// <summary>
    /// Monta a política de um escopo a partir das configurações JÁ CARREGADAS.
    /// Puro (sem I/O): quem chama é a fábrica do DI, que faz as leituras de banco
    /// e passa os objetos aqui — mantendo a regra de herança num lugar só,
    /// testável sem banco.
    /// </summary>
    public static EmailDeliveryPolicy Build(
        ServerConfiguration server,
        ClientConfiguration? client,
        SiteConfiguration? site,
        string scopeKey)
    {
        ArgumentNullException.ThrowIfNull(server);

        // Herança dura (site ?? cliente ?? servidor): um nível que definiu o
        // booleano manda — inclusive para DESLIGAR o modo de teste. Sem isso, um
        // cliente não conseguiria desligar o test-mode que nasce ligado.
        var testMode = site?.EmailTestModeEnabled
            ?? client?.EmailTestModeEnabled
            ?? server.EmailTestModeEnabled;

        var recipientsCsv = FirstNonEmpty(
            site?.EmailTestRecipients, client?.EmailTestRecipients, server.EmailTestRecipients);

        var rateLimit = site?.EmailRateLimitPerMinute
            ?? client?.EmailRateLimitPerMinute
            ?? server.EmailRateLimitPerMinute;

        return new EmailDeliveryPolicy(
            testMode,
            EmailSettingsCatalog.NormalizeRecipients(recipientsCsv),
            EmailSettingsCatalog.NormalizeRateLimit(rateLimit),
            string.IsNullOrWhiteSpace(scopeKey) ? "server" : scopeKey);
    }

    /// <summary>
    /// Política de FALHA (configuração ilegível): test-mode LIGADO e lista vazia.
    /// Mantém o comportamento de "nada sai para cliente real por acidente" mesmo
    /// com o banco indisponível — e com a lista vazia o roteador mantém o
    /// destinatário original, deixando o envio real ainda condicionado a
    /// EmailEnabled.
    /// </summary>
    public static EmailDeliveryPolicy FailSafe(string scopeKey) =>
        new(true, [], EmailSettingsCatalog.NormalizeRateLimit(30), scopeKey);

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
