using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.Interfaces;
using Microsoft.Extensions.Caching.Memory;

namespace Discovery.Api.Services;

/// <summary>
/// Armazena tickets opacos de uso único para bootstrap do Discovery Router no Redis
/// (multi-réplica) com fallback para IMemoryCache em nó único / testes.
/// </summary>
public sealed class RouterBootstrapService : IRouterBootstrapService
{
    public const int DefaultTtlSeconds = 60;
    private const string KeyPrefix = "router:bootstrap:";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IRedisService? _redisService;
    private readonly IMemoryCache _memoryCache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RouterBootstrapService> _logger;
    private readonly Lock _memoryLock = new();

    public RouterBootstrapService(
        IMemoryCache memoryCache,
        ILogger<RouterBootstrapService> logger,
        IRedisService? redisService = null,
        TimeProvider? timeProvider = null)
    {
        _memoryCache = memoryCache;
        _logger = logger;
        _redisService = redisService;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<RouterBootstrapIssueResult> IssueAsync(
        Guid userId,
        Guid agentId,
        Guid sessionId,
        string agentHostname,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (userId == Guid.Empty)
            throw new ArgumentException("UserId must not be empty.", nameof(userId));
        if (agentId == Guid.Empty)
            throw new ArgumentException("AgentId must not be empty.", nameof(agentId));
        if (sessionId == Guid.Empty)
            throw new ArgumentException("SessionId must not be empty.", nameof(sessionId));

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var expiresAtUtc = now.AddSeconds(DefaultTtlSeconds);
        var ticket = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var key = BuildStorageKey(ticket);
        var principal = new RouterBootstrapPrincipal(
            userId,
            agentId,
            sessionId,
            string.IsNullOrWhiteSpace(agentHostname) ? agentId.ToString("D") : agentHostname.Trim(),
            expiresAtUtc);

        if (_redisService is { IsConnected: true })
        {
            var payload = JsonSerializer.Serialize(principal, JsonOptions);
            await _redisService.SetAsync(key, payload, DefaultTtlSeconds);
        }
        else
        {
            lock (_memoryLock)
            {
                _memoryCache.Set(key, principal, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(DefaultTtlSeconds),
                    Size = 1
                });
            }
        }

        return new RouterBootstrapIssueResult(ticket, DefaultTtlSeconds, expiresAtUtc);
    }

    public async Task<RouterBootstrapPrincipal?> ConsumeAsync(
        string ticket,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(ticket))
            return null;

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var key = BuildStorageKey(ticket.Trim());

        if (_redisService is { IsConnected: true })
        {
            var raw = await _redisService.GetAsync(key);
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            RouterBootstrapPrincipal? principal;
            try
            {
                principal = JsonSerializer.Deserialize<RouterBootstrapPrincipal>(raw, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "RouterBootstrapService: payload inválido no Redis para ticket.");
                return null;
            }

            if (!IsValid(principal, now))
                return null;

            var claimed = await _redisService.SetIfNotExistsAsync($"{key}:used", "1", DefaultTtlSeconds + 5);
            if (!claimed)
                return null;

            await _redisService.DeleteAsync(key);
            return principal;
        }

        lock (_memoryLock)
        {
            if (!_memoryCache.TryGetValue<RouterBootstrapPrincipal>(key, out var principal))
                return null;

            if (!IsValid(principal, now))
            {
                if (principal is not null && principal.ExpiresAtUtc <= now)
                    _memoryCache.Remove(key);
                return null;
            }

            _memoryCache.Remove(key);
            return principal;
        }
    }

    private static bool IsValid(RouterBootstrapPrincipal? principal, DateTime nowUtc)
    {
        return principal is not null
            && principal.UserId != Guid.Empty
            && principal.AgentId != Guid.Empty
            && principal.SessionId != Guid.Empty
            && principal.ExpiresAtUtc > nowUtc;
    }

    private static string BuildStorageKey(string ticket)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(ticket));
        return KeyPrefix + Convert.ToHexStringLower(hash);
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
