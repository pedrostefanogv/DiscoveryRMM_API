using System.Text.Json;
using System.Text.Json.Nodes;
using Discovery.Api.Filters;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Configurations.Commands;
using Discovery.Core.Cqrs.Configurations.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services.Email;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/configurations")]
public class ConfigurationsController(
    IMediator mediator,
    IAiModelCatalogService aiCatalog,
    IConfigurationResolver configurationResolver,
    IBackgroundProcessingScheduleService scheduleService,
    DiscoveryDbContext db,
    ILogger<ConfigurationsController> logger) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private string? CurrentUser => HttpContext.Items["Username"] as string;

    private async Task<IActionResult?> EnsureSiteConfigAccessAsync(
        Guid siteId,
        ActionType action,
        IScopeContext scopeContext,
        ISiteRepository siteRepo)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.SiteConfig, action);
        if (access.HasGlobalAccess)
            return null;

        var site = await siteRepo.GetByIdAsync(siteId);
        if (site is null)
            return NotFound(new { error = "Site not found." });

        if (!TenantScopePolicy.Allows(access, site.ClientId, siteId))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Você não tem acesso a este site." });

        return null;
    }

    /// <summary>
    /// Aplica o tick persistido. Falha aqui NÃO invalida o salvamento da
    /// configuração — apenas fica registrada para a sincronização periódica.
    /// </summary>
    private async Task ApplyScheduleSafeAsync()
    {
        try
        {
            await scheduleService.ApplyAsync(force: false, HttpContext.RequestAborted);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao aplicar o agendamento após salvar a configuração.");
        }
    }

    // ── Server ──────────────────────────────────────────────────────────

    [HttpGet("server")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetServer()
    {
        var result = await mediator.Send(new GetServerConfigQuery());
        return result.Match<IActionResult>(
            success: config => Ok(ProjectServerConfigForClient(config)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpGet("server/metadata")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetServerMetadata()
    {
        var server = (await mediator.Send(new GetServerConfigQuery())).Value;
        if (server is null)
            return Ok(new ConfigurationMetadataResult(new(), [], AgentHomeTabCatalog.ValidTabs.ToArray()));

        var result = await mediator.Send(new GetConfigurationMetadataQuery("Server", server.Id));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>
    /// Cópia da configuração do servidor para o cliente web: nunca expõe segredos
    /// (Secret Key do storage e ApiKey/EmbeddingApiKey de IA) — apenas flags de
    /// "configurado", para que o front preserve o valor ao salvar.
    /// </summary>
    private static ServerConfiguration ProjectServerConfigForClient(ServerConfiguration config)
    {
        var clone = JsonSerializer.Deserialize<ServerConfiguration>(
            JsonSerializer.Serialize(config, JsonOptions), JsonOptions) ?? config;

        clone.ObjectStorageSecretKeyConfigured = !string.IsNullOrWhiteSpace(config.ObjectStorageSecretKey);
        clone.ObjectStorageSecretKey = string.Empty;

        var ai = DeserializeAiSettings(clone.AIIntegrationSettingsJson);
        if (ai is not null)
        {
            clone.AiApiKeyConfigured = !string.IsNullOrWhiteSpace(ai.ApiKey);
            ai.ApiKey = null;
            ai.EmbeddingApiKey = null;
            clone.AIIntegrationSettingsJson = JsonSerializer.Serialize(ai, JsonOptions);
        }

        clone.RemoteAccessWebRtcPolicyJson = RedactWebRtcTurnCredential(clone.RemoteAccessWebRtcPolicyJson);

        ProjectEmailForClient(config, clone);

        return clone;
    }

    /// <summary>
    /// Projeta os campos de e-mail para o cliente web: preenche os sinalizadores
    /// "configurado" a partir das colunas cifradas e LIMPA os valores cifrados.
    ///
    /// Por que existe: os segredos de e-mail (usuário/senha/token) são write-only.
    /// O GET de configuração devolve a ENTIDADE inteira, então qualquer valor que
    /// esteja nela chega ao browser. Os campos <c>*Encrypted</c> já têm
    /// [JsonIgnore] no domínio, mas isso só cobre a serialização padrão — a
    /// projeção aqui passa por um clone que é serializado e reusado no
    /// export/import, então o valor precisa ser ZERADO explicitamente, não apenas
    /// ignorado.
    ///
    /// O sinalizador entra no lugar: o console mostra "senha definida" e, ao
    /// salvar sem tocar no campo, reenvia a sentinela — o backend mantém o valor
    /// gravado. Sem ele o operador não teria como saber que existe credencial, e
    /// salvar qualquer outro campo a apagaria em silêncio.
    /// </summary>
    private static void ProjectEmailForClient(ServerConfiguration source, ServerConfiguration clone)
    {
        clone.EmailUsernameConfigured = !string.IsNullOrWhiteSpace(source.EmailUsernameEncrypted);
        clone.EmailPasswordConfigured = !string.IsNullOrWhiteSpace(source.EmailPasswordEncrypted);
        clone.EmailApiTokenConfigured = !string.IsNullOrWhiteSpace(source.EmailApiTokenEncrypted);

        clone.EmailUsernameEncrypted = null;
        clone.EmailPasswordEncrypted = null;
        clone.EmailApiTokenEncrypted = null;

        // O blob persistido nunca contém segredo (contrato), mas um blob legado ou
        // importado à mão pode conter: limpa na projeção como segunda barreira.
        clone.EmailSettingsJson = RedactEmailSecretsInJson(clone.EmailSettingsJson) ?? "{}";
    }

    private static void ProjectEmailForClient(ClientConfiguration source, ClientConfiguration clone)
    {
        clone.EmailUsernameConfigured = !string.IsNullOrWhiteSpace(source.EmailUsernameEncrypted);
        clone.EmailPasswordConfigured = !string.IsNullOrWhiteSpace(source.EmailPasswordEncrypted);
        clone.EmailApiTokenConfigured = !string.IsNullOrWhiteSpace(source.EmailApiTokenEncrypted);

        clone.EmailUsernameEncrypted = null;
        clone.EmailPasswordEncrypted = null;
        clone.EmailApiTokenEncrypted = null;

        clone.EmailSettingsJson = RedactEmailSecretsInJson(clone.EmailSettingsJson);
    }

    private static void ProjectEmailForClient(SiteConfiguration source, SiteConfiguration clone)
    {
        clone.EmailUsernameConfigured = !string.IsNullOrWhiteSpace(source.EmailUsernameEncrypted);
        clone.EmailPasswordConfigured = !string.IsNullOrWhiteSpace(source.EmailPasswordEncrypted);
        clone.EmailApiTokenConfigured = !string.IsNullOrWhiteSpace(source.EmailApiTokenEncrypted);

        clone.EmailUsernameEncrypted = null;
        clone.EmailPasswordEncrypted = null;
        clone.EmailApiTokenEncrypted = null;

        clone.EmailSettingsJson = RedactEmailSecretsInJson(clone.EmailSettingsJson);
    }

    /// <summary>
    /// Remove password/apiToken do BLOB de e-mail antes de devolvê-lo ao browser.
    /// Fail-open CONTROLADO (igual ao do TURN): se o JSON não desserializa, devolve
    /// o original — o valor já estava lá e um JSON corrompido não pode apagar a
    /// configuração na tela.
    /// </summary>
    private static string? RedactEmailSecretsInJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return json;

        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj)
                return json;

            var hadSecrets = false;
            foreach (var key in new[] { "password", "apiToken" })
            {
                if (obj.ContainsKey(key) && obj[key] is not null)
                {
                    obj.Remove(key);
                    hadSecrets = true;
                }
            }

            return hadSecrets ? obj.ToJsonString(JsonOptions) : json;
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>
    /// Remove a credencial do TURN do JSON de configuração devolvido ao console.
    ///
    /// A credencial é um SEGREDO: com ela, qualquer um que a leia pode usar o
    /// relay do operador (consumindo banda e mascarando a origem do tráfego).
    /// Devolvê-la em claro no GET exporia o segredo a qualquer usuário com
    /// permissão de LEITURA de configuração — inclusive escopos que apenas
    /// herdam a política e nunca a editaram.
    ///
    /// O campo `turnCredentialConfigured` entra no lugar: o console mostra
    /// "credencial definida" e, ao salvar sem tocar no campo, reenvia a
    /// credencial existente (o backend faz merge do valor guardado). Sem esse
    /// sinalizador o operador não teria como saber que há uma credencial, e
    /// salvar qualquer outro campo a apagaria em silêncio.
    ///
    /// Fail-open CONTROLADO: se o JSON não desserializa, devolvemos o original.
    /// Isso não vaza nada novo (o valor já estava lá) e evita que um JSON
    /// corrompido apague a configuração na tela.
    /// </summary>
    private static string RedactWebRtcTurnCredential(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
            return json ?? "{}";

        try
        {
            var policy = JsonSerializer.Deserialize<RemoteAccessWebRtcPolicy>(json, JsonOptions);
            if (policy?.Ice is null || string.IsNullOrWhiteSpace(policy.Ice.TurnCredential))
                return json;

            var configured = !string.IsNullOrWhiteSpace(policy.Ice.TurnCredential);
            policy.Ice.TurnCredential = string.Empty;

            // Serializa e acrescenta o sinalizador: o value object não o carrega
            // (é campo de APRESENTAÇÃO, não de política), então é injetado aqui
            // para não poluir o contrato persistido.
            using var doc = JsonDocument.Parse(policy.ToJson());
            var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("ice") && property.Value.ValueKind == JsonValueKind.Object)
                    {
                        writer.WritePropertyName("ice");
                        writer.WriteStartObject();
                        foreach (var iceProp in property.Value.EnumerateObject())
                            iceProp.WriteTo(writer);
                        writer.WriteBoolean("turnCredentialConfigured", configured);
                        writer.WriteEndObject();
                        continue;
                    }
                    property.WriteTo(writer);
                }
                writer.WriteEndObject();
            }

            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static string? RedactAiSecretsInJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
            return json;

        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj)
                return json;

            var keysToRemove = obj
                .Where(kv => string.Equals(kv.Key, "apiKey", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(kv.Key, "embeddingApiKey", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();

            if (keysToRemove.Count == 0)
                return json;

            foreach (var key in keysToRemove)
                obj.Remove(key);

            return obj.ToJsonString(JsonOptions);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static ClientConfiguration ProjectClientConfigForClient(ClientConfiguration config)
    {
        var clone = JsonSerializer.Deserialize<ClientConfiguration>(
            JsonSerializer.Serialize(config, JsonOptions), JsonOptions) ?? config;
        clone.AIIntegrationSettingsJson = RedactAiSecretsInJson(clone.AIIntegrationSettingsJson);
        ProjectEmailForClient(config, clone);
        return clone;
    }

    private static SiteConfiguration ProjectSiteConfigForClient(SiteConfiguration config)
    {
        var clone = JsonSerializer.Deserialize<SiteConfiguration>(
            JsonSerializer.Serialize(config, JsonOptions), JsonOptions) ?? config;
        clone.AIIntegrationSettingsJson = RedactAiSecretsInJson(clone.AIIntegrationSettingsJson);
        ProjectEmailForClient(config, clone);
        return clone;
    }

    private static object ProjectAiCredentialForClient(AiProviderCredential c) => new
    {
        c.Id,
        c.ScopeType,
        c.ClientId,
        c.SiteId,
        c.Provider,
        c.BaseUrl,
        c.EmbeddingBaseUrl,
        c.KeyFingerprintHash,
        c.HasApiKey,
        c.HasEmbeddingApiKey,
        c.CreatedAt,
        c.UpdatedAt,
        c.CreatedBy,
        c.UpdatedBy
    };

    private static AIIntegrationSettings? DeserializeAiSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<AIIntegrationSettings>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Atualiza a configuração do servidor com semântica de MERGE (patch): apenas as
    /// chaves enviadas são alteradas. Mantido para compatibilidade; antes substituía a
    /// entidade inteira e apagava campos ausentes do payload (bug de perda de dados).
    /// </summary>
    [HttpPut("server")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> UpdateServer([FromBody] Dictionary<string, object> updates)
    {
        var result = await mediator.Send(new PatchServerConfigCommand(updates, CurrentUser));
        if (result.IsSuccess)
            await ApplyScheduleSafeAsync();

        var payload = result.Match<IActionResult>(
            success: config => Ok(ProjectServerConfigForClient(config)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
        return payload;
    }

    [HttpPatch("server")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> PatchServer([FromBody] Dictionary<string, object> updates)
    {
        var result = await mediator.Send(new PatchServerConfigCommand(updates, CurrentUser));
        if (result.IsSuccess)
            await ApplyScheduleSafeAsync();

        return result.Match<IActionResult>(
            success: config => Ok(ProjectServerConfigForClient(config)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPost("server/reset")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> ResetServer()
    {
        var result = await mediator.Send(new ResetServerConfigCommand(CurrentUser));
        return result.Match<IActionResult>(
            success: config => Ok(ProjectServerConfigForClient(config)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPost("server/branding/assets/{slot}")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    [RequestSizeLimit(2_097_152)]
    public async Task<IActionResult> UploadBrandingAsset(
        string slot,
        IFormFile? file,
        [FromServices] IBrandingAssetService brandingAssetService,
        CancellationToken ct)
    {
        if (!brandingAssetService.IsValidSlot(slot))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = $"Slot de branding inválido: '{slot}'." } } });

        if (file is null || file.Length <= 0)
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = "Selecione um arquivo de imagem para enviar." } } });

        if (file.Length > 2_097_152)
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = "Arquivo excede o limite de upload." } } });

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await brandingAssetService.UploadAsync(slot, stream, CurrentUser, ct);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = ex.Message } } });
        }
    }

    [HttpDelete("server/branding/assets/{slot}")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> DeleteBrandingAsset(
        string slot,
        [FromServices] IBrandingAssetService brandingAssetService,
        CancellationToken ct)
    {
        if (!brandingAssetService.IsValidSlot(slot))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = $"Slot de branding inválido: '{slot}'." } } });

        try
        {
            var result = await brandingAssetService.DeleteAsync(slot, CurrentUser, ct);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = ex.Message } } });
        }
    }

    /// <summary>
    /// Impacto de bloquear campos no servidor: overrides de clientes/sites que a
    /// cascata removeria. Usado para confirmar antes de aplicar locks.
    /// </summary>
    [HttpPost("server/locks/impact")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetLocksImpact([FromBody] LockImpactRequest request)
    {
        var result = await mediator.Send(new GetServerLocksImpactQuery(request.Fields ?? []));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>Exporta a configuração do servidor sem segredos.</summary>
    [HttpGet("server/export")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> ExportServer()
    {
        var result = await mediator.Send(new ExportServerConfigurationQuery());
        return result.Match<IActionResult>(
            // O handler de export zera os segredos de storage/IA, mas o BLOB de
            // e-mail e as colunas cifradas ainda podem carregar valor num backup
            // restaurado de outro ambiente — segunda barreira aqui, no ponto em
            // que o payload sai do processo.
            success: export => Ok(RedactExportEmailSecrets(export)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>
    /// Tira do export qualquer resíduo de segredo de e-mail (blob + colunas
    /// cifradas). O export é um arquivo que circula por e-mail/ticket do
    /// operador — exatamente o lugar onde um segredo cifrado com a chave da
    /// instalação não pode aparecer.
    /// </summary>
    private static ServerConfigurationExport RedactExportEmailSecrets(ServerConfigurationExport export)
    {
        var settings = export.Settings;
        // JsonObject não expõe Keys: materializa os nomes antes de mutar (mutar
        // durante a enumeração invalida o enumerador).
        foreach (var key in settings.Select(pair => pair.Key).ToArray())
        {
            if (key.StartsWith("email", StringComparison.OrdinalIgnoreCase) &&
                key.EndsWith("Encrypted", StringComparison.OrdinalIgnoreCase))
            {
                settings[key] = string.Empty;
                continue;
            }

            if (key.Equals("emailSettingsJson", StringComparison.OrdinalIgnoreCase) &&
                settings[key] is JsonValue value &&
                value.TryGetValue<string>(out var json) &&
                !string.IsNullOrWhiteSpace(json))
            {
                settings[key] = RedactEmailSecretsInJson(json) ?? "{}";
            }
        }

        return export with { Settings = settings };
    }

    /// <summary>Importa configuração exportada (merge validado). DryRun só valida as chaves.</summary>
    [HttpPost("server/import")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> ImportServer([FromBody] ServerImportRequest request)
    {
        var result = await mediator.Send(
            new ImportServerConfigurationCommand(request.Settings ?? [], request.DryRun, CurrentUser));

        if (result.IsSuccess)
            await ApplyScheduleSafeAsync();

        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>Testa a API key de IA armazenada (write-only) contra o provider.</summary>
    [HttpPost("server/ai/test")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> TestStoredAiKey(CancellationToken ct)
    {
        var result = await mediator.Send(new TestStoredAiKeyCommand(), ct);
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPost("server/object-storage/test")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> TestObjectStorage(
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
        Discovery.Core.ValueObjects.ObjectStorageDraftInput? draft,
        CancellationToken ct)
    {
        var result = await mediator.Send(new TestObjectStorageCommand(draft), ct);
        return result.Match<IActionResult>(success: Ok, failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPost("server/object-storage/cors-probe")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> CreateObjectStorageCorsProbe(
        [FromServices] IObjectStorageProviderFactory storageFactory,
        CancellationToken ct)
    {
        try
        {
            var effective = await storageFactory.ResolveEffectiveSettingsAsync(ct);
            if (!effective.Configured)
                return BadRequest(new { errors = new[] { new { Code = "NotConfigured", Message = "Configure e salve o Object Storage antes de testar o CORS." } } });

            var objectKey = $"diagnostics/cors-probe-{Guid.NewGuid():N}.txt";
            var storage = await storageFactory.CreateObjectStorageServiceAsync(ct);
            var uploadUrl = await storage.GetPresignedUploadUrlAsync(objectKey, ttlMinutes: 2, "text/plain", ct);
            return Ok(new { objectKey, uploadUrl });
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or Discovery.Core.ValueObjects.ObjectStorageNotConfiguredException
            or NotSupportedException)
        {
            return BadRequest(new { errors = new[] { new { Code = "StorageError", Message = ex.Message } } });
        }
    }

    [HttpDelete("server/object-storage/cors-probe")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> DeleteObjectStorageCorsProbe(
        [FromQuery] string objectKey,
        [FromServices] IObjectStorageProviderFactory storageFactory,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(objectKey)
            || !objectKey.StartsWith("diagnostics/cors-probe-", StringComparison.Ordinal)
            || objectKey.Contains("..", StringComparison.Ordinal))
        {
            return BadRequest(new { errors = new[] { new { Code = "Validation", Message = "Chave de diagnóstico inválida." } } });
        }

        try
        {
            var storage = await storageFactory.CreateObjectStorageServiceAsync(ct);
            await storage.DeleteAsync(objectKey, ct);
            return NoContent();
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or Discovery.Core.ValueObjects.ObjectStorageNotConfiguredException
            or NotSupportedException)
        {
            return BadRequest(new { errors = new[] { new { Code = "StorageError", Message = ex.Message } } });
        }
    }

    [HttpPost("server/nats/test")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> TestNats([FromBody] NatsConnectionTestRequest req, CancellationToken ct)
    {
        var result = await mediator.Send(
            new TestNatsConnectionCommand(req.Url ?? string.Empty, req.User, req.Password), ct);
        return result.Match<IActionResult>(success: Ok, failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPatch("server/nats")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> PatchNats([FromBody] Dictionary<string, object> updates)
    {
        var result = await mediator.Send(new PatchNatsConfigCommand(updates, CurrentUser));
        return result.Match<IActionResult>(success: Ok, failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>
    /// Obtém as configurações globais de anexos de tickets (habilitado, tamanho máximo, tipos permitidos).
    /// </summary>
    [HttpGet("server/ticket-attachments")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetTicketAttachmentSettings()
    {
        var result = await mediator.Send(new GetTicketAttachmentSettingsQuery());
        return result.Match<IActionResult>(success: Ok, failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPut("server/ticket-attachments")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> UpdateTicketAttachmentSettings([FromBody] TicketAttachmentSettings settings)
    {
        var result = await mediator.Send(new UpdateTicketAttachmentSettingsCommand(settings, CurrentUser));
        return result.Match<IActionResult>(
            success: config => Ok(TicketAttachmentSettings.FromJson(config.TicketAttachmentSettingsJson)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    // ── E-mail (SMTP) ──────────────────────────────────────────────────
    //
    // Endpoints de OPERAÇÃO da tela de e-mail. Os campos em si são salvos pelo
    // PATCH/PUT de configuração já existente (as colunas Email* estão no catálogo
    // de campos gerenciados); o que vive aqui é o que precisa de I/O fora do
    // banco: descoberta automática, teste de conexão, envio de teste, verificação
    // de DNS e leitura da caixa de saída.
    //
    // Regras que valem para TODOS:
    //  1) nenhuma resposta devolve senha/token (nem do draft que o operador mandou);
    //  2) o "draft" permite testar ANTES de salvar e nunca é persistido;
    //  3) endpoints que testam credencial têm rate limit por usuário — sem isso
    //     viram oráculo de força bruta contra o SMTP (o atacante autenticado
    //     testaria senhas em massa e a resposta diria "usuário/senha recusados").

    /// <summary>
    /// Detecta automaticamente o servidor SMTP a partir do e-mail do operador.
    /// Não persiste nada: devolve a sugestão e a trilha de tentativas para a tela.
    /// </summary>
    [HttpPost("server/email/autoconfig")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> AutoconfigServerEmail(
        [FromBody] EmailAutoconfigRequest request,
        [FromServices] IEmailAutoconfigService autoconfig,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request?.Email) || !EmailSettingsCatalog.IsValidAddress(request.Email))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = "Informe um e-mail válido para detectar o servidor." } } });

        var result = await autoconfig.DetectAsync(request.Email.Trim(), ct);
        return Ok(ProjectAutoconfigForClient(result));
    }

    /// <summary>
    /// Detecta o servidor SMTP no escopo do cliente (mesma detecção; o escopo
    /// existe para o operador não precisar de permissão global para configurar o
    /// cliente dele).
    /// </summary>
    [HttpPost("clients/{clientId:guid}/email/autoconfig")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> AutoconfigClientEmail(
        Guid clientId,
        [FromBody] EmailAutoconfigRequest request,
        [FromServices] IEmailAutoconfigService autoconfig,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request?.Email) || !EmailSettingsCatalog.IsValidAddress(request.Email))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = "Informe um e-mail válido para detectar o servidor." } } });

        var result = await autoconfig.DetectAsync(request.Email.Trim(), ct);
        return Ok(ProjectAutoconfigForClient(result));
    }

    /// <summary>Detecta o servidor SMTP no escopo do site.</summary>
    [HttpPost("sites/{siteId:guid}/email/autoconfig")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> AutoconfigSiteEmail(
        Guid siteId,
        [FromBody] EmailAutoconfigRequest request,
        [FromServices] IEmailAutoconfigService autoconfig,
        [FromServices] IScopeContext scopeContext,
        [FromServices] ISiteRepository siteRepo,
        CancellationToken ct)
    {
        if (await EnsureSiteConfigAccessAsync(siteId, ActionType.View, scopeContext, siteRepo) is { } denied)
            return denied;

        if (string.IsNullOrWhiteSpace(request?.Email) || !EmailSettingsCatalog.IsValidAddress(request.Email))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = "Informe um e-mail válido para detectar o servidor." } } });

        var result = await autoconfig.DetectAsync(request.Email.Trim(), ct);
        return Ok(ProjectAutoconfigForClient(result));
    }

    /// <summary>
    /// Testa a conexão SMTP sem enviar e-mail: conecta, faz EHLO, negocia
    /// STARTTLS/SSL quando a configuração pede e autentica.
    ///
    /// Aceita "draft": o operador testa antes de salvar. O draft NUNCA é
    /// persistido — é só o candidato desta chamada. Sem draft, testa o que está
    /// gravado (com os segredos vindos das colunas cifradas).
    /// </summary>
    [HttpPost("server/email/test-connection")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> TestServerEmailConnection(
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
        EmailSettingsDraft? draft,
        [FromServices] IEmailSender emailSender,
        [FromServices] IEmailSettingsResolver emailSettingsResolver,
        CancellationToken ct)
    {
        if (CheckEmailTestRateLimit("test-connection") is { } limited)
            return limited;

        var effective = await BuildEffectiveSettingsAsync(draft, emailSettingsResolver, ct);
        var (isValid, errors) = EmailSettingsValidator.Validate(effective);
        if (!isValid)
            return BadRequest(new { errors = errors.Select(e => new { Code = "VALIDATION", Message = e }) });

        var probe = await EmailConnectionProbe.ProbeAsync(effective, ct);
        return Ok(new
        {
            ok = probe.Ok,
            transport = EmailSettingsCatalog.DescribeTransport(effective),
            server = $"{effective.Host}:{effective.Port}",
            auth = probe.AuthOk,
            error = probe.Error,
            warnings = EmailSettingsValidator.Warnings(effective),
        });
    }

    /// <summary>
    /// Envia uma mensagem de teste para o destinatário informado, respeitando o
    /// modo de teste (que redireciona e marca [TESTE]).
    /// </summary>
    [HttpPost("server/email/test-send")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> SendServerEmailTest(
        [FromBody] EmailTestSendRequest request,
        [FromServices] IEmailSender emailSender,
        [FromServices] IEmailSettingsResolver emailSettingsResolver,
        [FromServices] IEmailOutboxService outboxService,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request?.To) || !EmailSettingsCatalog.IsValidAddress(request.To))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = "Informe um destinatário válido para o teste." } } });

        if (CheckEmailTestRateLimit("test-send") is { } limited)
            return limited;

        var effective = await BuildEffectiveSettingsAsync(request.Draft, emailSettingsResolver, ct);

        var message = new EmailMessage(
            To: request.To.Trim(),
            Subject: "Teste de envio de e-mail — Discovery RMM",
            HtmlBody: null,
            TextBody: "Este é um e-mail de teste enviado pela configuração de e-mail do Discovery RMM.\n"
                + "Se você o recebeu, o servidor SMTP está configurado corretamente.",
            FromAddress: effective.FromAddress,
            FromName: effective.FromName,
            ReplyTo: effective.ReplyTo);

        // O roteador aplica test-mode e rate limit: o retorno já diz o transporte.
        var result = await emailSender.SendAsync(message, effective, ct);
        try
        {
            await outboxService.RecordImmediateResultAsync(message, result, source: "test-send", ct: ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao registrar envio de teste no histórico de e-mail.");
        }

        return Ok(result);
    }

    /// <summary>
    /// Verifica SPF/DKIM/DMARC do domínio do remetente por DNS (TXT).
    /// Devolve os achados e avisos — nunca bloqueia nada: são recomendações de
    /// entregabilidade, não pré-requisito para enviar.
    /// </summary>
    [HttpPost("server/email/verify-domain")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> VerifyServerEmailDomain(
        [FromBody] EmailVerifyDomainRequest request,
        [FromServices] IEmailSettingsResolver emailSettingsResolver,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request?.FromAddress) || !EmailSettingsCatalog.IsValidAddress(request.FromAddress))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = "Informe um endereço de remetente válido." } } });

        if (CheckEmailTestRateLimit("verify-domain") is { } limited)
            return limited;

        var from = request.FromAddress.Trim();
        var domain = from[(from.LastIndexOf('@') + 1)..];

        var result = await EmailDomainVerifier.VerifyAsync(domain, request.Selector, ct);

        var warnings = new List<string>(result.Warnings);

        // Aviso de desalinhamento: o SMTP autentica com um usuário que pode ser de
        // OUTRO domínio. Sem isso o operador veria "SPF/DKIM OK" para o domínio do
        // remetente enquanto o servidor enviaria em nome de outro — configuração
        // que entrega no spam e é difícil de explicar depois.
        var effective = await emailSettingsResolver.ResolveServerAsync(ct);
        if (!string.IsNullOrWhiteSpace(effective.Username) && effective.Username.Contains('@'))
        {
            var usernameDomain = effective.Username[(effective.Username.LastIndexOf('@') + 1)..];
            if (!string.Equals(usernameDomain, domain, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(
                    $"O usuário SMTP configurado é de outro domínio ('{usernameDomain}') e o remetente é de '{domain}'. " +
                    "Isso costuma fazer o e-mail cair em spam; alinhe o remetente ao domínio autenticado.");
            }
        }

        return Ok(new
        {
            spf = result.Spf,
            dkim = result.Dkim,
            dmarc = result.Dmarc,
            warnings,
        });
    }

    /// <summary>
    /// Lista as últimas mensagens da caixa de saída em arquivo (.eml), com corpo.
    /// É a forma de inspecionar o que "sairia" quando o envio real está desligado
    /// (EmailEnabled=false) ou o modo de teste está ligado — o padrão do produto.
    /// </summary>
    [HttpGet("server/email/outbox")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetEmailOutbox(
        [FromQuery] int take,
        [FromServices] FileDropEmailSender fileDrop,
        CancellationToken ct)
    {
        // Teto de 200: a tela mostra uma lista curta e cada item lê o arquivo do
        // disco inteiro. Deixar "take" livre transformaria o endpoint num
        // amplificador de I/O trivial de disparar.
        var bounded = Math.Clamp(take <= 0 ? 50 : take, 1, 200);

        var items = await fileDrop.ListRecentAsync(bounded);
        var result = new List<object>(items.Count);

        foreach (var item in items)
        {
            // ListRecentAsync já devolve tudo que a tela precisa, mas o corpo só
            // vem em ReadAsync — lemos aqui para o visualizador funcionar sem uma
            // segunda chamada por item.
            EmailDropMessage? full = null;
            try
            {
                full = await fileDrop.ReadAsync(item.Id);
            }
            catch (Exception ex)
            {
                // Um .eml ilegível não pode derrubar a listagem inteira.
                logger.LogDebug(ex, "Falha ao ler a mensagem {Id} da caixa de saída.", item.Id);
            }

            result.Add(new
            {
                item.Id,
                item.To,
                item.From,
                item.Subject,
                item.Date,
                item.Transport,
                item.SizeBytes,
                item.HasAttachments,
                htmlBody = full?.HtmlBody,
                textBody = full?.TextBody,
                attachmentNames = full?.AttachmentNames ?? Array.Empty<string>(),
            });
        }

        return Ok(new { total = result.Count, items = result });
    }

    [HttpDelete("server/email/outbox")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> ClearEmailOutbox(
        [FromServices] FileDropEmailSender fileDrop,
        CancellationToken ct)
    {
        var deleted = await fileDrop.ClearAllAsync(ct);
        return Ok(new { deleted });
    }

    [HttpPost("server/email/outbox/{id}/resend")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> ResendOutboxEmail(
        string id,
        [FromServices] FileDropEmailSender fileDrop,
        [FromServices] IEmailSender emailSender,
        [FromServices] IEmailSettingsResolver emailSettingsResolver,
        [FromServices] IEmailOutboxService outboxService,
        CancellationToken ct)
    {
        if (CheckEmailTestRateLimit("outbox-resend") is { } limited)
            return limited;

        var full = await fileDrop.ReadAsync(id);
        if (full is null)
            return NotFound(new { error = "Mensagem não encontrada na caixa de saída." });

        var effective = await emailSettingsResolver.ResolveServerAsync(ct);

        var toAddress = full.Metadata.To.Trim();
        string? toDisplayName = null;
        if (MimeKit.InternetAddressList.TryParse(full.Metadata.To, out var parsedList))
        {
            var mailbox = parsedList.Mailboxes.FirstOrDefault();
            if (mailbox is not null && !string.IsNullOrWhiteSpace(mailbox.Address))
            {
                toAddress = mailbox.Address.Trim();
                toDisplayName = string.IsNullOrWhiteSpace(mailbox.Name) ? null : mailbox.Name.Trim();
            }
        }

        var msg = new EmailMessage(
            To: toAddress,
            Subject: full.Metadata.Subject,
            HtmlBody: full.HtmlBody,
            TextBody: full.TextBody,
            FromAddress: effective.FromAddress,
            FromName: effective.FromName,
            ReplyTo: effective.ReplyTo,
            ToDisplayName: toDisplayName);

        var result = await emailSender.SendAsync(msg, effective, ct);
        try
        {
            await outboxService.RecordImmediateResultAsync(msg, result, source: "filedrop-resend", ct: ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao registrar reenvio da caixa de saída no histórico.");
        }

        if (result.Sent && string.Equals(result.Transport, SmtpEmailSender.TransportName, StringComparison.OrdinalIgnoreCase))
            await fileDrop.DeleteAsync(id, ct);

        return Ok(result);
    }

    [HttpGet("server/email/history")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetEmailHistory(
        [FromQuery] int take,
        [FromQuery] string? status,
        [FromServices] IEmailOutboxService outboxService,
        CancellationToken ct)
    {
        var bounded = Math.Clamp(take <= 0 ? 50 : take, 1, 200);
        var history = await outboxService.ListHistoryAsync(bounded, status, ct);
        return Ok(history);
    }

    [HttpPost("server/email/history/{id:guid}/retry")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> RetryEmailHistory(
        Guid id,
        [FromServices] IEmailOutboxService outboxService,
        CancellationToken ct)
    {
        if (CheckEmailTestRateLimit("history-retry") is { } limited)
            return limited;

        var updated = await outboxService.RetryAsync(id, ct);
        if (updated is null)
            return NotFound(new { error = "Registro de envio não encontrado." });

        return Ok(updated);
    }

    [HttpPost("server/email/preview-template")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> PreviewEmailTemplate(
        [FromBody] EmailTemplatePreviewRequest? request,
        [FromServices] IConfigurationResolver configResolver,
        [FromServices] IEmailTemplateRenderer renderer,
        CancellationToken ct)
    {
        var server = await configResolver.GetServerAsync();
        BrandingSettings? branding = null;
        if (BrandingSettingsValidator.TryParseAndNormalize(server.BrandingSettingsJson, out var parsedBranding, out _))
            branding = parsedBranding;

        var key = string.IsNullOrWhiteSpace(request?.TemplateKey) ? "ticket-created" : request.TemplateKey.Trim().ToLowerInvariant();
        var (template, sampleData) = BuildSampleEmailTemplate(key, branding);
        var (html, text) = renderer.RenderAsync(template, sampleData, branding, ct);

        // Substitui assunto com os mesmos placeholders básicos
        var renderedSubject = template.Subject;
        foreach (var (k, v) in sampleData)
            renderedSubject = renderedSubject.Replace($"{{{{{k}}}}}", v?.ToString() ?? string.Empty, StringComparison.Ordinal);

        return Ok(new { templateKey = key, subject = renderedSubject, html, text });
    }

    private static (EmailTemplate Template, Dictionary<string, object?> Data) BuildSampleEmailTemplate(string key, BrandingSettings? branding)
    {
        var brandName = !string.IsNullOrWhiteSpace(branding?.ApplicationName)
            ? branding!.ApplicationName!
            : !string.IsNullOrWhiteSpace(branding?.CompanyName)
                ? branding!.CompanyName!
                : "Discovery RMM";

        return key switch
        {
            "test" => (
                new EmailTemplate(
                    "Teste de envio de e-mail — {{brand.applicationName}}",
                    "<p>Olá <strong>{{recipient.name}}</strong>,</p><p>Este é um e-mail de teste enviado pela configuração SMTP do servidor.</p><p>Se você o recebeu, a integração de e-mail está operacional.</p>",
                    "Olá {{recipient.name}}, este é um e-mail de teste enviado pela configuração SMTP do servidor."),
                new Dictionary<string, object?> { ["recipient.name"] = "Administrador", ["brand.applicationName"] = brandName }
            ),
        "ticket-updated" => (
            new EmailTemplate(
                "[Chamado #{{ticket.number}}] Atualização: {{ticket.title}}",
                "<p>Olá <strong>{{recipient.name}}</strong>,</p><p>O chamado <strong>#{{ticket.number}} — {{ticket.title}}</strong> foi atualizado para o status <strong>{{ticket.status}}</strong>.</p><p><em>Comentário:</em> {{ticket.comment}}</p>",
                "Chamado #{{ticket.number}} ({{ticket.title}}) atualizado para {{ticket.status}}: {{ticket.comment}}"),
            new Dictionary<string, object?>
            {
                ["recipient.name"] = "Maria Silva",
                ["ticket.number"] = "1042",
                ["ticket.title"] = "Impressora fiscal sem comunicação",
                ["ticket.status"] = "Em atendimento",
                ["ticket.comment"] = "Driver reinstalado e fila reiniciada no PDV-03."
            }
        ),
        "sensor-alert" => (
            new EmailTemplate(
                "[Alerta {{alert.severity}}] {{agent.hostname}}: {{sensor.name}}",
                "<p>Um sensor entrou em estado crítico no dispositivo <strong>{{agent.hostname}}</strong>:</p><ul><li><strong>Sensor:</strong> {{sensor.name}}</li><li><strong>Valor atual:</strong> {{alert.value}}</li><li><strong>Cliente / Site:</strong> {{client.name}} / {{site.name}}</li></ul>",
                "Alerta {{alert.severity}} em {{agent.hostname}}: {{sensor.name}} = {{alert.value}} ({{client.name}} / {{site.name}})"),
            new Dictionary<string, object?>
            {
                ["alert.severity"] = "Crítico",
                ["agent.hostname"] = "SRV-SQL-01",
                ["sensor.name"] = "Uso de Disco (C:)",
                ["alert.value"] = "96.4%",
                ["client.name"] = "Empresa Exemplo",
                ["site.name"] = "Matriz"
            }
        ),
        "file-share" => (
            new EmailTemplate(
                "Arquivo compartilhado com você: {{file.name}}",
                "<p>Olá,</p><p>Um arquivo seguro foi compartilhado com você:</p><p><strong>{{file.name}}</strong> ({{file.size}})</p><p>Validade do link: <strong>{{link.expiresAt}}</strong>.</p>",
                "Arquivo compartilhado: {{file.name}} ({{file.size}}). Validade: {{link.expiresAt}}."),
            new Dictionary<string, object?>
            {
                ["file.name"] = "Relatorio-Inventario-Mensal.pdf",
                ["file.size"] = "2,4 MB",
                ["link.expiresAt"] = "21/12/2026 18:00"
            }
        ),
        "deploy-invite" => (
            new EmailTemplate(
                "Convite de instalação do agente ({{scope.label}}) — {{brand.applicationName}}",
                "<p>Olá <strong>{{recipient.name}}</strong>,</p><p>Você recebeu um convite para instalar e registrar o agente <strong>{{brand.applicationName}}</strong> no ambiente <strong>{{scope.label}}</strong>.</p><h3 style=\"margin:16px 0 8px 0;font-size:15px;\">1. Baixe e instale o agente</h3><p><a href=\"{{installer.downloadUrl}}\" style=\"display:inline-block;padding:10px 18px;background:{{brand.primaryColor}};color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;\">Baixar instalador do agente</a></p><h3 style=\"margin:16px 0 8px 0;font-size:15px;\">2. Registre o agente com este convite</h3><p>Salve e abra o arquivo anexo <code>{{invite.fileName}}</code> ou utilize o código de inscrição abaixo:</p><pre style=\"padding:10px;background:#f6f8fa;border:1px solid #d1d9e0;border-radius:6px;font-family:Consolas,Menlo,monospace;font-size:12px;\">{{invite.enrollmentCode}}</pre><p style=\"font-size:12px;color:#59636e;\"><strong>Tipo:</strong> {{invite.usageMode}} &middot; <strong>Válido até:</strong> {{invite.expiresAt}}</p>",
                "Olá {{recipient.name}}, instale o agente em {{installer.downloadUrl}} e abra o anexo {{invite.fileName}} ou use o código {{invite.enrollmentCode}}."),
            new Dictionary<string, object?>
            {
                ["recipient.name"] = "Carlos Pereira",
                ["scope.label"] = "Empresa Exemplo / Matriz",
                ["brand.applicationName"] = brandName,
                ["installer.downloadUrl"] = "https://rmm.exemplo.com/api/v1/download/agent/generic",
                ["invite.fileName"] = "discovery-agent.dagent",
                ["invite.enrollmentCode"] = "mdz_deploy_exemplo@rmm.exemplo.com",
                ["invite.usageMode"] = "Uso único",
                ["invite.expiresAt"] = "25/12/2026 18:00 UTC"
            }
        ),
        _ => (
            new EmailTemplate(
                "[Chamado #{{ticket.number}}] Novo chamado aberto: {{ticket.title}}",
                "<p>Olá <strong>{{recipient.name}}</strong>,</p><p>Seu chamado <strong>#{{ticket.number}}</strong> foi registrado com prioridade <strong>{{ticket.priority}}</strong>.</p><p>{{ticket.description}}</p>",
                "Chamado #{{ticket.number}} registrado ({{ticket.priority}}): {{ticket.description}}"),
            new Dictionary<string, object?>
            {
                ["recipient.name"] = "João Santos",
                ["ticket.number"] = "1043",
                ["ticket.title"] = "Lentidão ao acessar ERP",
                ["ticket.priority"] = "Alta",
                ["ticket.description"] = "Usuários do financeiro relatam timeout desde as 09:30."
            }
        ),
        };
    }

    /// <summary>
    /// Projeta o resultado da descoberta para o cliente. O caminho NÃO devolve
    /// segredo nenhum — a descoberta não autentica — mas a projeção existe para
    /// garantir que a sugestão nunca carregue Password/ApiToken caso a
    /// implementação mude, e para anexar o texto humano do transporte.
    /// </summary>
    private static object ProjectAutoconfigForClient(EmailAutoconfigResult result) => new
    {
        result.Found,
        suggested = result.Suggested is null ? null : new
        {
            result.Suggested.Enabled,
            result.Suggested.Host,
            result.Suggested.Port,
            security = result.Suggested.Security.ToString(),
            transport = EmailSettingsCatalog.DescribeTransport(result.Suggested),
            result.Suggested.Username,
            result.Suggested.FromAddress,
            result.Suggested.FromName,
            result.Suggested.ReplyTo,
            result.Suggested.TimeoutSeconds,
            result.Suggested.Provider,
            result.Suggested.DetectionSource,
            result.Suggested.DetectedAtUtc,
            // Sinaliza que a senha precisará ser preenchida: a descoberta acha o
            // servidor, nunca a credencial.
            passwordRequired = true,
        },
        steps = result.Steps,
        result.Provider,
        result.Error,
    };

    /// <summary>
    /// Monta a configuração efetiva para um teste: o draft (se veio) sobre a
    /// configuração resolvida, ou a própria configuração resolvida.
    ///
    /// O draft é mesclado com a MESMA regra de herança do merge real
    /// (<see cref="EmailSettingsMerger"/>), para o teste refletir exatamente o
    /// que aconteceria ao salvar.
    /// </summary>
    private static async Task<EmailSettings> BuildEffectiveSettingsAsync(
        EmailSettingsDraft? draft,
        IEmailSettingsResolver resolver,
        CancellationToken ct)
    {
        var saved = await resolver.ResolveServerAsync(ct);
        if (draft is null)
            return saved;

        var candidate = new EmailSettings
        {
            Enabled = true,
            Host = draft.Host,
            Port = draft.Port > 0 ? draft.Port : saved.Port,
            Security = draft.Security,
            AllowInsecureTransport = draft.AllowInsecureTransport,
            Username = draft.Username,
            Password = draft.Password,
            ApiToken = draft.ApiToken,
            FromAddress = draft.FromAddress,
            FromName = draft.FromName,
            ReplyTo = draft.ReplyTo,
            TimeoutSeconds = draft.TimeoutSeconds,
        };

        // O draft vence campo a campo o que está salvo, EXCETO os segredos: um
        // draft sem senha (o console nunca devolve o valor) deve usar a senha
        // gravada, senão o teste de conexão falharia dizendo "usuário/senha
        // recusados" para uma configuração que está correta.
        return EmailSettingsCatalog.Normalize(candidate with
        {
            Username = string.IsNullOrWhiteSpace(draft.Username) ? saved.Username : draft.Username,
            Password = string.IsNullOrWhiteSpace(draft.Password) ? saved.Password : draft.Password,
            ApiToken = string.IsNullOrWhiteSpace(draft.ApiToken) ? saved.ApiToken : draft.ApiToken,
        });
    }

    /// <summary>
    /// Rate limit por usuário para os endpoints que TESTAM credencial.
    ///
    /// Sem isto, um usuário autenticado com permissão de configuração poderia
    /// usar o test-connection como oráculo de força bruta contra o SMTP (a
    /// resposta distingue "usuário/senha recusados" de "não foi possível
    /// conectar"), e o test-send como caminho para disparar e-mail em massa pelo
    /// servidor da instalação.
    ///
    /// Implementação própria (contador em memória por usuário + janela) em vez do
    /// rate limiter global do ASP.NET: aquele é particionado por IP no pipeline e
    /// NÃO enxerga o usuário autenticado — num escritório atrás de um NAT, todos
    /// compartilhariam a cota e um operador sozinho esgotaria a dos colegas.
    /// Devolve o IActionResult 429 quando o limite estoura, ou null quando passa.
    /// </summary>
    private IActionResult? CheckEmailTestRateLimit(string operation)
    {
        var user = CurrentUser ?? "anonymous";
        var key = $"{operation}:{user}";

        var entry = EmailTestRateLimitState.GetOrAdd(key, _ => new EmailTestRateWindow());
        var now = DateTimeOffset.UtcNow;

        lock (entry)
        {
            if (now - entry.WindowStart >= EmailTestRateWindow.Window)
            {
                entry.WindowStart = now;
                entry.Count = 0;
            }

            entry.Count++;
            if (entry.Count > EmailTestRateWindow.PermitLimit)
            {
                logger.LogWarning(
                    "Rate limit do teste de e-mail atingido (operação={Operation}, usuário={User}).",
                    operation, user);
                return StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    errors = new[]
                    {
                        new
                        {
                            Code = "RATE_LIMITED",
                            Message = "Muitas tentativas de teste em sequência. Aguarde um minuto e tente novamente.",
                        },
                    },
                });
            }
        }

        return null;
    }

    /// <summary>Estado em processo dos contadores de teste (por usuário + operação).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, EmailTestRateWindow> EmailTestRateLimitState = new();

    /// <summary>Janela deslizante simples do rate limit de teste.</summary>
    private sealed class EmailTestRateWindow
    {
        /// <summary>Teto por janela: generoso para configuração legítima, apertado contra varredura.</summary>
        public const int PermitLimit = 10;

        public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

        public DateTimeOffset WindowStart { get; set; } = DateTimeOffset.UtcNow;
        public int Count { get; set; }
    }

    // ── Clients ────────────────────────────────────────────────────────

    [HttpGet("clients/{clientId:guid}")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetClient(Guid clientId)
    {
        var result = await mediator.Send(new GetClientConfigQuery(clientId));
        return result.Match<IActionResult>(
            success: c => Ok(ProjectClientConfigForClient(c)),
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPut("clients/{clientId:guid}")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> UpdateClient(Guid clientId, [FromBody] ClientConfiguration config)
    {
        var result = await mediator.Send(new UpdateClientConfigCommand(clientId, config, CurrentUser));
        return result.Match<IActionResult>(
            success: c => Ok(ProjectClientConfigForClient(c)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPatch("clients/{clientId:guid}")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> PatchClient(Guid clientId, [FromBody] Dictionary<string, object> updates)
    {
        var result = await mediator.Send(new PatchClientConfigCommand(clientId, updates, CurrentUser));
        return result.Match<IActionResult>(
            success: c => Ok(ProjectClientConfigForClient(c)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpDelete("clients/{clientId:guid}")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.Delete, ScopeSource.FromRoute)]
    public async Task<IActionResult> DeleteClient(Guid clientId)
    {
        await mediator.Send(new DeleteClientConfigCommand(clientId));
        return NoContent();
    }

    // ── Sites ──────────────────────────────────────────────────────────

    [HttpGet("sites/{siteId:guid}")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSite(
        Guid siteId,
        [FromServices] IScopeContext scopeContext,
        [FromServices] ISiteRepository siteRepo)
    {
        if (await EnsureSiteConfigAccessAsync(siteId, ActionType.View, scopeContext, siteRepo) is { } denied)
            return denied;

        var result = await mediator.Send(new GetSiteConfigQuery(siteId));
        return result.Match<IActionResult>(
            success: c => Ok(ProjectSiteConfigForClient(c)),
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPut("sites/{siteId:guid}")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateSite(
        Guid siteId,
        [FromBody] SiteConfiguration config,
        [FromServices] IScopeContext scopeContext,
        [FromServices] ISiteRepository siteRepo)
    {
        if (await EnsureSiteConfigAccessAsync(siteId, ActionType.Edit, scopeContext, siteRepo) is { } denied)
            return denied;

        var result = await mediator.Send(new UpdateSiteConfigCommand(siteId, config, CurrentUser));
        return result.Match<IActionResult>(
            success: c => Ok(ProjectSiteConfigForClient(c)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPatch("sites/{siteId:guid}")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> PatchSite(
        Guid siteId,
        [FromBody] Dictionary<string, object> updates,
        [FromServices] IScopeContext scopeContext,
        [FromServices] ISiteRepository siteRepo)
    {
        if (await EnsureSiteConfigAccessAsync(siteId, ActionType.Edit, scopeContext, siteRepo) is { } denied)
            return denied;

        var result = await mediator.Send(new PatchSiteConfigCommand(siteId, updates, CurrentUser));
        return result.Match<IActionResult>(
            success: c => Ok(ProjectSiteConfigForClient(c)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpDelete("sites/{siteId:guid}")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteSite(
        Guid siteId,
        [FromServices] IScopeContext scopeContext,
        [FromServices] ISiteRepository siteRepo)
    {
        if (await EnsureSiteConfigAccessAsync(siteId, ActionType.Delete, scopeContext, siteRepo) is { } denied)
            return denied;

        await mediator.Send(new DeleteSiteConfigCommand(siteId));
        return NoContent();
    }

    /// <summary>
    /// Resolve a configuração efetiva (merged: server → client → site) para um site específico.
    /// </summary>
    [HttpGet("sites/{siteId:guid}/effective")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSiteEffective(
        Guid siteId,
        [FromServices] IScopeContext scopeContext,
        [FromServices] ISiteRepository siteRepo)
    {
        if (await EnsureSiteConfigAccessAsync(siteId, ActionType.View, scopeContext, siteRepo) is { } denied)
            return denied;

        var result = await mediator.Send(new GetSiteEffectiveConfigQuery(siteId));
        return result.Match<IActionResult>(success: Ok, failure: BadRequest);
    }

    /// <summary>Configuração efetiva de um cliente (server → client).</summary>
    [HttpGet("clients/{clientId:guid}/effective")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetClientEffective(Guid clientId)
    {
        var result = await mediator.Send(new GetClientEffectiveConfigQuery(clientId));
        return result.Match<IActionResult>(success: Ok, failure: BadRequest);
    }

    /// <summary>Metadados de edição por campo (origem + locks) no escopo do cliente.</summary>
    [HttpGet("clients/{clientId:guid}/metadata")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetClientMetadata(Guid clientId)
        => await SendMetadata("Client", clientId);

    /// <summary>Metadados de edição por campo (origem + locks) no escopo do site.</summary>
    [HttpGet("sites/{siteId:guid}/metadata")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSiteMetadata(
        Guid siteId,
        [FromServices] IScopeContext scopeContext,
        [FromServices] ISiteRepository siteRepo)
    {
        if (await EnsureSiteConfigAccessAsync(siteId, ActionType.View, scopeContext, siteRepo) is { } denied)
            return denied;

        return await SendMetadata("Site", siteId);
    }

    private async Task<IActionResult> SendMetadata(string entityType, Guid entityId)
    {
        var result = await mediator.Send(new GetConfigurationMetadataQuery(entityType, entityId));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    // ── Processamento em segundo plano (ciclos agendados) ───────────────

    /// <summary>
    /// Configuração efetiva dos ciclos (métricas de atendente e triagem por IA)
    /// para um cliente: global + override do cliente.
    /// </summary>
    [HttpGet("background-processing/effective")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetBackgroundProcessingEffective(
        [FromQuery] Guid? clientId, CancellationToken ct)
    {
        var settings = await configurationResolver.ResolveBackgroundProcessingAsync(clientId, ct);
        return Ok(settings);
    }

    /// <summary>Última execução (e resumo) dos ciclos por escopo de cliente.</summary>
    [HttpGet("background-processing/status")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetBackgroundProcessingStatus(
        [FromQuery] Guid? clientId, CancellationToken ct)
    {
        var query = db.ProcessingScopeStates.AsNoTracking();
        if (clientId.HasValue)
            query = query.Where(state => state.ScopeId == clientId.Value);

        var states = await query
            .OrderBy(state => state.ScopeType)
            .ThenBy(state => state.ScopeId)
            .ToListAsync(ct);

        return Ok(states);
    }

    /// <summary>
    /// Tick aplicado vs desejado por processo, kill switch e próximo disparo.
    /// </summary>
    [HttpGet("background-processing/schedule")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetBackgroundProcessingSchedule(CancellationToken ct)
        => Ok(await scheduleService.GetStatusAsync(ct));

    /// <summary>
    /// Pede o recálculo forçado (backfill) dos snapshots de métricas do escopo
    /// informado (null = global). O trabalho roda em lotes no job de backfill.
    /// </summary>
    [HttpPost("background-processing/backfill")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> RequestBackgroundProcessingBackfill(
        [FromQuery] Guid? clientId,
        [FromQuery] bool purgeOrphans,
        [FromServices] IBackgroundProcessingBackfillService backfillService,
        CancellationToken ct)
    {
        var state = await backfillService.RequestAsync(clientId, purgeOrphans, CurrentUser, ct);
        return Accepted(state);
    }

    /// <summary>Cancela um backfill pendente/em andamento do escopo.</summary>
    [HttpPost("background-processing/backfill/cancel")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> CancelBackgroundProcessingBackfill(
        [FromQuery] Guid? clientId,
        [FromServices] IBackgroundProcessingBackfillService backfillService,
        CancellationToken ct)
    {
        var cancelled = await backfillService.CancelAsync(clientId, CurrentUser, ct);
        return cancelled ? NoContent() : NotFound();
    }

    // ── AI ─────────────────────────────────────────────────────────────

    [HttpGet("ai/credentials")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetAiCredentials(CancellationToken ct)
    {
        var result = await mediator.Send(new GetAiCredentialsQuery(), ct);
        return result.Match<IActionResult>(
            success: list => Ok(list.Select(ProjectAiCredentialForClient)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPost("ai/credentials")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> CreateAiCredential([FromBody] AiProviderCredential credential, CancellationToken ct)
    {
        var result = await mediator.Send(new CreateAiCredentialCommand(credential), ct);
        return result.Match<IActionResult>(
            success: cred => Ok(ProjectAiCredentialForClient(cred)),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpDelete("ai/credentials/{credentialId:guid}")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Delete, ScopeSource.Global)]
    public async Task<IActionResult> DeleteAiCredential(Guid credentialId, CancellationToken ct)
    {
        await mediator.Send(new DeleteAiCredentialCommand(credentialId), ct);
        return NoContent();
    }

    [HttpGet("ai/models")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetAiModels([FromQuery] Guid? clientId = null, [FromQuery] Guid? siteId = null, [FromQuery] string? search = null, CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetAiModelsQuery(clientId, siteId, search), ct);
        return result.Match<IActionResult>(success: Ok, failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    // ── AI Key Validation ─────────────────────────────────────────────────

    /// <summary>
    /// Valida uma API key contra o provider (GET /auth/key no OpenRouter; GET /models nos demais provedores).
    /// </summary>
    [HttpPost("ai/validate-key")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Execute, ScopeSource.Global)]
    public async Task<IActionResult> ValidateAiKey([FromBody] AiKeyValidationRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            return BadRequest(new { errors = new[] { new { Code = "VALIDATION", Message = "API key é obrigatória." } } });

        var provider = !string.IsNullOrWhiteSpace(request.Provider)
            ? request.Provider
            : AIIntegrationSettings.ProviderOpenRouter;

        var baseUrl = !string.IsNullOrWhiteSpace(request.BaseUrl)
            ? request.BaseUrl
            : provider.ToLowerInvariant() switch
            {
                AIIntegrationSettings.ProviderOpenRouter => AIIntegrationSettings.OpenRouterDefaultBaseUrl,
                _ => AIIntegrationSettings.OpenAiDefaultBaseUrl
            };

        try
        {
            var valid = await aiCatalog.ValidateApiKeyAsync(provider, baseUrl, request.ApiKey, ct);
            return Ok(new { valid, provider });
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return Ok(new { valid = false, provider, error = "API key não autorizada (401)." });
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            return Ok(new { valid = false, provider, error = "Acesso negado (403). Verifique as permissões da API key." });
        }
        catch (InvalidOperationException ex)
        {
            return Ok(new { valid = false, provider, error = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao validar API key para provider {Provider}", provider);
            return Ok(new { valid = false, provider, error = $"Erro ao validar: {ex.Message}" });
        }
    }

    // ── OpenRouter Models ──────────────────────────────────────────────────

    /// <summary>
    /// Lista modelos disponíveis diretamente da API OpenRouter (chat, embeddings, rerank).
    /// Cache de 60 minutos, use ?refresh=true para forçar atualização.
    /// </summary>
    [HttpGet("ai/openrouter/models")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetOpenRouterModels(
        [FromQuery] string? modality = null,
        [FromQuery] bool refresh = false,
        CancellationToken ct = default)
    {
        var result = await aiCatalog.ListOpenRouterModelsAsync(modality, refresh, ct);
        return Ok(result);
    }
}

/// <summary>
/// Payload do teste de NATS. Todos os campos são opcionais: a tela envia apenas
/// a URL e as credenciais ficam no servidor. Sem isso o model binding devolvia
/// 400 ("The User/Password field is required") antes de chegar ao validador.
/// </summary>
public record NatsConnectionTestRequest(string? Url, string? User, string? Password);
public record LockImpactRequest(string[] Fields);
public record ServerImportRequest(Dictionary<string, object> Settings, bool DryRun);

/// <summary>Corpo da descoberta automática: só o e-mail do operador.</summary>
public record EmailAutoconfigRequest(string? Email);

/// <summary>
/// Rascunho de configuração de e-mail enviado pelos endpoints de TESTE.
///
/// Existe para o operador testar antes de salvar (a tela não obriga a gravar uma
/// configuração possivelmente errada só para descobrir se ela funciona). NUNCA é
/// persistido. Todos os campos são opcionais: o que não vier é herdado da
/// configuração salva — em especial a SENHA, que o GET nunca devolve.
/// </summary>
public record EmailSettingsDraft(
    string? Host,
    int Port,
    EmailTransportSecurity Security,
    bool AllowInsecureTransport,
    string? Username,
    string? Password,
    string? ApiToken,
    string? FromAddress,
    string? FromName,
    string? ReplyTo,
    int TimeoutSeconds);

/// <summary>Corpo do envio de teste: destinatário obrigatório e draft opcional.</summary>
public record EmailTestSendRequest(string? To, EmailSettingsDraft? Draft);

/// <summary>Corpo da verificação de domínio (SPF/DKIM/DMARC).</summary>
public record EmailVerifyDomainRequest(string? FromAddress, string? Selector);

/// <summary>Corpo do preview de template de e-mail com branding.</summary>
public record EmailTemplatePreviewRequest(string? TemplateKey);
