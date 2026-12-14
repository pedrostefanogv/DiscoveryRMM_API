using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Discovery.Infrastructure.Repositories;

public class ServerConfigurationRepository : IServerConfigurationRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string CacheKey = "config:server:singleton:v2";
    private const int CacheTtlSeconds = 300;

    private sealed record CachedServerConfiguration(
        ServerConfiguration Config,
        string? EmailUsernameEncrypted,
        string? EmailPasswordEncrypted,
        string? EmailApiTokenEncrypted,
        bool NatsUseScopedSubjects);

    private readonly DiscoveryDbContext _db;
    private readonly IRedisService _redisService;
    private readonly IConfiguration _configuration;

    public ServerConfigurationRepository(DiscoveryDbContext db, IRedisService redisService, IConfiguration configuration)
    {
        _db = db;
        _redisService = redisService;
        _configuration = configuration;
    }

    public async Task<ServerConfiguration?> GetAsync()
    {
        var cached = await _redisService.GetAsync(CacheKey);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<CachedServerConfiguration>(cached, JsonOptions);
                if (envelope?.Config is not null)
                {
                    envelope.Config.EmailUsernameEncrypted = envelope.EmailUsernameEncrypted;
                    envelope.Config.EmailPasswordEncrypted = envelope.EmailPasswordEncrypted;
                    envelope.Config.EmailApiTokenEncrypted = envelope.EmailApiTokenEncrypted;
                    envelope.Config.NatsUseScopedSubjects = envelope.NatsUseScopedSubjects;
                    return envelope.Config;
                }
            }
            catch (JsonException)
            {
                await _redisService.DeleteAsync(CacheKey);
            }
        }

        var config = await _db.ServerConfigurations
            .AsNoTracking()
            .OrderBy(config => config.CreatedAt)
            .FirstOrDefaultAsync();

        if (config is not null)
            await CacheAsync(config);

        return config;
    }

    public async Task<ServerConfiguration> GetOrCreateDefaultAsync()
    {
        var existing = await GetAsync();
        if (existing is not null) return existing;

        var config = new ServerConfiguration { Id = IdGenerator.NewId() };
        ApplyNatsEnvironmentDefaults(config);
        _db.ServerConfigurations.Add(config);
        await _db.SaveChangesAsync();
        await CacheAsync(config);
        return config;
    }

    /// <summary>
    /// Semeia os campos de NATS a partir da configuração de ambiente do servidor
    /// (chaves Nats__*, escritas pelo instalador em /etc/discovery-api/discovery.env)
    /// na PRIMEIRA criação da linha de configuração.
    ///
    /// Sem isso, uma instalação nova subia com NatsServerHostExternal e
    /// NatsWebSocketExternalUrl vazios: os viewers do portal recebiam
    /// natsWsUrl = null e não abriam o WebSocket do NATS ("Conectando ao agent...
    /// aguardando NATS"), mesmo com o host externo informado no instalador.
    /// Quando a URL WSS não vier explícita, ela é derivada do host externo
    /// (o mesmo nginx do portal publica o NATS em /nats/ no mesmo host).
    /// Linhas já existentes NÃO são tocadas — o painel continua sendo a fonte
    /// de verdade depois da primeira gravação.
    /// </summary>
    private void ApplyNatsEnvironmentDefaults(ServerConfiguration config)
    {
        var nats = _configuration.GetSection("Nats");

        var externalHost = nats["ServerHostExternal"]?.Trim();
        if (!string.IsNullOrWhiteSpace(externalHost))
            config.NatsServerHostExternal = externalHost;

        var internalHost = nats["ServerHostInternal"]?.Trim();
        if (!string.IsNullOrWhiteSpace(internalHost))
            config.NatsServerHostInternal = internalHost;

        if (bool.TryParse(nats["UseWssExternal"], out var useWssExternal))
            config.NatsUseWssExternal = useWssExternal;

        var wsExternalUrl = nats["WebSocketExternalUrl"]?.Trim();
        if (string.IsNullOrWhiteSpace(wsExternalUrl)
            && config.NatsUseWssExternal
            && !string.IsNullOrWhiteSpace(config.NatsServerHostExternal))
        {
            wsExternalUrl = $"wss://{config.NatsServerHostExternal.Trim().TrimEnd('/')}/nats/";
        }

        if (!string.IsNullOrWhiteSpace(wsExternalUrl))
            config.NatsWebSocketExternalUrl = wsExternalUrl;
    }

    public async Task UpdateAsync(ServerConfiguration config)
    {
        config.UpdatedAt = DateTime.UtcNow;
        _db.ServerConfigurations.Update(config);
        await _db.SaveChangesAsync();
        await CacheAsync(config);
    }

    public async Task<bool> ExistsAsync()
    {
        return await _db.ServerConfigurations.AsNoTracking().AnyAsync();
    }

    private async Task CacheAsync(ServerConfiguration config)
    {
        var envelope = new CachedServerConfiguration(
            config,
            config.EmailUsernameEncrypted,
            config.EmailPasswordEncrypted,
            config.EmailApiTokenEncrypted,
            config.NatsUseScopedSubjects);
        var payload = JsonSerializer.Serialize(envelope, JsonOptions);
        await _redisService.SetAsync(CacheKey, payload, CacheTtlSeconds);
    }
}
