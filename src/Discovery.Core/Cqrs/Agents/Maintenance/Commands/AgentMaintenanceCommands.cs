using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Crud.Commands;

namespace Discovery.Core.Cqrs.Agents.Maintenance.Commands;

public sealed record SetAgentMaintenanceCommand(
    Guid AgentId,
    bool Enabled,
    string? Reason,
    DateTime? UntilUtc = null,
    Guid ChangedByUserId = default
) : ICommand<Result<AgentDto>>;

public sealed record SetScopeMaintenanceCommand(
    string ScopeType,
    Guid? ScopeId,
    IReadOnlyList<Guid>? AgentIds,
    bool Enabled,
    string? Reason,
    DateTime? UntilUtc = null,
    Guid ChangedByUserId = default,
    bool SkipAuthorization = false
) : ICommand<Result<BulkMaintenanceResultDto>>;

public sealed record BulkMaintenanceResultDto(
    int AffectedCount,
    IReadOnlyList<Guid> AgentIds,
    bool MaintenanceEnabled,
    DateTime ChangedAtUtc,
    DateTime? UntilUtc,
    string? Reason
);
