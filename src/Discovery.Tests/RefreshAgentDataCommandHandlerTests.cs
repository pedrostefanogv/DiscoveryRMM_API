using System.Text.Json;
using Discovery.Core.Cqrs;
using Discovery.Core.Cqrs.Agents.Automation.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;

namespace Discovery.Tests;

/// <summary>
/// Recoleta sob demanda de inventário ("refresh-on-demand").
///
/// Cobre a regressão introduzida na migração para CQRS (commit 9a6689e): o guard
/// de "ao menos uma flag" que existia antes foi removido, e um corpo vazio passou
/// a devolver 200 com o agente fazendo default apenas para portas + conexões —
/// o operador pedia "tudo" e recebia "rede", sem aviso.
/// </summary>
[TestFixture]
public class RefreshAgentDataCommandHandlerTests
{
    private static readonly Guid AgentId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid SiteId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static RefreshAgentDataCommandHandler BuildHandler(
        CapturingDispatcher dispatcher,
        bool agentExists = true)
        => new(
            new FakeAgentRepository(agentExists ? AgentId : null, SiteId),
            dispatcher,
            // O handler só usa o site para resolver o ClientId do escopo. O proxy
            // compartilhado devolve null (site desconhecido) e o teste de escopo
            // global continua válido; o caso de negação usa escopo restrito.
            F02NullProxy<ISiteRepository>.Create(),
            F02ScopeContextStub.Global());

    private static JsonElement ParsePayload(AgentCommand command)
    {
        using var document = JsonDocument.Parse(command.Payload);
        return document.RootElement.Clone();
    }

    // ── Guard: nenhuma flag ───────────────────────────────────────────────────

    [Test]
    public async Task NoFlags_IsRejectedAndNothingIsDispatched()
    {
        var dispatcher = new CapturingDispatcher();

        var result = await BuildHandler(dispatcher)
            .Handle(new RefreshAgentDataCommand(AgentId), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Errors[0].Code, Is.EqualTo("Validation"));
            // O ponto central: NADA vai para o agente. Sem o guard, sairia um
            // comando com todas as flags false e o agente coletaria só rede.
            Assert.That(dispatcher.Last, Is.Null);
        });
    }

    /// <summary>
    /// As três flags adicionadas DEPOIS do guard original precisam valer sozinhas.
    /// O guard pré-CQRS olhava só 5 flags: reaproveitá-lo rejeitaria estes pedidos
    /// legítimos (a aba "Autoruns" envia exatamente { startupItems: true }).
    /// </summary>
    [TestCase(nameof(RefreshAgentDataCommand.StartupItems))]
    [TestCase(nameof(RefreshAgentDataCommand.ScheduledTasks))]
    [TestCase(nameof(RefreshAgentDataCommand.WindowsUpdates))]
    [TestCase(nameof(RefreshAgentDataCommand.ListeningPorts))]
    [TestCase(nameof(RefreshAgentDataCommand.OpenConnections))]
    [TestCase(nameof(RefreshAgentDataCommand.Software))]
    [TestCase(nameof(RefreshAgentDataCommand.Printers))]
    [TestCase(nameof(RefreshAgentDataCommand.Hardware))]
    public async Task SingleFlagAlone_IsAccepted(string flagName)
    {
        var dispatcher = new CapturingDispatcher();
        var cmd = flagName switch
        {
            nameof(RefreshAgentDataCommand.StartupItems) => new RefreshAgentDataCommand(AgentId, StartupItems: true),
            nameof(RefreshAgentDataCommand.ScheduledTasks) => new RefreshAgentDataCommand(AgentId, ScheduledTasks: true),
            nameof(RefreshAgentDataCommand.WindowsUpdates) => new RefreshAgentDataCommand(AgentId, WindowsUpdates: true),
            nameof(RefreshAgentDataCommand.ListeningPorts) => new RefreshAgentDataCommand(AgentId, ListeningPorts: true),
            nameof(RefreshAgentDataCommand.OpenConnections) => new RefreshAgentDataCommand(AgentId, OpenConnections: true),
            nameof(RefreshAgentDataCommand.Software) => new RefreshAgentDataCommand(AgentId, Software: true),
            nameof(RefreshAgentDataCommand.Printers) => new RefreshAgentDataCommand(AgentId, Printers: true),
            nameof(RefreshAgentDataCommand.Hardware) => new RefreshAgentDataCommand(AgentId, Hardware: true),
            _ => throw new ArgumentOutOfRangeException(nameof(flagName), flagName, null),
        };

        var result = await BuildHandler(dispatcher).Handle(cmd, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, $"flag '{flagName}' deveria ser aceita sozinha");
            Assert.That(dispatcher.Last, Is.Not.Null);
        });
    }

    // ── Validações de agente/escopo ───────────────────────────────────────────

    [Test]
    public async Task UnknownAgent_ReturnsNotFound()
    {
        var dispatcher = new CapturingDispatcher();

        var result = await BuildHandler(dispatcher, agentExists: false)
            .Handle(new RefreshAgentDataCommand(AgentId, Hardware: true), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Errors[0].Code, Is.EqualTo("NotFound"));
            Assert.That(dispatcher.Last, Is.Null);
        });
    }

    [Test]
    public async Task AgentOutsideScope_ReturnsForbidden()
    {
        var dispatcher = new CapturingDispatcher();
        var handler = new RefreshAgentDataCommandHandler(
            new FakeAgentRepository(AgentId, SiteId),
            dispatcher,
            F02NullProxy<ISiteRepository>.Create(),
            // Escopo restrito a um cliente que NÃO é o dono do site do agente.
            F02ScopeContextStub.ForClients(Guid.NewGuid()));

        var result = await handler.Handle(
            new RefreshAgentDataCommand(AgentId, Hardware: true), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
            Assert.That(dispatcher.Last, Is.Null);
        });
    }

    // ── Payload enviado ao agente ─────────────────────────────────────────────

    [Test]
    public async Task FullRecollection_SendsAllEightFlagsTrueAndOperationRefreshOnDemand()
    {
        var dispatcher = new CapturingDispatcher();

        var result = await BuildHandler(dispatcher).Handle(
            new RefreshAgentDataCommand(
                AgentId,
                ListeningPorts: true,
                OpenConnections: true,
                Software: true,
                Printers: true,
                Hardware: true,
                StartupItems: true,
                ScheduledTasks: true,
                WindowsUpdates: true),
            CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        var payload = ParsePayload(dispatcher.Last!);

        Assert.Multiple(() =>
        {
            Assert.That(dispatcher.Last!.CommandType, Is.EqualTo(CommandType.SystemInfo));
            Assert.That(payload.GetProperty("Operation").GetString(), Is.EqualTo("refresh-on-demand"));
            // Nomes PascalCase: é o contrato que o agente Go lê
            // (Discovery/src/app/systeminfo_handler.go).
            Assert.That(payload.GetProperty("Ports").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("Connections").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("Software").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("Printers").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("Hardware").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("StartupItems").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("ScheduledTasks").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("WindowsUpdates").GetBoolean(), Is.True);
            Assert.That(payload.TryGetProperty("RequestedAt", out _), Is.True);
        });
    }

    [Test]
    public async Task PartialRequest_OnlyRequestedFlagIsTrue()
    {
        var dispatcher = new CapturingDispatcher();

        await BuildHandler(dispatcher).Handle(
            new RefreshAgentDataCommand(AgentId, StartupItems: true), CancellationToken.None);

        var payload = ParsePayload(dispatcher.Last!);

        Assert.Multiple(() =>
        {
            Assert.That(payload.GetProperty("StartupItems").GetBoolean(), Is.True);
            Assert.That(payload.GetProperty("Ports").GetBoolean(), Is.False);
            Assert.That(payload.GetProperty("Connections").GetBoolean(), Is.False);
            Assert.That(payload.GetProperty("Software").GetBoolean(), Is.False);
            Assert.That(payload.GetProperty("Hardware").GetBoolean(), Is.False);
            Assert.That(payload.GetProperty("WindowsUpdates").GetBoolean(), Is.False);
        });
    }

    // ── Desfecho do dispatch (Sent vs Queued) ─────────────────────────────────

    [Test]
    public async Task DispatchSent_ReportsSentAndNotQueued()
    {
        var dispatcher = new CapturingDispatcher(CommandDispatchOutcome.Sent);

        var result = await BuildHandler(dispatcher).Handle(
            new RefreshAgentDataCommand(AgentId, Hardware: true), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Value!.Sent, Is.True);
            Assert.That(result.Value!.Queued, Is.False);
        });
    }

    /// <summary>
    /// Agente offline: o dispatcher persiste o comando como Pending. O handler
    /// PRECISA propagar isso — é o que permite a UI dizer "entrou na fila" em vez
    /// de prometer uma coleta que ainda não começou.
    /// </summary>
    [Test]
    public async Task DispatchQueued_ReportsQueuedAndNotSent()
    {
        var dispatcher = new CapturingDispatcher(CommandDispatchOutcome.Queued);

        var result = await BuildHandler(dispatcher).Handle(
            new RefreshAgentDataCommand(AgentId, Hardware: true), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Value!.Queued, Is.True);
            Assert.That(result.Value!.Sent, Is.False);
        });
    }

    // ── Fakes ─────────────────────────────────────────────────────────────────

    private sealed class CapturingDispatcher(CommandDispatchOutcome outcome = CommandDispatchOutcome.Sent)
        : IAgentCommandDispatcher
    {
        public AgentCommand? Last { get; private set; }

        public Task<AgentCommand> DispatchAsync(AgentCommand command, CancellationToken cancellationToken = default)
            => Task.FromResult(command);

        public Task<AgentCommandDispatchResult> DispatchWithOutcomeAsync(
            AgentCommand command,
            CancellationToken cancellationToken = default)
        {
            Last = command;
            return Task.FromResult(new AgentCommandDispatchResult(command, outcome));
        }
    }

    private sealed class FakeAgentRepository(Guid? existingAgentId, Guid siteId) : IAgentRepository
    {
        public Task<Agent?> GetByIdAsync(Guid id)
            => Task.FromResult(existingAgentId == id
                ? new Agent { Id = id, Hostname = "host-1", SiteId = siteId }
                : null);

        public Task<IReadOnlyList<Agent>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Agent>>([]);

        public Task<IEnumerable<Agent>> GetAllAsync() => Task.FromResult<IEnumerable<Agent>>([]);
        public Task<IEnumerable<Agent>> GetBySiteIdAsync(Guid siteId) => Task.FromResult<IEnumerable<Agent>>([]);
        public Task<IEnumerable<Agent>> GetByClientIdAsync(Guid clientId) => Task.FromResult<IEnumerable<Agent>>([]);
        public Task<Agent> CreateAsync(Agent agent) => Task.FromResult(agent);
        public Task UpdateAsync(Agent agent) => Task.CompletedTask;
        public Task UpdateStatusAsync(Guid id, AgentStatus status, string? ipAddress) => Task.CompletedTask;
        public Task<IReadOnlyList<Agent>> GetOnlineAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Agent>>([]);
        public Task<IReadOnlyList<Agent>> GetOnlineIncludingTrashedAsync(CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<Agent?> GetByIdForDecommissionAsync(Guid id) => throw new NotSupportedException();
        public Task ApproveZeroTouchAsync(Guid agentId) => Task.CompletedTask;
        public Task SetPolicySyncAsync(Guid id, string fingerprint, DateTime syncedAt, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task SetMaintenanceAsync(Guid id, bool enabled, string? reason, Guid changedByUserId)
            => Task.CompletedTask;
        public Task TransferSiteAsync(Guid agentId, Guid newSiteId) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task<IReadOnlyList<Agent>> FindByFingerprintAsync(string fingerprintHash, Guid clientId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Agent>>([]);
    }

}
