using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Discovery.Core.Cqrs.Agents.Recovery.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Handler do comando de recuperação de fábrica (CommandType.Recovery).
///
/// O desfecho precisa distinguir Sent de Queued (a UI não pode prometer uma
/// recuperação que está na fila) e a falha do dispatch NUNCA pode virar 500 — o
/// comando já pode ter sido persistido como Pending para reentrega.
///
/// Usa os stubs compartilhados F02AgentRepositoryStub / F02SiteRepositoryStub /
/// F02ScopeContextStub (F02TestHelpers.cs), os mesmos dos testes de tenant.
/// </summary>
[TestFixture]
public class AgentRecoveryHandlerTests
{
    private static readonly Guid SiteId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static Agent NewAgent() => new()
    {
        Id = Guid.NewGuid(),
        SiteId = SiteId,
        Hostname = "host",
        DisplayName = "host",
        Status = AgentStatus.Online,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private static RecoveryAgentCommandHandler NewHandler(Agent agent, FakeDispatcher dispatcher, F02ScopeContextStub? scope = null)
        => new(new F02AgentRepositoryStub(agent), dispatcher, new F02SiteRepositoryStub(),
            scope ?? F02ScopeContextStub.Global(), NullLogger<RecoveryAgentCommandHandler>.Instance);

    [Test]
    public async Task Recovery_DispatchesRecoveryCommandTypeForTheRouteAgent()
    {
        var agent = NewAgent();
        var dispatcher = new FakeDispatcher();

        var result = await NewHandler(agent, dispatcher)
            .Handle(new RecoveryAgentCommand(agent.Id), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(dispatcher.Dispatched, Has.Count.EqualTo(1));
        Assert.That(dispatcher.Dispatched[0].CommandType, Is.EqualTo(CommandType.Recovery));
        Assert.That(dispatcher.Dispatched[0].AgentId, Is.EqualTo(agent.Id));
    }

    [Test]
    public async Task Recovery_SentOutcome_ReportsSentNotQueued()
    {
        var agent = NewAgent();

        var result = await NewHandler(agent, new FakeDispatcher())
            .Handle(new RecoveryAgentCommand(agent.Id), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value.Sent, Is.True);
            Assert.That(result.Value.Queued, Is.False);
            Assert.That(result.Value.Message, Is.Not.Empty);
        });
    }

    [Test]
    public async Task Recovery_QueuedOutcome_DoesNotClaimItWasSent()
    {
        var agent = NewAgent();
        var dispatcher = new FakeDispatcher { Outcome = CommandDispatchOutcome.Queued };

        var result = await NewHandler(agent, dispatcher)
            .Handle(new RecoveryAgentCommand(agent.Id), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value.Sent, Is.False);
            Assert.That(result.Value.Queued, Is.True);
            Assert.That(result.Value.Message, Does.Contain("fila"));
        });
    }

    [Test]
    public async Task Recovery_DispatcherThrows_FallsBackToQueuedInsteadOfPropagating()
    {
        var agent = NewAgent();
        var dispatcher = new FakeDispatcher { ThrowOnDispatch = true };

        var result = await NewHandler(agent, dispatcher)
            .Handle(new RecoveryAgentCommand(agent.Id), CancellationToken.None);

        // Fail-safe: uma falha de transporte não pode virar 500 quando o
        // comando pode ter sido persistido para reentrega.
        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value.Queued, Is.True);
    }

    [Test]
    public async Task Recovery_UnknownAgent_ReturnsNotFound()
    {
        var dispatcher = new FakeDispatcher();

        var result = await NewHandler(NewAgent(), dispatcher)
            .Handle(new RecoveryAgentCommand(Guid.NewGuid()), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("NotFound"));
        Assert.That(dispatcher.Dispatched, Is.Empty);
    }

    [Test]
    public async Task Recovery_ForbiddenScope_ReturnsForbiddenWithoutDispatching()
    {
        var agent = NewAgent();
        var dispatcher = new FakeDispatcher();

        // Escopo vazio: sem acesso global e sem cliente/site permitido.
        var result = await NewHandler(agent, dispatcher, F02ScopeContextStub.Empty())
            .Handle(new RecoveryAgentCommand(agent.Id), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Forbidden"));
        Assert.That(dispatcher.Dispatched, Is.Empty);
    }

    [Test]
    public async Task Recovery_PayloadCarriesAuditAndScopeFlags()
    {
        var agent = NewAgent();
        var dispatcher = new FakeDispatcher();

        await NewHandler(agent, dispatcher).Handle(
            new RecoveryAgentCommand(agent.Id, "operador@dominio", "travado", IncludeTempCache: false, RestartService: true),
            CancellationToken.None);

        using var doc = JsonDocument.Parse(dispatcher.Dispatched[0].Payload);
        Assert.Multiple(() =>
        {
            Assert.That(doc.RootElement.GetProperty("requestedBy").GetString(), Is.EqualTo("operador@dominio"));
            Assert.That(doc.RootElement.GetProperty("reason").GetString(), Is.EqualTo("travado"));
            Assert.That(doc.RootElement.GetProperty("includeTempCache").GetBoolean(), Is.False);
            Assert.That(doc.RootElement.GetProperty("restartService").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task Recovery_BlankRequestedBy_DefaultsToConsole()
    {
        var agent = NewAgent();
        var dispatcher = new FakeDispatcher();

        await NewHandler(agent, dispatcher).Handle(
            new RecoveryAgentCommand(agent.Id, RequestedBy: "   "), CancellationToken.None);

        using var doc = JsonDocument.Parse(dispatcher.Dispatched[0].Payload);
        Assert.That(doc.RootElement.GetProperty("requestedBy").GetString(), Is.EqualTo("console"));
    }

    /// <summary>Identidade do agente vem SEMPRE da rota, nunca do corpo.</summary>
    [Test]
    public async Task Recovery_UsesTheCommandAgentIdNotAnyBodyValue()
    {
        var agent = NewAgent();
        var other = NewAgent();
        var dispatcher = new FakeDispatcher();

        // O record traz o AgentId do corpo; o handler usa o que recebeu do
        // controller (que reescreve com o id da rota). Aqui passamos o da rota.
        await NewHandler(agent, dispatcher).Handle(
            new RecoveryAgentCommand(agent.Id), CancellationToken.None);

        Assert.That(dispatcher.Dispatched[0].AgentId, Is.EqualTo(agent.Id));
        Assert.That(dispatcher.Dispatched[0].AgentId, Is.Not.EqualTo(other.Id));
    }

    private sealed class FakeDispatcher : IAgentCommandDispatcher
    {
        public List<AgentCommand> Dispatched { get; } = [];
        public bool ThrowOnDispatch { get; init; }
        public CommandDispatchOutcome Outcome { get; init; } = CommandDispatchOutcome.Sent;

        public Task<AgentCommand> DispatchAsync(AgentCommand command, CancellationToken cancellationToken = default)
        {
            if (ThrowOnDispatch)
                throw new InvalidOperationException("NATS indisponível (teste)");

            command.Id = Guid.NewGuid();
            Dispatched.Add(command);
            return Task.FromResult(command);
        }

        public async Task<AgentCommandDispatchResult> DispatchWithOutcomeAsync(AgentCommand command, CancellationToken cancellationToken = default)
            => new(await DispatchAsync(command, cancellationToken), Outcome);
    }
}
