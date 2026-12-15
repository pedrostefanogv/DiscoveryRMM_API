using System.Text.Json.Serialization;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Automation.Commands;

namespace Discovery.Core.Cqrs.Agents.P2p.Commands;

/// <summary>
/// Comando para solicitar pré-carga P2P de packages em um agent específico.
/// O agent decide se executa agora ou adia conforme o score de eleição local
/// (o melhor candidato baixa primeiro; os demais aguardam o artifact aparecer
/// no gossip e replicam via re-seed, sem ir à internet).
/// Handler: Discovery.Infrastructure Cqrs.Agents.CommandHandlers.
/// </summary>
public sealed record RequestP2pPreloadCommand(
    Guid AgentId,
    [property: JsonPropertyName("packages")] List<PreloadPackageRequest> Packages,
    [property: JsonPropertyName("action")] string? Action
) : ICommand<Result<VoidResult>>;

public sealed record PreloadPackageRequest(
    [property: JsonPropertyName("packageId")] string PackageId,
    [property: JsonPropertyName("actionType")] string? ActionType,
    [property: JsonPropertyName("installationType")] string? InstallationType = null,
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("force")] bool Force = false
);

/// <summary>
/// Dispara pré-carga P2P para um escopo (Global, Cliente, Site ou lista
/// específica de agentes), com filtro opcional de tags. Agentes offline têm o
/// comando persistido na fila para execução assim que reconectarem.
/// </summary>
public sealed record RequestP2pPreloadForScopeCommand(
    Guid? ClientId,
    Guid? SiteId,
    IReadOnlyList<Guid>? AgentIds,
    IReadOnlyList<string>? IncludeTags,
    IReadOnlyList<string>? ExcludeTags,
    List<PreloadPackageRequest> Packages,
    string? Action,
    string? CorrelationId = null
) : ICommand<Result<AutomationScopeDispatchResultDto>>;

public sealed record P2pPreloadScopeBody(
    [property: JsonPropertyName("packages")] List<PreloadPackageRequest> Packages,
    [property: JsonPropertyName("action")] string? Action = "preload",
    [property: JsonPropertyName("clientId")] Guid? ClientId = null,
    [property: JsonPropertyName("siteId")] Guid? SiteId = null,
    [property: JsonPropertyName("agentIds")] IReadOnlyList<Guid>? AgentIds = null,
    [property: JsonPropertyName("includeTags")] IReadOnlyList<string>? IncludeTags = null,
    [property: JsonPropertyName("excludeTags")] IReadOnlyList<string>? ExcludeTags = null
);

public sealed record GetP2pPreloadStatusQuery(
    string PackageId,
    string? InstallationType,
    string? Version,
    string Scope = "global",
    Guid? TenantId = null,
    Guid? SiteId = null,
    IReadOnlyList<Guid>? AgentIds = null
) : IQuery<Result<P2pPreloadStatusDto>>;

public sealed record P2pPreloadAgentStatusItemDto(
    Guid AgentId,
    string Hostname,
    bool IsOnline,
    bool Cached,
    DateTime? LastSeenAt
);

public sealed record P2pPreloadStatusDto(
    string PackageId,
    string InstallationType,
    string? Version,
    string ArtifactKey,
    int TotalAgents,
    int CachedCount,
    int PendingCount,
    IReadOnlyList<P2pPreloadAgentStatusItemDto> Agents
);
