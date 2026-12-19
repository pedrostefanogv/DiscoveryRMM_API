using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Identity;

namespace Discovery.Infrastructure.Services;

public class AutomationScriptService : IAutomationScriptService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IAutomationScriptRepository _scriptRepository;
    private readonly IAutomationScriptAuditRepository _auditRepository;
    private readonly ILoggingService _loggingService;
    private readonly IUserRepository? _userRepository;

    public AutomationScriptService(
        IAutomationScriptRepository scriptRepository,
        IAutomationScriptAuditRepository auditRepository,
        ILoggingService loggingService,
        IUserRepository? userRepository = null)
    {
        _scriptRepository = scriptRepository;
        _auditRepository = auditRepository;
        _loggingService = loggingService;
        _userRepository = userRepository;
    }

    public Task<CursorPageDto<AutomationScriptSummaryDto>> GetListPageAsync(
        Guid? clientId,
        bool activeOnly,
        string? cursor,
        int limit,
        CancellationToken cancellationToken = default)
        => GetListPageAsync(clientId, activeOnly, cursor, limit, cancellationToken, null, null);

    public async Task<CursorPageDto<AutomationScriptSummaryDto>> GetListPageAsync(
        Guid? clientId,
        bool activeOnly,
        string? cursor,
        int limit,
        CancellationToken cancellationToken,
        string? search,
        AutomationScriptType? scriptType,
        UserScopeAccess? scopeAccess = null)
    {
        _ = cancellationToken;
        var safeLimit = Math.Clamp(limit, 1, 200);
        var items = await _scriptRepository.GetListPageAsync(clientId, activeOnly, cursor, safeLimit, search, scriptType, scopeAccess);
        var slice = CursorPaginationHelper.SlicePage<AutomationScriptDefinition>(items, safeLimit);
        var pageItems = slice.Page.Select(ToSummaryDto).ToList();
        return new CursorPageDto<AutomationScriptSummaryDto>(
            pageItems.AsReadOnly(),
            pageItems.Count,
            cursor,
            slice.HasMore && slice.LastItem is not null ? CursorPaginationHelper.EncodeCreatedAtCursor(slice.LastItem.UpdatedAt, slice.LastItem.Id) : null,
            slice.HasMore,
            safeLimit);
    }

    public async Task<AutomationScriptDetailDto?> GetByIdAsync(
        Guid id,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        var script = await _scriptRepository.GetByIdAsync(id, includeInactive);
        return script is null ? null : ToDetailDto(script);
    }

    public async Task<AutomationScriptDetailDto> CreateAsync(
        CreateAutomationScriptRequest request,
        string? changedBy,
        string? ipAddress,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        ValidateRequest(request.Name, request.Summary, request.Content);
        var parametersJson = ScriptParameterValidator.SerializeDefinitions(request.Parameters);

        var script = new AutomationScriptDefinition
        {
            ClientId = request.ClientId,
            Name = request.Name.Trim(),
            Summary = request.Summary.Trim(),
            ScriptType = request.ScriptType,
            Version = string.IsNullOrWhiteSpace(request.Version) ? "1.0.0" : request.Version.Trim(),
            Content = request.Content,
            ParametersJson = parametersJson,
            LogOutputToAgent = request.LogOutputToAgent,
            WriteOutputToNote = request.WriteOutputToNote,
            IsActive = request.IsActive
        };

        var created = await _scriptRepository.CreateAsync(script);
        var newSnapshot = BuildAuditSnapshot(created);

        await _auditRepository.CreateAsync(new AutomationScriptAudit
        {
            ScriptId = created.Id,
            ChangeType = AutomationScriptChangeType.Created,
            NewValueJson = JsonSerializer.Serialize(newSnapshot, JsonOptions),
            ChangedBy = changedBy,
            IpAddress = ipAddress,
            CorrelationId = correlationId,
            Reason = "created"
        });

        await _loggingService.LogInfoAsync(
            LogType.Automation,
            LogSource.Api,
            "Automation script created.",
            new
            {
                correlationId,
                scriptId = created.Id,
                scriptName = created.Name,
                scriptType = created.ScriptType.ToString(),
                version = created.Version
            },
            clientId: created.ClientId?.ToString());

        return ToDetailDto(created);
    }

    public async Task<AutomationScriptDetailDto?> UpdateAsync(
        Guid id,
        UpdateAutomationScriptRequest request,
        string? changedBy,
        string? ipAddress,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        ValidateRequest(request.Name, request.Summary, request.Content);
        var trimmedReason = request.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
            throw new InvalidOperationException("Reason is required when updating a script.");
        if (trimmedReason.Length > 2000)
            throw new InvalidOperationException("Reason must have up to 2000 characters.");
        var parametersJson = ScriptParameterValidator.SerializeDefinitions(request.Parameters);

        var existing = await _scriptRepository.GetByIdAsync(id, includeInactive: true);
        if (existing is null)
            return null;

        var oldSnapshot = BuildAuditSnapshot(existing);
        var oldIsActive = existing.IsActive;

        existing.Name = request.Name.Trim();
        existing.Summary = request.Summary.Trim();
        existing.ScriptType = request.ScriptType;
        existing.Version = string.IsNullOrWhiteSpace(request.Version) ? existing.Version : request.Version.Trim();
        existing.Content = request.Content;
        existing.ParametersJson = parametersJson;
        existing.LogOutputToAgent = request.LogOutputToAgent;
        existing.WriteOutputToNote = request.WriteOutputToNote;
        existing.IsActive = request.IsActive;

        await _scriptRepository.UpdateAsync(existing);

        var updated = await _scriptRepository.GetByIdAsync(id, includeInactive: true) ?? existing;
        var newSnapshot = BuildAuditSnapshot(updated);

        await _auditRepository.CreateAsync(new AutomationScriptAudit
        {
            ScriptId = updated.Id,
            ChangeType = oldIsActive != updated.IsActive
                ? (updated.IsActive ? AutomationScriptChangeType.Activated : AutomationScriptChangeType.Deactivated)
                : AutomationScriptChangeType.Updated,
            OldValueJson = JsonSerializer.Serialize(oldSnapshot, JsonOptions),
            NewValueJson = JsonSerializer.Serialize(newSnapshot, JsonOptions),
            ChangedBy = changedBy,
            IpAddress = ipAddress,
            CorrelationId = correlationId,
            Reason = trimmedReason
        });

        await _loggingService.LogInfoAsync(
            LogType.Automation,
            LogSource.Api,
            "Automation script updated.",
            new
            {
                correlationId,
                scriptId = updated.Id,
                scriptName = updated.Name,
                scriptType = updated.ScriptType.ToString(),
                version = updated.Version,
                active = updated.IsActive
            },
            clientId: updated.ClientId?.ToString());

        return ToDetailDto(updated);
    }

    public async Task<bool> DeleteAsync(
        Guid id,
        string? changedBy,
        string? ipAddress,
        string correlationId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        var existing = await _scriptRepository.GetByIdAsync(id, includeInactive: true);
        if (existing is null)
            return false;

        var oldSnapshot = BuildAuditSnapshot(existing);
        await _scriptRepository.DeleteAsync(id);

        await _auditRepository.CreateAsync(new AutomationScriptAudit
        {
            ScriptId = id,
            ChangeType = AutomationScriptChangeType.Deleted,
            OldValueJson = JsonSerializer.Serialize(oldSnapshot, JsonOptions),
            ChangedBy = changedBy,
            IpAddress = ipAddress,
            CorrelationId = correlationId,
            Reason = reason
        });

        await _loggingService.LogWarningAsync(
            LogType.Automation,
            LogSource.Api,
            "Automation script deleted.",
            new { correlationId, scriptId = id, scriptName = existing.Name, reason },
            clientId: existing.ClientId?.ToString());

        return true;
    }

    public async Task<IReadOnlyList<AutomationScriptAuditDto>> GetAuditAsync(
        Guid id,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var entries = await _auditRepository.GetByScriptIdAsync(id, limit);
        var actors = await AuditActorResolver.ResolveUsersAsync(
            _userRepository,
            entries.Select(e => e.ChangedBy),
            cancellationToken);

        return entries
            .Select(entry =>
            {
                var actorId = AuditActorResolver.ParseUserId(entry.ChangedBy);
                ResolvedAuditActor? actor = null;
                if (actorId.HasValue)
                    actors.TryGetValue(actorId.Value, out actor);

                return new AutomationScriptAuditDto
                {
                    Id = entry.Id,
                    ScriptId = entry.ScriptId,
                    ChangeType = entry.ChangeType.ToString(),
                    Reason = entry.Reason,
                    OldValueJson = entry.OldValueJson,
                    NewValueJson = entry.NewValueJson,
                    ChangedBy = entry.ChangedBy,
                    ChangedByName = actor?.FullName,
                    ChangedByLogin = actor?.Login,
                    ChangedByEmail = actor?.Email,
                    IpAddress = entry.IpAddress,
                    CorrelationId = entry.CorrelationId,
                    ChangedAt = entry.ChangedAt
                };
            })
            .ToList();
    }

    public async Task<AutomationScriptConsumeDto?> GetConsumePayloadAsync(
        Guid id,
        string? changedBy,
        string? ipAddress,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        var script = await _scriptRepository.GetByIdAsync(id, includeInactive: false);
        if (script is null)
            return null;

        var payload = new AutomationScriptConsumeDto
        {
            ScriptId = script.Id,
            Name = script.Name,
            Version = script.Version,
            ScriptType = script.ScriptType,
            Summary = script.Summary,
            LastUpdatedAt = script.LastUpdatedAt,
            Content = script.Content,
            ContentHashSha256 = ComputeHash(script.Content),
            Parameters = ScriptParameterValidator.ParseDefinitions(script.ParametersJson),
            LogOutputToAgent = script.LogOutputToAgent,
            WriteOutputToNote = script.WriteOutputToNote
        };

        await _auditRepository.CreateAsync(new AutomationScriptAudit
        {
            ScriptId = script.Id,
            ChangeType = AutomationScriptChangeType.Consumed,
            NewValueJson = JsonSerializer.Serialize(new
            {
                script.Id,
                script.Name,
                script.Version,
                script.ScriptType
            }, JsonOptions),
            ChangedBy = changedBy,
            IpAddress = ipAddress,
            CorrelationId = correlationId,
            Reason = "consume-payload"
        });

        await _loggingService.LogInfoAsync(
            LogType.Automation,
            LogSource.Api,
            "Automation script payload consumed.",
            new
            {
                correlationId,
                scriptId = script.Id,
                scriptName = script.Name,
                version = script.Version
            },
            clientId: script.ClientId?.ToString());

        return payload;
    }

    private static void ValidateRequest(string name, string summary, string content)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("Name is required.");

        if (name.Length > 200)
            throw new InvalidOperationException("Name must have up to 200 characters.");

        if (string.IsNullOrWhiteSpace(summary))
            throw new InvalidOperationException("Summary is required.");

        if (summary.Length > 2000)
            throw new InvalidOperationException("Summary must have up to 2000 characters.");

        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("Content is required.");

        if (content.Length > 200000)
            throw new InvalidOperationException("Content size limit exceeded (200000 chars).");
    }

    private static string ComputeHash(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static AutomationScriptSummaryDto ToSummaryDto(AutomationScriptDefinition script)
    {
        var parameters = ScriptParameterValidator.ParseDefinitions(script.ParametersJson);
        return new AutomationScriptSummaryDto
        {
            Id = script.Id,
            ClientId = script.ClientId,
            Name = script.Name,
            Summary = script.Summary,
            ScriptType = script.ScriptType,
            Version = script.Version,
            IsActive = script.IsActive,
            ParameterCount = parameters.Count,
            LogOutputToAgent = script.LogOutputToAgent,
            WriteOutputToNote = script.WriteOutputToNote,
            LastUpdatedAt = script.LastUpdatedAt,
            CreatedAt = script.CreatedAt
        };
    }

    private static AutomationScriptDetailDto ToDetailDto(AutomationScriptDefinition script)
    {
        var parameters = ScriptParameterValidator.ParseDefinitions(script.ParametersJson);
        return new AutomationScriptDetailDto
        {
            Id = script.Id,
            ClientId = script.ClientId,
            Name = script.Name,
            Summary = script.Summary,
            ScriptType = script.ScriptType,
            Version = script.Version,
            IsActive = script.IsActive,
            ParameterCount = parameters.Count,
            LogOutputToAgent = script.LogOutputToAgent,
            WriteOutputToNote = script.WriteOutputToNote,
            LastUpdatedAt = script.LastUpdatedAt,
            CreatedAt = script.CreatedAt,
            Content = script.Content,
            ContentHashSha256 = ComputeHash(script.Content),
            Parameters = parameters,
            UpdatedAt = script.UpdatedAt
        };
    }

    private static object BuildAuditSnapshot(AutomationScriptDefinition script)
    {
        var parameters = ScriptParameterValidator.ParseDefinitions(script.ParametersJson)
            .Select(p => new
            {
                p.Name,
                p.Label,
                p.Type,
                p.Required,
                DefaultValue = string.Equals(p.Type, "secret", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.DefaultValue)
                    ? "***"
                    : p.DefaultValue,
                p.Description,
                p.Options
            })
            .ToList();

        return new
        {
            script.Id,
            script.ClientId,
            script.Name,
            script.Summary,
            script.ScriptType,
            script.Version,
            script.IsActive,
            script.LogOutputToAgent,
            script.WriteOutputToNote,
            Parameters = parameters,
            script.LastUpdatedAt,
            script.CreatedAt,
            script.UpdatedAt,
            script.Content,
            ContentHashSha256 = ComputeHash(script.Content)
        };
    }
}
