using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;
using Discovery.Infrastructure.Services;
using Discovery.Core.Cqrs.Agents.Automation.Commands;

namespace Discovery.Tests;

[TestFixture]
public class LinuxAutomationAndSensorTests
{
    private static readonly Guid SiteId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    [Test]
    public async Task AutomationScopeDispatcher_SkipsLinuxAgentsForPowerShellAndBatchScripts()
    {
        var winAgent = NewAgent("WIN-01", "Windows Server 2022");
        var linuxAgent = NewAgent("LNX-01", "Ubuntu 24.04 LTS");

        var dispatcher = new CapturingDispatcher();
        var reports = new CapturingReportRepo();

        var result = await AutomationScopeDispatcher.DispatchAsync(
            [winAgent, linuxAgent],
            "site",
            SiteId,
            CommandType.Script,
            "{}",
            "corr-ps",
            taskId: null,
            scriptId: Guid.NewGuid(),
            AutomationExecutionSourceType.RunNow,
            new { mode = "script-run-now" },
            queueOfflineAgents: true,
            dispatcher,
            reports,
            CancellationToken.None,
            scriptType: AutomationScriptType.PowerShell);

        Assert.That(result.Dispatched, Is.EqualTo(1));
        Assert.That(result.SkippedIncompatibleOs, Is.EqualTo(1));
        Assert.That(dispatcher.Dispatched.Select(c => c.AgentId), Is.EqualTo(new[] { winAgent.Id }));

        var linuxItem = result.Items.Single(i => i.AgentId == linuxAgent.Id);
        Assert.That(linuxItem.Status, Is.EqualTo(AutomationScopeDispatchStatus.SkippedIncompatibleOs));
        Assert.That(linuxItem.Error, Does.Contain("PowerShell"));
    }

    [Test]
    public async Task AutomationScopeDispatcher_AllowsShellScriptsOnLinuxAgents()
    {
        var linuxAgent = NewAgent("LNX-01", "Debian GNU/Linux 12");
        var dispatcher = new CapturingDispatcher();
        var reports = new CapturingReportRepo();

        var result = await AutomationScopeDispatcher.DispatchAsync(
            [linuxAgent],
            "site",
            SiteId,
            CommandType.Script,
            "{}",
            "corr-sh",
            taskId: null,
            scriptId: Guid.NewGuid(),
            AutomationExecutionSourceType.RunNow,
            new { mode = "script-run-now" },
            queueOfflineAgents: true,
            dispatcher,
            reports,
            CancellationToken.None,
            scriptType: AutomationScriptType.Shell);

        Assert.That(result.Dispatched, Is.EqualTo(1));
        Assert.That(result.SkippedIncompatibleOs, Is.Zero);
    }

    [Test]
    public void SensorChannelCatalog_AndDeriveChannels_SupportLoad1mAndSwapUsedPercent()
    {
        var cpuDef = new SensorDefinition { SensorType = SensorType.Cpu };
        var cpuChannels = SensorChannelCatalog.Resolve(cpuDef);
        Assert.That(cpuChannels.Any(c => c.Key == "load_1m" && c.Thresholdable), Is.True);

        var derivedCpu = SensorEvaluator.DeriveChannels(
            cpuDef,
            new AgentSensorMeasureDto { UsedPercent = 42.5, Load1m = 1.75 },
            null);
        Assert.That(derivedCpu["used_percent"], Is.EqualTo(42.5));
        Assert.That(derivedCpu["load_1m"], Is.EqualTo(1.75));

        var memDef = new SensorDefinition { SensorType = SensorType.Memory };
        var memChannels = SensorChannelCatalog.Resolve(memDef);
        Assert.That(memChannels.Any(c => c.Key == "swap_used_percent" && c.Unit == SensorChannelUnit.Percent && c.Thresholdable), Is.True);

        var derivedMem = SensorEvaluator.DeriveChannels(
            memDef,
            new AgentSensorMeasureDto { UsedPercent = 60, SwapUsedPercent = 18.2 },
            null);
        Assert.That(derivedMem["used_percent"], Is.EqualTo(60));
        Assert.That(derivedMem["swap_used_percent"], Is.EqualTo(18.2));
    }

    [Test]
    public void AgentLabelExpressionValidator_AcceptsPlatformField()
    {
        var node = new AgentLabelRuleExpressionNodeDto
        {
            NodeType = AgentLabelNodeType.Condition,
            Field = AgentLabelField.Platform,
            Operator = AgentLabelComparisonOperator.Equals,
            Value = "linux"
        };

        var errors = AgentLabelExpressionValidator.Validate(node);
        Assert.That(errors, Is.Empty, string.Join(" | ", errors));
    }

    [Test]
    public async Task AutomationScopeDispatcher_SkipsLinuxAgentsForWindowsPackageAndCustomTasks()
    {
        var winAgent = NewAgent("WIN-01", "Windows 11 Pro");
        var linuxAgent = NewAgent("LNX-01", "Ubuntu 24.04 LTS");
        var dispatcher = new CapturingDispatcher();
        var reports = new CapturingReportRepo();

        var pkgResult = await AutomationScopeDispatcher.DispatchAsync(
            [winAgent, linuxAgent],
            "site",
            SiteId,
            CommandType.PowerShell,
            "choco install git -y",
            "corr-pkg",
            taskId: Guid.NewGuid(),
            scriptId: null,
            AutomationExecutionSourceType.RunNow,
            new { mode = "task-run-now" },
            queueOfflineAgents: true,
            dispatcher,
            reports,
            CancellationToken.None,
            scriptType: null,
            taskActionType: AutomationTaskActionType.InstallPackage,
            installationType: AppInstallationType.Chocolatey);

        var customResult = await AutomationScopeDispatcher.DispatchAsync(
            [winAgent, linuxAgent],
            "site",
            SiteId,
            CommandType.PowerShell,
            "Get-Process",
            "corr-custom",
            taskId: Guid.NewGuid(),
            scriptId: null,
            AutomationExecutionSourceType.RunNow,
            new { mode = "task-run-now" },
            queueOfflineAgents: true,
            dispatcher,
            reports,
            CancellationToken.None,
            scriptType: null,
            taskActionType: AutomationTaskActionType.CustomCommand);

        Assert.Multiple(() =>
        {
            Assert.That(pkgResult.Dispatched, Is.EqualTo(1));
            Assert.That(pkgResult.SkippedIncompatibleOs, Is.EqualTo(1));
            Assert.That(pkgResult.Items.Single(i => i.AgentId == linuxAgent.Id).Status, Is.EqualTo(AutomationScopeDispatchStatus.SkippedIncompatibleOs));

            Assert.That(customResult.Dispatched, Is.EqualTo(1));
            Assert.That(customResult.SkippedIncompatibleOs, Is.EqualTo(1));
            Assert.That(customResult.Items.Single(i => i.AgentId == linuxAgent.Id).Status, Is.EqualTo(AutomationScopeDispatchStatus.SkippedIncompatibleOs));
            Assert.That(dispatcher.Dispatched.All(c => c.AgentId == winAgent.Id), Is.True);
        });
    }

    [Test]
    public async Task BuildAgentCommandFromTaskAsync_BlocksIncompatibleActionsOnLinuxAgent()
    {
        var psScriptId = Guid.NewGuid();
        var shScriptId = Guid.NewGuid();
        var scriptService = new FakeAutomationScriptService(new Dictionary<Guid, AutomationScriptDetailDto>
        {
            [psScriptId] = new() { Id = psScriptId, Name = "PS", ScriptType = AutomationScriptType.PowerShell, Content = "Get-Date", ContentHashSha256 = "abc" },
            [shScriptId] = new() { Id = shScriptId, Name = "SH", ScriptType = AutomationScriptType.Shell, Content = "date", ContentHashSha256 = "def" }
        });

        var psTask = new AutomationTaskDetailDto { Id = Guid.NewGuid(), Name = "PS Task", ActionType = AutomationTaskActionType.RunScript, ScriptId = psScriptId };
        var shTask = new AutomationTaskDetailDto { Id = Guid.NewGuid(), Name = "SH Task", ActionType = AutomationTaskActionType.RunScript, ScriptId = shScriptId };
        var pkgTask = new AutomationTaskDetailDto { Id = Guid.NewGuid(), Name = "Winget", ActionType = AutomationTaskActionType.InstallPackage, InstallationType = AppInstallationType.Winget, PackageId = "Git.Git" };
        var customTask = new AutomationTaskDetailDto { Id = Guid.NewGuid(), Name = "Custom", ActionType = AutomationTaskActionType.CustomCommand, CommandPayload = "whoami" };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAutomationTaskCommandHandler.BuildAgentCommandFromTaskAsync(Guid.NewGuid(), psTask, scriptService, null!, CancellationToken.None, null, "Ubuntu 24.04 LTS"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAutomationTaskCommandHandler.BuildAgentCommandFromTaskAsync(Guid.NewGuid(), pkgTask, scriptService, null!, CancellationToken.None, null, "Ubuntu 24.04 LTS"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAutomationTaskCommandHandler.BuildAgentCommandFromTaskAsync(Guid.NewGuid(), customTask, scriptService, null!, CancellationToken.None, null, "Debian GNU/Linux 12"));

        var shCommand = await RunAutomationTaskCommandHandler.BuildAgentCommandFromTaskAsync(
            Guid.NewGuid(), shTask, scriptService, null!, CancellationToken.None, null, "Ubuntu 24.04 LTS");
        Assert.That(shCommand.CommandType, Is.EqualTo(CommandType.Script));
    }

    [Test]
    public void FilterDeliverableTasks_ShouldExcludeWindowsOnlyTasksForLinuxAgents()
    {
        var psScriptId = Guid.NewGuid();
        var shScriptId = Guid.NewGuid();
        var scripts = new Dictionary<Guid, AutomationScriptDefinition>
        {
            [psScriptId] = new() { Id = psScriptId, Name = "PS", ScriptType = AutomationScriptType.PowerShell, Content = "Write-Host hi", IsActive = true },
            [shScriptId] = new() { Id = shScriptId, Name = "SH", ScriptType = AutomationScriptType.Shell, Content = "echo hi", IsActive = true }
        };

        var tasks = new List<AutomationTaskDefinition>
        {
            new() { Id = Guid.NewGuid(), Name = "PS", ActionType = AutomationTaskActionType.RunScript, ScriptId = psScriptId, IsActive = true },
            new() { Id = Guid.NewGuid(), Name = "SH", ActionType = AutomationTaskActionType.RunScript, ScriptId = shScriptId, IsActive = true },
            new() { Id = Guid.NewGuid(), Name = "Pkg", ActionType = AutomationTaskActionType.InstallPackage, InstallationType = AppInstallationType.Winget, PackageId = "Git.Git", IsActive = true },
            new() { Id = Guid.NewGuid(), Name = "Cmd", ActionType = AutomationTaskActionType.CustomCommand, CommandPayload = "Get-Service", IsActive = true }
        };

        var linuxTasks = AutomationTaskService.FilterDeliverableTasks(tasks, scripts, null, "Ubuntu 24.04 LTS");
        var windowsTasks = AutomationTaskService.FilterDeliverableTasks(tasks, scripts, null, "Windows 11 Pro");

        Assert.Multiple(() =>
        {
            Assert.That(linuxTasks.Select(t => t.Name), Is.EqualTo(new[] { "SH" }));
            Assert.That(windowsTasks, Has.Count.EqualTo(4));
        });
    }

    private sealed class FakeAutomationScriptService(Dictionary<Guid, AutomationScriptDetailDto> scripts) : IAutomationScriptService
    {
        public Task<CursorPageDto<AutomationScriptSummaryDto>> GetListPageAsync(Guid? clientId, bool activeOnly, string? cursor, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AutomationScriptDetailDto?> GetByIdAsync(Guid id, bool includeInactive = false, CancellationToken cancellationToken = default)
            => Task.FromResult(scripts.TryGetValue(id, out var s) ? s : null);

        public Task<AutomationScriptDetailDto> CreateAsync(CreateAutomationScriptRequest request, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AutomationScriptDetailDto?> UpdateAsync(Guid id, UpdateAutomationScriptRequest request, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid id, string? changedBy, string? ipAddress, string correlationId, string? reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AutomationScriptAuditDto>> GetAuditAsync(Guid id, int limit = 100, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AutomationScriptConsumeDto?> GetConsumePayloadAsync(Guid id, string? changedBy, string? ipAddress, string correlationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static Agent NewAgent(string hostname, string os) => new()
    {
        Id = Guid.NewGuid(),
        SiteId = SiteId,
        Hostname = hostname,
        OperatingSystem = os,
        Status = AgentStatus.Online
    };

    private sealed class CapturingDispatcher : IAgentCommandDispatcher
    {
        public List<AgentCommand> Dispatched { get; } = [];

        public Task<AgentCommand> DispatchAsync(AgentCommand command, CancellationToken cancellationToken = default)
        {
            command.Id = Guid.NewGuid();
            Dispatched.Add(command);
            return Task.FromResult(command);
        }

        public async Task<AgentCommandDispatchResult> DispatchWithOutcomeAsync(AgentCommand command, CancellationToken cancellationToken = default)
            => new(await DispatchAsync(command, cancellationToken), CommandDispatchOutcome.Sent);
    }

    private sealed class CapturingReportRepo : IAutomationExecutionReportRepository
    {
        public List<AutomationExecutionReport> Created { get; } = [];

        public Task<AutomationExecutionReport> CreateAsync(AutomationExecutionReport report)
        {
            report.Id = Guid.NewGuid();
            Created.Add(report);
            return Task.FromResult(report);
        }

        public Task<AutomationExecutionReport?> GetByCommandIdAsync(Guid commandId) => throw new NotSupportedException();
        public Task<AutomationExecutionReport?> GetByIdAsync(Guid id) => throw new NotSupportedException();
        public Task<bool> MarkCancelledAsync(Guid executionId, string? errorMessage, DateTime cancelledAt) => throw new NotSupportedException();
        public Task<IReadOnlyList<AutomationExecutionReport>> GetByAgentIdAsync(
            Guid agentId,
            int limit = 100,
            AutomationExecutionStatus? status = null,
            AutomationExecutionSourceType? sourceType = null,
            Guid? taskId = null,
            Guid? scriptId = null,
            string? correlationId = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<AutomationExecutionReport>> GetByTaskIdAsync(Guid taskId, int limit = 100) => throw new NotSupportedException();
        public Task UpdateAckAsync(Guid commandId, Guid? taskId, Guid? scriptId, string? ackMetadataJson, DateTime acknowledgedAt, string? correlationId) => throw new NotSupportedException();
        public Task UpdateResultAsync(Guid commandId, Guid? taskId, Guid? scriptId, bool success, int? exitCode, string? errorMessage, string? resultMetadataJson, DateTime resultReceivedAt, string? correlationId) => throw new NotSupportedException();
        public Task UpdateResultFromCommandAsync(Guid commandId, bool success, int? exitCode, string? errorMessage, string? resultMetadataJson, DateTime resultReceivedAt) => throw new NotSupportedException();
        public Task UpsertPolicyExecutionAsync(Guid agentId, Guid commandId, Guid? taskId, Guid? scriptId, AutomationExecutionSourceType sourceType, AutomationExecutionStatus status, string? correlationId) => throw new NotSupportedException();
    }
}
