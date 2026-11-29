using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;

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
        ObjectStorage.ObjectStorageHealthService? objectStorageHealth = null)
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

            converted = ProtectPatchValue(key, converted);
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
        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
            EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);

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
        _resolver.ClearCache();
        _objectStorageFactory?.InvalidateCache();
        _objectStorageHealth?.Invalidate();
        await _redisService.DeleteAsync(ServerConfigCacheKey);
        await _audit.LogChangeAsync("Server", existing.Id, "*", null, null, "Reset to defaults", resetBy);
        return reset;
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
        ProtectSensitiveData(config);
        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
            EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);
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
            converted = ProtectPatchValue(key, converted);
            EnsureAllowedPatchValue("Client", key, converted, blockedFields);
            prop.SetValue(config, converted);
            await _audit.LogChangeAsync("Client", config.Id, key, MaskForAudit(key, oldValue), MaskForAudit(key, converted?.ToString()), null, updatedBy);
        }

        ProtectSensitiveData(config);

        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
            EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);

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
        ProtectSensitiveData(config);
        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
            EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);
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
            converted = ProtectPatchValue(key, converted);
            EnsureAllowedPatchValue("Site", key, converted, blockedFields);
            prop.SetValue(config, converted);
            await _audit.LogChangeAsync("Site", config.Id, key, MaskForAudit(key, oldValue), MaskForAudit(key, converted?.ToString()), null, updatedBy);
        }

        ProtectSensitiveData(config);

        EnsureRemoteProxyPolicyJsonValid(config.RemoteProxyPolicyJson);
            EnsureRemoteAccessWebRtcPolicyJsonValid(config.RemoteAccessWebRtcPolicyJson);

        await ValidateOrThrowAsync(config, [.. updates.Keys]);
        config.Version++;
        config.UpdatedBy = updatedBy;
        if (isNew)
            await _siteRepo.CreateAsync(config);
        else
            await _siteRepo.UpdateAsync(config);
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
        return key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
               key.Equals(nameof(ServerConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase) ||
               key.Equals(nameof(ClientConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase) ||
               key.Equals(nameof(SiteConfiguration.AIIntegrationSettingsJson), StringComparison.OrdinalIgnoreCase);
    }
}
