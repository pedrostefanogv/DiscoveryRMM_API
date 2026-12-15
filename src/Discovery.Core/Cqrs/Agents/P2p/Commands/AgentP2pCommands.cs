using System.Text.Json.Serialization;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Automation.Commands;
using Discovery.Core.DTOs;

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
    [property: JsonPropertyName("force")] bool Force = false,
    [property: JsonPropertyName("pin")] bool Pin = false,
    [property: JsonPropertyName("respectMaintenanceWindow")] bool RespectMaintenanceWindow = false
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
    string? CorrelationId = null,
    bool SaveAsCampaign = false,
    string? CampaignName = null,
    int ReadinessThresholdPercent = 80,
    bool PinArtifact = false,
    bool RespectMaintenanceWindow = false
) : ICommand<Result<AutomationScopeDispatchResultDto>>;

public sealed record P2pPreloadScopeBody(
    [property: JsonPropertyName("packages")] List<PreloadPackageRequest> Packages,
    [property: JsonPropertyName("action")] string? Action = "preload",
    [property: JsonPropertyName("clientId")] Guid? ClientId = null,
    [property: JsonPropertyName("siteId")] Guid? SiteId = null,
    [property: JsonPropertyName("agentIds")] IReadOnlyList<Guid>? AgentIds = null,
    [property: JsonPropertyName("includeTags")] IReadOnlyList<string>? IncludeTags = null,
    [property: JsonPropertyName("excludeTags")] IReadOnlyList<string>? ExcludeTags = null,
    [property: JsonPropertyName("saveAsCampaign")] bool SaveAsCampaign = false,
    [property: JsonPropertyName("campaignName")] string? CampaignName = null,
    [property: JsonPropertyName("readinessThresholdPercent")] int ReadinessThresholdPercent = 80,
    [property: JsonPropertyName("pinArtifact")] bool PinArtifact = false,
    [property: JsonPropertyName("respectMaintenanceWindow")] bool RespectMaintenanceWindow = false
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

public sealed record P2pPreloadCampaignDto(
    Guid Id,
    string Name,
    string PackageId,
    string InstallationType,
    string? Version,
    string? ActionType,
    bool ForceCache,
    bool PinArtifact,
    bool RespectMaintenanceWindow,
    int ReadinessThresholdPercent,
    string ScopeType,
    Guid? ClientId,
    Guid? SiteId,
    IReadOnlyList<string> IncludeTags,
    IReadOnlyList<string> ExcludeTags,
    int TotalTargeted,
    int DispatchedCount,
    int QueuedCount,
    int CachedCount,
    int PendingCount,
    int ReadinessPercent,
    bool ThresholdReached,
    string Status,
    Guid? LinkedTaskId,
    string? CreatedBy,
    DateTime CreatedAtUtc,
    DateTime? LastDispatchedAtUtc,
    DateTime UpdatedAtUtc,
    bool LinkedTaskDeleted = false
);

public sealed record ListP2pPreloadCampaignsQuery(
    Guid? ClientId = null,
    Guid? SiteId = null,
    string? Status = null
) : IQuery<Result<IReadOnlyList<P2pPreloadCampaignDto>>>;

public sealed record RetryPendingP2pCampaignCommand(
    Guid CampaignId,
    string? CorrelationId = null
) : ICommand<Result<AutomationScopeDispatchResultDto>>;

public sealed record CancelP2pPreloadCampaignCommand(
    Guid CampaignId
) : ICommand<Result<P2pPreloadCampaignDto>>;

public sealed record ConvertP2pCampaignToPolicyCommand(
    Guid CampaignId,
    string? PolicyName = null,
    bool TriggerImmediate = false,
    bool TriggerOnAgentCheckIn = true,
    string? ChangedBy = null,
    string? IpAddress = null,
    string? CorrelationId = null
) : ICommand<Result<AutomationTaskDetailDto>>;

public sealed record UpdateP2pPreloadCampaignCommand(
    Guid CampaignId,
    string? Name = null,
    string? ActionType = null,
    bool? ForceCache = null,
    bool? PinArtifact = null,
    bool? RespectMaintenanceWindow = null,
    int? ReadinessThresholdPercent = null,
    IReadOnlyList<string>? IncludeTags = null,
    IReadOnlyList<string>? ExcludeTags = null
) : ICommand<Result<P2pPreloadCampaignDto>>;

public sealed record DeleteP2pPreloadCampaignCommand(
    Guid CampaignId
) : ICommand<Result<VoidResult>>;

public sealed record P2pPreloadCampaignAgentDetailDto(
    Guid AgentId,
    string Hostname,
    bool IsOnline,
    bool Cached,
    DateTime? CachedLastSeenAt,
    string? LastCommandStatus,
    DateTime? LastCommandAt,
    string? LastCommandOutput,
    string? LastCommandError
);

public sealed record P2pPreloadCampaignDetailDto(
    P2pPreloadCampaignDto Campaign,
    IReadOnlyList<P2pPreloadCampaignAgentDetailDto> Agents
);

public sealed record GetP2pCampaignDetailQuery(
    Guid CampaignId
) : IQuery<Result<P2pPreloadCampaignDetailDto>>;

public sealed record P2pPreloadHistoryItemDto(
    Guid CommandId,
    Guid AgentId,
    string Hostname,
    string Action,
    IReadOnlyList<string> PackageIds,
    string Status,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    string? Result,
    string? ErrorMessage
);

public sealed record ListP2pPreloadHistoryQuery(
    Guid? AgentId = null,
    int Limit = 50
) : IQuery<Result<IReadOnlyList<P2pPreloadHistoryItemDto>>>;
