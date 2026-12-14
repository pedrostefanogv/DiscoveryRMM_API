using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Core.Enums;

namespace Discovery.Api.Controllers;

// ── Request/Response DTOs compartilhados entre AgentsController e AgentAuthController ──

public record CreateAgentRequest(Guid SiteId, string Hostname, string? DisplayName, string? OperatingSystem, string? OsVersion, string? AgentVersion, string? CommitHash);
public record UpdateAgentRequest(Guid SiteId, string Hostname, string? DisplayName);
public record SendCommandRequest(CommandType CommandType, string Payload);
public record StartRemoteDebugRequest(string? LogLevel = "info", int? TtlMinutes = 20, string? PreferredTransport = null);
public record SetRemoteDebugLevelRequest(string? LogLevel);
public record RemoteDebugStartResponse(Guid SessionId, Guid CommandId, Guid AgentId, string LogLevel, DateTime StartedAtUtc, DateTime ExpiresAtUtc, string PreferredTransport, string NatsSubject);
public record HardwareReportRequest(string? Hostname, string? DisplayName, AgentStatus? Status, string? OperatingSystem, string? OsVersion, string? AgentVersion, string? CommitHash, string? LastIpAddress, string? MacAddress, AgentHardwareInfo? Hardware, HardwareComponentsPayload? Components, JsonElement? InventoryRaw, string? InventorySchemaVersion, DateTime? InventoryCollectedAt, int? MachineScore, string? LoggedUser = null);
public record HardwareComponentsPayload(List<DiskInfo>? Disks, List<NetworkAdapterInfo>? NetworkAdapters, List<MemoryModuleInfo>? MemoryModules, List<PrinterInfo>? Printers, List<ListeningPortInfo>? ListeningPorts, List<OpenSocketInfo>? OpenSockets);
public record CreateTokenRequest(string? Description);
public record ForceAutomationSyncRequest(bool Policies = true, bool Inventory = false, bool Software = false, bool AppStore = false);
/// <summary>Flags do force sync em massa; o escopo (cliente/site) vem da rota.</summary>
public record ForceAutomationSyncScopeRequest(bool? Policies = null, bool? Inventory = null, bool? Software = null, bool? AppStore = null);
public record RefreshAgentDataRequest(bool ListeningPorts = false, bool OpenConnections = false, bool Software = false, bool Printers = false, bool Hardware = false, bool StartupItems = false, bool ScheduledTasks = false, bool WindowsUpdates = false);
public record StartupItemActionRequest(string Action, string Type, string Name, string? Source = null, string? Hive = null);
public record ScheduledTaskEditRequest(string TriggerType, string? Time = null, int[]? DaysOfWeek = null, int? DaysInterval = null, string? ActionPath = null, string? ActionArgs = null);
public record ScheduledTaskActionRequest(string Action, string TaskName, string? TaskPath = null, ScheduledTaskEditRequest? Edit = null);
public record SoftwareInventoryReportRequest(DateTime? CollectedAt, List<SoftwareInventoryItemRequest>? Software);
public record SoftwareInventoryItemRequest(string Name, string? Version, string? Publisher, string? InstallId, string? Serial, string? Source, string? InstallDate, string? InstallSource, string? AvailableVersion = null, bool UpdateAvailable = false, string? UpdateSource = null, string? UpdatePackageId = null);
public record UpdateSoftwareRequest(bool ConfirmUnapproved = false);
/// <summary>
/// Instala um app do catálogo da loja que ainda não está na máquina. Sem
/// InventoryId: o pacote vem do catálogo (packageId + tipo de instalação).
/// </summary>
public record InstallSoftwareRequest(string PackageId, AppInstallationType InstallationType = AppInstallationType.Winget, bool? ConfirmUnapproved = null);
public record UpsertAgentCustomFieldValueRequest(JsonElement Value);
public record SendFanoutCommandRequest(CommandType CommandType, string Payload, DateTime? ExpiresAtUtc = null, string? IdempotencyKey = null, Guid? CommandId = null);
public record FanoutDispatchResponse(Guid DispatchId, string Subject, string TargetScope, Guid? TargetClientId, Guid? TargetSiteId, DateTime IssuedAtUtc, DateTime? ExpiresAtUtc, string IdempotencyKey);
public record RestartRequest(int DelaySeconds = 15, bool Force = false, string? Message = null);
public record ShutdownRequest(int DelaySeconds = 30, bool Force = false, string? Message = null);
public record WakeOnLanRequest(string? BroadcastAddress = null);
public record TransferAgentRequest(Guid TargetSiteId, string? Reason);
public record BulkTransferAgentsRequest(IReadOnlyList<Guid> AgentIds, Guid TargetSiteId, string? Reason);
public record SetAgentMaintenanceRequest(bool Enabled, string? Reason, DateTime? UntilUtc = null);
public record SetBulkAgentsMaintenanceRequest(IReadOnlyList<Guid> AgentIds, bool Enabled, string? Reason, DateTime? UntilUtc = null);
public record SetAgentMaintenanceResponse(Guid AgentId, bool MaintenanceEnabled, string EffectiveStatus, DateTime ChangedAtUtc, string? Reason);