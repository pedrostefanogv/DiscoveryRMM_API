using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services.Email;
using Microsoft.Extensions.Hosting;

namespace Discovery.Infrastructure.Services;

public class ConfigurationService : IConfigurationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string ServerConfigCacheKey = "config:server";
    private static readonly int ServerConfigCacheTtlSeconds = (int)TimeSpan.FromMinutes(5).TotalSeconds;

    private readonly IServerConfigurationRepository _serverRepo;
    private readonly IClientConfigurationRepository _clientRepo;
    private readonly ISiteConfigurationRepository _siteRepo;
    private readonly ISiteRepository _siteRepository;
    private readonly IConfigurationAuditService _audit;
    private readonly IConfigurationResolver _resolver;
    private readonly ISecretProtector _secretProtector;
    private readonly IRedisService _redisService;
    private readonly INatsConnectionValidator _natsConnectionValidator;
    private readonly IObjectStorageProviderFactory? _objectStorageFactory;
    private readonly ObjectStorage.ObjectStorageHealthService? _objectStorageHealth;
    private readonly IHostEnvironment? _hostEnvironment;
    private readonly IAgentMessaging? _agentMessaging;
    private readonly ISyncInvalidationPublisher? _syncInvalidationPublisher;

    public ConfigurationService(
        IServerConfigurationRepository serverRepo,
        IClientConfigurationRepository clientRepo,
        ISiteConfigurationRepository siteRepo,
        ISiteRepository siteRepository,
        IConfigurationAuditService audit,
        IConfigurationResolver resolver,
        ISecretProtector secretProtector,
        IRedisService redisService,
        INatsConnectionValidator natsConnectionValidator,
        IObjectStorageProviderFactory? objectStorageFactory = null,
        ObjectStorage.ObjectStorageHealthService? objectStorageHealth = null,
        IHostEnvironment? hostEnvironment = null,
        IAgentMessaging? agentMessaging = null,
        ISyncInvalidationPublisher? syncInvalidationPublisher = null)
    {
        _serverRepo = serverRepo;
        _clientRepo = clientRepo;
        _siteRepo = siteRepo;
        _siteRepository = siteRepository;
        _audit = audit;
        _resolver = resolver;
        _secretProtector = secretProtector;
        _redisService = redisService;
        _natsConnectionValidator = natsConnectionValidator;
        _objectStorageFactory = objectStorageFactory;
        _objectStorageHealth = objectStorageHealth;
        _hostEnvironment = hostEnvironment;
        _agentMessaging = agentMessaging;
        _syncInvalidationPublisher = syncInvalidationPublisher;
    }

    // ============ Server ============

    public async Task<ServerConfiguration> GetServerConfigAsync()
    {
        var cached = await _redisService.GetAsync(ServerConfigCacheKey);
        if (cached is not null)
        {
            var deserialized = JsonSerializer.Deserialize<ServerConfiguration>(cached, JsonOptions);
            if (deserialized is not null)
                return deserialized;
        }

        var config = await _serverRepo.GetOrCreateDefaultAsync();
        await _redisService.SetAsync(ServerConfigCacheKey, JsonSerializer.Serialize(config, JsonOptions), ServerConfigCacheTtlSeconds);
        return config;
    }

    public async Task<ServerConfiguration> PatchServerAsync(Dictionary<string, object> updates, string? updatedBy = null)
    {
        var config = await _serverRepo.GetOrCreateDefaultAsync();
        var previousLocks = ParseLockedFields(config.LockedFieldsJson);

        EnsureKnownFields(typeof(ServerConfiguration), updates, "Server");

        foreach (var (key, value) in updates)
        {
            var prop = typeof(ServerConfiguration).GetProperty(key,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (prop is null || !prop.CanWrite) continue;

            if (prop.Name.Equals(nameof(ServerConfiguration.ObjectStorageSecretKey), StringComparison.OrdinalIgnoreCase)
                && IsSecretUnchanged(value, config.ObjectStorageSecretKey))
            {
                continue;
            }

            var oldValue = prop.GetValue(config)?.ToString();
            var converted = ConvertToPropertyValue(value, prop.PropertyType);

            // "Limpar" o segredo grava string vazia — nunca null na coluna não-anulável.
            if (prop.Name.Equals(nameof(ServerConfiguration.ObjectStorageSecretKey), StringComparison.OrdinalIgnoreCase)
                && converted is null)
            {
                converted = string.Empty;
            }

            if (prop.Name.Equals(nameof(ServerConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase)
                && converted is string aiJson)
            {
                converted = MergeAiSecrets(aiJson, config.AIIntegrationSettingsJson);
            }

            if (prop.Name.Equals(nameof(ServerConfiguration.RemoteAccessWebRtcPolicyJson), StringComparison.OrdinalIgnoreCase)
                && converted is string webRtcJson)
            {
                converted = MergeWebRtcSecrets(webRtcJson, config.RemoteAccessWebRtcPolicyJson);
            }

            // Escrita dos SEGREDOS de e-mail: valor vazio/null/sentinela mantém o
            // que já está na coluna; valor novo é cifrado antes de tocar no banco.
            if (TryGetEmailSecretTarget(prop.Name, out var secretTarget))
            {
                var newSecret = MergeEmailSecret(value, ReadEmailSecret(config, secretTarget));
                WriteEmailSecret(config, secretTarget, newSecret);
                // Auditoria SEM o valor: o payload de segredo nunca entra no log de
                // configuração (nem cifrado, que daria a pista de que ele existe).
                await _audit.LogChangeAsync(
                    "Server", config.Id, key,
                    MaskForAudit(key, oldValue), MaskForAudit(key, newSecret),
                    null, updatedBy);
                continue;
            }

            converted = ProtectPatchValue(key, converted);

            // Blob de e-mail: extrai eventuais segredos (password/apiToken) se não
            // vierem como colunas explícitas, normaliza, tira os segredos do JSON
            // e limpa o cache resolvido mais abaixo.
            if (prop.Name.Equals(nameof(ServerConfiguration.EmailSettingsJson), StringComparison.OrdinalIgnoreCase)
                && converted is string emailJson)
            {
                await ApplyExtractedEmailSecretsFromJsonAsync(
                    "Server", config.Id, config, emailJson, updates, blockedFields: null, updatedBy);
                converted = PrepareEmailJsonForPersist(emailJson, isOverride: false);
            }

            if (prop.Name.Equals(nameof(ServerConfiguration.BrandingSettingsJson), StringComparison.OrdinalIgnoreCase))
            {
                var brandingRaw = converted as string;
                if (!BrandingSettingsValidator.TryParseAndNormalize(brandingRaw, out var normalizedBranding, out var brandingErrors))
                {
                    throw new ArgumentException($"BrandingSettingsJson: {string.Join(" ", brandingErrors)}");
                }

                converted = string.IsNullOrWhiteSpace(brandingRaw)
                    ? string.Empty
                    : BrandingSettingsValidator.ToCanonicalJson(normalizedBranding);
            }

            prop.SetValue(config, converted);
            await _audit.LogChangeAsync("Server", config.Id, key, MaskForAudit(key, oldValue), MaskForAudit(key, converted?.ToString()), null, updatedBy);
        }

        // Recusa o salvamento de um JSON de IA que não desserializa: um campo
        // numérico limpo no formulário vira NaN no cliente e vira null no JSON, e
        // DeserializeOrDefault() engole a exceção devolvendo o PADRÃO — todas as
        // configurações de IA do servidor (inclusive a API Key) voltariam ao
        // default sem nenhum aviso.
        EnsureServerAiSettingsJsonDeserializable(config);

        // Um JSON de sensores inválido derrubaria o sync em silêncio (o parser de
        // leitura cai nos defaults). Recusa o salvamento, como já se faz com IA.
        if (!Discovery.Core.Configuration.SensorsSettings.TryParseStrict(config.SensorsSettingsJson, out _, out var sensorsSettingsError))
        {
            throw new ArgumentException(sensorsSettingsError);
        }

        // Allowlist de proxy: um JSON inválido aqui seria lido em runtime pelo
        // parser tolerante, que cai em bloqueio total — o operador salvaria a
        // política, veria "sucesso" e o proxy continuaria mudo, sem pista do
        // motivo. Recusa o salvamento, como já se faz com IA e sensores.
        // Normaliza campo jsonb herdável vazio ("" -> null) e recusa JSON
        // malformado com 400 nomeando o campo: sem isto o banco devolvia
        // 22P02 e o operador via só "Erro interno do servidor" (500).
        NormalizeAndValidateJsonbFields(config);
        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
        EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);

        // Configuração de e-mail inválida é recusada ANTES de gravar: o operador
        // não pode ver "salvo" e só descobrir o problema num envio real.
        EnsureEmailSettingsValid(ReadEmailSettingsForValidation(config, isOverride: false), "servidor");

        await ValidateOrThrowAsync(config, [.. updates.Keys]);
        config.Version++;
        config.UpdatedBy = updatedBy;
        await _serverRepo.UpdateAsync(config);

        var addedLocks = GetAddedLocks(previousLocks, ParseLockedFields(config.LockedFieldsJson));
        if (addedLocks.Count > 0)
            await ApplyServerLockCascadeAsync(addedLocks, updatedBy);

        _resolver.ClearCache();
        _objectStorageFactory?.InvalidateCache();
        _objectStorageHealth?.Invalidate();
        await _redisService.DeleteAsync(ServerConfigCacheKey);
        var isBrandingUpdate = updates.Keys.Any(k =>
            string.Equals(k, nameof(ServerConfiguration.BrandingSettingsJson), StringComparison.OrdinalIgnoreCase));
        if (isBrandingUpdate)
        {
            await PublishBrandingUpdatedSafeAsync(config.BrandingSettingsJson);
        }
        await PublishConfigurationSyncInvalidationSafeAsync(
            isBrandingUpdate ? "branding_updated" : "server_config_updated");
        return config;
    }

    public async Task<ServerConfiguration> ResetServerAsync(string? resetBy = null)
    {
        var existing = await _serverRepo.GetOrCreateDefaultAsync();
        var reset = new ServerConfiguration
        {
            Id = existing.Id,
            CreatedAt = existing.CreatedAt,
            CreatedBy = existing.CreatedBy,
            UpdatedBy = resetBy,
            Version = existing.Version + 1
        };
        await _serverRepo.UpdateAsync(reset);
        await BrandingAssetService.DeleteAllSlotFilesAsync(_objectStorageFactory, _hostEnvironment?.ContentRootPath);
        _resolver.ClearCache();
        _objectStorageFactory?.InvalidateCache();
        _objectStorageHealth?.Invalidate();
        await _redisService.DeleteAsync(ServerConfigCacheKey);
        await _audit.LogChangeAsync("Server", existing.Id, "*", null, null, "Reset to defaults", resetBy);
        await PublishBrandingUpdatedSafeAsync(reset.BrandingSettingsJson);
        await PublishConfigurationSyncInvalidationSafeAsync("server_config_reset");
        return reset;
    }

    private async Task PublishConfigurationSyncInvalidationSafeAsync(string reason)
    {
        if (_syncInvalidationPublisher is null)
            return;

        try
        {
            await _syncInvalidationPublisher.PublishGlobalAsync(SyncResourceType.Configuration, reason);
        }
        catch
        {
            // Best-effort: falha de ping de sync não pode impedir salvar configurações.
        }
    }

    private async Task PublishBrandingUpdatedSafeAsync(string? brandingSettingsJson)
    {
        if (_agentMessaging is null)
            return;

        try
        {
            var normalized = BrandingSettingsValidator.DeserializeNormalized(brandingSettingsJson);
            var canonicalJson = BrandingSettingsValidator.ToCanonicalJson(normalized);
            await _agentMessaging.PublishBrandingUpdatedAsync(canonicalJson);
        }
        catch
        {
            // Best-effort: falha de NATS nunca pode impedir salvar ou resetar configurações.
        }
    }

    // ============ Client ============

    public async Task<ClientConfiguration?> GetClientConfigAsync(Guid clientId)
        => await _clientRepo.GetByClientIdAsync(clientId);

    public async Task<ClientConfiguration> CreateClientConfigAsync(Guid clientId, ClientConfiguration config, string? createdBy = null)
    {
        var blockedFields = await GetGlobalBlockedFieldsAsync();
        EnsureNoBlockedOverrides(config, blockedFields, "Client");

        // O PUT (create/update completos) não passa pelo ValidateOrThrowAsync do
        // PATCH; valida aqui os campos com regra própria que ele pode gravar.
        await ValidateOrThrowAsync(config, [nameof(ClientConfiguration.AgentHomeTab)]);

        ProtectSensitiveData(config);
        config.ClientId = clientId;
        config.CreatedBy = createdBy;
        config.UpdatedBy = createdBy;
        await _clientRepo.CreateAsync(config);
        _resolver.ClearCache();
        await _audit.LogChangeAsync("Client", config.Id, "*", null, null, "Created", createdBy);
        return config;
    }

    public async Task<ClientConfiguration> UpdateClientAsync(Guid clientId, ClientConfiguration config, string? updatedBy = null)
    {
        var blockedFields = await GetGlobalBlockedFieldsAsync();
        EnsureNoBlockedOverrides(config, blockedFields, "Client");


        var existing = await _clientRepo.GetByClientIdAsync(clientId);
        if (existing is null)
            return await CreateClientConfigAsync(clientId, config, updatedBy);

        var previousLocks = ParseLockedFields(existing.LockedFieldsJson);

        config.Id = existing.Id;
        config.ClientId = clientId;
        config.CreatedAt = existing.CreatedAt;
        config.CreatedBy = existing.CreatedBy;
        config.Version = existing.Version + 1;
        config.UpdatedBy = updatedBy;
        if (!string.IsNullOrWhiteSpace(config.RemoteAccessWebRtcPolicyJson))
        {
            config.RemoteAccessWebRtcPolicyJson = MergeWebRtcSecrets(
                config.RemoteAccessWebRtcPolicyJson, existing.RemoteAccessWebRtcPolicyJson);
        }

        // O PUT chega com a entidade do formulário: se o console não reenviar os
        // segredos de e-mail (o GET nunca os devolve), preserva os que já estavam
        // gravados — senão salvar a tela inteira apagaria a senha SMTP.
        PreserveEmailSecretsFrom(config, existing);
        ApplyExtractedEmailSecretsForFullUpdate(config);
        config.EmailSettingsJson = PrepareEmailJsonForPersist(config.EmailSettingsJson, isOverride: true);

        ProtectSensitiveData(config);
        // Normaliza campo jsonb herdável vazio ("" -> null) e recusa JSON
        // malformado com 400 nomeando o campo: sem isto o banco devolvia
        // 22P02 e o operador via só "Erro interno do servidor" (500).
        NormalizeAndValidateJsonbFields(config);
        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
        EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);
        EnsureEmailSettingsValid(ReadEmailSettingsForValidation(config, isOverride: true), "cliente");
        await ValidateOrThrowAsync(config, [nameof(ClientConfiguration.AgentHomeTab)]);
        await _clientRepo.UpdateAsync(config);

        var addedLocks = GetAddedLocks(previousLocks, ParseLockedFields(config.LockedFieldsJson));
        if (addedLocks.Count > 0)
            await ApplyClientLockCascadeAsync(clientId, addedLocks, updatedBy);

        _resolver.ClearCache();
        await _audit.LogChangeAsync("Client", config.Id, "*", null, null, "Full update", updatedBy);
        return config;
    }

    public async Task<ClientConfiguration> PatchClientAsync(Guid clientId, Dictionary<string, object> updates, string? updatedBy = null)
    {
        var blockedFields = await GetGlobalBlockedFieldsAsync();

        var config = await _clientRepo.GetByClientIdAsync(clientId);
        var isNew = config is null;
        var previousLocks = ParseLockedFields(config?.LockedFieldsJson);
        if (config is null)
        {
            config = new ClientConfiguration { ClientId = clientId };
        }

        EnsureKnownFields(typeof(ClientConfiguration), updates, "Client");

        foreach (var (key, value) in updates)
        {
            var prop = typeof(ClientConfiguration).GetProperty(key,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (prop is null || !prop.CanWrite) continue;
            var oldValue = prop.GetValue(config)?.ToString();
            var converted = ConvertToPropertyValue(value, prop.PropertyType);
            if (prop.Name.Equals(nameof(ClientConfiguration.RemoteAccessWebRtcPolicyJson), StringComparison.OrdinalIgnoreCase)
                && converted is string webRtcJson)
            {
                converted = MergeWebRtcSecrets(webRtcJson, config.RemoteAccessWebRtcPolicyJson);
            }

            // Segredos de e-mail no nível cliente: write-only, cifrados em repouso.
            // O lock do nível superior continua valendo (EnsureAllowedPatchValue
            // logo abaixo) — só o segredo novo é cifrado aqui.
            if (TryGetEmailSecretTarget(prop.Name, out var secretTarget))
            {
                var newSecret = MergeEmailSecret(value, ReadEmailSecret(config, secretTarget));
                EnsureAllowedPatchValue("Client", key, newSecret, blockedFields);
                WriteEmailSecret(config, secretTarget, newSecret);
                await _audit.LogChangeAsync(
                    "Client", config.Id, key,
                    MaskForAudit(key, oldValue), MaskForAudit(key, newSecret),
                    null, updatedBy);
                continue;
            }

            converted = ProtectPatchValue(key, converted);

            if (prop.Name.Equals(nameof(ClientConfiguration.EmailSettingsJson), StringComparison.OrdinalIgnoreCase)
                && converted is string emailJson)
            {
                await ApplyExtractedEmailSecretsFromJsonAsync(
                    "Client", config.Id, config, emailJson, updates, blockedFields, updatedBy);
                converted = PrepareEmailJsonForPersist(emailJson, isOverride: true);
            }

            EnsureAllowedPatchValue("Client", key, converted, blockedFields);
            prop.SetValue(config, converted);
            await _audit.LogChangeAsync("Client", config.Id, key, MaskForAudit(key, oldValue), MaskForAudit(key, converted?.ToString()), null, updatedBy);
        }

        ProtectSensitiveData(config);

        // Normaliza campo jsonb herdável vazio ("" -> null) e recusa JSON
        // malformado com 400 nomeando o campo: sem isto o banco devolvia
        // 22P02 e o operador via só "Erro interno do servidor" (500).
        NormalizeAndValidateJsonbFields(config);
        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
        EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);

        EnsureEmailSettingsValid(ReadEmailSettingsForValidation(config, isOverride: true), "cliente");

        await ValidateOrThrowAsync(config, [.. updates.Keys]);
        config.Version++;
        config.UpdatedBy = updatedBy;
        if (isNew)
            await _clientRepo.CreateAsync(config);
        else
            await _clientRepo.UpdateAsync(config);

        var addedLocks = GetAddedLocks(previousLocks, ParseLockedFields(config.LockedFieldsJson));
        if (addedLocks.Count > 0)
            await ApplyClientLockCascadeAsync(clientId, addedLocks, updatedBy);

        // Mexeu em e-mail no nível cliente: o cache resolvido dos sites abaixo
        // (que herdam deste cliente) fica velho até o TTL de 5 min — limpa agora
        // para o teste de conexão logo depois do salvamento já ver o valor novo.
        if (PatchTouchesEmail(updates.Keys))
            await InvalidateEmailCachesAsync();
        else
            _resolver.ClearCache();

        return config;
    }

    public async Task DeleteClientConfigAsync(Guid clientId, string? deletedBy = null)
    {
        var existing = await _clientRepo.GetByClientIdAsync(clientId);
        if (existing is null) return;
        await _clientRepo.DeleteAsync(clientId);
        _resolver.ClearCache();
        await _audit.LogChangeAsync("Client", existing.Id, "*", null, null, "Deleted (reset to server inheritance)", deletedBy);
    }

    public async Task ResetClientPropertyAsync(Guid clientId, string propertyName, string? resetBy = null)
    {
        var config = await _clientRepo.GetByClientIdAsync(clientId);
        if (config is null) return;

        var prop = typeof(ClientConfiguration).GetProperty(propertyName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
        if (prop is null || !prop.CanWrite) return;
        if (!IsNullableProperty(prop.PropertyType))
            throw new InvalidOperationException($"Property '{propertyName}' is not inheritable (not nullable).");

        var oldValue = prop.GetValue(config)?.ToString();
        // null = herdar do nível superior (mesma semântica de EnsureAllowedPatchValue).
        prop.SetValue(config, null);
        await _audit.LogChangeAsync("Client", config.Id, propertyName, oldValue, null, "Reset to inherit", resetBy);
        config.Version++;
        config.UpdatedBy = resetBy;
        await _clientRepo.UpdateAsync(config);
        _resolver.ClearCache();
    }

    // ============ Site ============

    public async Task<SiteConfiguration?> GetSiteConfigAsync(Guid siteId)
        => await _siteRepo.GetBySiteIdAsync(siteId);

    public async Task<SiteConfiguration> CreateSiteConfigAsync(Guid siteId, SiteConfiguration config, string? createdBy = null)
    {
        var site = await _siteRepository.GetByIdAsync(siteId)
            ?? throw new InvalidOperationException($"Site '{siteId}' not found.");

        var blockedFields = await GetBlockedFieldsForClientAsync(site.ClientId);
        EnsureNoBlockedOverrides(config, blockedFields, "Site");

        // O PUT (create/update completos) não passa pelo ValidateOrThrowAsync do
        // PATCH; valida aqui os campos com regra própria que ele pode gravar.
        await ValidateOrThrowAsync(config, [nameof(SiteConfiguration.AgentHomeTab)]);

        ProtectSensitiveData(config);
        config.SiteId = siteId;
        config.ClientId = site.ClientId;
        config.CreatedBy = createdBy;
        config.UpdatedBy = createdBy;
        await _siteRepo.CreateAsync(config);
        _resolver.ClearCache();
        await _audit.LogChangeAsync("Site", config.Id, "*", null, null, "Created", createdBy);
        return config;
    }

    public async Task<SiteConfiguration> UpdateSiteAsync(Guid siteId, SiteConfiguration config, string? updatedBy = null)
    {
        var existing = await _siteRepo.GetBySiteIdAsync(siteId);
        if (existing is null)
            return await CreateSiteConfigAsync(siteId, config, updatedBy);

        var blockedFields = await GetBlockedFieldsForClientAsync(existing.ClientId);
        EnsureNoBlockedOverrides(config, blockedFields, "Site");


        config.Id = existing.Id;
        config.SiteId = siteId;
        config.ClientId = existing.ClientId;
        config.CreatedAt = existing.CreatedAt;
        config.CreatedBy = existing.CreatedBy;
        config.Version = existing.Version + 1;
        config.UpdatedBy = updatedBy;
        if (!string.IsNullOrWhiteSpace(config.RemoteAccessWebRtcPolicyJson))
        {
            config.RemoteAccessWebRtcPolicyJson = MergeWebRtcSecrets(
                config.RemoteAccessWebRtcPolicyJson, existing.RemoteAccessWebRtcPolicyJson);
        }

        // Mesmo motivo do UpdateClientAsync: o GET não devolve segredos, então o
        // PUT não pode apagá-los por omissão.
        PreserveEmailSecretsFrom(config, existing);
        ApplyExtractedEmailSecretsForFullUpdate(config);
        config.EmailSettingsJson = PrepareEmailJsonForPersist(config.EmailSettingsJson, isOverride: true);

        ProtectSensitiveData(config);
        // Normaliza campo jsonb herdável vazio ("" -> null) e recusa JSON
        // malformado com 400 nomeando o campo: sem isto o banco devolvia
        // 22P02 e o operador via só "Erro interno do servidor" (500).
        NormalizeAndValidateJsonbFields(config);
        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
        EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);
        EnsureEmailSettingsValid(ReadEmailSettingsForValidation(config, isOverride: true), "site");
        await ValidateOrThrowAsync(config, [nameof(SiteConfiguration.AgentHomeTab)]);
        await _siteRepo.UpdateAsync(config);
        _resolver.ClearCache();
        await _audit.LogChangeAsync("Site", config.Id, "*", null, null, "Full update", updatedBy);
        return config;
    }

    public async Task<SiteConfiguration> PatchSiteAsync(Guid siteId, Dictionary<string, object> updates, string? updatedBy = null)
    {
        var config = await _siteRepo.GetBySiteIdAsync(siteId);
        var isNew = config is null;
        Guid clientId;
        if (config is null)
        {
            var site = await _siteRepository.GetByIdAsync(siteId)
                ?? throw new InvalidOperationException($"Site '{siteId}' not found.");

            clientId = site.ClientId;

            config = new SiteConfiguration
            {
                SiteId = siteId,
                ClientId = site.ClientId,
                CreatedBy = updatedBy,
                UpdatedBy = updatedBy
            };
        }
        else
        {
            clientId = config.ClientId;
        }

        var blockedFields = await GetBlockedFieldsForClientAsync(clientId);

        EnsureKnownFields(typeof(SiteConfiguration), updates, "Site");

        foreach (var (key, value) in updates)
        {
            var prop = typeof(SiteConfiguration).GetProperty(key,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (prop is null || !prop.CanWrite) continue;
            var oldValue = prop.GetValue(config)?.ToString();
            var converted = ConvertToPropertyValue(value, prop.PropertyType);
            if (prop.Name.Equals(nameof(ClientConfiguration.RemoteAccessWebRtcPolicyJson), StringComparison.OrdinalIgnoreCase)
                && converted is string webRtcJson)
            {
                converted = MergeWebRtcSecrets(webRtcJson, config.RemoteAccessWebRtcPolicyJson);
            }

            // Segredos de e-mail no nível site: mesma semântica write-only.
            if (TryGetEmailSecretTarget(prop.Name, out var secretTarget))
            {
                var newSecret = MergeEmailSecret(value, ReadEmailSecret(config, secretTarget));
                EnsureAllowedPatchValue("Site", key, newSecret, blockedFields);
                WriteEmailSecret(config, secretTarget, newSecret);
                await _audit.LogChangeAsync(
                    "Site", config.Id, key,
                    MaskForAudit(key, oldValue), MaskForAudit(key, newSecret),
                    null, updatedBy);
                continue;
            }

            converted = ProtectPatchValue(key, converted);

            if (prop.Name.Equals(nameof(SiteConfiguration.EmailSettingsJson), StringComparison.OrdinalIgnoreCase)
                && converted is string emailJson)
            {
                await ApplyExtractedEmailSecretsFromJsonAsync(
                    "Site", config.Id, config, emailJson, updates, blockedFields, updatedBy);
                converted = PrepareEmailJsonForPersist(emailJson, isOverride: true);
            }

            EnsureAllowedPatchValue("Site", key, converted, blockedFields);
            prop.SetValue(config, converted);
            await _audit.LogChangeAsync("Site", config.Id, key, MaskForAudit(key, oldValue), MaskForAudit(key, converted?.ToString()), null, updatedBy);
        }

        ProtectSensitiveData(config);

        // Normaliza campo jsonb herdável vazio ("" -> null) e recusa JSON
        // malformado com 400 nomeando o campo: sem isto o banco devolvia
        // 22P02 e o operador via só "Erro interno do servidor" (500).
        NormalizeAndValidateJsonbFields(config);
        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
        EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);

        EnsureEmailSettingsValid(ReadEmailSettingsForValidation(config, isOverride: true), "site");

        await ValidateOrThrowAsync(config, [.. updates.Keys]);
        config.Version++;
        config.UpdatedBy = updatedBy;
        if (isNew)
            await _siteRepo.CreateAsync(config);
        else
            await _siteRepo.UpdateAsync(config);

        if (PatchTouchesEmail(updates.Keys))
            await InvalidateEmailCachesAsync();
        else
            _resolver.ClearCache();

        return config;
    }

    public async Task DeleteSiteConfigAsync(Guid siteId, string? deletedBy = null)
    {
        var existing = await _siteRepo.GetBySiteIdAsync(siteId);
        if (existing is null) return;
        await _siteRepo.DeleteAsync(siteId);
        _resolver.ClearCache();
        await _audit.LogChangeAsync("Site", existing.Id, "*", null, null, "Deleted (reset to client/server inheritance)", deletedBy);
    }

    public async Task ResetSitePropertyAsync(Guid siteId, string propertyName, string? resetBy = null)
    {
        var config = await _siteRepo.GetBySiteIdAsync(siteId);
        if (config is null) return;

        var prop = typeof(SiteConfiguration).GetProperty(propertyName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
        if (prop is null || !prop.CanWrite) return;
        if (!IsNullableProperty(prop.PropertyType))
            throw new InvalidOperationException($"Property '{propertyName}' is not inheritable (not nullable).");

        var oldValue = prop.GetValue(config)?.ToString();
        // null = herdar do nível superior (mesma semântica de EnsureAllowedPatchValue).
        prop.SetValue(config, null);
        await _audit.LogChangeAsync("Site", config.Id, propertyName, oldValue, null, "Reset to inherit", resetBy);
        config.Version++;
        config.UpdatedBy = resetBy;
        await _siteRepo.UpdateAsync(config);
        _resolver.ClearCache();
    }

    // ============ Validação ============

    public async Task<(bool IsValid, string[] Errors)> ValidateAsync(object config)
    {
        var errors = new List<string>();
        var type = config.GetType();

        CheckRange(type, config, "InventoryIntervalHours", 1, 168, errors);
        CheckRange(type, config, "AgentHeartbeatIntervalSeconds", 10, 3600, errors);
        CheckRange(type, config, "AgentOnlineGraceSeconds", 60, 3600, errors);
        CheckRange(type, config, "RemoteConsentTimeoutSeconds", 10, 600, errors);
        // Teto global herdável das tools MCP. 0 é ACEITO: é o sentinela de SEM
        // LIMITE (McpToolRateLimitCatalog.UnlimitedCallsPerMinute) e o default da
        // instalação desde 2026-11-28. A faixa abaixo valida apenas um limite
        // EXPLÍCITO (1..600); um valor absurdo continua sendo erro de digitação e
        // é recusado ANTES de ser salvo — quem quiser desligar o teto salva 0.
        // Cliente/site continuam com null = herda (a validação é pulada).
        CheckRange(type, config, "McpToolCallsPerMinute",
            McpToolRateLimitCatalog.UnlimitedCallsPerMinute, McpToolRateLimitCatalog.MaxCallsPerMinute, errors);
        CheckRemoteConsentText(type, config, "RemoteConsentMessage", errors);
        CheckRemoteConsentText(type, config, "RemoteConsentBannerText", errors);
        CheckRange(type, config, "ObjectStorageUrlTtlHours", 1, 168, errors);
        CheckRange(type, config, "NatsAgentJwtTtlMinutes", 15, 4320, errors);
        CheckRange(type, config, "NatsUserJwtTtlMinutes", 15, 4320, errors);
        CheckAgentHomeTab(config, errors);

        if (config is ServerConfiguration serverConfiguration)
        {
            var settings = TicketAttachmentSettings.FromServerConfiguration(serverConfiguration);
            errors.AddRange(settings.Validate());
            errors.AddRange(ValidateAgentUpdatePolicyJson(serverConfiguration.AgentUpdatePolicyJson, nameof(ServerConfiguration.AgentUpdatePolicyJson)));

            if (!BrandingSettingsValidator.TryParseAndNormalize(serverConfiguration.BrandingSettingsJson, out _, out var brandingErrors))
            {
                foreach (var brandingError in brandingErrors)
                    errors.Add($"BrandingSettingsJson: {brandingError}");
            }

            if (serverConfiguration.NatsAuthEnabled && !serverConfiguration.NatsUseScopedSubjects)
                errors.Add("NatsUseScopedSubjects must remain enabled while NATS auth is active.");

            // Validate NATS server hosts (apenas formato — não testa conectividade pois o servidor pode exigir auth)
            if (string.IsNullOrWhiteSpace(serverConfiguration.NatsServerHostInternal))
                errors.Add("NatsServerHostInternal cannot be empty.");

            if (string.IsNullOrWhiteSpace(serverConfiguration.NatsServerHostExternal))
                errors.Add("NatsServerHostExternal cannot be empty.");
        }
        else if (config is ClientConfiguration clientConfiguration)
        {
            errors.AddRange(ValidateAgentUpdatePolicyJson(clientConfiguration.AgentUpdatePolicyJson, nameof(ClientConfiguration.AgentUpdatePolicyJson)));
        }
        else if (config is SiteConfiguration siteConfiguration)
        {
            errors.AddRange(ValidateAgentUpdatePolicyJson(siteConfiguration.AgentUpdatePolicyJson, nameof(SiteConfiguration.AgentUpdatePolicyJson)));
        }

        return (errors.Count == 0, errors.ToArray());
    }

    /// <summary>
    /// Textos de consentimento: limite de 500 caracteres. No servidor vazio é
    /// rejeitado; em cliente/site vazio/nulo significa "herdar".
    /// </summary>
    private static void CheckRemoteConsentText(Type type, object config, string propertyName, List<string> errors)
    {
        var prop = type.GetProperty(propertyName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
        if (prop is null) return;

        var raw = prop.GetValue(config) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (config is ServerConfiguration)
                errors.Add($"{propertyName} cannot be empty.");
            return;
        }

        if (raw.Length > 500)
            errors.Add($"{propertyName} não pode exceder 500 caracteres.");
    }

    /// <summary>
    /// Valida a página inicial do agent (agentHomeTab). No servidor o valor é
    /// obrigatório; em cliente/site vazio/nulo significa "herdar do nível acima".
    /// </summary>
    private static void CheckAgentHomeTab(object config, List<string> errors)
    {
        var prop = config.GetType().GetProperty("AgentHomeTab",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
        if (prop is null) return;

        var raw = prop.GetValue(config) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (config is ServerConfiguration)
                errors.Add("AgentHomeTab cannot be empty.");
            return;
        }

        if (!AgentHomeTabCatalog.IsValid(raw))
        {
            errors.Add(
                $"AgentHomeTab inválido: '{raw}'. "
                + $"Valores aceitos: {string.Join(", ", AgentHomeTabCatalog.ValidTabs)}.");
        }
    }

    public Task<(bool IsValid, string[] Errors)> ValidateJsonAsync(string objectType, string json)
    {
        try
        {
            JsonDocument.Parse(json);
            return Task.FromResult((true, Array.Empty<string>()));
        }
        catch (JsonException ex)
        {
            return Task.FromResult((false, new[] { $"Invalid JSON for {objectType}: {ex.Message}" }));
        }
    }

    /// <summary>
    /// Rejeita chaves desconhecidas, somente-leitura ou de auditoria em um patch.
    /// Antes, campos inexistentes (ex.: nomes legados/typos) eram ignorados silenciosamente
    /// e a API devolvia 200 como se o valor tivesse sido salvo.
    /// </summary>
    private static void EnsureKnownFields(Type type, Dictionary<string, object> updates, string level)
        => ConfigurationPatchValidator.EnsureKnownFields(type, updates.Keys, level);

    /// <summary>
    /// Valida o resultado do merge, mas só bloqueia quando o erro se refere a um
    /// campo efetivamente alterado no patch. Isso evita "lockout" por estado legado
    /// inválido armazenado (que o admin ainda precisa poder corrigir).
    /// </summary>
    /// <summary>
    /// Garante que o JSON de configurações de IA do SERVIDOR continua desserializável
    /// antes de persistir (ver o motivo no chamador, PatchServerAsync). Vale só para o
    /// servidor: client/site guardam um override com campos anuláveis e já passam por
    /// SanitizeAiOverrideJson.
    /// </summary>
    /// <summary>
    /// Prepara o BLOB de e-mail para PERSISTÊNCIA: normaliza faixas/aparência e
    /// remove os segredos que porventura tenham vindo no JSON do console.
    ///
    /// A limpeza usa <c>EmailSettingsCatalog.ToPersistedJson</c>, que zera
    /// Password/ApiToken. Motivo: o GET projeta a ENTIDADE inteira para o browser
    /// e o export/import copia o blob como está — um segredo dentro do JSONB
    /// vazaria por esses dois caminhos (e em qualquer log de blob). Os segredos
    /// moram nas colunas cifradas, aplicadas em separado.
    ///
    /// JSON inválido NÃO é silenciado aqui: a validação logo abaixo reprova e o
    /// operador recebe o erro em vez de "salvo com sucesso" com o blob corrompido.
    /// </summary>
    private static string PrepareEmailJsonForPersist(string? incomingJson, bool isOverride)
    {
        if (string.IsNullOrWhiteSpace(incomingJson))
            return "{}";

        // JSON que não desserializa vira "defaults" em FromPersistedJson. Reescrever
        // aqui apagaria a configuração do operador em silêncio (mesmo problema que
        // EnsureServerAiSettingsJsonDeserializable evita com a IA) — então o
        // original é preservado e quem reprova é TryParseEmailJsonStrict.
        if (!TryParseEmailJsonStrict(incomingJson, out var typed))
            return incomingJson;

        // No SERVIDOR o blob é a BASE da herança: gravar o objeto completo é
        // correto (os defaults são o valor inicial de quem herda).
        if (!isOverride)
            return EmailSettingsCatalog.ToPersistedJson(typed ?? EmailSettingsCatalog.FromPersistedJson(incomingJson));

        // Em CLIENTE/SITE o blob é um OVERRIDE PARCIAL. Gravar aqui o objeto
        // completo materializaria os defaults como se o operador os tivesse
        // escolhido — e é assim que um cliente que só queria trocar o HOST passa a
        // forçar Enabled=false e Port=587 sobre o servidor, apagando o kill switch
        // e a porta que estavam herdados. Por isso o override é montado SÓ com os
        // campos REALMENTE presentes no JSON recebido.
        return BuildEmailOverrideJson(typed ?? EmailSettingsCatalog.FromPersistedJson(incomingJson), incomingJson!);
    }

    /// <summary>
    /// Monta o JSON de override de e-mail de cliente/site contendo APENAS os campos
    /// que vieram no payload. É o que preserva a semântica "ausente = herda" no
    /// nível de baixo: cada campo ausente fica null no
    /// <see cref="EmailSettingsOverride"/> e o merge o resolve pelo nível de cima.
    ///
    /// Os segredos nunca entram (moram em coluna cifrada própria) — a limpeza do
    /// <c>ToPersistedJson(EmailSettingsOverride?)</c> é a segunda barreira.
    /// </summary>
    private static string BuildEmailOverrideJson(EmailSettings parsed, string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson);
        var root = document.RootElement;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in root.EnumerateObject())
                present.Add(property.Name);
        }

        bool Has(string name) => present.Contains(name);

        var ov = new EmailSettingsOverride
        {
            // bool? só é preenchido quando o campo VEIO: um "enabled" ausente tem de
            // continuar null para herdar o servidor (é a razão de o override usar
            // bool? e não bool).
            Enabled = Has("enabled") ? parsed.Enabled : null,
            Host = parsed.Host,
            Port = Has("port") ? parsed.Port : null,
            Security = Has("security") ? parsed.Security : null,
            AllowInsecureTransport = Has("allowInsecureTransport") ? parsed.AllowInsecureTransport : null,
            Username = parsed.Username,
            FromAddress = parsed.FromAddress,
            FromName = parsed.FromName,
            ReplyTo = parsed.ReplyTo,
            TimeoutSeconds = Has("timeoutSeconds") ? parsed.TimeoutSeconds : null,
            Provider = parsed.Provider,
            DetectionSource = parsed.DetectionSource,
            DetectedAtUtc = parsed.DetectedAtUtc,
        };

        return EmailSettingsCatalog.ToPersistedJson(ov);
    }

    /// <summary>
    /// Desserializa o BLOB de e-mail de forma ESTRITA, só para validação.
    /// Devolve false quando o texto não é JSON válido: nesse caso ele não pode ser
    /// aceito, porque o parser tolerante (<c>EmailSettingsCatalog.FromPersistedJson</c>)
    /// cairia nos defaults em runtime e o operador veria a configuração "sumir".
    /// </summary>
    private static bool TryParseEmailJsonStrict(string? json, out EmailSettings? settings)
    {
        settings = null;
        if (string.IsNullOrWhiteSpace(json))
            return true;

        try
        {
            settings = JsonSerializer.Deserialize<EmailSettings>(json, JsonOptions);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Valida o BLOB de e-mail EFETIVO antes de gravar e recusa o salvamento
    /// quando ele não passa em <see cref="EmailSettingsValidator"/>.
    ///
    /// Por que reprovar na ESCRITA e não só no envio: o console mostra "salvo com
    /// sucesso" e o operador só descobre que a senha está pela metade (ou que a
    /// porta/seleção de TLS se contradizem) quando um e-mail real falha — muito
    /// depois, e sem ligação óbvia com o que foi digitado. Gravar configuração
    /// que o próprio produto considera inválida é o mesmo antipadrão já barrado
    /// em IA, sensores e proxy.
    ///
    /// Só valida quando o envio está LIGADO ou quando há campos de transporte
    /// preenchidos: um escopo de cliente/site que ainda não configurou nada
    /// (herda tudo) precisa continuar salvando sem erro.
    /// </summary>
    private static void EnsureEmailSettingsValid(EmailSettings? settings, string fieldLabel)
    {
        if (settings is null)
            return;

        var hasTransport = !string.IsNullOrWhiteSpace(settings.Host)
            || !string.IsNullOrWhiteSpace(settings.Username)
            || !string.IsNullOrWhiteSpace(settings.FromAddress);

        if (!settings.Enabled && !hasTransport)
            return;

        var (isValid, errors) = EmailSettingsValidator.Validate(settings);
        if (isValid)
            return;

        throw new ArgumentException(
            $"Configuração de e-mail inválida ({fieldLabel}): {string.Join(" ", errors)}");
    }

    /// <summary>
    /// Verdadeiro quando o patch toca em algum campo do subsistema de e-mail —
    /// o gatilho para limpar o cache resolvido (que senão só expiraria em 5 min).
    /// </summary>
    private static bool PatchTouchesEmail(IEnumerable<string> keys) =>
        keys.Any(key => !string.IsNullOrWhiteSpace(key)
            && key.StartsWith("Email", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Invalida o cache resolvido depois de mexer em qualquer campo de e-mail.
    ///
    /// Sem isto a mudança só valeria quando o TTL de 5 minutos do cache de site
    /// expirasse: o operador liga/desliga o envio, testa logo em seguida e o teste
    /// continua respondendo com a configuração antiga — o pior tipo de bug de
    /// configuração, porque parece que "não salvou".
    /// </summary>
    private async Task InvalidateEmailCachesAsync()
    {
        _resolver.ClearCache();
        await _redisService.DeleteAsync(ServerConfigCacheKey);
    }

    /// <summary>
    /// Recusa o salvamento de uma allowlist de proxy que não desserializa.
    ///
    /// Sem esta guarda o parser tolerante (RemoteProxyPolicy.Parse) cairia em
    /// bloqueio total em runtime: o operador veria "salvo com sucesso" e o proxy
    /// continuaria recusando todos os destinos, sem pista do motivo real.
    /// Mesmo tratamento já dado a AIIntegrationSettingsJson e SensorsSettingsJson.
    /// </summary>
    private static void EnsureRemoteProxyPolicyJsonValid(string? json)
    {
        if (!RemoteProxyPolicy.TryParseStrict(json, out _, out var error))
        {
            throw new ArgumentException(error);
        }
    }

    /// <summary>
    /// Recusa o salvamento de uma política de WebRTC que não valida.
    ///
    /// Sem esta guarda o parser tolerante (RemoteAccessWebRtcPolicy.Parse) cairia
    /// em WebRTC DESLIGADO em runtime: o operador veria "salvo com sucesso" e o
    /// transporte continuaria em NATS sem pista do motivo. Pior ainda no caso do
    /// relayOnly sem TURN, que produziria uma sessão que nunca conecta.
    /// Mesmo tratamento já dado a RemoteProxyPolicyJson e AIIntegrationSettingsJson.
    /// </summary>
    private static void EnsureRemoteAccessWebRtcPolicyJsonValid(string? json)
    {
        if (!RemoteAccessWebRtcPolicy.TryParseStrict(json, out _, out var error))
        {
            throw new ArgumentException(error);
        }
    }

    /// <summary>
    /// TODOS os campos persistidos em coluna <c>jsonb</c> de Server/Client/Site.
    ///
    /// A lista precisa espelhar as colunas jsonb do banco (ver
    /// DiscoveryDbContext.Configurations.cs): qualquer campo de fora dela
    /// continua exposto ao 22P02 quando alguém manda "" no PATCH/PUT.
    ///
    /// A string VAZIA é tratada como "não definido" e normalizada para
    /// <c>null</c>. Não é preciosismo: a coluna é <c>jsonb</c> e <c>""</c> NÃO é
    /// JSON válido — o Postgres recusa o INSERT/UPDATE com
    /// <c>22P02: invalid input syntax for type json</c>, que o middleware
    /// converte no genérico "Erro interno do servidor" (500), sem pista do
    /// campo culpado.
    ///
    /// Foi exatamente esse 500 que quebrava o primeiro salvamento de
    /// configuração de um cliente/site. A correção dos DEFAULTS das entidades
    /// fechou o caminho que a própria API percorria; esta normalização fecha o
    /// caminho de quem MANDA "" explicitamente no PATCH/PUT (cliente de API),
    /// que continuaria produzindo o mesmo 500 opaco.
    ///
    /// Semântica: "" e null significam a MESMA coisa ("herda"), então converter
    /// um no outro não perde informação — só evita o erro no banco.
    /// </summary>
    internal static readonly string[] JsonbHereditaryFields =
    [
        nameof(ServerConfiguration.AutoTicketPolicyJson),
        nameof(ServerConfiguration.MaintenanceWindowJson),
        nameof(ServerConfiguration.McpToolPolicyJson),
        nameof(ServerConfiguration.EmailSettingsJson),
        nameof(ServerConfiguration.BackgroundProcessingSettingsJson),
        nameof(ServerConfiguration.SensorsSettingsJson),
        nameof(ServerConfiguration.TicketAttachmentSettingsJson),
        nameof(ClientConfiguration.AutoTicketPolicyJson),
        nameof(ClientConfiguration.MaintenanceWindowJson),
        nameof(ClientConfiguration.McpToolPolicyJson),
        nameof(ClientConfiguration.EmailSettingsJson),
        nameof(ClientConfiguration.BackgroundProcessingSettingsJson),
        nameof(SiteConfiguration.AutoTicketPolicyJson),
        nameof(SiteConfiguration.MaintenanceWindowJson),
        nameof(SiteConfiguration.McpToolPolicyJson),
        nameof(SiteConfiguration.EmailSettingsJson),
    ];

    /// <summary>
    /// Devolve <c>null</c> para JSON vazio/branco; caso contrário devolve o valor
    /// original. Aplicado a TODO campo jsonb herdável antes de gravar.
    /// </summary>
    private static string? NormalizeJsonbValue(string? json)
        => string.IsNullOrWhiteSpace(json) ? null : json;

    /// <summary>
    /// Normaliza os campos jsonb herdáveis da entidade e recusa um JSON que não
    /// desserializa, para o erro chegar ao operador como 400 explicando QUAL
    /// campo está malformado — em vez do 500 genérico vindo do banco.
    ///
    /// Cobre os três níveis: são a mesma classe de defeito e o mesmo INSERT.
    /// </summary>
    internal static void NormalizeAndValidateJsonbFields(object config)
    {
        var type = config.GetType();

        foreach (var field in JsonbHereditaryFields)
        {
            var prop = type.GetProperty(field);
            if (prop is null || !prop.CanWrite)
                continue; // o campo não existe neste nível

            if (prop.GetValue(config) is not string current)
                continue;

            var normalized = NormalizeJsonbValue(current);
            if (normalized is null)
            {
                // "" -> null: mesma semântica ("herda"), sem o 22P02 no banco.
                prop.SetValue(config, null);
                continue;
            }

            // Valida o que sobrou: JSON malformado aqui viraria 500 no banco
            // (22P02) em vez de um 400 dizendo qual campo corrigir.
            try
            {
                using var _ = System.Text.Json.JsonDocument.Parse(normalized);
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new ArgumentException(
                    $"O campo '{field}' não contém um JSON válido: {ex.Message}");
            }
        }
    }

    private static void EnsureServerAiSettingsJsonDeserializable(ServerConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(config.AIIntegrationSettingsJson))
            return;

        try
        {
            JsonSerializer.Deserialize<AIIntegrationSettings>(config.AIIntegrationSettingsJson, JsonSerializerOptions.Web);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException(
                "Configurações de IA inválidas: há campo numérico vazio ou fora de formato "
                + "(temperatura, top-p, penalidades, tokens, rounds ou dimensões do vetor). "
                + "Preencha os valores e salve novamente — o servidor recusou o salvamento para "
                + "não redefinir as configurações de IA ao padrão. Detalhe: " + ex.Message);
        }
    }

    private async Task ValidateOrThrowAsync(object config, IReadOnlyCollection<string>? touchedKeys = null)
    {
        var (_, errors) = await ValidateAsync(config);
        if (errors.Length == 0)
            return;

        if (touchedKeys is null || touchedKeys.Count == 0)
            throw new ArgumentException(string.Join(" ", errors));

        var relevant = errors
            .Where(error => touchedKeys.Any(key =>
                !string.IsNullOrWhiteSpace(key) &&
                error.Contains(key, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        if (relevant.Length > 0)
            throw new ArgumentException(string.Join(" ", relevant));
    }

    /// <summary>
    /// Segredo de storage é write-only: vazio ou igual ao já armazenado = não alterar.
    /// null explícito significa "limpar" e não é tratado aqui (retorna false).
    /// </summary>
    private static bool IsSecretUnchanged(object? incoming, string? currentProtected)
    {
        if (incoming is null)
            return false; // limpar

        if (incoming is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Null)
                return false; // limpar

            if (element.ValueKind != JsonValueKind.String)
                return false;

            var text = element.GetString();
            if (string.IsNullOrWhiteSpace(text))
                return true; // manter
            return string.Equals(text, currentProtected, StringComparison.Ordinal);
        }

        var raw = incoming.ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        return string.Equals(raw, currentProtected, StringComparison.Ordinal);
    }

    /// <summary>
    /// Sentinela que o console envia no lugar de um segredo que ele NÃO conhece
    /// (o GET nunca devolve senha/token). Aceita as duas formas porque o campo é
    /// só um "placeholder visual" no front: a máscara de asteriscos é a do
    /// <c>type=password</c> do navegador e a de bolinhas é a que o design system
    /// usa. Tratar as duas como "manter" evita o cenário em que salvar qualquer
    /// outro campo do formulário apaga a senha em silêncio.
    /// </summary>
    private static readonly string[] SecretPlaceholders = ["********", "••••••••"];

    /// <summary>
    /// Verdadeiro quando o valor recebido NÃO deve substituir o segredo atual:
    /// vazio/só-espaços, a sentinela de máscara, ou exatamente o valor já
    /// armazenado (o console reenviando o que tinha).
    ///
    /// Espelha <see cref="IsSecretUnchanged"/> (usado pelo segredo de storage),
    /// mas com a diferença importante de que aqui NÃO existe "limpar": os
    /// segredos de e-mail são write-only puros, e apagar a senha por engano
    /// derruba o envio de e-mail do servidor inteiro. Quem realmente quer limpar
    /// manda a string vazia pela rota de reset, não pelo patch do formulário.
    /// </summary>
    private static bool IsEmailSecretUnchanged(object? incoming, string? currentEncrypted)
    {
        if (incoming is null)
            return true;

        if (incoming is JsonElement element)
        {
            if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return true;

            if (element.ValueKind != JsonValueKind.String)
                return true;

            return IsEmailSecretUnchanged(element.GetString(), currentEncrypted);
        }

        var raw = incoming.ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        if (SecretPlaceholders.Contains(raw, StringComparer.Ordinal))
            return true;

        return string.Equals(raw, currentEncrypted, StringComparison.Ordinal);
    }

    /// <summary>
    /// Copia os segredos de e-mail já gravados para a entidade que está sendo
    /// salva, quando ela vem SEM eles (ou com a sentinela de máscara).
    ///
    /// Usado nos PUT completos, onde a entidade chega inteira do formulário: o GET
    /// de configuração NUNCA devolve senha/token (são write-only), então o corpo
    /// do PUT sempre vem sem eles e gravar como veio apagaria a credencial a cada
    /// "salvar" da tela. Mesma proteção que o merge de IA/WebRTC já faz no blob.
    /// </summary>
    private static void PreserveEmailSecretsFrom(object target, object existing)
    {
        foreach (var secretTarget in (EmailSecretTarget[])[EmailSecretTarget.Username, EmailSecretTarget.Password, EmailSecretTarget.ApiToken])
        {
            var current = ReadEmailSecret(existing, secretTarget);
            if (string.IsNullOrWhiteSpace(current))
                continue;

            var incoming = ReadEmailSecret(target, secretTarget);
            if (IsEmailSecretUnchanged(incoming, current))
                WriteEmailSecret(target, secretTarget, current);
            else
                WriteEmailSecret(target, secretTarget, incoming);
        }
    }

    /// <summary>Identifica qual dos três segredos de e-mail um nome de propriedade representa.</summary>
    private enum EmailSecretTarget
    {
        Username,
        Password,
        ApiToken,
    }

    /// <summary>
    /// Mapeia o nome da propriedade (nas TRÊS entidades, que usam os mesmos nomes)
    /// para o segredo correspondente. Devolve false para qualquer outra coluna —
    /// é o que permite reusar o mesmo laço nos três níveis.
    /// </summary>
    private static bool TryGetEmailSecretTarget(string propertyName, out EmailSecretTarget target)
    {
        if (propertyName.Equals(nameof(ServerConfiguration.EmailUsernameEncrypted), StringComparison.OrdinalIgnoreCase))
        {
            target = EmailSecretTarget.Username;
            return true;
        }

        if (propertyName.Equals(nameof(ServerConfiguration.EmailPasswordEncrypted), StringComparison.OrdinalIgnoreCase))
        {
            target = EmailSecretTarget.Password;
            return true;
        }

        if (propertyName.Equals(nameof(ServerConfiguration.EmailApiTokenEncrypted), StringComparison.OrdinalIgnoreCase))
        {
            target = EmailSecretTarget.ApiToken;
            return true;
        }

        target = default;
        return false;
    }

    /// <summary>Lê o valor cifrado atual de um dos segredos de e-mail.</summary>
    private static string? ReadEmailSecret(object config, EmailSecretTarget target) => config switch
    {
        ServerConfiguration server => target switch
        {
            EmailSecretTarget.Username => server.EmailUsernameEncrypted,
            EmailSecretTarget.Password => server.EmailPasswordEncrypted,
            _ => server.EmailApiTokenEncrypted,
        },
        ClientConfiguration client => target switch
        {
            EmailSecretTarget.Username => client.EmailUsernameEncrypted,
            EmailSecretTarget.Password => client.EmailPasswordEncrypted,
            _ => client.EmailApiTokenEncrypted,
        },
        SiteConfiguration site => target switch
        {
            EmailSecretTarget.Username => site.EmailUsernameEncrypted,
            EmailSecretTarget.Password => site.EmailPasswordEncrypted,
            _ => site.EmailApiTokenEncrypted,
        },
        _ => null,
    };

    /// <summary>Grava (já cifrado) o valor de um dos segredos de e-mail.</summary>
    private static void WriteEmailSecret(object config, EmailSecretTarget target, string? value)
    {
        switch (config)
        {
            case ServerConfiguration server:
                if (target == EmailSecretTarget.Username) server.EmailUsernameEncrypted = value;
                else if (target == EmailSecretTarget.Password) server.EmailPasswordEncrypted = value;
                else server.EmailApiTokenEncrypted = value;
                break;
            case ClientConfiguration client:
                if (target == EmailSecretTarget.Username) client.EmailUsernameEncrypted = value;
                else if (target == EmailSecretTarget.Password) client.EmailPasswordEncrypted = value;
                else client.EmailApiTokenEncrypted = value;
                break;
            case SiteConfiguration site:
                if (target == EmailSecretTarget.Username) site.EmailUsernameEncrypted = value;
                else if (target == EmailSecretTarget.Password) site.EmailPasswordEncrypted = value;
                else site.EmailApiTokenEncrypted = value;
                break;
        }
    }

    /// <summary>
    /// Reúne BLOB + segredos cifrados de um nível num <see cref="EmailSettings"/>
    /// único, com a semântica de override (null/vazio = herda do nível de baixo).
    ///
    /// O <paramref name="isOverride"/> distingue servidor (blob completo) de
    /// cliente/site (blob parcial): no servidor o blob é a BASE da herança; nos
    /// outros ele só descreve o que aquele escopo sobrescreveu — e é por isso que
    /// o parse tolerante do override é o certo ali, e não o do blob cheio.
    /// </summary>
    private EmailSettings ReadEmailSettingsForValidation(object config, bool isOverride)
    {
        string? json = config switch
        {
            ServerConfiguration server => server.EmailSettingsJson,
            ClientConfiguration client => client.EmailSettingsJson,
            SiteConfiguration site => site.EmailSettingsJson,
            _ => null,
        };

        var settings = isOverride
            ? EmailSettingsMerger.Merge(null, EmailSettingsCatalog.OverrideFromPersistedJson(json))
            : EmailSettingsCatalog.FromPersistedJson(json);

        var username = config switch
        {
            ServerConfiguration s => s.EmailUsernameEncrypted,
            ClientConfiguration c => c.EmailUsernameEncrypted,
            _ => ((SiteConfiguration)config).EmailUsernameEncrypted,
        };
        var password = config switch
        {
            ServerConfiguration s => s.EmailPasswordEncrypted,
            ClientConfiguration c => c.EmailPasswordEncrypted,
            _ => ((SiteConfiguration)config).EmailPasswordEncrypted,
        };
        var apiToken = config switch
        {
            ServerConfiguration s => s.EmailApiTokenEncrypted,
            ClientConfiguration c => c.EmailApiTokenEncrypted,
            _ => ((SiteConfiguration)config).EmailApiTokenEncrypted,
        };

        return new EmailSecretCodec(_secretProtector).ApplyToSettings(settings, username, password, apiToken);
    }

    /// <summary>
    /// Aplica a semântica write-only a UM dos três segredos de e-mail do patch.
    ///
    /// Devolve o valor CIFRADO que deve ser gravado na coluna:
    /// <list type="bullet">
    /// <item>sentinela/vazio/null -> o que já estava (mantém);</item>
    /// <item>valor novo -> cifrado com <see cref="ISecretProtector"/>.</item>
    /// </list>
    /// Nunca devolve texto claro: o retorno vai direto para a coluna
    /// <c>*_encrypted</c>. O blob JSONB nunca recebe segredo nenhum.
    /// </summary>
    private string? MergeEmailSecret(object? incoming, string? currentEncrypted)
        => IsEmailSecretUnchanged(incoming, currentEncrypted)
            ? currentEncrypted
            : _secretProtector.IsProtected(incoming!.ToString()!)
                ? incoming.ToString()
                : _secretProtector.Protect(incoming.ToString()!);

    /// <summary>
    /// Extrai <c>password</c> e <c>apiToken</c> de um blob JSON de e-mail
    /// (case-insensitive), ignorando nulos, vazios e sentinelas de máscara.
    /// </summary>
    private static (string? Password, string? ApiToken) ExtractEmailSecretsFromJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return (null, null);

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (null, null);

            string? password = null;
            string? apiToken = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                    continue;
                var val = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(val) || SecretPlaceholders.Contains(val, StringComparer.Ordinal))
                    continue;

                if (string.Equals(prop.Name, "password", StringComparison.OrdinalIgnoreCase))
                    password = val;
                else if (string.Equals(prop.Name, "apiToken", StringComparison.OrdinalIgnoreCase))
                    apiToken = val;
            }
            return (password, apiToken);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private async Task ApplyExtractedEmailSecretsFromJsonAsync(
        string scope,
        Guid scopeEntityId,
        object config,
        string emailJson,
        Dictionary<string, object> updates,
        HashSet<string>? blockedFields,
        string? updatedBy)
    {
        var (password, apiToken) = ExtractEmailSecretsFromJson(emailJson);

        if (!string.IsNullOrWhiteSpace(password)
            && !updates.Keys.Any(k => k.Equals(nameof(ServerConfiguration.EmailPasswordEncrypted), StringComparison.OrdinalIgnoreCase)))
        {
            var current = ReadEmailSecret(config, EmailSecretTarget.Password);
            if (!IsEmailSecretUnchanged(password, current))
            {
                var newSecret = MergeEmailSecret(password, current);
                if (blockedFields is not null)
                    EnsureAllowedPatchValue(scope, nameof(ServerConfiguration.EmailPasswordEncrypted), newSecret, blockedFields);
                WriteEmailSecret(config, EmailSecretTarget.Password, newSecret);
                await _audit.LogChangeAsync(
                    scope, scopeEntityId, nameof(ServerConfiguration.EmailPasswordEncrypted),
                    MaskForAudit(nameof(ServerConfiguration.EmailPasswordEncrypted), current),
                    MaskForAudit(nameof(ServerConfiguration.EmailPasswordEncrypted), newSecret),
                    null, updatedBy);
            }
        }

        if (!string.IsNullOrWhiteSpace(apiToken)
            && !updates.Keys.Any(k => k.Equals(nameof(ServerConfiguration.EmailApiTokenEncrypted), StringComparison.OrdinalIgnoreCase)))
        {
            var current = ReadEmailSecret(config, EmailSecretTarget.ApiToken);
            if (!IsEmailSecretUnchanged(apiToken, current))
            {
                var newSecret = MergeEmailSecret(apiToken, current);
                if (blockedFields is not null)
                    EnsureAllowedPatchValue(scope, nameof(ServerConfiguration.EmailApiTokenEncrypted), newSecret, blockedFields);
                WriteEmailSecret(config, EmailSecretTarget.ApiToken, newSecret);
                await _audit.LogChangeAsync(
                    scope, scopeEntityId, nameof(ServerConfiguration.EmailApiTokenEncrypted),
                    MaskForAudit(nameof(ServerConfiguration.EmailApiTokenEncrypted), current),
                    MaskForAudit(nameof(ServerConfiguration.EmailApiTokenEncrypted), newSecret),
                    null, updatedBy);
            }
        }
    }

    private static void ApplyExtractedEmailSecretsForFullUpdate(object config)
    {
        var json = config switch
        {
            ClientConfiguration c => c.EmailSettingsJson,
            SiteConfiguration s => s.EmailSettingsJson,
            _ => null,
        };
        var (password, apiToken) = ExtractEmailSecretsFromJson(json);

        if (!string.IsNullOrWhiteSpace(password)
            && IsEmailSecretUnchanged(ReadEmailSecret(config, EmailSecretTarget.Password), currentEncrypted: null))
        {
            WriteEmailSecret(config, EmailSecretTarget.Password, password);
        }

        if (!string.IsNullOrWhiteSpace(apiToken)
            && IsEmailSecretUnchanged(ReadEmailSecret(config, EmailSecretTarget.ApiToken), currentEncrypted: null))
        {
            WriteEmailSecret(config, EmailSecretTarget.ApiToken, apiToken);
        }
    }

    /// <summary>
    /// Preserva ApiKey/EmbeddingApiKey já armazenados (cifrados) quando o patch não os
    /// reenvia — o GET não devolve os valores, então um patch de IA não pode apagá-los.
    /// </summary>
    private static string MergeAiSecrets(string? incomingJson, string? existingJson)
    {
        if (string.IsNullOrWhiteSpace(incomingJson))
            return existingJson ?? string.Empty;
        if (string.IsNullOrWhiteSpace(existingJson))
            return incomingJson;

        try
        {
            var incoming = JsonSerializer.Deserialize<AIIntegrationSettings>(incomingJson, JsonOptions);
            var existing = JsonSerializer.Deserialize<AIIntegrationSettings>(existingJson, JsonOptions);
            if (incoming is null || existing is null)
                return incomingJson;

            if (string.IsNullOrWhiteSpace(incoming.ApiKey))
                incoming.ApiKey = existing.ApiKey;
            if (string.IsNullOrWhiteSpace(incoming.EmbeddingApiKey))
                incoming.EmbeddingApiKey = existing.EmbeddingApiKey;

            return JsonSerializer.Serialize(incoming, JsonOptions);
        }
        catch
        {
            return incomingJson;
        }
    }

    /// <summary>
    /// Preserva <c>Ice.TurnCredential</c> quando o console reenvia a política sem
    /// preencher a senha (o GET redige o segredo e emite <c>turnCredentialConfigured</c>).
    /// Só preserva se ainda houver URLs TURN configuradas; remover todos os TURN
    /// limpa a credencial junto.
    /// </summary>
    internal static string MergeWebRtcSecrets(string? incomingJson, string? existingJson)
    {
        if (string.IsNullOrWhiteSpace(incomingJson) || string.IsNullOrWhiteSpace(existingJson))
            return incomingJson ?? string.Empty;

        try
        {
            var incoming = JsonSerializer.Deserialize<Discovery.Core.Configuration.RemoteAccessWebRtcPolicy>(incomingJson, JsonOptions);
            var existing = JsonSerializer.Deserialize<Discovery.Core.Configuration.RemoteAccessWebRtcPolicy>(existingJson, JsonOptions);
            if (incoming?.Ice is null || existing?.Ice is null)
                return incomingJson;

            var hasTurnUrls = incoming.Ice.TurnUrls?.Any(u => !string.IsNullOrWhiteSpace(u)) ?? false;
            if (hasTurnUrls
                && string.IsNullOrWhiteSpace(incoming.Ice.TurnCredential)
                && !string.IsNullOrWhiteSpace(existing.Ice.TurnCredential))
            {
                incoming.Ice.TurnCredential = existing.Ice.TurnCredential;
                return incoming.ToJson();
            }

            return incomingJson;
        }
        catch
        {
            return incomingJson;
        }
    }

    /// <summary>
    /// Valida uma faixa numérica inteira.
    ///
    /// Cobre <c>int</c> e <c>int?</c>: um <c>int?</c> COM valor é boxeado como
    /// <c>int</c> puro (Nullable&lt;T&gt; tem boxing próprio), então o pattern
    /// <c>is int</c> casa nos dois casos. Um <c>int?</c> sem valor chega como
    /// <c>null</c> e significa "herda do nível superior" — não é validado, que é o
    /// comportamento desejado nos escopos de cliente/site.
    ///
    /// Propriedade ausente no tipo também é ignorada (o mesmo helper é usado para
    /// Server/Client/Site, que não têm todos os campos).
    /// </summary>
    private static void CheckRange(Type type, object obj, string propName, int min, int max, List<string> errors)
    {
        var prop = type.GetProperty(propName);
        if (prop is null)
            return;

        // Um int? com valor é BOXEADO como int puro (Nullable<T> tem boxing
        // próprio), então este pattern cobre int E int? com valor. Um int? sem
        // valor chega como null e significa "herda" — não é validado.
        if (prop.GetValue(obj) is int value && (value < min || value > max))
            errors.Add($"{propName} must be between {min} and {max}.");
    }

    internal static object? ConvertToPropertyValue(object value, Type propertyType)
    {
        var isNullable = IsNullableProperty(propertyType);
        var targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (value is JsonElement je)
            return ConvertJsonElement(je, targetType, isNullable);

        if (value is null)
            return isNullable ? null : Activator.CreateInstance(targetType);

        if (targetType.IsEnum)
            return value is string s
                ? Enum.Parse(targetType, s, ignoreCase: true)
                : Enum.ToObject(targetType, value);

        return Convert.ChangeType(value, targetType);
    }

    internal static object? ConvertJsonElement(JsonElement element, Type targetType, bool isNullable)
    {
        if (element.ValueKind == JsonValueKind.Null)
            return isNullable ? null : Activator.CreateInstance(targetType);

        if (targetType == typeof(bool))
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                try
                {
                    return element.GetBoolean();
                }
                catch (InvalidOperationException ex)
                {
                    throw new ArgumentException($"Não foi possível converter o valor JSON ({element.GetRawText()}) para o tipo Boolean.", ex);
                }
            }

            // bool.TryParse: "yes"/"" e numeros no lugar de booleano viram erro CLARO
            // em vez de FormatException cru escapando como 500.
            if (!bool.TryParse(element.GetString(), out var parsed))
                throw new ArgumentException($"Não foi possível converter o valor JSON '{element.GetRawText()}' para o tipo Boolean.");
            return parsed;
        }

        if (targetType == typeof(string))
        {
            // Se o frontend enviar um objeto JSON (ex: AIIntegrationSettingsJson como {...}),
            // serializamos para string JSON em vez de lançar exceção.
            if (element.ValueKind == JsonValueKind.Object || element.ValueKind == JsonValueKind.Array)
                return element.GetRawText();

            // Booleano/número para uma propriedade string: devolvemos o literal JSON ("true"/"false"/"300").
            // Sem isto, GetString() lança a exceção crua do JsonElement
            // ("The requested operation requires an element of type 'String', but the target element has type 'True'."),
            // que vazava como 400 sem contexto para o usuário (ex.: PATCH {"SensorsSettingsJson":true}).
            if (element.ValueKind == JsonValueKind.True)
                return "true";

            if (element.ValueKind == JsonValueKind.False)
                return "false";

            if (element.ValueKind == JsonValueKind.Number)
                return element.GetRawText();

            return element.GetString();
        }

        if (targetType.IsEnum)
            return Enum.Parse(targetType, element.GetRawText().Trim('"'), ignoreCase: true);

        // Tipos numéricos e de valor: usar os getters tipados do JsonElement para números,
        // e Convert.ChangeType (cultura invariante) quando vierem como string.
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (targetType == typeof(long)) return element.GetInt64();
            if (targetType == typeof(int)) return element.GetInt32();
            if (targetType == typeof(short)) return element.GetInt16();
            if (targetType == typeof(byte)) return element.GetByte();
            if (targetType == typeof(sbyte)) return element.GetSByte();
            if (targetType == typeof(uint)) return element.GetUInt32();
            if (targetType == typeof(ulong)) return element.GetUInt64();
            if (targetType == typeof(double)) return element.GetDouble();
            if (targetType == typeof(float)) return element.GetSingle();
            if (targetType == typeof(decimal)) return element.GetDecimal();
        }

        if (targetType == typeof(Guid))
        {
            try
            {
                return element.ValueKind == JsonValueKind.String
                    ? element.GetGuid()
                    : Guid.Parse(element.GetRawText());
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                throw new ArgumentException($"Não foi possível converter o valor JSON ({element.GetRawText()}) para o tipo Guid.", ex);
            }
        }

        // Convert.ChangeType NÃO converte string para DateTimeOffset/TimeSpan
        // (IConvertible não cobre esses tipos) — usar os parsers dedicados.
        if (targetType == typeof(DateTime) || targetType == typeof(DateTimeOffset))
        {
            var text = element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();
            var style = DateTimeStyles.RoundtripKind;
            try
            {
                return targetType == typeof(DateTime)
                    ? (object)DateTime.Parse(text, CultureInfo.InvariantCulture, style)
                    : DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, style);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                throw new ArgumentException($"Não foi possível converter o valor JSON '{text}' para o tipo {targetType.Name}.", ex);
            }
        }

        if (targetType == typeof(TimeSpan))
        {
            var text = element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();
            if (!TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var timeSpan))
                throw new ArgumentException($"Não foi possível converter o valor JSON '{text}' para o tipo TimeSpan.");
            return timeSpan;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            try
            {
                return Convert.ChangeType(element.GetString(), targetType, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                throw new ArgumentException($"Não foi possível converter o valor JSON '{element.GetString()}' para o tipo {targetType.Name}.", ex);
            }
        }

        throw new ArgumentException($"Não foi possível converter o valor JSON ({element.GetRawText()}) para o tipo {targetType.Name}.");
    }

    private static bool IsNullableProperty(Type propertyType)
        => !propertyType.IsValueType || Nullable.GetUnderlyingType(propertyType) is not null;

    private async Task<HashSet<string>> GetGlobalBlockedFieldsAsync()
    {
        var server = await _serverRepo.GetOrCreateDefaultAsync();
        return ParseLockedFields(server.LockedFieldsJson);
    }

    private async Task<HashSet<string>> GetBlockedFieldsForClientAsync(Guid clientId)
    {
        var server = await _serverRepo.GetOrCreateDefaultAsync();
        var client = await _clientRepo.GetByClientIdAsync(clientId);

        var blocked = ParseLockedFields(server.LockedFieldsJson);
        blocked.UnionWith(ParseLockedFields(client?.LockedFieldsJson));
        return blocked;
    }

    private static HashSet<string> ParseLockedFields(string? lockedFieldsJson)
    {
        if (string.IsNullOrWhiteSpace(lockedFieldsJson))
            return [];

        try
        {
            var fields = JsonSerializer.Deserialize<string[]>(lockedFieldsJson, JsonSerializerOptions.Web) ?? [];
            return ConfigurationFieldCatalog.NormalizeFieldSet(fields);
        }
        catch
        {
            return [];
        }
    }

    private static void EnsureAllowedPatchValue(string level, string fieldName, object? value, HashSet<string> blockedFields)
    {
        // null no patch significa "voltar para herança" e é permitido mesmo quando bloqueado.
        if (value is null) return;

        var normalizedFieldName = ConfigurationFieldCatalog.NormalizeFieldName(fieldName);
        if (blockedFields.Contains(normalizedFieldName))
            throw new InvalidOperationException($"Field '{fieldName}' is blocked at a higher level and cannot be overridden at {level} level.");
    }

    private static void EnsureNoBlockedOverrides(object config, HashSet<string> blockedFields, string level)
    {
        var props = config.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        foreach (var prop in props)
        {
            if (prop.Name.Equals(nameof(ClientConfiguration.LockedFieldsJson), StringComparison.OrdinalIgnoreCase) ||
                prop.Name.Equals(nameof(SiteConfiguration.LockedFieldsJson), StringComparison.OrdinalIgnoreCase))
                continue;

            var normalizedPropertyName = ConfigurationFieldCatalog.NormalizeFieldName(prop.Name);
            if (!blockedFields.Contains(normalizedPropertyName))
                continue;

            var value = prop.GetValue(config);
            if (value is not null)
                throw new InvalidOperationException($"Field '{prop.Name}' is blocked at a higher level and cannot be overridden at {level} level.");
        }
    }

    private static HashSet<string> GetAddedLocks(HashSet<string> previousLocks, HashSet<string> currentLocks)
    {
        var added = new HashSet<string>(currentLocks, StringComparer.OrdinalIgnoreCase);
        added.ExceptWith(previousLocks);
        return added;
    }

    private async Task ApplyServerLockCascadeAsync(HashSet<string> addedLocks, string? changedBy)
    {
        var clients = await _clientRepo.GetAllAsync();
        foreach (var client in clients)
        {
            var changedClient = RemoveLocksAndOverrides(client, addedLocks, removeLocalLocks: true);
            if (changedClient)
            {
                client.Version++;
                client.UpdatedBy = changedBy;
                await _clientRepo.UpdateAsync(client);
            }

            var siteConfigs = await _siteRepo.GetByClientIdAsync(client.ClientId);
            foreach (var site in siteConfigs)
            {
                var changedSite = RemoveLocksAndOverrides(site, addedLocks, removeLocalLocks: true);
                if (!changedSite) continue;

                site.Version++;
                site.UpdatedBy = changedBy;
                await _siteRepo.UpdateAsync(site);
            }
        }
    }

    private async Task ApplyClientLockCascadeAsync(Guid clientId, HashSet<string> addedLocks, string? changedBy)
    {
        var siteConfigs = await _siteRepo.GetByClientIdAsync(clientId);
        foreach (var site in siteConfigs)
        {
            var changed = RemoveLocksAndOverrides(site, addedLocks, removeLocalLocks: true);
            if (!changed) continue;

            site.Version++;
            site.UpdatedBy = changedBy;
            await _siteRepo.UpdateAsync(site);
        }
    }

    private static bool RemoveLocksAndOverrides(ClientConfiguration config, HashSet<string> fields, bool removeLocalLocks)
    {
        var changed = false;

        foreach (var field in fields)
            changed |= ClearProperty(config, field);

        if (removeLocalLocks)
        {
            var locks = ParseLockedFields(config.LockedFieldsJson);
            if (locks.RemoveWhere(f => fields.Contains(f)) > 0)
            {
                config.LockedFieldsJson = JsonSerializer.Serialize(locks.OrderBy(x => x).ToArray(), JsonSerializerOptions.Web);
                changed = true;
            }
        }

        return changed;
    }

    private static bool RemoveLocksAndOverrides(SiteConfiguration config, HashSet<string> fields, bool removeLocalLocks)
    {
        var changed = false;

        foreach (var field in fields)
            changed |= ClearProperty(config, field);

        if (removeLocalLocks)
        {
            var locks = ParseLockedFields(config.LockedFieldsJson);
            if (locks.RemoveWhere(f => fields.Contains(f)) > 0)
            {
                config.LockedFieldsJson = JsonSerializer.Serialize(locks.OrderBy(x => x).ToArray(), JsonSerializerOptions.Web);
                changed = true;
            }
        }

        return changed;
    }

    private static bool ClearProperty(object target, string propertyName)
    {
        var prop = target.GetType().GetProperty(propertyName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);

        if (prop is null || !prop.CanWrite)
            return false;

        if (!IsNullableProperty(prop.PropertyType))
            return false;

        if (prop.GetValue(target) is null)
            return false;

        prop.SetValue(target, null);
        return true;
    }

    private static IEnumerable<string> ValidateAgentUpdatePolicyJson(string? json, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            var policy = JsonSerializer.Deserialize<AgentUpdatePolicy>(json, JsonSerializerOptions.Web) ?? new AgentUpdatePolicy();
            return policy.Validate().Select(error => $"{fieldName}: {error}");
        }
        catch (JsonException ex)
        {
            return [$"{fieldName}: invalid JSON ({ex.Message})"];
        }
    }

    private void ProtectSensitiveData(ServerConfiguration config)
    {
        if (!string.IsNullOrWhiteSpace(config.ObjectStorageSecretKey) && !_secretProtector.IsProtected(config.ObjectStorageSecretKey))
            config.ObjectStorageSecretKey = _secretProtector.Protect(config.ObjectStorageSecretKey);

        config.AIIntegrationSettingsJson = ProtectAiJson(config.AIIntegrationSettingsJson);
    }

    private void ProtectSensitiveData(ClientConfiguration config)
    {
        // Client/Site armazenam apenas campos sobrescritíveis (AIIntegrationSettingsOverride).
        // ApiKey e campos globais são removidos na sanitização — sempre herdados do servidor.
        config.AIIntegrationSettingsJson = SanitizeAiOverrideJson(config.AIIntegrationSettingsJson);
    }

    private void ProtectSensitiveData(SiteConfiguration config)
    {
        config.AIIntegrationSettingsJson = SanitizeAiOverrideJson(config.AIIntegrationSettingsJson);
    }

    private object? ProtectPatchValue(string key, object? converted)
    {
        if (converted is null)
            return null;

        if (key.Equals(nameof(ServerConfiguration.ObjectStorageSecretKey), StringComparison.OrdinalIgnoreCase) &&
            converted is string secret &&
            !string.IsNullOrWhiteSpace(secret))
        {
            return _secretProtector.IsProtected(secret) ? secret : _secretProtector.Protect(secret);
        }

        if (key.Equals(nameof(ServerConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase) ||
            key.Equals(nameof(ClientConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase) ||
            key.Equals(nameof(SiteConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase))
        {
            return converted is string json ? ProtectAiJson(json) : converted;
        }

        return converted;
    }

    private string ProtectAiJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return string.Empty;

        try
        {
            var ai = JsonSerializer.Deserialize<AIIntegrationSettings>(json, JsonSerializerOptions.Web);
            if (ai is null)
                return json;

            if (!string.IsNullOrWhiteSpace(ai.ApiKey) && !_secretProtector.IsProtected(ai.ApiKey))
                ai.ApiKey = _secretProtector.Protect(ai.ApiKey);

            if (!string.IsNullOrWhiteSpace(ai.EmbeddingApiKey) && !_secretProtector.IsProtected(ai.EmbeddingApiKey))
                ai.EmbeddingApiKey = _secretProtector.Protect(ai.EmbeddingApiKey);

            return JsonSerializer.Serialize(ai, JsonSerializerOptions.Web);
        }
        catch
        {
            return json;
        }
    }

    private static string? SanitizeAiOverrideJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var full = JsonSerializer.Deserialize<AIIntegrationSettings>(json, JsonSerializerOptions.Web);
            if (full is null)
                return null;

            var ov = new AIIntegrationSettingsOverride
            {
                Enabled              = full.Enabled,
                ChatAIEnabled        = full.ChatAIEnabled,
                KnowledgeBaseEnabled = full.KnowledgeBaseEnabled,
                ChatModel            = full.ChatModel,
                PromptTemplate       = full.PromptTemplate,
                Temperature          = full.Temperature,
                MaxTokensPerRequest  = full.MaxTokensPerRequest,
                MaxHistoryMessages   = full.MaxHistoryMessages,
                MaxKbContextTokens   = full.MaxKbContextTokens,
                MaxKbChunks          = full.MaxKbChunks,
                MinSimilarityScore   = full.MinSimilarityScore,
            };

            return JsonSerializer.Serialize(ov, JsonSerializerOptions.Web);
        }
        catch
        {
            return json;
        }
    }

    private static string? MaskForAudit(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return value;

        if (!IsSensitiveField(key))
            return value;

        return "***redacted***";
    }

    private static bool IsSensitiveField(string key)
    {
        // Campos do subsistema de e-mail. O BLOB (EmailSettingsJson) e as três
        // colunas cifradas são mascarados pelo MESMO motivo do JSON de IA/WebRTC:
        // o diff auditado é exibido na tela de auditoria e lido por qualquer
        // usuário com permissão de leitura de configuração. Mesmo cifrado, o
        // valor não pode aparecer (dá a pista de que existe credencial e ocupa
        // espaço no histórico à toa).
        if (key.StartsWith("Email", StringComparison.OrdinalIgnoreCase)
            && (key.EndsWith("Encrypted", StringComparison.OrdinalIgnoreCase)
                || key.Equals("EmailSettingsJson", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
               key.Equals(nameof(ServerConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase) ||
               key.Equals(nameof(ClientConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase) ||
               key.Equals(nameof(SiteConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase);
    }
}
