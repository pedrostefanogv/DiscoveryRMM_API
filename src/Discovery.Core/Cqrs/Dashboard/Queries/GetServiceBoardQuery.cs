using Discovery.Core.Cqrs;

namespace Discovery.Core.Cqrs.Dashboard.Queries;

/// <summary>
/// Fila unificada do Service Board: chamados ativos, automações em falha/execução
/// recente (24h), agentes com patches pendentes e alertas reais de sensores —
/// com autorização por fonte, filtros server-side antes da paginação, SLA real,
/// KPIs acionáveis e métricas opcionais do Modo Gestor.
/// </summary>
public sealed record GetServiceBoardQuery(
    Guid? ClientId,
    Guid? SiteId,
    int Limit = 50,
    int Page = 1,
    string? Lens = null,
    Guid? DepartmentId = null,
    Guid? AssignedToUserId = null,
    string? Kinds = null,
    string? Severity = null,
    string? SlaStatus = null,
    string? Search = null,
    bool IncludeManagerMetrics = false
) : IQuery<Result<ServiceBoardDto>>;

public sealed record ServiceBoardDto(
    DateTime GeneratedAtUtc,
    ServiceBoardCountsDto Counts,
    IReadOnlyList<ServiceBoardItemDto> Items,
    IReadOnlyList<string>? AllowedKinds = null,
    int FilteredTotal = 0,
    int Page = 1,
    int PageSize = 50,
    ServiceBoardKpisDto? Kpis = null,
    ServiceBoardManagerSummaryDto? ManagerSummary = null,
    string? ETag = null);

public sealed record ServiceBoardCountsDto(int Ticket, int Automation, int Patch, int Alert);

public sealed record ServiceBoardKpisDto(
    int SlaBreached,
    int SlaAtRisk,
    int Unassigned,
    int AiEscalated,
    int Mine,
    int MyDepartments,
    int Paused,
    int WithoutWorklog);

public sealed record ServiceBoardDepartmentHealthDto(
    Guid? DepartmentId,
    string DepartmentName,
    bool CanExecuteOnMachines,
    int OpenCount,
    int SlaBreachedCount,
    int UnassignedCount,
    int WithoutWorklogCount);

public sealed record ServiceBoardManagerSummaryDto(
    double SlaComplianceRatePct,
    int OpenTicketsCount,
    int SlaBreachedCount,
    int TicketsWithoutWorklogCount,
    int AiEscalatedOpenCount,
    int AiEscalatedResolvedLast30dCount,
    IReadOnlyList<ServiceBoardDepartmentHealthDto> Departments);

public sealed record ServiceBoardItemDto(
    string Kind,
    Guid Id,
    string Title,
    string Status,
    string Priority,
    double AgeHours,
    Guid? ClientId,
    string? ClientName,
    Guid? SiteId,
    string DeepLink,
    string? ShortCode = null,
    string? ResourceType = null,
    Guid? ResourceId = null,
    string? SiteName = null,
    Guid? WorkflowStateId = null,
    string? WorkflowStateName = null,
    string? WorkflowStateColor = null,
    bool IsSlaPaused = false,
    Guid? DepartmentId = null,
    string? DepartmentName = null,
    Guid? AssignedToUserId = null,
    string? AssignedToName = null,
    string? RequesterName = null,
    Guid? AgentId = null,
    string? AgentName = null,
    DateTime? SlaDueAtUtc = null,
    DateTime? SlaFirstResponseDueAtUtc = null,
    string? SlaStatus = null,
    bool IsAiEscalated = false,
    bool CanTreat = false,
    bool CanExecuteOnMachines = false,
    bool HasWorklog = false,
    DateTime? UpdatedAtUtc = null);
