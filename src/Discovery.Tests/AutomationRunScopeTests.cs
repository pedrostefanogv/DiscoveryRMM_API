using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Agents.Automation.Commands;
using Discovery.Core.Cqrs.Agents.P2p.Commands;
using Discovery.Core.Cqrs.AutomationScripts.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;
using Discovery.Infrastructure.Cqrs.AutomationScripts;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Defesa de objeto das operações de automação: não basta ter acesso ao agente
/// ou à rota; task/script referenciados precisam ser do mesmo cliente do alvo.
/// </summary>
[TestFixture]
public class AutomationRunScopeTests
{
    private static AutomationTaskDetailDto TaskForClient(Guid clientId) => new()
    {
        Id = Guid.NewGuid(), Name = "Task", ActionType = AutomationTaskActionType.RunScript,
        ScopeType = AppApprovalScopeType.Client, ScopeId = clientId, ScopeClientId = clientId,
        IsActive = true,
    };

    private static AutomationScriptDetailDto ScriptForClient(Guid? clientId) => new()
    {
        Id = Guid.NewGuid(), Name = "Script", ClientId = clientId, Content = "Write-Output 1",
        IsActive = true,
    };

    private static IAutomationTaskService TaskServiceReturning(AutomationTaskDetailDto task)
        => F02NullProxy<IAutomationTaskService>.Create((method, _) =>
            method.Name == nameof(IAutomationTaskService.GetByIdAsync)
                ? Task.FromResult<AutomationTaskDetailDto?>(task) : null);

    private static IAutomationScriptService ScriptServiceReturning(AutomationScriptDetailDto script)
        => F02NullProxy<IAutomationScriptService>.Create((method, _) =>
            method.Name == nameof(IAutomationScriptService.GetByIdAsync)
                ? Task.FromResult<AutomationScriptDetailDto?>(script) : null);

    [Test]
    public void TaskGuard_MatchesOnlyGlobalOrSameClient()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var siteA = Guid.NewGuid(); var siteB = Guid.NewGuid();
        var agentA = Guid.NewGuid(); var agentB = Guid.NewGuid();
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(TaskForClient(clientA), clientA), Is.True);
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(TaskForClient(clientA), clientB), Is.False);
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(
            new AutomationTaskDetailDto { ScopeType = AppApprovalScopeType.Global }, clientB), Is.True);

        var siteTask = new AutomationTaskDetailDto { ScopeType = AppApprovalScopeType.Site, ScopeId = siteA, ScopeClientId = clientA };
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(siteTask, clientA, siteA, agentA), Is.True);
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(siteTask, clientA, siteB, agentA), Is.False, "task de site A não pode rodar em site B do mesmo cliente");
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(siteTask, clientA), Is.False, "task de site A não pode rodar no escopo inteiro do cliente");

        var agentTask = new AutomationTaskDetailDto { ScopeType = AppApprovalScopeType.Agent, ScopeId = agentA, ScopeClientId = clientA };
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(agentTask, clientA, siteA, agentA), Is.True);
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(agentTask, clientA, siteA, agentB), Is.False, "task de agente A não pode rodar no agente B");
        Assert.That(AutomationExecutionScopeGuard.TaskBelongsToClient(agentTask, clientA, siteA), Is.False, "task de agente não pode rodar em escopo de site/cliente");
    }

    [Test]
    public void ScriptGuard_GlobalOrSameClientOnly()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        Assert.That(AutomationExecutionScopeGuard.ScriptBelongsToClient(ScriptForClient(null), clientB), Is.True);
        Assert.That(AutomationExecutionScopeGuard.ScriptBelongsToClient(ScriptForClient(clientA), clientA), Is.True);
        Assert.That(AutomationExecutionScopeGuard.ScriptBelongsToClient(ScriptForClient(clientA), clientB), Is.False);
    }

    [Test]
    public async Task RunAutomationTaskForAgent_OtherClientTask_IsForbidden()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var siteId = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var agentRepo = new F02AgentRepositoryStub(new Agent { Id = agentId, SiteId = siteId, Hostname = "PC-A" });
        var siteRepo = new F02SiteRepositoryStub(new Site { Id = siteId, ClientId = clientA, Name = "A" });
        var handler = new RunAutomationTaskCommandHandler(
            agentRepo, TaskServiceReturning(TaskForClient(clientB)), F02NullProxy<IAutomationScriptService>.Create(),
            F02NullProxy<IAgentCommandDispatcher>.Create(), F02NullProxy<IAutomationExecutionReportRepository>.Create(),
            F02NullProxy<IAppPackageRepository>.Create(), siteRepo, F02ScopeContextStub.ForClients(clientA));

        var result = await handler.Handle(new RunAutomationTaskCommand(agentId, Guid.NewGuid()), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
    }

    [Test]
    public async Task RunAutomationScriptForAgent_OtherClientScript_IsForbidden()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var siteId = Guid.NewGuid(); var agentId = Guid.NewGuid();
        var agentRepo = new F02AgentRepositoryStub(new Agent { Id = agentId, SiteId = siteId, Hostname = "PC-A" });
        var siteRepo = new F02SiteRepositoryStub(new Site { Id = siteId, ClientId = clientA, Name = "A" });
        var handler = new RunAutomationScriptCommandHandler(
            agentRepo, ScriptServiceReturning(ScriptForClient(clientB)), F02NullProxy<IAgentCommandDispatcher>.Create(),
            F02NullProxy<IAutomationExecutionReportRepository>.Create(), siteRepo, F02ScopeContextStub.ForClients(clientA));

        var result = await handler.Handle(new RunAutomationScriptCommand(agentId, Guid.NewGuid()), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
    }

    [Test]
    public async Task ScriptSubresources_OtherClientScript_AreNotFoundBeforeLoadingData()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var script = ScriptForClient(clientB);
        var service = ScriptServiceReturning(script);
        var scope = F02ScopeContextStub.ForClients(clientA);
        var sites = new F02SiteRepositoryStub(new Site { Id = Guid.NewGuid(), ClientId = clientA, Name = "A" });

        var fields = await new GetAvailableScriptCustomFieldsQueryHandler(
                F02NullProxy<ICustomFieldService>.Create(), null!, service, scope, sites)
            .Handle(new GetAvailableScriptCustomFieldsQuery(ScriptId: script.Id), CancellationToken.None);
        var history = await new GetScriptExecutionHistoryQueryHandler(
                service, F02NullProxy<IAutomationExecutionReportRepository>.Create(), sites, scope, null!)
            .Handle(new GetScriptExecutionHistoryQuery(script.Id), CancellationToken.None);

        Assert.That(fields.Errors[0].Code, Is.EqualTo("NotFound"));
        Assert.That(history.Errors[0].Code, Is.EqualTo("NotFound"));
    }

    private static IAgentRepository AgentRepoForClient(Guid clientId, Agent agent)
        => F02NullProxy<IAgentRepository>.Create((method, _) => method.Name switch
        {
            nameof(IAgentRepository.GetByClientIdAsync) => Task.FromResult<IEnumerable<Agent>>(new[] { agent }),
            nameof(IAgentRepository.GetBySiteIdAsync) => Task.FromResult<IEnumerable<Agent>>(new[] { agent }),
            nameof(IAgentRepository.GetByIdAsync) => Task.FromResult<Agent?>(agent),
            _ => null,
        });

    private static IClientRepository ClientRepoFor(Guid clientId)
        => F02NullProxy<IClientRepository>.Create((method, _) =>
            method.Name == nameof(IClientRepository.GetByIdAsync)
                ? Task.FromResult<Client?>(new Client { Id = clientId, Name = "Cliente" }) : null);

    private static IAgentMessaging ConnectedMessaging()
        => F02NullProxy<IAgentMessaging>.Create((method, _) => method.Name == "get_IsConnected" ? true : null);

    [Test]
    public async Task RunAutomationTaskForClientScope_OtherClientTask_IsForbidden()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var siteId = Guid.NewGuid(); var agent = new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "PC-A" };
        var handler = new RunAutomationTaskForScopeCommandHandler(
            TaskServiceReturning(TaskForClient(clientB)), F02NullProxy<IAutomationScriptService>.Create(),
            F02NullProxy<IAppPackageRepository>.Create(), AgentRepoForClient(clientA, agent),
            new F02SiteRepositoryStub(new Site { Id = siteId, ClientId = clientA, Name = "A" }), ClientRepoFor(clientA),
            ConnectedMessaging(), F02NullProxy<IAgentCommandDispatcher>.Create(),
            F02NullProxy<IAutomationExecutionReportRepository>.Create(),
            F02NullProxy<IOptionsMonitor<NatsCommandRedeliveryOptions>>.Create());

        var result = await handler.Handle(
            new RunAutomationTaskForScopeCommand(Guid.NewGuid(), clientA, null), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
    }

    [Test]
    public async Task RunAutomationScriptForClientScope_OtherClientScript_IsForbidden()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var siteId = Guid.NewGuid(); var agent = new Agent { Id = Guid.NewGuid(), SiteId = siteId, Hostname = "PC-A" };
        var handler = new RunAutomationScriptForScopeCommandHandler(
            ScriptServiceReturning(ScriptForClient(clientB)), AgentRepoForClient(clientA, agent),
            new F02SiteRepositoryStub(new Site { Id = siteId, ClientId = clientA, Name = "A" }), ClientRepoFor(clientA),
            ConnectedMessaging(), F02NullProxy<IAgentCommandDispatcher>.Create(),
            F02NullProxy<IAutomationExecutionReportRepository>.Create(),
            F02NullProxy<IOptionsMonitor<NatsCommandRedeliveryOptions>>.Create());

        var result = await handler.Handle(
            new RunAutomationScriptForScopeCommand(Guid.NewGuid(), clientA, null), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
    }

    private static RequestP2pPreloadForScopeCommand PreloadFor(Guid? clientId, Guid? siteId)
        => new(clientId, siteId, null, null, null,
            [new PreloadPackageRequest("7zip.7zip", "InstallPackage", "winget")], "preload");

    private static RequestP2pPreloadForScopeCommandHandler P2pHandler(
        Guid? siteClientId, IClientRepository clientRepo, IScopeContext scope)
        => new(F02NullProxy<IAgentRepository>.Create(),
            new F02SiteRepositoryStub(siteClientId.HasValue
                ? new Site { Id = SiteAId, ClientId = siteClientId.Value, Name = "B" } : new Site { Id = SiteAId, ClientId = Guid.NewGuid(), Name = "A" }),
            clientRepo, F02NullProxy<IAgentLabelRepository>.Create(),
            F02NullProxy<IAgentCommandDispatcher>.Create(), F02NullProxy<IAppPackageRepository>.Create(),
            F02NullProxy<IOptionsMonitor<NatsCommandRedeliveryOptions>>.Create(),
            scopeContext: scope);

    private static readonly Guid SiteAId = Guid.NewGuid();

    [Test]
    public async Task P2pPreloadForScope_SiteOutsideAccess_IsForbidden()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var handler = P2pHandler(clientB, F02NullProxy<IClientRepository>.Create(), F02ScopeContextStub.ForClients(clientA));

        var result = await handler.Handle(PreloadFor(null, SiteAId), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
    }

    [Test]
    public async Task P2pPreloadForScope_ClientOutsideAccess_IsForbidden()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var handler = P2pHandler(null, ClientRepoFor(clientB), F02ScopeContextStub.ForClients(clientA));

        var result = await handler.Handle(PreloadFor(clientB, null), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
    }

    [Test]
    public async Task CreateTask_RunScriptFromOtherClient_IsRejectedBeforePersist()
    {
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var script = new AutomationScriptDefinition
        {
            Id = Guid.NewGuid(), Name = "Script B", ClientId = clientB,
            Content = "Write-Output 1", IsActive = true,
        };
        var scripts = F02NullProxy<IAutomationScriptRepository>.Create((method, _) =>
            method.Name == nameof(IAutomationScriptRepository.GetByIdAsync)
                ? Task.FromResult<AutomationScriptDefinition?>(script) : null);
        var clients = F02NullProxy<IClientRepository>.Create((method, _) =>
            method.Name == nameof(IClientRepository.GetByIdAsync)
                ? Task.FromResult<Client?>(new Client { Id = clientA, Name = "Cliente A" }) : null);
        var services = new ServiceCollection().BuildServiceProvider();
        var service = new AutomationTaskService(
            F02NullProxy<IAutomationTaskRepository>.Create(),
            F02NullProxy<IAutomationTaskAuditRepository>.Create(),
            scripts,
            F02NullProxy<IAgentRepository>.Create(),
            new F02SiteRepositoryStub(),
            clients,
            F02NullProxy<IAgentLabelRepository>.Create(),
            F02NullProxy<ILoggingService>.Create(),
            F02NullProxy<ICustomFieldService>.Create(),
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AutomationTaskService>.Instance);
        var request = new CreateAutomationTaskRequest
        {
            Name = "Task A", ActionType = AutomationTaskActionType.RunScript,
            ScriptId = script.Id, ScopeType = AppApprovalScopeType.Client,
            ScopeId = clientA, TriggerImmediate = true, IsActive = true,
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateAsync(request, "user:test", null, "corr"));

        Assert.That(error!.Message, Does.Contain("outro cliente"));
    }
}
