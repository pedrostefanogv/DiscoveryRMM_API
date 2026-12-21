using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.ValueObjects;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Serviço para resolver configurações com herança hierárquica.
/// Implementa a lógica de: Server → Client → Site
/// </summary>
public interface IConfigurationResolver
{
    /// <summary>
    /// Obtem a configuração de servidor.
    /// </summary>
    Task<ServerConfiguration> GetServerAsync();
    
    /// <summary>
    /// Obtem a configuração de cliente com valores herdados de servidor.
    /// </summary>
    Task<ClientConfiguration?> GetClientAsync(Guid clientId);
    
    /// <summary>
    /// Obtem a configuração de site com valores herdados de cliente/servidor.
    /// </summary>
    Task<SiteConfiguration?> GetSiteAsync(Guid siteId);
    
    /// <summary>
    /// Obtem o valor efetivo de uma configuração específica, considerando herança.
    /// Busca em: Site (se existir) → Client (se existir) → Server
    /// </summary>
    Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null);
    
    /// <summary>
    /// Obtem um objeto de configuração referenciado por tipo (ex: BrandingSettings).
    /// </summary>
    Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class;
    
    /// <summary>
    /// Obtem as configurações de branding efetivas.
    /// </summary>
    Task<BrandingSettings> GetBrandingSettingsAsync();
    
    /// <summary>
    /// Obtem as configurações de IA efetivas.
    /// </summary>
    Task<AIIntegrationSettings> GetAISettingsAsync();
    
    /// <summary>
    /// Resolve configuração completa para um site sem nenhum valor null (herança aplicada).
    /// </summary>
    Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId);

    /// <summary>
    /// Resolve configuração completa para um cliente (server → client), sem nível de site.
    /// Implementação padrão lança para não quebrar fakes de teste que não a utilizam.
    /// </summary>
    Task<ResolvedConfiguration> ResolveForClientAsync(Guid clientId)
        => throw new NotSupportedException("ResolveForClientAsync não implementado.");

    /// <summary>
    /// Resolve a configuração efetiva do escopo servidor (sem cliente/site),
    /// para gates que precisam validar a política global antes de conhecer um
    /// cliente. Implementação padrão mantém compatibilidade com fakes de teste.
    /// </summary>
    Task<ResolvedConfiguration> ResolveForServerAsync()
        => throw new NotSupportedException("ResolveForServerAsync não implementado.");

    /// <summary>
    /// Resolve a configuração efetiva para um cliente (ou site, quando informado),
    /// incluindo os campos de política do Portal do Cliente e SSO do Agent.
    /// </summary>
    Task<ResolvedConfiguration> ResolveForScopeAsync(Guid clientId, Guid? siteId = null)
        => siteId.HasValue && siteId.Value != Guid.Empty
            ? ResolveForSiteAsync(siteId.Value)
            : ResolveForClientAsync(clientId);

    /// <summary>
    /// Configuração efetiva dos processamentos em segundo plano (métricas de
    /// atendente e triagem por IA) para um cliente: global + override do cliente
    /// (null/Empty = apenas o global). Ausentes no override herdam o global.
    /// </summary>
    Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(
        Guid? clientId, CancellationToken ct = default);

    /// <summary>
    /// Valida se todas as referências de herança estão corretas.
    /// </summary>
    Task ValidateInheritanceAsync();
    
    /// <summary>
    /// Limpa cache de configurações (útil para testes ou refresh forçado).
    /// </summary>
    void ClearCache();
}
