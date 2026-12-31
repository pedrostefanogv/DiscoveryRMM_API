using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services.ObjectStorage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Factory para criar IObjectStorageService baseado no provider configurado em ServerConfiguration.
/// Permite trocar provedor apenas alterando BD - sem mudança de código.
/// 
/// Todos os provedores S3-compatíveis são resolvidos via SDK MinIO.
/// </summary>
public class ObjectStorageProviderFactory : IObjectStorageProviderFactory
{
    private const string CacheKey = "object-storage:service";
    private readonly SemaphoreSlim _cacheBuildLock = new(1, 1);
    private readonly IServerConfigurationRepository _serverConfigRepository;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ObjectStorageProviderFactory> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ISecretProtector _secretProtector;
    private readonly IOptions<ObjectStorageOptions> _objectStorageOptions;
    private readonly ObjectStorageTelemetry? _telemetry;

    public ObjectStorageProviderFactory(
        IServerConfigurationRepository serverConfigRepository,
        IMemoryCache cache,
        ILogger<ObjectStorageProviderFactory> logger,
        ILoggerFactory loggerFactory,
        ISecretProtector secretProtector,
        IOptions<ObjectStorageOptions> objectStorageOptions,
        ObjectStorageTelemetry? telemetry = null)
    {
        _serverConfigRepository = serverConfigRepository ?? throw new ArgumentNullException(nameof(serverConfigRepository));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
        _objectStorageOptions = objectStorageOptions ?? throw new ArgumentNullException(nameof(objectStorageOptions));
        _telemetry = telemetry;
    }

    /// <summary>
    /// Configuracao efetiva: exclusivamente o provedor S3 externo configurado
    /// em ServerConfiguration no banco. O modo interno (RustFS local) foi removido.
    /// </summary>
    private ObjectStorageSettings ResolveSettings(ServerConfiguration serverConfig)
    {
        if (serverConfig.ObjectStorageInternal || string.Equals(_objectStorageOptions.Value.Mode, "internal", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Modo interno (RustFS) foi descontinuado e e ignorado. Configure um provedor S3 externo em Configuracoes do Servidor.");
        }
        return ObjectStorageSettingsFromServerConfiguration(serverConfig);
    }

    /// <summary>
    /// Criar instância de storage service para o provider atualmente configurado.
    /// </summary>
    public IObjectStorageService CreateObjectStorageService()
        => new DeferredObjectStorageProvider(CreateObjectStorageServiceAsync());

    public async Task<IObjectStorageService> CreateObjectStorageServiceAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue<IObjectStorageService>(CacheKey, out var cachedService) && cachedService is not null)
            return cachedService;

        await _cacheBuildLock.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue<IObjectStorageService>(CacheKey, out cachedService) && cachedService is not null)
                return cachedService;

            var config = await _serverConfigRepository.GetAsync() ??
                await _serverConfigRepository.GetOrCreateDefaultAsync();
            var settings = ResolveSettings(config);
            var errors = settings.Validate();
            if (errors.Count > 0)
            {
                _logger.LogWarning(
                    "Object storage não está configurado. Operações de storage serão indisponíveis. Erros: {Errors}",
                    string.Join("; ", errors));
                var notConfigured = new NotConfiguredObjectStorageProvider(errors);
                _cache.Set(CacheKey, notConfigured, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15),
                    Size = 1
                });
                return notConfigured;
            }

            _logger.LogInformation("Creating ObjectStorageService using MinIO S3-compatible provider");
            var service = CreateMinioStorageService(settings);
            _cache.Set(CacheKey, service, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
                Size = 1
            });
            return service;
        }
        finally
        {
            _cacheBuildLock.Release();
        }
    }

    public void InvalidateCache()
    {
        _cache.Remove(CacheKey);
    }

    public async Task<ObjectStorageEffectiveSettings> ResolveEffectiveSettingsAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        var config = await _serverConfigRepository.GetOrCreateDefaultAsync();
        var settings = ResolveSettings(config);
        return new ObjectStorageEffectiveSettings(settings, InternalMode: false, settings.IsConfigured());
    }

    /// <summary>
    /// Validar se a configuração é válida para o provider S3 externo ativo.
    /// </summary>
    public async Task<List<string>> ValidateConfigurationAsync()
    {
        var config = await _serverConfigRepository.GetOrCreateDefaultAsync();
        var settings = ResolveSettings(config);
        return settings.Validate();
    }

    /// <summary>
    /// Testar conectividade com o storage usando as configurações atuais do servidor.
    /// </summary>
    public async Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        var config = await _serverConfigRepository.GetOrCreateDefaultAsync();
        var settings = ResolveSettings(config);
        var validationErrors = settings.Validate();

        if (validationErrors.Count > 0)
        {
            return new ObjectStorageTestResult(
                Success: false,
                ConfigurationValid: false,
                BucketReachable: false,
                Errors: validationErrors.ToArray(),
                LatencyMs: 0);
        }

        using var childLoggerScope = new MinioObjectStorageProvider(settings, _loggerFactory.CreateLogger<MinioObjectStorageProvider>());
        return await childLoggerScope.TestConnectionAsync(cancellationToken);
    }

    public async Task<ObjectStorageTestResult> TestDraftConnectionAsync(
        ObjectStorageDraftInput draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var current = await _serverConfigRepository.GetOrCreateDefaultAsync();
        // draft.Internal e aceito por compatibilidade de JSON e ignorado.
        var draftConfig = new ServerConfiguration
        {
            ObjectStorageInternal = false,
            ObjectStorageEndpoint = draft.Endpoint ?? current.ObjectStorageEndpoint,
            ObjectStorageBucketName = draft.BucketName ?? current.ObjectStorageBucketName,
            ObjectStorageRegion = draft.Region ?? current.ObjectStorageRegion,
            ObjectStorageAccessKey = draft.AccessKey ?? current.ObjectStorageAccessKey,
            ObjectStorageSecretKey = string.IsNullOrWhiteSpace(draft.SecretKey)
                ? current.ObjectStorageSecretKey
                : draft.SecretKey,
            ObjectStorageUrlTtlHours = draft.UrlTtlHours ?? current.ObjectStorageUrlTtlHours,
            ObjectStorageUsePathStyle = draft.UsePathStyle ?? current.ObjectStorageUsePathStyle,
            ObjectStorageSslVerify = draft.SslVerify ?? current.ObjectStorageSslVerify,
        };

        var settings = ResolveSettings(draftConfig);
        var validationErrors = settings.Validate();

        if (validationErrors.Count > 0)
        {
            return new ObjectStorageTestResult(
                Success: false,
                ConfigurationValid: false,
                BucketReachable: false,
                Errors: validationErrors.ToArray(),
                LatencyMs: 0);
        }

        using var service = new MinioObjectStorageProvider(settings, _loggerFactory.CreateLogger<MinioObjectStorageProvider>());
        return await service.TestConnectionAsync(cancellationToken);
    }

    /// <summary>
    /// Criar serviço S3-compatível via SDK MinIO, independente do provedor de nuvem.
    /// </summary>
    private IObjectStorageService CreateMinioStorageService(ObjectStorageSettings settings)
    {
        var childLogger = _loggerFactory.CreateLogger<MinioObjectStorageProvider>();
        var service = new MinioObjectStorageProvider(settings, childLogger);

        // Decorator de metricas PASSIVAS: nao faz nenhuma chamada adicional ao S3,
        // apenas mede as operacoes que a aplicacao ja executa.
        return _telemetry is null
            ? service
            : new InstrumentedObjectStorageProvider(service, _telemetry);
    }

    /// <summary>
    /// Converter ServerConfiguration para ObjectStorageSettings.
    /// Descriptografa a chave secreta se necessário.
    /// </summary>
    private ObjectStorageSettings ObjectStorageSettingsFromServerConfiguration(
        Discovery.Core.Entities.ServerConfiguration serverConfig)
    {

        var decryptedSecret = _secretProtector.UnprotectOrSelf(serverConfig.ObjectStorageSecretKey);
        return new ObjectStorageSettings
        {
            BucketName = serverConfig.ObjectStorageBucketName,
            Endpoint = serverConfig.ObjectStorageEndpoint,
            // Campo Região em branco é normal (R2/MinIO): resolver pelo endpoint.
            Region = ObjectStorageRegionResolver.Resolve(
                serverConfig.ObjectStorageRegion, serverConfig.ObjectStorageEndpoint),
            AccessKey = serverConfig.ObjectStorageAccessKey,
            SecretKey = decryptedSecret,
            UrlTtlHours = serverConfig.ObjectStorageUrlTtlHours,
            UsePathStyle = serverConfig.ObjectStorageUsePathStyle,
            SslVerify = serverConfig.ObjectStorageSslVerify
        };
    }
}

/// <summary>
/// Provider retornado quando o object storage não está configurado.
/// Todas as operações lançam InvalidOperationException com mensagem clara.
/// TestConnectionAsync retorna resultado estruturado sem lançar.
/// </summary>
file sealed class NotConfiguredObjectStorageProvider : IObjectStorageService
{
    private readonly string _reason;

    public NotConfiguredObjectStorageProvider(List<string> errors)
    {
        _reason = string.Join("; ", errors);
    }

    private ObjectStorageNotConfiguredException NotConfigured() =>
        new($"Object storage não está configurado e não pode ser usado. Configure o storage em Configurações > Servidor. Detalhes: {_reason}");

    public Task<StorageObject> UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<Stream> DownloadAsync(string objectKey, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task DownloadToAsync(string objectKey, Stream destination, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<string> GetPresignedDownloadUrlAsync(string objectKey, int ttlHours, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<string> GetPresignedDownloadUrlAsync(string objectKey, TimeSpan ttl, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<string> GetPresignedDownloadUrlAsync(string objectKey, TimeSpan ttl, string? downloadFileName, string? responseContentType = null, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<string> GetPresignedUploadUrlAsync(string objectKey, int ttlMinutes, string contentType, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<string> GetPresignedUploadUrlAsync(string objectKey, int ttlMinutes, string contentType, long? contentLengthBytes, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<StorageObject?> GetMetadataAsync(string objectKey, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<ObjectStorageListing> ListObjectsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<string> CreateMultipartUploadAsync(string objectKey, string contentType, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<string> GetPresignedUploadPartUrlAsync(string objectKey, string uploadId, int partNumber, int ttlMinutes, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task CompleteMultipartUploadAsync(string objectKey, string uploadId, IReadOnlyList<MultipartUploadPart> parts, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task AbortMultipartUploadAsync(string objectKey, string uploadId, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<IReadOnlyList<MultipartUploadPart>> ListMultipartUploadPartsAsync(string objectKey, string uploadId, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<IReadOnlyList<MultipartUploadSessionInfo>> ListMultipartUploadSessionsAsync(string? prefix, int maxSessions, CancellationToken cancellationToken = default)
        => throw NotConfigured();

    public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ObjectStorageTestResult(
            Success: false,
            ConfigurationValid: false,
            BucketReachable: false,
            Errors: [_reason],
            LatencyMs: 0));
}

file sealed class DeferredObjectStorageProvider : IObjectStorageService
{
    private readonly Task<IObjectStorageService> _innerTask;

    public DeferredObjectStorageProvider(Task<IObjectStorageService> innerTask)
    {
        _innerTask = innerTask;
    }

    private Task<IObjectStorageService> GetInnerAsync() => _innerTask;

    public async Task<StorageObject> UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).UploadAsync(objectKey, content, contentType, cancellationToken);

    public async Task<Stream> DownloadAsync(string objectKey, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).DownloadAsync(objectKey, cancellationToken);

    public async Task DownloadToAsync(string objectKey, Stream destination, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).DownloadToAsync(objectKey, destination, cancellationToken);

    public async Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).ExistsAsync(objectKey, cancellationToken);

    public async Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).DeleteAsync(objectKey, cancellationToken);

    public async Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).DeleteByPrefixAsync(prefix, cancellationToken);

    public async Task<string> GetPresignedDownloadUrlAsync(string objectKey, int ttlHours, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).GetPresignedDownloadUrlAsync(objectKey, ttlHours, cancellationToken);

    public async Task<string> GetPresignedDownloadUrlAsync(string objectKey, TimeSpan ttl, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).GetPresignedDownloadUrlAsync(objectKey, ttl, cancellationToken);

    public async Task<string> GetPresignedDownloadUrlAsync(string objectKey, TimeSpan ttl, string? downloadFileName, string? responseContentType = null, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).GetPresignedDownloadUrlAsync(objectKey, ttl, downloadFileName, responseContentType, cancellationToken);

    public async Task<string> GetPresignedUploadUrlAsync(string objectKey, int ttlMinutes, string contentType, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).GetPresignedUploadUrlAsync(objectKey, ttlMinutes, contentType, cancellationToken);

    public async Task<string> GetPresignedUploadUrlAsync(string objectKey, int ttlMinutes, string contentType, long? contentLengthBytes, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).GetPresignedUploadUrlAsync(objectKey, ttlMinutes, contentType, contentLengthBytes, cancellationToken);

    public async Task<StorageObject?> GetMetadataAsync(string objectKey, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).GetMetadataAsync(objectKey, cancellationToken);

    public async Task<ObjectStorageListing> ListObjectsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).ListObjectsAsync(prefix, maxObjects, cancellationToken);

    public async Task<string> CreateMultipartUploadAsync(string objectKey, string contentType, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).CreateMultipartUploadAsync(objectKey, contentType, cancellationToken);

    public async Task<string> GetPresignedUploadPartUrlAsync(string objectKey, string uploadId, int partNumber, int ttlMinutes, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).GetPresignedUploadPartUrlAsync(objectKey, uploadId, partNumber, ttlMinutes, cancellationToken);

    public async Task CompleteMultipartUploadAsync(string objectKey, string uploadId, IReadOnlyList<MultipartUploadPart> parts, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).CompleteMultipartUploadAsync(objectKey, uploadId, parts, cancellationToken);

    public async Task AbortMultipartUploadAsync(string objectKey, string uploadId, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).AbortMultipartUploadAsync(objectKey, uploadId, cancellationToken);

    public async Task<IReadOnlyList<MultipartUploadPart>> ListMultipartUploadPartsAsync(string objectKey, string uploadId, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).ListMultipartUploadPartsAsync(objectKey, uploadId, cancellationToken);

    public async Task<IReadOnlyList<MultipartUploadSessionInfo>> ListMultipartUploadSessionsAsync(string? prefix, int maxSessions, CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).ListMultipartUploadSessionsAsync(prefix, maxSessions, cancellationToken);

    public async Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
        => await (await GetInnerAsync()).TestConnectionAsync(cancellationToken);
}
