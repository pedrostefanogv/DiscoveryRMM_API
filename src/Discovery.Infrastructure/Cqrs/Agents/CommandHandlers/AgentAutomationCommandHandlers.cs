using System.Text.Json;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Automation.Commands;
using Discovery.Core.Cqrs.Agents.Automation.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Mediator;

namespace Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;

public sealed class RunAutomationTaskCommandHandler(
    IAgentRepository agentRepo,
    IAutomationTaskService taskService,
    IAutomationScriptService scriptService,
    IAgentCommandDispatcher dispatcher,
    IAutomationExecutionReportRepository reportRepo,
    IAppPackageRepository appPackageRepo,
    ISiteRepository siteRepo,
    IScopeContext scopeContext
) : IRequestHandler<RunAutomationTaskCommand, Result<AutomationExecutionDto>>
{
    public async ValueTask<Result<AutomationExecutionDto>> Handle(RunAutomationTaskCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null) return Result<AutomationExecutionDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<AutomationExecutionDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        var task = await taskService.GetByIdAsync(cmd.TaskId, includeInactive: false, ct);
        if (task is null) return Result<AutomationExecutionDto>.Failure(Error.NotFound("Automation task not found or inactive."));
        if (!AutomationExecutionScopeGuard.TaskBelongsToClient(task, site?.ClientId ?? Guid.Empty, agent.SiteId, agent.Id))
            return Result<AutomationExecutionDto>.Failure(Error.Forbidden("A tarefa não pertence ao escopo deste agente."));

        AgentCommand command;
        try
        {
            command = await BuildAgentCommandFromTaskAsync(
                cmd.AgentId,
                task,
                scriptService,
                appPackageRepo,
                ct,
                site?.ClientId ?? Guid.Empty,
                agent.OperatingSystem);
        }
        catch (InvalidOperationException ex)
        {
            return Result<AutomationExecutionDto>.Failure(Error.Validation("task", ex.Message));
        }

        var created = await dispatcher.DispatchAsync(command, ct);
        await CreateReportAsync(reportRepo, created, task.Id, task.ScriptId, AutomationExecutionSourceType.RunNow,
            new { mode = "task-run-now", actionType = task.ActionType.ToString() }, cmd.CorrelationId);

        return Result<AutomationExecutionDto>.Success(new AutomationExecutionDto(created.Id, created.Status.ToString(), created.CreatedAt));
    }

    internal static async Task<AgentCommand> BuildAgentCommandFromTaskAsync(
        Guid agentId,
        AutomationTaskDetailDto task,
        IAutomationScriptService scriptService,
        IAppPackageRepository appPackageRepo,
        CancellationToken ct,
        Guid? targetClientId = null,
        string? targetOperatingSystem = null)
    {
        if (task.ActionType != AutomationTaskActionType.RunScript && !string.IsNullOrWhiteSpace(targetOperatingSystem))
        {
            var (osCompatible, osReason) = AutomationOsGuard.EvaluateTask(
                task.ActionType,
                scriptType: null,
                task.InstallationType,
                targetOperatingSystem);
            if (!osCompatible)
                throw new InvalidOperationException(osReason ?? "Tarefa incompatível com o SO do agente.");
        }

        return task.ActionType switch
        {
            AutomationTaskActionType.RunScript => await BuildRunScriptCommandAsync(agentId, task, scriptService, targetClientId, targetOperatingSystem),
            AutomationTaskActionType.InstallPackage => await BuildPackageCommandAsync(agentId, task, appPackageRepo, "install", ct),
            AutomationTaskActionType.UpdatePackage => await BuildPackageCommandAsync(agentId, task, appPackageRepo, "update", ct),
            AutomationTaskActionType.RemovePackage => await BuildPackageCommandAsync(agentId, task, appPackageRepo, "remove", ct),
            AutomationTaskActionType.UpdateOrInstallPackage => await BuildPackageCommandAsync(agentId, task, appPackageRepo, "update-or-install", ct),
            AutomationTaskActionType.CustomCommand => BuildCustomCommand(agentId, task),
            _ => throw new InvalidOperationException("Unsupported automation task action type.")
        };
    }

    private static async Task<AgentCommand> BuildRunScriptCommandAsync(
        Guid agentId,
        AutomationTaskDetailDto task,
        IAutomationScriptService scriptService,
        Guid? targetClientId,
        string? targetOperatingSystem = null)
    {
        if (!task.ScriptId.HasValue) throw new InvalidOperationException("Automation task has no ScriptId.");
        var script = await scriptService.GetByIdAsync(task.ScriptId.Value, includeInactive: false);
        if (script is null) throw new InvalidOperationException("Referenced automation script not found or inactive.");
        // Task legada pode apontar para script de outro cliente (o hardening de
        // escrita bloqueia novos vínculos, mas dados antigos precisam ser barrados
        // também no run-now). Script global é compartilhado.
        if (targetClientId.HasValue && script.ClientId.HasValue && script.ClientId.Value != targetClientId.Value)
            throw new InvalidOperationException("O script selecionado pertence a outro cliente.");

        if (!string.IsNullOrWhiteSpace(targetOperatingSystem))
        {
            var (osCompatible, osReason) = AutomationOsGuard.Evaluate(script.ScriptType, targetOperatingSystem);
            if (!osCompatible)
                throw new InvalidOperationException(osReason ?? "Script incompatível com o SO do agente.");
        }

        var resolved = ScriptParameterValidator.ResolveExecutionParameters(
            script.Parameters.Where(p => !p.Required || !string.IsNullOrEmpty(p.DefaultValue)).ToList(),
            null);

        var payload = ScriptCommandPayloadBuilder.Build(
            script.Id,
            script.Name,
            script.ScriptType,
            script.Content,
            script.ContentHashSha256,
            resolved.Values,
            resolved.SecretParameterNames,
            task.WriteOutputToNote || script.WriteOutputToNote,
            script.LogOutputToAgent,
            dryRun: false,
            structuredResult: false);

        return new AgentCommand { AgentId = agentId, CommandType = CommandType.Script, Payload = payload };
    }

    /// <summary>
    /// Busca os switches silenciosos do pacote no catálogo (case-insensitive, tolerante a falhas).
    /// Retorna null se o pacote não existir ou não tiver switches — o chamador usa o comportamento padrão.
    /// </summary>
    private static async Task<(string Silent, string SilentWithProgress)?> ResolveSilentSwitchesAsync(
        IAppPackageRepository appPackageRepo, AppInstallationType installationType, string packageId, CancellationToken ct)
    {
        try
        {
            var package = await appPackageRepo.GetByInstallationTypeAndPackageIdAsync(installationType, packageId, cancellationToken: ct);
            if (package is null || string.IsNullOrWhiteSpace(package.MetadataJson))
                return null;

            using var json = System.Text.Json.JsonDocument.Parse(package.MetadataJson);
            var root = json.RootElement;

            // Metadata malformado (root não-objeto) não deve derrubar o dispatch.
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                return null;

            string? GetProp(string name)
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        return prop.Value.GetString()?.Trim();
                    }
                }
                return null;
            }

            var silent = GetProp("silent");
            var silentWithProgress = GetProp("silentWithProgress");

            if (string.IsNullOrWhiteSpace(silent) && string.IsNullOrWhiteSpace(silentWithProgress))
                return null;

            return (silent ?? string.Empty, silentWithProgress ?? string.Empty);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // EnumerateObject em JSON não-objeto lança InvalidOperationException.
            return null;
        }
    }

    private static async Task<AgentCommand> BuildPackageCommandAsync(Guid agentId, AutomationTaskDetailDto task, IAppPackageRepository appPackageRepo, string operation, CancellationToken ct)
    {
        if (!task.InstallationType.HasValue || string.IsNullOrWhiteSpace(task.PackageId))
            throw new InvalidOperationException("Package action requires InstallationType and PackageId.");

        var packageId = task.PackageId.Trim();
        var payload = task.InstallationType.Value switch
        {
            AppInstallationType.Winget => await BuildWingetPayloadAsync(appPackageRepo, packageId, operation, ct),
            AppInstallationType.Chocolatey => operation switch
            {
                "install" => $"choco install {packageId} -y",
                "update" => $"choco upgrade {packageId} -y",
                "remove" => $"choco uninstall {packageId} -y",
                _ => $"choco upgrade {packageId} -y --ignore-not-installed ; if ($LASTEXITCODE -ne 0) {{ choco install {packageId} -y }}"
            },
            _ => throw new InvalidOperationException("Unsupported package installation type.")
        };
        return new AgentCommand { AgentId = agentId, CommandType = CommandType.PowerShell, Payload = payload };
    }

    /// <summary>
    /// Monta o comando winget. Resolve o executável mesmo sob NT AUTHORITY\SYSTEM
    /// (Sessão 0), onde o alias de %LOCALAPPDATA%\Microsoft\WindowsApps não está no PATH,
    /// e anexa switches silenciosos do catálogo via --custom.
    /// </summary>
    internal static async Task<string> BuildWingetPayloadAsync(IAppPackageRepository appPackageRepo, string packageId, string operation, CancellationToken ct)
    {
        var silentSwitches = await ResolveSilentSwitchesAsync(appPackageRepo, AppInstallationType.Winget, packageId, ct);

        // Remove/upgrade: usa SilentWithProgress como fallback quando Silent não existe.
        var switches = operation == "install"
            ? (string.IsNullOrWhiteSpace(silentSwitches?.Silent) ? silentSwitches?.SilentWithProgress : silentSwitches?.Silent)
            : (string.IsNullOrWhiteSpace(silentSwitches?.SilentWithProgress) ? silentSwitches?.Silent : silentSwitches?.SilentWithProgress);

        var customArg = string.IsNullOrWhiteSpace(switches)
            ? string.Empty
            : $" --custom \"{switches.Replace("\"", "`\"")}\"";

        const string resolveWinget =
            "$winget = (Get-Command winget -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source); " +
            "if (-not $winget) { $winget = Get-ChildItem -Path \"$env:ProgramFiles\\WindowsApps\\Microsoft.DesktopAppInstaller_*_*__8wekyb3d8bbwe\\winget.exe\" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName }; " +
            "if (-not $winget) { Write-Error 'winget.exe nao encontrado no PATH nem em WindowsApps.'; exit 1 }; ";

        const string commonFlags = "--exact --silent --disable-interactivity --accept-package-agreements --accept-source-agreements";

        return operation switch
        {
            "install" =>
                $"{resolveWinget}& $winget install --id {packageId} {commonFlags}{customArg}; if ($LASTEXITCODE -eq -1978335189 -or $LASTEXITCODE -eq -1978335135) {{ exit 0 }}; exit $LASTEXITCODE",
            "update" =>
                $"{resolveWinget}& $winget upgrade --id {packageId} {commonFlags}{customArg}; if ($LASTEXITCODE -eq -1978335189) {{ exit 0 }}; exit $LASTEXITCODE",
            "remove" =>
                $"{resolveWinget}& $winget uninstall --id {packageId} --exact --silent --disable-interactivity --accept-source-agreements; exit $LASTEXITCODE",
            _ =>
                $"{resolveWinget}& $winget upgrade --id {packageId} {commonFlags}{customArg}; " +
                "$rc = $LASTEXITCODE; " +
                "if ($rc -eq 0 -or $rc -eq -1978335189) { exit 0 }; " +
                $"& $winget install --id {packageId} {commonFlags}{customArg}; " +
                "if ($LASTEXITCODE -eq -1978335189 -or $LASTEXITCODE -eq -1978335135) { exit 0 }; exit $LASTEXITCODE"
        };
    }

    private static AgentCommand BuildCustomCommand(Guid agentId, AutomationTaskDetailDto task)
    {
        if (string.IsNullOrWhiteSpace(task.CommandPayload)) throw new InvalidOperationException("Custom action requires CommandPayload.");
        return new AgentCommand { AgentId = agentId, CommandType = CommandType.PowerShell, Payload = task.CommandPayload };
    }

    /// <summary>
    /// Registra a execução recém-despachada. O <paramref name="correlationId"/> vem do
    /// header X-Correlation-Id da requisição: sem ele o histórico perdia o vínculo
    /// com a operação disparada na UI.
    /// </summary>
    public static async Task CreateReportAsync(IAutomationExecutionReportRepository reportRepo, AgentCommand command, Guid? taskId, Guid? scriptId, AutomationExecutionSourceType sourceType, object metadata, string? correlationId = null)
    {
        await reportRepo.CreateAsync(new AutomationExecutionReport
        {
            CommandId = command.Id,
            AgentId = command.AgentId,
            TaskId = taskId,
            ScriptId = scriptId,
            SourceType = sourceType,
            Status = AutomationExecutionStatus.Dispatched,
            CorrelationId = string.IsNullOrWhiteSpace(correlationId)
                ? null
                : (correlationId.Trim().Length > 64 ? correlationId.Trim()[..64] : correlationId.Trim()),
            RequestMetadataJson = JsonSerializer.Serialize(metadata)
        });
    }
}

public sealed class RunAutomationScriptCommandHandler(
    IAgentRepository agentRepo,
    IAutomationScriptService scriptService,
    IAgentCommandDispatcher dispatcher,
    IAutomationExecutionReportRepository reportRepo,
    ISiteRepository siteRepo,
    IScopeContext scopeContext
) : IRequestHandler<RunAutomationScriptCommand, Result<AutomationExecutionDto>>
{
    public async ValueTask<Result<AutomationExecutionDto>> Handle(RunAutomationScriptCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null) return Result<AutomationExecutionDto>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<AutomationExecutionDto>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        var script = await scriptService.GetByIdAsync(cmd.ScriptId, includeInactive: false, ct);
        if (script is null) return Result<AutomationExecutionDto>.Failure(Error.NotFound("Automation script not found or inactive."));
        if (!AutomationExecutionScopeGuard.ScriptBelongsToClient(script, site?.ClientId ?? Guid.Empty))
            return Result<AutomationExecutionDto>.Failure(Error.Forbidden("O script não pertence ao cliente deste agente."));

        var (osCompatible, osReason) = AutomationOsGuard.Evaluate(script.ScriptType, agent.OperatingSystem);
        if (!osCompatible)
            return Result<AutomationExecutionDto>.Failure(Error.Validation("scriptType", osReason ?? "Script incompatível com o SO do agente."));

        ResolvedScriptParameters resolved;
        try
        {
            resolved = ScriptParameterValidator.ResolveExecutionParameters(script.Parameters, cmd.Parameters);
        }
        catch (InvalidOperationException ex)
        {
            return Result<AutomationExecutionDto>.Failure(Error.Validation("parameters", ex.Message));
        }

        var payload = ScriptCommandPayloadBuilder.Build(
            script.Id,
            script.Name,
            script.ScriptType,
            script.Content,
            script.ContentHashSha256,
            resolved.Values,
            resolved.SecretParameterNames,
            script.WriteOutputToNote,
            script.LogOutputToAgent,
            dryRun: false,
            structuredResult: false);

        var command = new AgentCommand { AgentId = cmd.AgentId, CommandType = CommandType.Script, Payload = payload };
        var created = await dispatcher.DispatchAsync(command, ct);
        await RunAutomationTaskCommandHandler.CreateReportAsync(reportRepo, created, null, script.Id, AutomationExecutionSourceType.RunNow,
            new
            {
                mode = "script-run-now",
                version = script.Version,
                contentHash = script.ContentHashSha256,
                parameterNames = resolved.Values.Keys.ToArray()
            }, cmd.CorrelationId);

        return Result<AutomationExecutionDto>.Success(new AutomationExecutionDto(created.Id, created.Status.ToString(), created.CreatedAt));
    }
}

public sealed class ForceAutomationSyncCommandHandler(
    IAgentRepository agentRepo,
    IAgentCommandDispatcher dispatcher,
    IAutomationExecutionReportRepository reportRepo,
    ISiteRepository siteRepo,
    IScopeContext scopeContext
) : IRequestHandler<ForceAutomationSyncCommand, Result<VoidResult>>
{
    public async ValueTask<Result<VoidResult>> Handle(ForceAutomationSyncCommand cmd, CancellationToken ct)
    {
        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null) return Result<VoidResult>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Automation, ActionType.Execute);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<VoidResult>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        var flags = ResolveForceSyncFlags(cmd);

        // As flags vão EXPLÍCITAS no payload: o agent respeita "tudo desmarcado"
        // (não re-sincroniza nada) em vez de cair no default histórico.
        var payload = JsonSerializer.Serialize(new
        {
            Operation = "force-sync",
            Policies = flags.Policies,
            Inventory = flags.Inventory,
            Software = flags.Software,
            AppStore = flags.AppStore,
            TaskIds = cmd.TaskIds,
            RequestedAt = DateTime.UtcNow
        });

        var command = new AgentCommand { AgentId = cmd.AgentId, CommandType = CommandType.SystemInfo, Payload = payload };
        var created = await dispatcher.DispatchAsync(command, ct);
        await RunAutomationTaskCommandHandler.CreateReportAsync(reportRepo, created, null, null, AutomationExecutionSourceType.ForceSync,
            new { taskIds = cmd.TaskIds, flags.Policies, flags.Inventory, flags.Software, flags.AppStore }, cmd.CorrelationId);

        return Result<VoidResult>.Success(VoidResult.Value);
    }

    /// <summary>
    /// Resolve as flags efetivas do force sync. Sem nenhuma flag informada
    /// (cliente legado / body vazio), mantém o default histórico do agent
    /// (policies + inventory). Com flags informadas, o valor explícito manda —
    /// inclusive "tudo desmarcado".
    /// </summary>
    internal static ForceSyncFlags ResolveForceSyncFlags(ForceAutomationSyncCommand cmd)
    {
        var anyProvided = cmd.Policies.HasValue || cmd.Inventory.HasValue
            || cmd.Software.HasValue || cmd.AppStore.HasValue;

        return anyProvided
            ? new ForceSyncFlags(
                cmd.Policies ?? false,
                cmd.Inventory ?? false,
                cmd.Software ?? false,
                cmd.AppStore ?? false)
            : new ForceSyncFlags(Policies: true, Inventory: true, Software: false, AppStore: false);
    }
}

/// <summary>Flags efetivas de um force sync.</summary>
internal readonly record struct ForceSyncFlags(bool Policies, bool Inventory, bool Software, bool AppStore);

public sealed class RefreshAgentDataCommandHandler(
    IAgentRepository agentRepo,
    IAgentCommandDispatcher dispatcher,
    ISiteRepository siteRepo,
    IScopeContext scopeContext
) : IRequestHandler<RefreshAgentDataCommand, Result<RefreshAgentDataDispatchResult>>
{
    /// <summary>
    /// Flags de coleta aceitas pelo endpoint. Todas `false` NÃO significa "tudo".
    /// </summary>
    private static bool HasAnyFlag(RefreshAgentDataCommand cmd)
        => cmd.ListeningPorts || cmd.OpenConnections || cmd.Software || cmd.Printers
            || cmd.Hardware || cmd.StartupItems || cmd.ScheduledTasks || cmd.WindowsUpdates;

    public async ValueTask<Result<RefreshAgentDataDispatchResult>> Handle(RefreshAgentDataCommand cmd, CancellationToken ct)
    {
        // Guard restaurado: a validação original ("at least one data type must be
        // requested") existia antes da migração para CQRS e foi removida junto.
        // Sem ela, um corpo vazio virava 200 e o agente fazia default apenas para
        // portas + conexões — o operador pedia "tudo" e recebia "rede" sem aviso.
        //
        // Fica no HANDLER (e não só no controller) porque o IRequestHandler tem
        // outros chamadores além do HTTP.
        //
        // ATENÇÃO: o guard antigo cobria 5 flags. As 8 são obrigatórias aqui —
        // StartupItems/ScheduledTasks/WindowsUpdates foram adicionados depois, e
        // uma checagem de 5 rejeitaria chamadas legítimas como { startupItems: true }.
        if (!HasAnyFlag(cmd))
            return Result<RefreshAgentDataDispatchResult>.Failure(
                Error.Validation("request", "Informe ao menos um tipo de dado para recoletar."));

        var agent = await agentRepo.GetByIdAsync(cmd.AgentId);
        if (agent is null) return Result<RefreshAgentDataDispatchResult>.Failure(Error.NotFound("Agent not found."));

        var site = await siteRepo.GetByIdAsync(agent.SiteId);
        var access = await scopeContext.GetAccessAsync(ResourceType.Agents, ActionType.Execute);
        if (!TenantScopePolicy.Allows(access, site?.ClientId ?? Guid.Empty, agent.SiteId))
            return Result<RefreshAgentDataDispatchResult>.Failure(Error.Forbidden("Você não tem acesso a este agente."));

        var payload = JsonSerializer.Serialize(new
        {
            Operation = "refresh-on-demand",
            Ports = cmd.ListeningPorts,
            Connections = cmd.OpenConnections,
            Software = cmd.Software,
            Printers = cmd.Printers,
            Hardware = cmd.Hardware,
            StartupItems = cmd.StartupItems,
            ScheduledTasks = cmd.ScheduledTasks,
            WindowsUpdates = cmd.WindowsUpdates,
            RequestedAt = DateTime.UtcNow
        });

        var command = new AgentCommand { AgentId = cmd.AgentId, CommandType = CommandType.SystemInfo, Payload = payload };

        // DispatchWithOutcomeAsync (e não DispatchAsync): o desfecho Sent/Queued é
        // o que permite a UI distinguir "enviado agora" de "entrou na fila" em vez
        // de inferir pelo status do agente. DispatchAsync descartaria essa informação.
        var dispatch = await dispatcher.DispatchWithOutcomeAsync(command, ct);

        return Result<RefreshAgentDataDispatchResult>.Success(
            new RefreshAgentDataDispatchResult(
                dispatch.Command.Id,
                Sent: dispatch.Outcome == CommandDispatchOutcome.Sent,
                Queued: dispatch.Outcome == CommandDispatchOutcome.Queued));
    }
}
