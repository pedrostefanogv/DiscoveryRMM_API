using System.Text.Json;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.AutomationScripts.Commands;
using Discovery.Core.Cqrs.AutomationScripts.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Cqrs.AutomationTasks;
using Discovery.Infrastructure.Data;
using Mediator;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Cqrs.AutomationScripts;

public sealed class GetAvailableScriptCustomFieldsQueryHandler(
    ICustomFieldService customFieldService,
    DiscoveryDbContext db,
    IAutomationScriptService scriptService,
    IScopeContext scopeContext,
    ISiteRepository siteRepo) : IRequestHandler<GetAvailableScriptCustomFieldsQuery, Result<CursorPageDto<AvailableScriptCustomFieldDto>>>
{
    public async ValueTask<Result<CursorPageDto<AvailableScriptCustomFieldDto>>> Handle(
        GetAvailableScriptCustomFieldsQuery q,
        CancellationToken ct)
    {
        if (q.ScriptId.HasValue)
        {
            var script = await scriptService.GetByIdAsync(q.ScriptId.Value, includeInactive: true, ct);
            if (script is null)
                return Result<CursorPageDto<AvailableScriptCustomFieldDto>>.Failure(Error.NotFound($"Script {q.ScriptId} not found"));

            var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.View);
            if (!await AutomationScriptReadAccess.AllowsAsync(access, script.ClientId, siteRepo, ct))
                return Result<CursorPageDto<AvailableScriptCustomFieldDto>>.Failure(Error.NotFound($"Script {q.ScriptId} not found"));
        }

        var safeLimit = Math.Clamp(q.Limit, 1, 200);
        var defs = await customFieldService.GetDefinitionsAsync(null, includeInactive: false, ct);
        var scriptEligible = defs
            .Where(d => d.ScopeType is CustomFieldScopeType.Agent or CustomFieldScopeType.Client or CustomFieldScopeType.Site)
            .OrderBy(d => d.ScopeType)
            .ThenBy(d => d.Label)
            .ThenBy(d => d.Id)
            .ToList();

        var bindingsByDef = new Dictionary<Guid, CustomFieldExecutionAccess>();
        if (q.ScriptId.HasValue)
        {
            var bindings = await db.CustomFieldExecutionAccesses
                .AsNoTracking()
                .Where(b => b.ScriptId == q.ScriptId.Value)
                .ToListAsync(ct);

            foreach (var b in bindings)
                bindingsByDef[b.DefinitionId] = b;
        }

        var search = q.Search?.Trim();
        var capability = q.Capability?.Trim().ToLowerInvariant();

        var filtered = scriptEligible.Select(d =>
        {
            bindingsByDef.TryGetValue(d.Id, out var binding);
            return new AvailableScriptCustomFieldDto
            {
                Id = d.Id,
                Name = d.Name,
                Label = d.Label,
                Description = d.Description,
                ScopeType = d.ScopeType,
                DataType = d.DataType,
                IsSecret = d.IsSecret,
                AllowRuntimeRead = d.AllowRuntimeRead,
                AllowAgentWrite = d.AllowAgentWrite,
                RuntimeAccessMode = d.RuntimeAccessMode,
                IsBoundToScript = binding is not null,
                BoundCanRead = binding?.CanRead ?? false,
                BoundCanWrite = binding?.CanWrite ?? false
            };
        }).Where(item =>
        {
            if (capability == "read" && (!item.AllowRuntimeRead || item.IsSecret))
                return false;
            if (capability == "write" && !item.AllowAgentWrite)
                return false;
            if (q.BoundOnly && !item.IsBoundToScript)
                return false;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var matches = item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || item.Label.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(item.Description) && item.Description.Contains(search, StringComparison.OrdinalIgnoreCase));
                if (!matches) return false;
            }
            return true;
        }).ToList();

        CursorPaginationHelper.TryDecodeIndexCursor(q.Cursor, out var startIndex);
        if (startIndex < 0) startIndex = 0;
        var pageItems = filtered.Skip(startIndex).Take(safeLimit).ToList();
        var hasMore = startIndex + pageItems.Count < filtered.Count;
        var nextCursor = hasMore
            ? CursorPaginationHelper.EncodeIndexCursor(startIndex + pageItems.Count)
            : null;

        return Result<CursorPageDto<AvailableScriptCustomFieldDto>>.Success(
            new CursorPageDto<AvailableScriptCustomFieldDto>(
                pageItems.AsReadOnly(),
                pageItems.Count,
                q.Cursor,
                nextCursor,
                hasMore,
                safeLimit));
    }
}

public sealed class GetScriptExecutionHistoryQueryHandler(
    IAutomationScriptService scriptService,
    IAutomationExecutionReportRepository reportRepo,
    ISiteRepository siteRepo,
    IScopeContext scopeContext,
    DiscoveryDbContext db) : IRequestHandler<GetScriptExecutionHistoryQuery, Result<CursorPageDto<ScriptExecutionHistoryItemDto>>>
{
    public async ValueTask<Result<CursorPageDto<ScriptExecutionHistoryItemDto>>> Handle(
        GetScriptExecutionHistoryQuery q,
        CancellationToken ct)
    {
        var script = await scriptService.GetByIdAsync(q.ScriptId, includeInactive: true, ct);
        if (script is null)
            return Result<CursorPageDto<ScriptExecutionHistoryItemDto>>.Failure(Error.NotFound($"Script {q.ScriptId} not found"));

        var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.View);
        if (!await AutomationScriptReadAccess.AllowsAsync(access, script.ClientId, siteRepo, ct))
            return Result<CursorPageDto<ScriptExecutionHistoryItemDto>>.Failure(Error.NotFound($"Script {q.ScriptId} not found"));

        // Filtra os agentes acessíveis no banco, antes do cursor/Take. O recorte
        // pós-paginação anterior esvaziava páginas, quebrava hasMore/nextCursor e
        // deixava passar relatórios de agentes na lixeira quando o lookup vinha vazio.
        var allowedAgentIds = await AutomationTaskReadAccess.GetAllowedAgentIdsAsync(db, access, ct);

        var safeLimit = Math.Clamp(q.Limit, 1, 200);
        var reports = await reportRepo.GetPageByScriptIdAsync(
            q.ScriptId, q.Cursor, safeLimit, q.Status, q.Search, ct, allowedAgentIds);
        var slice = CursorPaginationHelper.SlicePage(reports, safeLimit);

        if (slice.Page.Count == 0)
        {
            return Result<CursorPageDto<ScriptExecutionHistoryItemDto>>.Success(
                new CursorPageDto<ScriptExecutionHistoryItemDto>([], 0, q.Cursor, null, false, safeLimit));
        }

        var agentIds = slice.Page.Select(r => r.AgentId).Distinct().ToList();
        var agentsById = new Dictionary<Guid, Agent>();
        var agentRows = await db.Agents.AsNoTracking()
            .Where(a => agentIds.Contains(a.Id))
            .ToListAsync(ct);
        foreach (var ag in agentRows)
            agentsById[ag.Id] = ag;

        var items = new List<ScriptExecutionHistoryItemDto>(slice.Page.Count);
        foreach (var r in slice.Page)
        {
            agentsById.TryGetValue(r.AgentId, out var ag);

            items.Add(new ScriptExecutionHistoryItemDto
            {
                Id = r.Id,
                CommandId = r.CommandId,
                AgentId = r.AgentId,
                AgentHostname = ag?.Hostname,
                TaskId = r.TaskId,
                ScriptId = r.ScriptId,
                SourceType = r.SourceType.ToString(),
                Status = r.Status.ToString(),
                CorrelationId = r.CorrelationId,
                ResultMetadataJson = r.ResultMetadataJson,
                AcknowledgedAt = r.AcknowledgedAt,
                ResultReceivedAt = r.ResultReceivedAt,
                ExitCode = r.ExitCode,
                ErrorMessage = r.ErrorMessage,
                CreatedAt = r.CreatedAt
            });
        }

        var nextCursor = slice.HasMore && slice.LastItem is not null
            ? CursorPaginationHelper.EncodeCreatedAtCursor(slice.LastItem.CreatedAt, slice.LastItem.Id)
            : null;

        return Result<CursorPageDto<ScriptExecutionHistoryItemDto>>.Success(
            new CursorPageDto<ScriptExecutionHistoryItemDto>(
                items.AsReadOnly(),
                items.Count,
                q.Cursor,
                nextCursor,
                slice.HasMore,
                safeLimit));
    }
}

public sealed class TestAutomationScriptCommandHandler(
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    IAgentCommandDispatcher dispatcher,
    IScopeContext scopeContext) : IRequestHandler<TestAutomationScriptCommand, Result<TestAutomationScriptDispatchDto>>
{
    public async ValueTask<Result<TestAutomationScriptDispatchDto>> Handle(
        TestAutomationScriptCommand cmd,
        CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null)
            return Result<TestAutomationScriptDispatchDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<TestAutomationScriptDispatchDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        if (string.IsNullOrWhiteSpace(cmd.Content))
            return Result<TestAutomationScriptDispatchDto>.Failure(Error.Validation("content", "Content is required."));

        if (cmd.Content.Length > 200000)
            return Result<TestAutomationScriptDispatchDto>.Failure(Error.Validation("content", "Content size limit exceeded (200000 chars)."));

        ResolvedScriptParameters resolved;
        try
        {
            var defs = ScriptParameterValidator.NormalizeAndValidate(cmd.ParameterDefinitions);
            resolved = ScriptParameterValidator.ResolveExecutionParameters(defs, cmd.Parameters);
        }
        catch (InvalidOperationException ex)
        {
            return Result<TestAutomationScriptDispatchDto>.Failure(Error.Validation("parameters", ex.Message));
        }

        var payload = ScriptCommandPayloadBuilder.Build(
            cmd.ScriptId,
            string.IsNullOrWhiteSpace(cmd.Name) ? "script-test" : cmd.Name.Trim(),
            cmd.ScriptType,
            cmd.Content,
            contentHashSha256: null,
            resolved.Values,
            resolved.SecretParameterNames,
            writeOutputToNote: false,
            logOutputToAgent: false,
            dryRun: cmd.DryRun,
            structuredResult: true,
            timeoutSeconds: Math.Clamp(cmd.TimeoutSeconds ?? 120, 5, 300));

        var command = new AgentCommand
        {
            AgentId = cmd.AgentId,
            CommandType = CommandType.Script,
            Payload = payload
        };

        var created = await dispatcher.DispatchAsync(command, ct);
        return Result<TestAutomationScriptDispatchDto>.Success(new TestAutomationScriptDispatchDto
        {
            CommandId = created.Id,
            AgentId = created.AgentId,
            DryRun = cmd.DryRun,
            DispatchedAt = created.CreatedAt
        });
    }
}

public sealed class GetScriptTestResultQueryHandler(
    ICommandRepository commandRepo,
    IAgentRepository agentRepo,
    ISiteRepository siteRepo,
    ICustomFieldService customFieldService,
    DiscoveryDbContext db,
    IScopeContext scopeContext) : IRequestHandler<GetScriptTestResultQuery, Result<TestAutomationScriptResultDto>>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async ValueTask<Result<TestAutomationScriptResultDto>> Handle(
        GetScriptTestResultQuery q,
        CancellationToken ct)
    {
        var command = await commandRepo.GetByIdAsync(q.CommandId);
        if (command is null || command.CommandType != CommandType.Script)
            return Result<TestAutomationScriptResultDto>.Failure(Error.NotFound("Script test command not found."));

        var agent = await agentRepo.GetByIdAsync(command.AgentId);
        if (agent is null)
            return Result<TestAutomationScriptResultDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<TestAutomationScriptResultDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        var (dryRun, payloadScriptId, paramNames) = ParsePayloadMeta(command.Payload);
        // O payload é a fonte de verdade (script usado no teste). O query param
        // só serve de fallback para payloads antigos/sem scriptId, e não pode
        // sobrescrever os bindings de campos restritos de outro script.
        var effectiveScriptId = payloadScriptId ?? q.ScriptId;
        var isCompleted = command.Status is CommandStatus.Completed or CommandStatus.Failed or CommandStatus.Cancelled;

        var dto = new TestAutomationScriptResultDto
        {
            CommandId = command.Id,
            AgentId = command.AgentId,
            Status = command.Status.ToString(),
            IsCompleted = isCompleted,
            ExitCode = command.ExitCode,
            ErrorMessage = command.ErrorMessage,
            ParameterNamesSent = paramNames,
            DryRun = dryRun
        };

        if (!isCompleted)
            return Result<TestAutomationScriptResultDto>.Success(dto);

        var parsed = ParseStructuredOutput(command.Result);
        if (parsed is not null)
        {
            dto.Stdout = parsed.Stdout;
            dto.DurationMs = parsed.DurationMs;
            dto.CustomFieldsRead = parsed.CustomFieldsRead;
            if (!string.IsNullOrWhiteSpace(parsed.ErrorMessage) && string.IsNullOrWhiteSpace(dto.ErrorMessage))
                dto.ErrorMessage = parsed.ErrorMessage;
            dto.DryRun = parsed.DryRun ?? dryRun;
            dto.FieldWrites = await BuildFieldWritePreviewsAsync(
                command.AgentId,
                effectiveScriptId,
                parsed.CollectedWrites ?? [],
                dto.DryRun,
                parsed.Applied ?? !dto.DryRun,
                ct);
        }
        else
        {
            dto.Stdout = command.Result;
        }

        return Result<TestAutomationScriptResultDto>.Success(dto);
    }

    private async Task<IReadOnlyList<ScriptTestFieldWritePreviewDto>> BuildFieldWritePreviewsAsync(
        Guid agentId,
        Guid? scriptId,
        IReadOnlyList<CollectedWriteEnvelope> writes,
        bool dryRun,
        bool applied,
        CancellationToken ct)
    {
        if (writes.Count == 0)
            return [];

        var defs = await customFieldService.GetDefinitionsAsync(null, includeInactive: false, ct);
        var defsByName = defs.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);

        var currentValues = await customFieldService.GetValuesAsync(
            CustomFieldScopeType.Agent,
            agentId,
            includeSecrets: false,
            ct,
            includeHidden: true);
        var valuesByDefId = currentValues.ToDictionary(v => v.DefinitionId, v => ParseJsonValue(v.ValueJson, v.IsSecret));

        var bindingsByDefId = new Dictionary<Guid, CustomFieldExecutionAccess>();
        if (scriptId.HasValue)
        {
            var bindings = await db.CustomFieldExecutionAccesses
                .AsNoTracking()
                .Where(b => b.ScriptId == scriptId.Value)
                .ToListAsync(ct);
            foreach (var b in bindings)
                bindingsByDefId[b.DefinitionId] = b;
        }

        var previews = new List<ScriptTestFieldWritePreviewDto>(writes.Count);
        foreach (var w in writes)
        {
            if (string.IsNullOrWhiteSpace(w.Name))
                continue;

            if (!defsByName.TryGetValue(w.Name.Trim(), out var def))
            {
                previews.Add(new ScriptTestFieldWritePreviewDto
                {
                    FieldName = w.Name.Trim(),
                    ProposedValue = w.Value,
                    Applied = false,
                    Status = "unknown_field",
                    Reason = "Campo não encontrado ou inativo no sistema."
                });
                continue;
            }

            valuesByDefId.TryGetValue(def.Id, out var currentVal);

            string? deniedReason = null;
            if (def.ScopeType != CustomFieldScopeType.Agent)
                deniedReason = $"Somente campos de escopo Agente podem ser gravados por scripts (escopo atual: {def.ScopeType}).";
            else if (!def.AllowAgentWrite)
                deniedReason = "O campo não permite gravação pelo agente (allowAgentWrite = false).";
            else if (def.RuntimeAccessMode == CustomFieldRuntimeAccessMode.Disabled)
                deniedReason = "Acesso em runtime desabilitado para este campo.";
            else if (def.RuntimeAccessMode == CustomFieldRuntimeAccessMode.RestrictedTaskScript)
            {
                if (!scriptId.HasValue)
                    deniedReason = "Campo em modo restrito: salve o script e vincule-o em Configurações → Campos customizados.";
                else if (!bindingsByDefId.TryGetValue(def.Id, out var binding) || !binding.CanWrite)
                    deniedReason = "Script não possui vínculo de gravação para este campo restrito.";
            }

            if (deniedReason is not null)
            {
                previews.Add(new ScriptTestFieldWritePreviewDto
                {
                    FieldName = def.Name,
                    FieldLabel = def.Label,
                    DefinitionId = def.Id,
                    DataType = def.DataType.ToString(),
                    CurrentValue = currentVal,
                    ProposedValue = def.IsSecret ? "***" : w.Value,
                    Applied = false,
                    Status = "denied",
                    Reason = deniedReason
                });
                continue;
            }

            previews.Add(new ScriptTestFieldWritePreviewDto
            {
                FieldName = def.Name,
                FieldLabel = def.Label,
                DefinitionId = def.Id,
                DataType = def.DataType.ToString(),
                CurrentValue = currentVal,
                ProposedValue = def.IsSecret ? "***" : w.Value,
                Applied = !dryRun && applied,
                Status = dryRun ? "simulated" : (applied ? "applied" : "simulated"),
                Reason = dryRun ? "Simulação (dry-run): valor validado, não gravado no banco." : "Valor gravado no agente."
            });
        }

        return previews.AsReadOnly();
    }

    private static object? ParseJsonValue(string? valueJson, bool isSecret)
    {
        if (isSecret) return "***";
        if (string.IsNullOrWhiteSpace(valueJson) || valueJson == "null") return null;
        try
        {
            return JsonSerializer.Deserialize<object?>(valueJson);
        }
        catch
        {
            return valueJson;
        }
    }

    private static (bool DryRun, Guid? ScriptId, IReadOnlyList<string> ParamNames) ParsePayloadMeta(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return (true, null, []);

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (true, null, []);

            var dryRun = !root.TryGetProperty("dryRun", out var dr) || dr.ValueKind != JsonValueKind.False;
            Guid? scriptId = null;
            if (root.TryGetProperty("scriptId", out var sid) && sid.ValueKind == JsonValueKind.String && Guid.TryParse(sid.GetString(), out var parsedSid))
                scriptId = parsedSid;

            var names = new List<string>();
            if (root.TryGetProperty("parameters", out var parms) && parms.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in parms.EnumerateObject())
                    names.Add(prop.Name);
            }

            return (dryRun, scriptId, names.AsReadOnly());
        }
        catch (JsonException)
        {
            return (true, null, []);
        }
    }

    private static StructuredScriptOutputEnvelope? ParseStructuredOutput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (!trimmed.StartsWith('{'))
            return null;

        try
        {
            return JsonSerializer.Deserialize<StructuredScriptOutputEnvelope>(trimmed, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class StructuredScriptOutputEnvelope
    {
        public string? Stdout { get; set; }
        public int? ExitCode { get; set; }
        public long? DurationMs { get; set; }
        public string? ErrorMessage { get; set; }
        public Dictionary<string, object?>? CustomFieldsRead { get; set; }
        public List<CollectedWriteEnvelope>? CollectedWrites { get; set; }
        public bool? DryRun { get; set; }
        public bool? Applied { get; set; }
    }

    private sealed class CollectedWriteEnvelope
    {
        public string Name { get; set; } = string.Empty;
        public object? Value { get; set; }
    }
}
