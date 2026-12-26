using Discovery.Core.DTOs;
using Discovery.Core.Enums;

namespace Discovery.Core.Interfaces;

public interface IAppStoreService
{
    Task<AppCatalogSearchResultDto> SearchCatalogAsync(
        AppInstallationType installationType,
        string? search,
        string? architecture,
        int limit,
        string? cursor,
        CancellationToken cancellationToken = default);

    Task<AppCatalogPackageDto?> GetCatalogPackageByIdAsync(
        AppInstallationType installationType,
        string packageId,
        CancellationToken cancellationToken = default);

    Task<AppCatalogPackageDto> UpsertCustomCatalogPackageAsync(
        UpsertCustomAppCatalogPackageRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Remove o instalador publicado do pacote custom (best-effort no object storage)
    /// mantendo o pacote. Retorna <c>false</c> se o pacote não existir ou não for Custom.
    /// </summary>
    Task<bool> DeleteCustomPackageFileAsync(
        string packageId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Remove o ícone/capa publicado do pacote custom (best-effort no object
    /// storage) mantendo o pacote e o instalador. Retorna <c>false</c> se o pacote
    /// não existir ou não for Custom.
    /// </summary>
    Task<bool> DeleteCustomPackageIconAsync(
        string packageId,
        CancellationToken cancellationToken = default);

    Task<AppApprovalRuleResolvedDto> UpsertRuleAsync(
        AppApprovalScopeType scopeType,
        Guid? scopeId,
        AppInstallationType installationType,
        string packageId,
        AppApprovalActionType action,
        bool? autoUpdateEnabled,
        string? reason,
        string? changedBy,
        string? ipAddress,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AppApprovalRuleResolvedDto>> GetRulesByScopeAsync(
        AppApprovalScopeType scopeType,
        Guid? scopeId,
        AppInstallationType installationType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Regras já resolvidas para o escopo, com a cadeia de herança
    /// Global → Cliente → Site → Agente. Usada pela aba Aprovações para mostrar
    /// o que o escopo herda e o que ele sobrescreve.
    /// </summary>
    Task<AppApprovalResolvedPageDto> GetResolvedRulesAsync(
        AppApprovalScopeType scopeType,
        Guid? scopeId,
        AppInstallationType installationType,
        string? search = null,
        CancellationToken cancellationToken = default);

    /// <summary>Remove a regra. Devolve false quando ela não existe (a API responde 404).</summary>
    Task<bool> DeleteRuleAsync(Guid ruleId, CancellationToken cancellationToken = default);

    /// <summary>Remove a regra. Devolve false quando ela não existe (a API responde 404).</summary>
    Task<bool> DeleteRuleAsync(Guid ruleId, string? reason, string? changedBy, string? ipAddress, CancellationToken cancellationToken = default);

    Task<AppApprovalAuditPageDto> GetAuditHistoryAsync(
        AppInstallationType installationType,
        string? packageId,
        AppApprovalScopeType? scopeType,
        Guid? scopeId,
        string? changedBy,
        DateTime? changedFrom,
        DateTime? changedTo,
        AppApprovalAuditChangeType? changeType,
        int limit,
        Guid? cursor,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EffectiveApprovedAppDto>> GetEffectiveAppsAsync(
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        AppInstallationType installationType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retorna uma fatia paginada por offset e o total de apps efetivos.
    /// Quando a política é All, pagina diretamente em SQL na tabela app_packages.
    /// </summary>
    async Task<(IReadOnlyList<EffectiveApprovedAppDto> Items, int TotalCount)> GetEffectiveAppsSliceAsync(
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        AppInstallationType installationType,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        var all = await GetEffectiveAppsAsync(clientId, siteId, agentId, installationType, cancellationToken);
        var ordered = all
            .OrderBy(a => a.PackageId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.InstallationType)
            .ToList();
        var safeSkip = Math.Clamp(skip, 0, ordered.Count);
        var safeTake = Math.Max(take, 0);
        return (ordered.Skip(safeSkip).Take(safeTake).ToList(), ordered.Count);
    }

    /// <summary>
    /// Verifica se um pacote está aprovado pela política da loja para o escopo
    /// informado. Resolve o escopo direto (agente/site/cliente) e, para
    /// PreApproved, avalia as regras efetivas sem enumerar o catálogo.
    /// </summary>
    Task<bool> IsPackageApprovedAsync(
        Guid? clientId,
        Guid? siteId,
        Guid? agentId,
        AppInstallationType installationType,
        string packageId,
        CancellationToken cancellationToken = default);

    Task<EffectiveApprovedAppPageDto> GetEffectiveAppsPageAsync(
        AppApprovalScopeType scopeType,
        Guid? scopeId,
        AppInstallationType installationType,
        string? search,
        int limit,
        string? cursor,
        CancellationToken cancellationToken = default);

    Task<AppApprovalPackageDiffDto> GetPackageDiffAsync(
        AppApprovalScopeType scopeType,
        Guid? scopeId,
        AppInstallationType installationType,
        string packageId,
        CancellationToken cancellationToken = default);

    Task<AppEffectivePackageDiffPageDto> GetEffectiveAppDiffsAsync(
        AppApprovalScopeType scopeType,
        Guid? scopeId,
        AppInstallationType installationType,
        string? search,
        int limit,
        string? cursor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Localiza (e, sem dry-run, remove com auditoria) regras de aprovação Custom
    /// cujo pacote não existe mais no catálogo (removido ou na lixeira).
    /// Double de teste que não implementar herda falha explícita.
    /// </summary>
    Task<CleanupOrphanApprovalRulesResult> CleanupOrphanApprovalRulesAsync(
        bool dryRun,
        string? changedBy,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Cleanup de regras órfãs não implementado neste double de teste.");
}
