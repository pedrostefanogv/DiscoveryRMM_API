using Discovery.Core.Cqrs.Dashboard.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Cqrs.Dashboard.QueryHandlers;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Testes do <see cref="GetServiceBoardQueryHandler"/>: merge das fontes,
/// WorkflowState real, SLA real, sensores, idade real de patches, RBAC parcial
/// por fonte, lentes server-side, Modo Gestor e ETag.
/// </summary>
[TestFixture]
public class ServiceBoardHandlerTests
{
    private static (Discovery.Infrastructure.Data.DiscoveryDbContext Db, Guid ClientAId, Guid ClientBId, Guid SiteAId, Guid AgentAId) Seed()
    {
        var db = BoardTestDbContext.NewContext();
        var clientAId = Guid.NewGuid();
        var clientBId = Guid.NewGuid();
        var siteAId = Guid.NewGuid();
        var siteBId = Guid.NewGuid();
        var agentAId = Guid.NewGuid();

        db.Clients.Add(new Client { Id = clientAId, Name = "Cliente A" });
        db.Clients.Add(new Client { Id = clientBId, Name = "Cliente B" });
        db.Sites.Add(new Site { Id = siteAId, ClientId = clientAId, Name = "Site A" });
        db.Sites.Add(new Site { Id = siteBId, ClientId = clientBId, Name = "Site B" });
        db.Agents.Add(new Agent { Id = agentAId, SiteId = siteAId, Hostname = "HOST-A", DisplayName = "Servidor A" });
        db.SaveChanges();

        return (db, clientAId, clientBId, siteAId, agentAId);
    }

    private sealed class PerResourceScopeStub(
        Guid? userId,
        Dictionary<ResourceType, UserScopeAccess> byResource) : IScopeContext
    {
        public Guid? UserId => userId;
        public Guid? ResolvedClientId { get; set; }
        public Guid? ResolvedSiteId { get; set; }
        public void SetUserId(Guid id) { }

        public Task<UserScopeAccess> GetAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(byResource.GetValueOrDefault(resource, new UserScopeAccess { HasGlobalAccess = false }));

        public Task<bool> HasGlobalAccessAsync(ResourceType resource, ActionType action)
            => Task.FromResult(byResource.TryGetValue(resource, out var acc) && acc.HasGlobalAccess);
    }

    [Test]
    public async Task Merge_OrdenaPrioridadeDepoisIdade_UsaSensores_E_TruncaEmLimit()
    {
        var (db, clientAId, _, siteAId, agentAId) = Seed();
        var now = DateTime.UtcNow;

        // Ticket crítico aberto há 10h (rank 5, idade 10).
        db.Tickets.Add(new Ticket
        {
            Id = Guid.NewGuid(), ClientId = clientAId, SiteId = siteAId,
            Title = "Servidor fora", Priority = TicketPriority.Critical,
            CreatedAt = now.AddHours(-10), UpdatedAt = now
        });
        // Sensor crítico em falha há 1h (rank 5, idade 1).
        var sensorId = Guid.NewGuid();
        db.SensorDefinitions.Add(new SensorDefinition
        {
            Id = sensorId, Name = "Disco cheio", IsActive = true, CreatedAt = now, UpdatedAt = now
        });
        db.AgentSensorStates.Add(new AgentSensorState
        {
            Id = Guid.NewGuid(), AgentId = agentAId, SensorId = sensorId,
            Status = SensorStatus.Failing, Severity = SensorSeverity.Critical,
            LastStatusChangedAt = now.AddHours(-1), UpdatedAt = now
        });
        // Automação em falha há 2h (rank 4).
        var taskId = Guid.NewGuid();
        db.AutomationTaskDefinitions.Add(new AutomationTaskDefinition { Id = taskId, Name = "Backup Noturno" });
        db.AutomationExecutionReports.Add(new AutomationExecutionReport
        {
            Id = Guid.NewGuid(), AgentId = agentAId, TaskId = taskId,
            Status = AutomationExecutionStatus.Failed, CreatedAt = now.AddHours(-2), UpdatedAt = now
        });
        // Agente com patch pendente visto há 48h (idade real via FirstSeenAt!).
        db.AgentWindowsUpdates.Add(new AgentWindowsUpdate
        {
            Id = Guid.NewGuid(), AgentId = agentAId, UpdateKey = "kb:KB1", GroupKey = "kb:KB1",
            Title = "CU", IsPresent = true, IsPending = true,
            Status = PatchUpdateStatus.Pending,
            ReportedAt = now, FirstSeenAt = now.AddHours(-48), LastSeenAt = now, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var handler = new GetServiceBoardQueryHandler(db, F02ScopeContextStub.Global());

        var full = await handler.Handle(new GetServiceBoardQuery(clientAId, null, Limit: 10), default);
        var board = full.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(board.Counts, Is.EqualTo(new ServiceBoardCountsDto(1, 1, 1, 1)));
            Assert.That(board.Items.Select(i => i.Kind).ToArray(),
                Is.EqualTo(new[] { "ticket", "alert", "automation", "patch" }));
            Assert.That(board.Items[0].DeepLink, Is.EqualTo("/tickets/" + board.Items[0].Id));
            Assert.That(board.Items[1].Title, Does.Contain("Disco cheio"));
            Assert.That(board.Items[1].DeepLink, Is.EqualTo($"/sensors?agentId={agentAId}"));
            Assert.That(board.Items[2].Title, Is.EqualTo("Backup Noturno"));
            Assert.That(board.Items[2].DeepLink, Is.EqualTo("/automation/operations"));
            Assert.That(board.Items[3].Title, Is.EqualTo("1 patches pendentes — Servidor A"));
            Assert.That(board.Items[3].AgeHours, Is.EqualTo(48).Within(0.5));
            Assert.That(board.Items[3].DeepLink, Is.EqualTo($"/agents/{agentAId}"));
            Assert.That(board.ETag, Is.Not.Null.And.Not.Empty);
        });

        var truncated = await handler.Handle(new GetServiceBoardQuery(clientAId, null, Limit: 2), default);
        Assert.Multiple(() =>
        {
            Assert.That(truncated.Value!.Items, Has.Count.EqualTo(2));
            Assert.That(truncated.Value!.FilteredTotal, Is.EqualTo(4));
            Assert.That(truncated.Value!.Items.Select(i => i.Kind).ToArray(), Is.EqualTo(new[] { "ticket", "alert" }));
            Assert.That(truncated.Value!.Counts.Patch, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task FiltroPorClientId_ExcluiItensDeOutroCliente()
    {
        var (db, clientAId, clientBId, siteAId, agentAId) = Seed();
        var now = DateTime.UtcNow;

        db.Tickets.Add(new Ticket
        {
            Id = Guid.NewGuid(), ClientId = clientAId, SiteId = siteAId,
            Title = "Do cliente A", Priority = TicketPriority.Medium,
            CreatedAt = now, UpdatedAt = now
        });
        db.Tickets.Add(new Ticket
        {
            Id = Guid.NewGuid(), ClientId = clientBId,
            Title = "Do cliente B", Priority = TicketPriority.Medium,
            CreatedAt = now, UpdatedAt = now
        });
        db.AutomationExecutionReports.Add(new AutomationExecutionReport
        {
            Id = Guid.NewGuid(), AgentId = agentAId, TaskId = null,
            Status = AutomationExecutionStatus.Failed, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var handler = new GetServiceBoardQueryHandler(db, F02ScopeContextStub.Global());
        var result = await handler.Handle(new GetServiceBoardQuery(clientAId, null, Limit: 50), default);

        var board = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(board.Items, Has.Count.EqualTo(2));
            Assert.That(board.Items.All(i => i.ClientId == clientAId), Is.True);
        });
    }

    [Test]
    public async Task WorkflowState_SlaStatus_Departamento_E_Lentes_Funcionam()
    {
        var (db, clientAId, _, siteAId, _) = Seed();
        var now = DateTime.UtcNow;
        var userId = Guid.NewGuid();
        var deptTi = Guid.NewGuid();
        var deptCompras = Guid.NewGuid();
        var wfEmAndamento = Guid.NewGuid();
        var wfPausado = Guid.NewGuid();

        db.Users.Add(new User { Id = userId, Login = "ana", FullName = "Ana Silva", IsActive = true });
        db.Departments.AddRange(
            new Department { Id = deptTi, Name = "TI", CanExecuteOnMachines = true, IsActive = true },
            new Department { Id = deptCompras, Name = "Compras", CanExecuteOnMachines = false, IsActive = true });
        db.DepartmentMembers.Add(new DepartmentMember { Id = Guid.NewGuid(), DepartmentId = deptCompras, UserId = userId, IsActive = true });
        db.WorkflowStates.AddRange(
            new WorkflowState { Id = wfEmAndamento, Name = "Em análise", Color = "#2563eb", PausesSla = false },
            new WorkflowState { Id = wfPausado, Name = "Aguardando cliente", Color = "#94a3b8", PausesSla = true });

        var breachedId = Guid.NewGuid();
        var pausedId = Guid.NewGuid();
        var aiId = Guid.NewGuid();

        db.Tickets.AddRange(
            new Ticket
            {
                Id = breachedId, ClientId = clientAId, SiteId = siteAId, DepartmentId = deptCompras,
                WorkflowStateId = wfEmAndamento, AssignedToUserId = userId,
                Title = "Compra monitor", Priority = TicketPriority.Medium,
                SlaExpiresAt = now.AddHours(-2), CreatedAt = now.AddHours(-10), UpdatedAt = now
            },
            new Ticket
            {
                Id = pausedId, ClientId = clientAId, SiteId = siteAId, DepartmentId = deptTi,
                WorkflowStateId = wfPausado,
                Title = "Aguardando retorno", Priority = TicketPriority.Low,
                SlaExpiresAt = now.AddHours(-5), CreatedAt = now.AddHours(-30), UpdatedAt = now
            },
            new Ticket
            {
                Id = aiId, ClientId = clientAId, SiteId = siteAId, DepartmentId = deptTi,
                WorkflowStateId = wfEmAndamento,
                Title = "[Escalonamento IA] Computador lento", Priority = TicketPriority.High,
                SlaExpiresAt = now.AddHours(2), CreatedAt = now.AddHours(-40), UpdatedAt = now
            });
        db.TicketWorklogs.Add(new TicketWorklog
        {
            Id = Guid.NewGuid(), TicketId = breachedId, UserId = userId, Minutes = 30, IsBillable = true,
            WorkDate = now, CreatedAt = now
        });
        await db.SaveChangesAsync();

        var scope = new PerResourceScopeStub(userId, new Dictionary<ResourceType, UserScopeAccess>
        {
            [ResourceType.Tickets] = new() { HasGlobalAccess = true },
            [ResourceType.Reports] = new() { HasGlobalAccess = true }
        });

        var handler = new GetServiceBoardQueryHandler(db, scope);
        var result = await handler.Handle(new GetServiceBoardQuery(null, null, Limit: 50, IncludeManagerMetrics: true), default);
        var board = result.Value!;

        Assert.Multiple(() =>
        {
            // Sem Patches/Automation/Sensors → só ticket!
            Assert.That(board.AllowedKinds, Is.EqualTo(new[] { "ticket" }));
            // Ordem: SLA breached > SLA at_risk > SLA paused!
            Assert.That(board.Items.Select(i => i.Id).ToArray(), Is.EqualTo(new[] { breachedId, aiId, pausedId }));
            Assert.That(board.Items[0].Status, Is.EqualTo("Em análise"));
            Assert.That(board.Items[0].SlaStatus, Is.EqualTo("breached"));
            Assert.That(board.Items[0].AssignedToName, Is.EqualTo("Ana Silva"));
            Assert.That(board.Items[0].DepartmentName, Is.EqualTo("Compras"));
            Assert.That(board.Items[0].HasWorklog, Is.True);
            Assert.That(board.Items[1].SlaStatus, Is.EqualTo("at_risk"));
            Assert.That(board.Items[1].IsAiEscalated, Is.True);
            Assert.That(board.Items[2].SlaStatus, Is.EqualTo("paused"));
            Assert.That(board.Items[2].IsSlaPaused, Is.True);
            Assert.That(board.Kpis!.SlaBreached, Is.EqualTo(1));
            Assert.That(board.Kpis.AiEscalated, Is.EqualTo(1));
            Assert.That(board.Kpis.WithoutWorklog, Is.EqualTo(2));
            Assert.That(board.ManagerSummary, Is.Not.Null);
            Assert.That(board.ManagerSummary!.Departments, Has.Count.EqualTo(2));
        });

        // Lente mine retorna apenas o ticket da Ana.
        var mineResult = await handler.Handle(new GetServiceBoardQuery(null, null, Limit: 50, Lens: "mine"), default);
        Assert.That(mineResult.Value!.Items.Select(i => i.Id).ToArray(), Is.EqualTo(new[] { breachedId }));
    }

    [Test]
    public async Task FiltroKinds_OcorreAntesDaPaginacao_EvitaTruncamentoFalso()
    {
        var (db, clientAId, _, siteAId, agentAId) = Seed();
        var now = DateTime.UtcNow;

        for (int i = 0; i < 5; i++)
        {
            db.Tickets.Add(new Ticket
            {
                Id = Guid.NewGuid(), ClientId = clientAId, SiteId = siteAId,
                Title = $"Urgente {i}", Priority = TicketPriority.Critical,
                CreatedAt = now.AddHours(-10), UpdatedAt = now
            });
        }
        db.AgentWindowsUpdates.Add(new AgentWindowsUpdate
        {
            Id = Guid.NewGuid(), AgentId = agentAId, UpdateKey = "kb:KB2", GroupKey = "kb:KB2",
            Title = "Security Patch", IsPresent = true, IsPending = true,
            Status = PatchUpdateStatus.Pending,
            ReportedAt = now, FirstSeenAt = now.AddHours(-5), LastSeenAt = now, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var handler = new GetServiceBoardQueryHandler(db, F02ScopeContextStub.Global());
        var result = await handler.Handle(new GetServiceBoardQuery(clientAId, null, Limit: 2, Kinds: "patch"), default);

        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Counts.Ticket, Is.EqualTo(5));
            Assert.That(result.Value!.Counts.Patch, Is.EqualTo(1));
            Assert.That(result.Value!.FilteredTotal, Is.EqualTo(1));
            Assert.That(result.Value!.Items, Has.Count.EqualTo(1));
            Assert.That(result.Value!.Items[0].Kind, Is.EqualTo("patch"));
        });
    }

    [Test]
    public async Task SensoresPassingOuSilenciados_NaoEntramNaFila()
    {
        var (db, _, _, _, agentAId) = Seed();
        var now = DateTime.UtcNow;
        var sensorId = Guid.NewGuid();

        db.SensorDefinitions.Add(new SensorDefinition { Id = sensorId, Name = "CPU", IsActive = true, CreatedAt = now, UpdatedAt = now });
        db.AgentSensorStates.AddRange(
            new AgentSensorState { Id = Guid.NewGuid(), AgentId = agentAId, SensorId = sensorId, TargetKey = "ok", Status = SensorStatus.Passing, Severity = SensorSeverity.Info, UpdatedAt = now },
            new AgentSensorState { Id = Guid.NewGuid(), AgentId = agentAId, SensorId = sensorId, TargetKey = "muted", Status = SensorStatus.Failing, Severity = SensorSeverity.Critical, MutedUntil = now.AddHours(2), UpdatedAt = now },
            new AgentSensorState { Id = Guid.NewGuid(), AgentId = agentAId, SensorId = sensorId, TargetKey = "warn", Status = SensorStatus.Warning, Severity = SensorSeverity.Warning, LastStatusChangedAt = now.AddHours(-3), UpdatedAt = now });
        await db.SaveChangesAsync();

        var handler = new GetServiceBoardQueryHandler(db, F02ScopeContextStub.Global());
        var result = await handler.Handle(new GetServiceBoardQuery(null, null, Limit: 50), default);

        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Counts.Alert, Is.EqualTo(1));
            Assert.That(result.Value!.Items.Single(i => i.Kind == "alert").Title, Does.Contain("CPU (warn)"));
        });
    }

    [Test]
    public async Task UsuarioSemPermissaoEmNenhumaFonte_RecebeForbidden()
    {
        var (db, _, _, _, _) = Seed();
        var handler = new GetServiceBoardQueryHandler(db, F02ScopeContextStub.Empty());
        var result = await handler.Handle(new GetServiceBoardQuery(null, null, Limit: 50), default);
        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
    }
}
