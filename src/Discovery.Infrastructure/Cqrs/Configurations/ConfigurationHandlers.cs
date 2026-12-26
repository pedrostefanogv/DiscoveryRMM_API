using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Configurations.Commands;
using Discovery.Core.Cqrs.Configurations.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services;
using Mediator;
using Microsoft.Extensions.Configuration;

namespace Discovery.Infrastructure.Cqrs.Configurations;

// ── Query Handlers ──────────────────────────────────────────────────

public sealed class GetServerConfigQueryHandler(IConfigurationService config)
    : IRequestHandler<GetServerConfigQuery, Result<ServerConfiguration>>
{
    public async ValueTask<Result<ServerConfiguration>> Handle(GetServerConfigQuery q, CancellationToken ct)
        => Result<ServerConfiguration>.Success(await config.GetServerConfigAsync());
}

public sealed class GetClientConfigQueryHandler(IConfigurationService config)
    : IRequestHandler<GetClientConfigQuery, Result<ClientConfiguration>>
{
    public async ValueTask<Result<ClientConfiguration>> Handle(GetClientConfigQuery q, CancellationToken ct)
    {
        var c = await config.GetClientConfigAsync(q.ClientId);
        return c is null
            ? Result<ClientConfiguration>.Failure(new[] { Error.NotFound($"Client config for {q.ClientId} not found") })
            : Result<ClientConfiguration>.Success(c);
    }
}

public sealed class GetSiteConfigQueryHandler(IConfigurationService config)
    : IRequestHandler<GetSiteConfigQuery, Result<SiteConfiguration>>
{
    public async ValueTask<Result<SiteConfiguration>> Handle(GetSiteConfigQuery q, CancellationToken ct)
    {
        var c = await config.GetSiteConfigAsync(q.SiteId);
        return c is null
            ? Result<SiteConfiguration>.Failure(new[] { Error.NotFound($"Site config for {q.SiteId} not found") })
            : Result<SiteConfiguration>.Success(c);
    }
}

public sealed class GetAiCredentialsQueryHandler(IAiProviderCredentialRepository repo)
    : IRequestHandler<GetAiCredentialsQuery, Result<IReadOnlyList<AiProviderCredential>>>
{
    public async ValueTask<Result<IReadOnlyList<AiProviderCredential>>> Handle(GetAiCredentialsQuery q, CancellationToken ct)
        => Result<IReadOnlyList<AiProviderCredential>>.Success(await repo.GetAllAsync(ct));
}

public sealed class GetAiModelsQueryHandler(IAiModelCatalogService catalog)
    : IRequestHandler<GetAiModelsQuery, Result<object>>
{
    public async ValueTask<Result<object>> Handle(GetAiModelsQuery q, CancellationToken ct)
    {
        var models = await catalog.ListModelsAsync(q.ClientId, q.SiteId, new AiModelSearchRequest { Search = q.Search }, ct);
        return Result<object>.Success(models!);
    }
}

// ── Command Handlers ─────────────────────────────────────────────────

public sealed class PatchServerConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<PatchServerConfigCommand, Result<ServerConfiguration>>
{
    public async ValueTask<Result<ServerConfiguration>> Handle(PatchServerConfigCommand cmd, CancellationToken ct)
    {
        var windowErrors = MaintenanceWindowJsonValidator.ValidatePatch(cmd.Updates);
        if (windowErrors.Count > 0)
            return Result<ServerConfiguration>.Failure(windowErrors);

        var brandingErrors = BrandingPatchHelper.ValidateAndCanonicalizePatch(cmd.Updates);
        if (brandingErrors.Count > 0)
            return Result<ServerConfiguration>.Failure(brandingErrors);

        return Result<ServerConfiguration>.Success(await config.PatchServerAsync(cmd.Updates, cmd.ChangedBy));
    }
}

public sealed class ResetServerConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<ResetServerConfigCommand, Result<ServerConfiguration>>
{
    public async ValueTask<Result<ServerConfiguration>> Handle(ResetServerConfigCommand cmd, CancellationToken ct)
        => Result<ServerConfiguration>.Success(await config.ResetServerAsync(cmd.ChangedBy));
}

public sealed class PatchNatsConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<PatchNatsConfigCommand, Result<ServerConfiguration>>
{
    public async ValueTask<Result<ServerConfiguration>> Handle(PatchNatsConfigCommand cmd, CancellationToken ct)
    {
        var windowErrors = MaintenanceWindowJsonValidator.ValidatePatch(cmd.Updates);
        if (windowErrors.Count > 0)
            return Result<ServerConfiguration>.Failure(windowErrors);

        return Result<ServerConfiguration>.Success(await config.PatchServerAsync(cmd.Updates, cmd.ChangedBy));
    }
}

public sealed class UpdateClientConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<UpdateClientConfigCommand, Result<ClientConfiguration>>
{
    public async ValueTask<Result<ClientConfiguration>> Handle(UpdateClientConfigCommand cmd, CancellationToken ct)
    {
        var windowErrors = MaintenanceWindowJsonValidator.ValidateConfiguration(cmd.Config);
        if (windowErrors.Count > 0)
            return Result<ClientConfiguration>.Failure(windowErrors);

        return Result<ClientConfiguration>.Success(await config.UpdateClientAsync(cmd.ClientId, cmd.Config, cmd.ChangedBy));
    }
}

public sealed class PatchClientConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<PatchClientConfigCommand, Result<ClientConfiguration>>
{
    public async ValueTask<Result<ClientConfiguration>> Handle(PatchClientConfigCommand cmd, CancellationToken ct)
    {
        var windowErrors = MaintenanceWindowJsonValidator.ValidatePatch(cmd.Updates);
        if (windowErrors.Count > 0)
            return Result<ClientConfiguration>.Failure(windowErrors);

        return Result<ClientConfiguration>.Success(await config.PatchClientAsync(cmd.ClientId, cmd.Updates, cmd.ChangedBy));
    }
}

public sealed class DeleteClientConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<DeleteClientConfigCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteClientConfigCommand cmd, CancellationToken ct)
    {
        await config.DeleteClientConfigAsync(cmd.ClientId);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class UpdateSiteConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<UpdateSiteConfigCommand, Result<SiteConfiguration>>
{
    public async ValueTask<Result<SiteConfiguration>> Handle(UpdateSiteConfigCommand cmd, CancellationToken ct)
    {
        var windowErrors = MaintenanceWindowJsonValidator.ValidateConfiguration(cmd.Config);
        if (windowErrors.Count > 0)
            return Result<SiteConfiguration>.Failure(windowErrors);

        return Result<SiteConfiguration>.Success(await config.UpdateSiteAsync(cmd.SiteId, cmd.Config, cmd.ChangedBy));
    }
}

public sealed class PatchSiteConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<PatchSiteConfigCommand, Result<SiteConfiguration>>
{
    public async ValueTask<Result<SiteConfiguration>> Handle(PatchSiteConfigCommand cmd, CancellationToken ct)
    {
        var windowErrors = MaintenanceWindowJsonValidator.ValidatePatch(cmd.Updates);
        if (windowErrors.Count > 0)
            return Result<SiteConfiguration>.Failure(windowErrors);

        return Result<SiteConfiguration>.Success(await config.PatchSiteAsync(cmd.SiteId, cmd.Updates, cmd.ChangedBy));
    }
}

public sealed class DeleteSiteConfigCommandHandler(IConfigurationService config)
    : IRequestHandler<DeleteSiteConfigCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteSiteConfigCommand cmd, CancellationToken ct)
    {
        await config.DeleteSiteConfigAsync(cmd.SiteId);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class CreateAiCredentialCommandHandler(IAiProviderCredentialRepository repo)
    : IRequestHandler<CreateAiCredentialCommand, Result<AiProviderCredential>>
{
    public async ValueTask<Result<AiProviderCredential>> Handle(CreateAiCredentialCommand cmd, CancellationToken ct)
        => Result<AiProviderCredential>.Success(await repo.CreateAsync(cmd.Credential, ct));
}

public sealed class DeleteAiCredentialCommandHandler(IAiProviderCredentialRepository repo)
    : IRequestHandler<DeleteAiCredentialCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(DeleteAiCredentialCommand cmd, CancellationToken ct)
    {
        await repo.DeleteAsync(cmd.CredentialId, ct);
        return Result<VoidResult>.Success(VoidResult.Value);
    }
}

public sealed class TestObjectStorageCommandHandler(
    IObjectStorageProviderFactory factory,
    Services.ObjectStorage.ObjectStorageHealthService? healthService = null)
    : IRequestHandler<TestObjectStorageCommand, Result<object>>
{
    public async ValueTask<Result<object>> Handle(TestObjectStorageCommand cmd, CancellationToken ct)
    {
        if (cmd.Draft is not null)
            return Result<object>.Success(await factory.TestDraftConnectionAsync(cmd.Draft, ct));

        var result = await factory.TestConnectionAsync(ct);
        if (result.Success)
            healthService?.Invalidate();
        return Result<object>.Success(result);
    }
}

public sealed class TestNatsConnectionCommandHandler(
    INatsConnectionValidator validator,
    IConfiguration configuration)
    : IRequestHandler<TestNatsConnectionCommand, Result<NatsConnectionTestResult>>
{
    public async ValueTask<Result<NatsConnectionTestResult>> Handle(TestNatsConnectionCommand cmd, CancellationToken ct)
    {
        // Sem credenciais explícitas, testa com as do servidor: é o cenário da
        // tela ("testar o NATS configurado") e o NATS de produção usa auth callout,
        // então uma conexão anônima sempre falharia.
        var user = string.IsNullOrWhiteSpace(cmd.User)
            ? configuration.GetValue<string>("Nats:AuthUser")
            : cmd.User;
        var password = string.IsNullOrWhiteSpace(cmd.Password)
            ? configuration.GetValue<string>("Nats:AuthPassword")
            : cmd.Password;

        var (ok, errors) = await validator.ValidateConnectionAsync(cmd.Url, user, password, ct);
        return Result<NatsConnectionTestResult>.Success(new NatsConnectionTestResult(ok, errors));
    }
}

// ── Effective Config / Ticket Attachments ──────────────────────────

public sealed class GetSiteEffectiveConfigQueryHandler(IConfigurationResolver resolver)
    : IRequestHandler<GetSiteEffectiveConfigQuery, Result<ResolvedConfiguration>>
{
    public async ValueTask<Result<ResolvedConfiguration>> Handle(GetSiteEffectiveConfigQuery q, CancellationToken ct)
    {
        var resolved = await resolver.ResolveForSiteAsync(q.SiteId);
        return Result<ResolvedConfiguration>.Success(resolved);
    }
}

public sealed class GetTicketAttachmentSettingsQueryHandler(IConfigurationService config)
    : IRequestHandler<GetTicketAttachmentSettingsQuery, Result<TicketAttachmentSettings>>
{
    public async ValueTask<Result<TicketAttachmentSettings>> Handle(GetTicketAttachmentSettingsQuery q, CancellationToken ct)
    {
        var server = await config.GetServerConfigAsync();
        // Config efetiva: JSON (fonte nova) com fallback às colunas legadas.
        var settings = TicketAttachmentSettings.FromServerConfiguration(server);
        return Result<TicketAttachmentSettings>.Success(settings);
    }
}

public sealed class GetCommentAttachmentSettingsQueryHandler(IConfigurationService config)
    : IRequestHandler<GetCommentAttachmentSettingsQuery, Result<TicketAttachmentSettings>>
{
    public async ValueTask<Result<TicketAttachmentSettings>> Handle(GetCommentAttachmentSettingsQuery q, CancellationToken ct)
    {
        var server = await config.GetServerConfigAsync();

        // Nível conversa: herda a configuração unificada (limite pequeno e
        // allowlist única). As colunas legadas continuam valendo como fallback
        // para bases que nunca salvaram o JSON pelo card de Anexos.
        var settings = TicketAttachmentSettings.FromServerConfiguration(server);

        return Result<TicketAttachmentSettings>.Success(settings);
    }
}

public sealed class UpdateTicketAttachmentSettingsCommandHandler(IConfigurationService config)
    : IRequestHandler<UpdateTicketAttachmentSettingsCommand, Result<ServerConfiguration>>
{
    public async ValueTask<Result<ServerConfiguration>> Handle(UpdateTicketAttachmentSettingsCommand cmd, CancellationToken ct)
    {
        var errors = cmd.Settings.Validate();
        if (errors.Length > 0)
            return Result<ServerConfiguration>.Failure(
                errors.Select(error => Error.Validation("TicketAttachmentSettingsJson", error)).ToArray());

        // O JSON é a fonte da verdade a partir do card de Anexos. As colunas
        // legadas são sincronizadas para não quebrar consumidores antigos (agent
        // desatualizado, telas que ainda leem AttachmentComment*/AttachmentTicket*).
        var contentTypesCsv = string.Join(',', cmd.Settings.AllowedContentTypes);
        var updated = await config.PatchServerAsync(
            new Dictionary<string, object>
            {
                [nameof(ServerConfiguration.TicketAttachmentSettingsJson)] = cmd.Settings.ToJson(),
                [nameof(ServerConfiguration.AttachmentCommentMaxFileSizeBytes)] = cmd.Settings.MaxFileSizeBytes,
                [nameof(ServerConfiguration.AttachmentCommentAllowedContentTypes)] = contentTypesCsv,
                [nameof(ServerConfiguration.AttachmentTicketMaxFileSizeBytes)] = cmd.Settings.MaxLargeFileSizeBytes,
                [nameof(ServerConfiguration.AttachmentTicketAllowedContentTypes)] = contentTypesCsv,
            },
            cmd.ChangedBy);

        return Result<ServerConfiguration>.Success(updated);
    }
}

// ── Effective config (client) / metadata de edição ──────────────────────

public sealed class GetClientEffectiveConfigQueryHandler(IConfigurationResolver resolver)
    : IRequestHandler<GetClientEffectiveConfigQuery, Result<ResolvedConfiguration>>
{
    public async ValueTask<Result<ResolvedConfiguration>> Handle(GetClientEffectiveConfigQuery q, CancellationToken ct)
        => Result<ResolvedConfiguration>.Success(await resolver.ResolveForClientAsync(q.ClientId));
}

/// <summary>
/// Metadados de edição por campo: origem efetiva (server/client/site) + locks de
/// `lockedFieldsJson`. Alimenta os editores de configuração (canEditAtClient/Site).
/// </summary>
public sealed class GetConfigurationMetadataQueryHandler(
    IConfigurationService config,
    IConfigurationResolver resolver,
    ISiteRepository siteRepository)
    : IRequestHandler<GetConfigurationMetadataQuery, Result<ConfigurationMetadataResult>>
{
    private static readonly HashSet<string> AuditProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "Version", "CreatedAt", "UpdatedAt", "CreatedBy", "UpdatedBy"
    };

    public async ValueTask<Result<ConfigurationMetadataResult>> Handle(
        GetConfigurationMetadataQuery q,
        CancellationToken ct)
    {
        var entityType = (q.EntityType ?? string.Empty).Trim();
        var server = await config.GetServerConfigAsync();
        var serverLocks = ParseLocks(server.LockedFieldsJson);

        var type = entityType.Equals("Client", StringComparison.OrdinalIgnoreCase)
            ? typeof(ClientConfiguration)
            : entityType.Equals("Site", StringComparison.OrdinalIgnoreCase)
                ? typeof(SiteConfiguration)
                : typeof(ServerConfiguration);

        ResolvedConfiguration? resolved = null;
        var clientLocks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (type == typeof(ClientConfiguration))
        {
            resolved = await resolver.ResolveForClientAsync(q.EntityId);
            var client = await config.GetClientConfigAsync(q.EntityId);
            clientLocks = ParseLocks(client?.LockedFieldsJson);
        }
        else if (type == typeof(SiteConfiguration))
        {
            resolved = await resolver.ResolveForSiteAsync(q.EntityId);
            var site = await config.GetSiteConfigAsync(q.EntityId);
            var clientId = site?.ClientId ?? (await siteRepository.GetByIdAsync(q.EntityId))?.ClientId;
            var client = clientId.HasValue ? await config.GetClientConfigAsync(clientId.Value) : null;
            clientLocks = ParseLocks(client?.LockedFieldsJson);
        }

        var fields = new Dictionary<string, ConfigurationFieldMetadataResult>(StringComparer.OrdinalIgnoreCase);

        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanWrite || AuditProperties.Contains(prop.Name))
                continue;
            if (prop.GetCustomAttribute<NotMappedAttribute>() is not null)
                continue;

            var lockedAtServer = serverLocks.Contains(prop.Name);
            var lockedAtClient = clientLocks.Contains(prop.Name);
            int? sourceType = resolved is null ? null : GetInheritanceSource(resolved, prop.Name);

            fields[ToCamelCase(prop.Name)] = new ConfigurationFieldMetadataResult(
                sourceType,
                CanEditAtClient: !lockedAtServer,
                CanEditAtSite: !lockedAtServer && !lockedAtClient,
                LockOwnerForClient: lockedAtServer ? "Server" : null,
                LockOwnerForSite: lockedAtServer ? "Server" : lockedAtClient ? "Client" : null);
        }

        var blocked = new HashSet<string>(serverLocks, StringComparer.OrdinalIgnoreCase);
        blocked.UnionWith(clientLocks);

        return Result<ConfigurationMetadataResult>.Success(
            new ConfigurationMetadataResult(
                fields,
                blocked.OrderBy(x => x).ToArray(),
                // Contrato da página inicial do agent exposto ao console pela própria
                // fonte de verdade (AgentHomeTabCatalog), evitando lista duplicada no site.
                AgentHomeTabCatalog.ValidTabs.ToArray()));
    }

    private static int GetInheritanceSource(ResolvedConfiguration resolved, string propertyName)
    {
        var key = propertyName switch
        {
            nameof(ServerConfiguration.AIIntegrationSettingsJson) => "AIIntegration",
            nameof(ServerConfiguration.AgentUpdatePolicyJson) => "AgentUpdate",
            nameof(ServerConfiguration.BackgroundProcessingSettingsJson) => "BackgroundProcessing",
            // Bloco de e-mail (servidor → cliente → site): a chave publicada pelo
            // ConfigurationResolver é "EmailSettings" (o nome curto), enquanto a
            // propriedade da entidade é "EmailSettingsJson". Sem esta tradução o
            // console exibiria a origem errada (Global) para toda a seção de
            // e-mail, mesmo com a herança funcionando de verdade.
            nameof(ServerConfiguration.EmailSettingsJson) => "EmailSettings",
            _ => propertyName
        };

        return resolved.Inheritance.TryGetValue(key, out var value)
            ? value
            : (int)ConfigurationPriorityType.Global;
    }

    private static HashSet<string> ParseLocks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var values = JsonSerializer.Deserialize<string[]>(json, JsonSerializerOptions.Web) ?? [];
            return new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || char.IsLower(name[0]))
            return name;

        var upperRun = 0;
        while (upperRun < name.Length && char.IsUpper(name[upperRun]))
            upperRun++;

        if (upperRun == 1)
            return char.ToLowerInvariant(name[0]) + name[1..];

        var take = upperRun - 1;
        return name[..take].ToLowerInvariant() + name[take..];
    }
}

// ── Ferramentas de configuração: locks, export/import e IA ──────────────

/// <summary>
/// Calcula quantos overrides de clientes/sites seriam removidos ao bloquear
/// determinados campos no nível do servidor (o backend remove a cascata).
/// </summary>
public sealed class GetServerLocksImpactQueryHandler(
    IClientConfigurationRepository clientRepo,
    ISiteConfigurationRepository siteRepo)
    : IRequestHandler<GetServerLocksImpactQuery, Result<ConfigurationLockImpact>>
{
    public async ValueTask<Result<ConfigurationLockImpact>> Handle(
        GetServerLocksImpactQuery q,
        CancellationToken ct)
    {
        var fields = (q.Fields ?? [])
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .Select(field => field.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var clients = (await clientRepo.GetAllAsync()).ToList();
        var sites = new List<SiteConfiguration>();
        foreach (var client in clients)
        {
            sites.AddRange(await siteRepo.GetByClientIdAsync(client.ClientId));
        }

        var impacts = new List<ConfigurationLockImpactField>(fields.Length);
        var affectedClientIds = new HashSet<Guid>();
        var affectedSiteIds = new HashSet<Guid>();

        foreach (var field in fields)
        {
            var clientCount = 0;
            foreach (var client in clients)
            {
                if (!HasLocalValue(client, field)) continue;
                clientCount++;
                affectedClientIds.Add(client.ClientId);
            }

            var siteCount = 0;
            foreach (var site in sites)
            {
                if (!HasLocalValue(site, field)) continue;
                siteCount++;
                affectedSiteIds.Add(site.SiteId);
            }

            impacts.Add(new ConfigurationLockImpactField(field, clientCount, siteCount));
        }

        return Result<ConfigurationLockImpact>.Success(
            new ConfigurationLockImpact(impacts, affectedClientIds.Count, affectedSiteIds.Count));
    }

    private static bool HasLocalValue(object target, string field)
    {
        var property = target.GetType().GetProperty(
            field,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

        return property is not null && property.GetValue(target) is not null;
    }
}

/// <summary>
/// Exporta a configuração do servidor sem segredos (cópia/backup ou promoção
/// entre ambientes). O import correspondente aplica via merge validado.
/// </summary>
public sealed class ExportServerConfigurationQueryHandler(IConfigurationService config)
    : IRequestHandler<ExportServerConfigurationQuery, Result<ServerConfigurationExport>>
{
    private static readonly HashSet<string> ExclusiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "version", "createdAt", "updatedAt", "createdBy", "updatedBy",
        "objectStorageSecretKeyConfigured", "aiApiKeyConfigured"
    };

    public async ValueTask<Result<ServerConfigurationExport>> Handle(
        ExportServerConfigurationQuery q,
        CancellationToken ct)
    {
        var server = await config.GetServerConfigAsync();

        // Serializa com a política camelCase já usada pela API e remove do payload
        // tudo que não é importável: auditoria, flags de leitura e segredos.
        var all = JsonSerializer.SerializeToNode(server, JsonSerializerOptions.Web)!.AsObject();
        var settings = new JsonObject();

        foreach (var (key, value) in all)
        {
            if (ExclusiveKeys.Contains(key)) continue;
            settings[key] = value?.DeepClone();
        }

        settings["objectStorageSecretKey"] = string.Empty;

        if (settings["aiIntegrationSettingsJson"] is JsonValue aiValue &&
            aiValue.TryGetValue<string>(out var aiJson) &&
            !string.IsNullOrWhiteSpace(aiJson))
        {
            var parsed = JsonSerializer.Deserialize<AIIntegrationSettings>(aiJson, JsonSerializerOptions.Web);
            if (parsed is not null)
            {
                parsed.ApiKey = null;
                parsed.EmbeddingApiKey = null;
                settings["aiIntegrationSettingsJson"] = JsonSerializer.Serialize(parsed, JsonSerializerOptions.Web);
            }
        }

        return Result<ServerConfigurationExport>.Success(new ServerConfigurationExport(
            SchemaVersion: "1",
            ExportedAt: DateTime.UtcNow.ToString("O"),
            ConfigurationVersion: server.Version,
            Settings: settings));
    }
}

/// <summary>
/// Importa configuração exportada. DryRun valida as chaves sem aplicar;
/// a aplicação real passa pelo PATCH (merge + validação + auditoria).
/// </summary>
public sealed class ImportServerConfigurationCommandHandler(IConfigurationService config)
    : IRequestHandler<ImportServerConfigurationCommand, Result<ServerConfigurationImportResult>>
{
    /// <summary>
    /// Campos que existiram e foram removidos do produto. Exports antigos ainda os
    /// trazem; devem ser ignorados em silêncio em vez de virarem erro de "campo
    /// não reconhecido" e quebrarem a restauração de um backup.
    /// </summary>
    private static readonly HashSet<string> RemovedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "AutoUpdateSettingsJson",
    };

    public async ValueTask<Result<ServerConfigurationImportResult>> Handle(
        ImportServerConfigurationCommand cmd,
        CancellationToken ct)
    {
        var updates = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in cmd.Settings ?? [])
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            // Import nunca altera segredos write-only.
            if (key.Equals(nameof(ServerConfiguration.ObjectStorageSecretKey), StringComparison.OrdinalIgnoreCase))
                continue;
            // Campo removido do produto: backup antigo, ignora.
            if (RemovedFields.Contains(key))
                continue;
            updates[key] = value;
        }

        var unknown = ConfigurationPatchValidator.FindUnknownFields(typeof(ServerConfiguration), updates.Keys);
        var unknownSet = new HashSet<string>(unknown, StringComparer.OrdinalIgnoreCase);
        var applied = updates.Keys.Where(key => !unknownSet.Contains(key)).ToArray();

        var brandingErrors = BrandingPatchHelper.ValidateAndCanonicalizePatch(updates);
        if (brandingErrors.Count > 0)
            return Result<ServerConfigurationImportResult>.Failure(brandingErrors);

        if (cmd.DryRun)
        {
            var current = await config.GetServerConfigAsync();
            return Result<ServerConfigurationImportResult>.Success(
                new ServerConfigurationImportResult(true, applied, unknown, current.Version));
        }

        if (unknown.Count > 0)
        {
            return Result<ServerConfigurationImportResult>.Failure(
                unknown.Select(key => Error.Validation(key, $"Campo não reconhecido: {key}")).ToArray());
        }

        var windowErrors = MaintenanceWindowJsonValidator.ValidatePatch(updates);
        if (windowErrors.Count > 0)
            return Result<ServerConfigurationImportResult>.Failure(windowErrors);

        var updated = await config.PatchServerAsync(updates, cmd.ChangedBy);
        return Result<ServerConfigurationImportResult>.Success(
            new ServerConfigurationImportResult(false, applied, [], updated.Version));
    }
}

/// <summary>
/// Valida a API key de IA já armazenada (write-only) contra o provider
/// configurado, executando sondas reais de autenticação, chat completion
/// e embeddings (quando habilitado).
/// </summary>
public sealed class TestStoredAiKeyCommandHandler(
    IConfigurationResolver resolver,
    IAiModelCatalogService catalog,
    IAiCredentialResolver credentialResolver,
    IHttpClientFactory httpClientFactory,
    IEmbeddingProvider embeddingProvider)
    : IRequestHandler<TestStoredAiKeyCommand, Result<StoredAiKeyTestResult>>
{
    public async ValueTask<Result<StoredAiKeyTestResult>> Handle(
        TestStoredAiKeyCommand cmd,
        CancellationToken ct)
    {
        var ai = await resolver.GetAISettingsAsync();
        var cred = await credentialResolver.ResolveAsync(null, null, ct);
        if (cred is not null)
        {
            if (!string.IsNullOrWhiteSpace(cred.ApiKey)) ai.ApiKey = cred.ApiKey;
            if (!string.IsNullOrWhiteSpace(cred.BaseUrl)) ai.BaseUrl = cred.BaseUrl;
            if (!string.IsNullOrWhiteSpace(cred.EmbeddingApiKey)) ai.EmbeddingApiKey = cred.EmbeddingApiKey;
            if (!string.IsNullOrWhiteSpace(cred.EmbeddingBaseUrl)) ai.EmbeddingBaseUrl = cred.EmbeddingBaseUrl;
            if (!string.IsNullOrWhiteSpace(cred.Provider)) ai.Provider = cred.Provider;
        }

        var (effectiveProvider, effectiveBaseUrl) = OpenAiProvider.AutoCorrectProviderAndBaseUrl(
            ai.Provider, ai.BaseUrl, ai.ChatModel ?? string.Empty);

        ai.ApiKey = ai.ApiKey?.Trim();
        var isOllama = string.Equals(effectiveProvider, AIIntegrationSettings.ProviderOllama, StringComparison.OrdinalIgnoreCase);
        if (!isOllama && string.IsNullOrWhiteSpace(ai.ApiKey))
            return Result<StoredAiKeyTestResult>.Success(
                new StoredAiKeyTestResult(false, effectiveProvider, "Nenhuma API key de IA configurada."));

        // Estágio 1: validação de autenticação
        try
        {
            var ok = await catalog.ValidateApiKeyAsync(effectiveProvider, effectiveBaseUrl, ai.ApiKey ?? string.Empty, ct);
            if (!ok)
            {
                return Result<StoredAiKeyTestResult>.Success(
                    new StoredAiKeyTestResult(false, effectiveProvider, "API key não autorizada pelo provider."));
            }
        }
        catch (HttpRequestException ex)
        {
            var msg = ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "API key inválida ou não autorizada pelo provider (401).",
                HttpStatusCode.PaymentRequired => "Créditos insuficientes no provider (402).",
                HttpStatusCode.Forbidden => "Acesso negado pelo provider (403).",
                _ => ex.StatusCode.HasValue
                    ? $"Erro HTTP {(int)ex.StatusCode.Value}: {ex.Message}"
                    : $"Falha de conexão com o provider: {ex.Message}"
            };
            return Result<StoredAiKeyTestResult>.Success(
                new StoredAiKeyTestResult(false, effectiveProvider, msg));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<StoredAiKeyTestResult>.Success(
                new StoredAiKeyTestResult(false, effectiveProvider, "Timeout ao validar autenticação no provider."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result<StoredAiKeyTestResult>.Success(
                new StoredAiKeyTestResult(false, effectiveProvider, ex.Message));
        }

        // Estágio 2: sonda real de Chat Completion
        bool? chatOk = null;
        long? latencyMs = null;

        if (!string.IsNullOrWhiteSpace(ai.ChatModel))
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var chatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                chatCts.CancelAfter(TimeSpan.FromSeconds(20));

                var chatUrl = $"{effectiveBaseUrl.TrimEnd('/')}/chat/completions";
                using var req = new HttpRequestMessage(HttpMethod.Post, chatUrl);
                if (!string.IsNullOrWhiteSpace(ai.ApiKey))
                {
                    try
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ai.ApiKey);
                    }
                    catch (FormatException)
                    {
                        throw new InvalidOperationException("Formato inválido de API key (contém caracteres não permitidos no header HTTP).");
                    }
                }

                var isOpenRouter = string.Equals(effectiveProvider, AIIntegrationSettings.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
                    || effectiveBaseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);
                if (isOpenRouter)
                {
                    var referer = string.IsNullOrWhiteSpace(ai.OpenRouterReferer)
                        ? "https://discovery-rmm.local"
                        : ai.OpenRouterReferer.Trim();
                    var title = string.IsNullOrWhiteSpace(ai.OpenRouterTitle)
                        ? "Discovery RMM"
                        : ai.OpenRouterTitle.Trim();
                    req.Headers.TryAddWithoutValidation("HTTP-Referer", referer);
                    req.Headers.TryAddWithoutValidation("X-Title", title);
                }

                var useMaxCompletionTokens = !string.Equals(effectiveProvider, AIIntegrationSettings.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
                    && (ai.ChatModel.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
                        || ai.ChatModel.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
                        || ai.ChatModel.StartsWith("o4", StringComparison.OrdinalIgnoreCase)
                        || ai.ChatModel.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase));

                object payload = useMaxCompletionTokens
                    ? new
                    {
                        model = ai.ChatModel,
                        messages = new[] { new { role = "user", content = "Reply with OK" } },
                        stream = false,
                        max_completion_tokens = 16
                    }
                    : new
                    {
                        model = ai.ChatModel,
                        messages = new[] { new { role = "user", content = "Reply with OK" } },
                        stream = false,
                        max_tokens = 16
                    };

                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                var client = httpClientFactory.CreateClient("AiChat");
                using var response = await client.SendAsync(req, chatCts.Token);
                sw.Stop();
                latencyMs = sw.ElapsedMilliseconds;

                var responseBody = await response.Content.ReadAsStringAsync(chatCts.Token);

                if (!response.IsSuccessStatusCode)
                {
                    var detail = TryExtractProviderError(responseBody);
                    var friendly = detail is not null
                        ? $"Erro HTTP {(int)response.StatusCode}: {detail}"
                        : $"Erro HTTP {(int)response.StatusCode} ({response.StatusCode}): {Truncate(responseBody, 200)}";
                    return Result<StoredAiKeyTestResult>.Success(
                        new StoredAiKeyTestResult(false, effectiveProvider, friendly, ai.ChatModel, latencyMs, ChatOk: false));
                }

                using var doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.TryGetProperty("error", out var errorEl)
                    && errorEl.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
                {
                    var detail = TryExtractErrorElement(errorEl) ?? Truncate(responseBody, 200);
                    return Result<StoredAiKeyTestResult>.Success(
                        new StoredAiKeyTestResult(false, effectiveProvider, detail, ai.ChatModel, latencyMs, ChatOk: false));
                }

                if (!doc.RootElement.TryGetProperty("choices", out var choicesEl)
                    || choicesEl.ValueKind != JsonValueKind.Array
                    || choicesEl.GetArrayLength() == 0)
                {
                    return Result<StoredAiKeyTestResult>.Success(
                        new StoredAiKeyTestResult(false, effectiveProvider, "Resposta inválida do provider (sem choices).", ai.ChatModel, latencyMs, ChatOk: false));
                }

                chatOk = true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                return Result<StoredAiKeyTestResult>.Success(
                    new StoredAiKeyTestResult(false, effectiveProvider, "Timeout ao testar chat completion (20s).", ai.ChatModel, sw.ElapsedMilliseconds, ChatOk: false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sw.Stop();
                return Result<StoredAiKeyTestResult>.Success(
                    new StoredAiKeyTestResult(false, effectiveProvider, Truncate(ex.Message, 200), ai.ChatModel, sw.ElapsedMilliseconds, ChatOk: false));
            }
        }

        // Estágio 3: sonda de Embeddings (quando habilitado)
        bool? embeddingOk = null;
        string? embeddingError = null;

        if (ai.EmbeddingEnabled && !string.IsNullOrWhiteSpace(ai.EmbeddingModel))
        {
            var embApiKey = !string.IsNullOrWhiteSpace(ai.EmbeddingApiKey) ? ai.EmbeddingApiKey : ai.ApiKey;
            var embBaseUrl = !string.IsNullOrWhiteSpace(ai.EmbeddingBaseUrl) ? ai.EmbeddingBaseUrl : effectiveBaseUrl;
            try
            {
                using var embCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                embCts.CancelAfter(TimeSpan.FromSeconds(15));
                await embeddingProvider.GenerateQueryEmbeddingAsync("ping", ai.EmbeddingModel, embApiKey, embBaseUrl, embCts.Token);
                embeddingOk = true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                embeddingOk = false;
                embeddingError = "Timeout ao testar embeddings (15s).";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                embeddingOk = false;
                embeddingError = Truncate(ex.Message, 200);
            }

            if (embeddingOk == false && chatOk is null)
            {
                return Result<StoredAiKeyTestResult>.Success(
                    new StoredAiKeyTestResult(false, effectiveProvider, embeddingError, ai.ChatModel, latencyMs, chatOk, embeddingOk, embeddingError));
            }
        }

        return Result<StoredAiKeyTestResult>.Success(
            new StoredAiKeyTestResult(true, effectiveProvider, null, ai.ChatModel, latencyMs, chatOk, embeddingOk, embeddingError));
    }

    private static string? TryExtractProviderError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var errorEl))
                return TryExtractErrorElement(errorEl);
        }
        catch (JsonException) { }
        return null;
    }

    private static string? TryExtractErrorElement(JsonElement errorEl)
    {
        if (errorEl.ValueKind == JsonValueKind.Object
            && errorEl.TryGetProperty("message", out var msgEl)
            && msgEl.ValueKind == JsonValueKind.String)
        {
            return Truncate(msgEl.GetString() ?? string.Empty, 200);
        }
        if (errorEl.ValueKind == JsonValueKind.String)
            return Truncate(errorEl.GetString() ?? string.Empty, 200);
        return null;
    }

    private static string Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= max ? value : value[..max] + "...");
}

internal static class BrandingPatchHelper
{
    public static IReadOnlyList<Error> ValidateAndCanonicalizePatch(IDictionary<string, object>? updates)
    {
        if (updates is null)
            return [];

        string? matchedKey = null;
        object? rawValue = null;
        foreach (var (key, value) in updates)
        {
            if (key.Equals(nameof(ServerConfiguration.BrandingSettingsJson), StringComparison.OrdinalIgnoreCase))
            {
                matchedKey = key;
                rawValue = value;
                break;
            }
        }

        if (matchedKey is null)
            return [];

        string? json = rawValue switch
        {
            null => null,
            string s => s,
            JsonElement { ValueKind: JsonValueKind.Null } => null,
            JsonElement { ValueKind: JsonValueKind.Undefined } => null,
            JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
            JsonElement el => el.GetRawText(),
            _ => rawValue.ToString()
        };

        if (!BrandingSettingsValidator.TryParseAndNormalize(json, out var normalized, out var errors))
        {
            return errors
                .Select(e => Error.Validation(nameof(ServerConfiguration.BrandingSettingsJson), e))
                .ToArray();
        }

        updates[matchedKey] = string.IsNullOrWhiteSpace(json)
            ? string.Empty
            : BrandingSettingsValidator.ToCanonicalJson(normalized);

        return [];
    }
}
