using System.Text.Json;
using System.Text.Json.Serialization;
using Discovery.Core.Interfaces;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Cache Redis do resultado da descoberta automática de servidor de e-mail.
///
/// Por que existe: cada DetectAsync pode gastar DNS + 3 requisições HTTP + até
/// 9 conexões TCP com handshake TLS — o orçamento inteiro (12s) no pior caso.
/// A tela de configuração chama isso a cada tecla/digitação de e-mail e depois
/// no "testar" seguinte; sem cache, o operador paga a latência toda vez e o
/// provedor dele recebe tráfego de sonda repetido.
///
/// Política de TTL (assimétrica de propósito):
/// <list type="bullet">
/// <item><b>Sucesso → 24h.</b> Configuração de saída de provedor não muda de
/// hora em hora; 24h mantém o caminho rápido sem congelar uma mudança real por
/// muito tempo.</item>
/// <item><b>Fracasso → 5 min.</b> Falha pode ser transitória (Wi-Fi caindo,
/// DNS do cliente fora, servidor do provedor reiniciando). Guardar por 24h
/// transformaria um blip em "detecção não funciona" pelo resto do dia; 5 min
/// evita martelar a rede enquanto isso.</item>
/// </list>
///
/// O cache NUNCA guarda senha/token (a descoberta não os produz) e falha em
/// SILÊNCIO: Redis fora do ar não pode impedir a descoberta — só a torna mais
/// lenta. Por isso toda operação aqui é best-effort e captura exceção.
/// </summary>
public sealed class EmailAutoconfigCache
{
    /// <summary>Prefixo das chaves. O domínio normalizado entra no fim.</summary>
    public const string KeyPrefix = "email:autoconfig:";

    /// <summary>TTL do resultado bem-sucedido (24h).</summary>
    public const int SuccessTtlSeconds = 24 * 60 * 60;

    /// <summary>TTL do resultado negativo (5 min).</summary>
    public const int FailureTtlSeconds = 5 * 60;

    /// <summary>
    /// Teto do JSON aceito na leitura. O que está no Redis é nosso, mas um
    /// payload gigante (chave envenenada por outro processo, Redis compartilhado
    /// entre ambientes) viraria alocação de memória no meio de um request.
    /// </summary>
    private const int MaxPayloadBytes = 64 * 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        // Mesma política do EmailSettingsCatalog: camelCase e sem campos nulos,
        // para o cache não carregar "Password": null e sugerir que existe segredo.
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IRedisService _redis;

    public EmailAutoconfigCache(IRedisService redis) => _redis = redis;

    /// <summary>Chave do domínio. Domínio já normalizado (minúsculo, sem ponto final).</summary>
    public static string BuildKey(string domain) => KeyPrefix + domain.Trim().ToLowerInvariant();

    /// <summary>
    /// Lê o resultado guardado. Devolve null quando não há entrada, quando o
    /// JSON não desserializa ou quando o Redis está indisponível — nos três
    /// casos o chamador simplesmente refaz a descoberta.
    /// </summary>
    public async Task<CachedAutoconfig?> GetAsync(string domain, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return null;

        try
        {
            ct.ThrowIfCancellationRequested();

            var payload = await _redis.GetAsync(BuildKey(domain));
            if (string.IsNullOrWhiteSpace(payload) || payload.Length > MaxPayloadBytes)
                return null;

            ct.ThrowIfCancellationRequested();

            return JsonSerializer.Deserialize<CachedAutoconfig>(payload, SerializerOptions);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Cache é otimização, não fonte de verdade: qualquer problema aqui
            // vira "miss" e a descoberta segue.
            return null;
        }
    }

    /// <summary>
    /// Grava o resultado. O TTL é escolhido pela própria entrada (o serviço não
    /// precisa lembrar da regra 24h/5min).
    /// </summary>
    public async Task SetAsync(string domain, CachedAutoconfig entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (string.IsNullOrWhiteSpace(domain))
            return;

        try
        {
            ct.ThrowIfCancellationRequested();

            var ttl = entry.Found ? SuccessTtlSeconds : FailureTtlSeconds;
            var payload = JsonSerializer.Serialize(entry, SerializerOptions);

            ct.ThrowIfCancellationRequested();

            await _redis.SetAsync(BuildKey(domain), payload, ttl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Idem GetAsync: não gravar no cache não é motivo para falhar a
            // detecção que já foi concluída.
        }
    }

    /// <summary>
    /// Entrada do cache. É um espelho do <c>EmailAutoconfigResult</c> porque o
    /// Core (onde o resultado vive) não pode referenciar Infrastructure e
    /// porque o cache não deve carregar o objeto de domínio inteiro — aqui só
    /// viajam host/porta/segurança/rótulos, nunca credencial.
    /// </summary>
    /// <param name="Found">Mesmo significado do resultado da descoberta.</param>
    /// <param name="Host">Host SMTP sugerido (null quando Found=false).</param>
    /// <param name="Port">Porta sugerida.</param>
    /// <param name="Security">Segurança sugerida, pelo nome do enum (legível e estável no JSON).</param>
    /// <param name="Provider">Rótulo do provedor.</param>
    /// <param name="DetectionSource">Como foi descoberto.</param>
    /// <param name="Error">Motivo, quando Found=false.</param>
    /// <param name="DetectedAtUtc">Quando a descoberta aconteceu (não quando foi lida do cache).</param>
    /// <param name="Steps">Trilha de passos preservada para a UI continuar mostrando o "porquê".</param>
    public sealed record CachedAutoconfig(
        bool Found,
        string? Host,
        int Port,
        string? Security,
        string? Provider,
        string? DetectionSource,
        string? Error,
        DateTimeOffset DetectedAtUtc,
        IReadOnlyList<EmailAutoconfigStep>? Steps);
}
