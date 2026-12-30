using System.Globalization;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>Veredito do rate limiter.</summary>
/// <param name="Allowed">Se o envio pode prosseguir.</param>
/// <param name="Count">Quantos envios já foram contados nesta janela (inclui este).</param>
/// <param name="Limit">Limite configurado para a janela.</param>
/// <param name="Backend">Backend que contou ("redis" / "memory" / "none").</param>
/// <param name="FailClosed">True quando a contagem não pôde ser confirmada e o envio foi negado por precaução.</param>
public sealed record EmailRateLimitDecision(bool Allowed, long Count, int Limit, string Backend, bool FailClosed);

/// <summary>
/// Limitador de envio por minuto, com chave por ESCOPO e por MINUTO.
///
/// Por que a chave inclui o minuto (<c>email:rl:&lt;scope&gt;:&lt;yyyyMMddHHmm&gt;</c>):
/// é uma janela fixa de 1 minuto. A alternativa (contador único + TTL) exigiria
/// acertar o TTL restante a cada incremento e um erro de relógio entre nós do
/// Redis bastaria para a janela nunca expirar. Com o minuto NA CHAVE, a própria
/// expiração do Redis/MemoryCache é a virada da janela: mesmo que a expiração
/// falhe, a próxima chave é diferente e o contador volta a zero sozinho.
///
/// FAIL-CLOSED (contrato seção 7): se o backend de contagem falhar, NEGAMOS o
/// envio. Rate limit que "abre quando dá erro" é o mesmo que não ter rate limit
/// — justamente quando o sistema está instável é que a proteção importa.
/// </summary>
public sealed class EmailRateLimiter
{
    /// <summary>Prefixo das chaves. Mantido igual ao do contrato para inspeção no Redis.</summary>
    public const string KeyPrefix = "email:rl";

    /// <summary>Teto defensivo: acima disso é configuração absurda, não limite real.</summary>
    private const int MaxSupportedLimit = 10_000;

    private readonly IRedisService? _redis;
    private readonly IMemoryCache _cache;
    private readonly ILogger<EmailRateLimiter> _logger;

    public EmailRateLimiter(IMemoryCache cache, ILogger<EmailRateLimiter> logger, IRedisService? redis = null)
    {
        _cache = cache;
        _logger = logger;
        _redis = redis;
    }

    /// <summary>
    /// Monta a chave do contador. Formato congelado:
    /// <c>email:rl:&lt;scope&gt;:&lt;yyyyMMddHHmm&gt;</c>.
    /// O escopo é normalizado (minúsculo, sem espaços) para que "Server" e
    /// "server" não virem duas cotas diferentes.
    /// </summary>
    public static string BuildKey(string? scopeKey, DateTimeOffset nowUtc)
    {
        var scope = string.IsNullOrWhiteSpace(scopeKey) ? "global" : scopeKey.Trim().ToLowerInvariant();
        // Evita que um escopo com ':' ou espaço polua o namespace das chaves.
        scope = scope.Replace(' ', '-').Replace(':', '-');
        var minute = nowUtc.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
        return $"{KeyPrefix}:{scope}:{minute}";
    }

    /// <summary>
    /// Conta mais um envio e diz se ele pode prosseguir.
    /// <paramref name="limitPerMinute"/> &lt;= 0 significa "sem limite" (decisão
    /// explícita do operador) e não consome backend nenhum.
    /// </summary>
    public async Task<EmailRateLimitDecision> TryAcquireAsync(
        string? scopeKey,
        int limitPerMinute,
        CancellationToken ct = default)
    {
        // Sem limite configurado: passa sem tocar em backend. Não é fail-open
        // acidental, é a semântica declarada de NormalizeRateLimit(<=0).
        if (limitPerMinute <= 0)
            return new EmailRateLimitDecision(true, 0, 0, "none", false);

        var limit = Math.Min(limitPerMinute, MaxSupportedLimit);
        var now = DateTimeOffset.UtcNow;
        var key = BuildKey(scopeKey, now);

        // Redis primeiro (contador compartilhado entre instâncias da API).
        if (_redis is { IsConnected: true })
        {
            try
            {
                var count = await _redis.IncrementAsync(key).ConfigureAwait(false);

                // Só define a expiração na PRIMEIRA contagem da janela: redefinir
                // a cada incremento estenderia a janela indefinidamente sob carga.
                if (count == 1)
                    await _redis.SetExpiryAsync(key, SecondsUntilNextMinute(now)).ConfigureAwait(false);

                if (count > limit)
                {
                    _logger.LogWarning(
                        "Rate limit de e-mail atingido (escopo={Scope}, janela={Key}, contagem={Count}, limite={Limit}). Envio negado.",
                        scopeKey, key, count, limit);
                    return new EmailRateLimitDecision(false, count, limit, "redis", false);
                }

                return new EmailRateLimitDecision(true, count, limit, "redis", false);
            }
            catch (Exception ex)
            {
                // Backend caiu no meio: NÃO caímos para memória silenciosamente,
                // porque num cluster isso daria a cada instância sua própria cota
                // (multiplicando o limite real). Negamos e registramos.
                _logger.LogWarning(ex,
                    "Falha ao contar o rate limit de e-mail no Redis (escopo={Scope}). Envio NEGADO por precaução (fail-closed).",
                    scopeKey);
                return new EmailRateLimitDecision(false, 0, limit, "redis", true);
            }
        }

        // Fallback em memória: processo único, sem Redis configurado.
        try
        {
            var count = _cache.GetOrCreate(key, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(SecondsUntilNextMinute(now));
                entry.Size = 1;
                return 0L;
            });
            count++;
            _cache.Set(key, count, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(SecondsUntilNextMinute(now)),
                Size = 1
            });

            if (count > limit)
            {
                _logger.LogWarning(
                    "Rate limit de e-mail atingido em memória (escopo={Scope}, janela={Key}, contagem={Count}, limite={Limit}). Envio negado.",
                    scopeKey, key, count, limit);
                return new EmailRateLimitDecision(false, count, limit, "memory", false);
            }

            return new EmailRateLimitDecision(true, count, limit, "memory", false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Falha ao contar o rate limit de e-mail em memória (escopo={Scope}). Envio NEGADO por precaução (fail-closed).",
                scopeKey);
            return new EmailRateLimitDecision(false, 0, limit, "memory", true);
        }
    }

    /// <summary>
    /// Segundos até a virada do minuto UTC. Garante pelo menos 1s para que a
    /// chave nunca nasça já expirada (o que zeraria o contador dentro da janela).
    /// </summary>
    internal static int SecondsUntilNextMinute(DateTimeOffset nowUtc)
    {
        var seconds = 60 - nowUtc.UtcDateTime.Second;
        return seconds < 1 ? 1 : seconds;
    }
}
