using Discovery.Api.Services;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.NKeys;

namespace Discovery.Tests;

/// <summary>
/// F4.5 — Testes negativos de isolamento multi-tenant: emissão de credenciais, ACLs
/// e remote debug tenant-scoped.
/// </summary>
[TestFixture]
public class NatsIsolationTests
{
    // ── Seed NATS válido gerado uma vez por sessão de testes ──────────────────
    private static readonly string TestAccountSeed =
        KeyPair.CreatePair(PrefixByte.Account).GetSeed();

    // ─────────────────────────────────────────────────────────────────────────
    // Grupo 1: Isolamento a nível de subject (NatsSubjectBuilder — sem deps)
    // ─────────────────────────────────────────────────────────────────────────

    [Test]
    public void CrossTenant_AgentSubjects_NeverOverlap()
    {
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteA = Guid.NewGuid();
        var siteB = Guid.NewGuid();
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();

        var subjectsA = AgentSubjectSet(clientA, siteA, agentA);
        var subjectsB = AgentSubjectSet(clientB, siteB, agentB);
        var overlap = subjectsA.Intersect(subjectsB).ToArray();

        Assert.That(overlap, Is.EquivalentTo(new[]
        {
            "$JS.API.STREAM.NAMES",
            $"$JS.API.STREAM.INFO.{NatsSubjectBuilder.GlobalFanoutStreamName}",
            $"$JS.API.CONSUMER.INFO.{NatsSubjectBuilder.GlobalFanoutStreamName}.>",
            $"$JS.API.CONSUMER.CREATE.{NatsSubjectBuilder.GlobalFanoutStreamName}.>",
            $"$JS.API.CONSUMER.MSG.NEXT.{NatsSubjectBuilder.GlobalFanoutStreamName}.>",
            $"$JS.ACK.{NatsSubjectBuilder.GlobalFanoutStreamName}.>",
            "_INBOX.>",
            NatsSubjectBuilder.GlobalAgentsCommandSubject(),
            NatsSubjectBuilder.ServerPongSubject(),
        }),
            "Subjects de tenants distintos não devem se sobrepor, exceto o canal global de fan-out.");
    }

    [Test]
    public void AgentSubjects_ContainNoLegacyPattern()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        foreach (var subject in AgentSubjectSet(clientId, siteId, agentId))
        {
            if (subject.StartsWith("$JS.", StringComparison.Ordinal) || subject.StartsWith("_INBOX.", StringComparison.Ordinal))
                continue;

            // O formato legado era "agent.{id}.*" — sem prefixo "tenant."
            Assert.That(subject, Does.StartWith("tenant."),
                $"Subject '{subject}' não segue o formato canônico tenant-scoped.");
        }
    }

    [Test]
    public void AgentSubjects_ContainInfraSubjects_TwentyThreePublishTwelveSubscribe()
    {
        var (pub, sub) = BuildAgentSubjectLists(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        Assert.That(pub, Has.Count.EqualTo(23),
            "Agente deve publicar em 23 subjects: 7 do próprio agente + $JS.API.STREAM.NAMES + 5 ACLs do fan-out por tenant + 5 ACLs do fan-out global + 5 ACLs do chat de suporte por tenant.");
        Assert.That(sub, Has.Count.EqualTo(12),
            "Agente deve assinar em 12 subjects: comandos + p2p + remote-debug.control + remote.session + supportchat.server + inbox.");
    }

    [Test]
    public void AgentSubjects_ContainExpectedCanonicalMessageTypes()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        var (pub, sub) = BuildAgentSubjectLists(clientId, siteId, agentId);
        var expectedPrefix = $"tenant.{clientId}.site.{siteId}.agent.{agentId}.";
        var tenantFanout = NatsSubjectBuilder.TenantFanoutStreamName(clientId);
        var globalFanout = NatsSubjectBuilder.GlobalFanoutStreamName;
        var tenantSupportChat = NatsSubjectBuilder.TenantSupportChatStreamName(clientId);

        Assert.That(
            pub,
            Is.EquivalentTo(new[]
            {
                expectedPrefix + "heartbeat",
                expectedPrefix + "result",
                expectedPrefix + "hardware",
                expectedPrefix + "remote-debug.log",
                expectedPrefix + "remote-debug.control",
                $"tenant.{clientId:N}.site.{siteId:N}.agent.{agentId:N}.remote.session.>",
                expectedPrefix + "supportchat.agent",
                "$JS.API.STREAM.NAMES",
                $"$JS.API.STREAM.INFO.{tenantFanout}",
                $"$JS.API.CONSUMER.INFO.{tenantFanout}.>",
                $"$JS.API.CONSUMER.CREATE.{tenantFanout}.>",
                $"$JS.API.CONSUMER.MSG.NEXT.{tenantFanout}.>",
                $"$JS.ACK.{tenantFanout}.>",
                $"$JS.API.STREAM.INFO.{globalFanout}",
                $"$JS.API.CONSUMER.INFO.{globalFanout}.>",
                $"$JS.API.CONSUMER.CREATE.{globalFanout}.>",
                $"$JS.API.CONSUMER.MSG.NEXT.{globalFanout}.>",
                $"$JS.ACK.{globalFanout}.>",
                $"$JS.API.STREAM.INFO.{tenantSupportChat}",
                $"$JS.API.CONSUMER.INFO.{tenantSupportChat}.>",
                $"$JS.API.CONSUMER.CREATE.{tenantSupportChat}.>",
                $"$JS.API.CONSUMER.MSG.NEXT.{tenantSupportChat}.>",
                $"$JS.ACK.{tenantSupportChat}.>",
            }),
            "Publish subjects devem conter somente os message types canônicos e ACLs JetStream isoladas por tenant.");

        Assert.That(
            sub,
            Is.EquivalentTo(new[]
            {
                expectedPrefix + "command",
                $"tenant.{clientId}.site.{siteId}.agents.command",
                $"tenant.{clientId}.agents.command",
                "tenant.global.agents.command",
                "tenant.global.pong",
                expectedPrefix + "sync.ping",
                expectedPrefix + "remote-debug.control",
                expectedPrefix + "supportchat.server",
                NatsSubjectBuilder.P2pClientEventsSubject(clientId),
#pragma warning disable CS0618 // Subject legado do P2P discovery: segue na lista canônica durante a transição com agents antigos (ver NatsCredentialsService).
                NatsSubjectBuilder.P2pSiteDiscoverySubject(clientId, siteId),
#pragma warning restore CS0618
                $"tenant.{clientId:N}.site.{siteId:N}.agent.{agentId:N}.remote.session.>",
                "_INBOX.>",
            }),
            "Subscribe subjects devem conter somente os message types canônicos.");
    }

    [Test]
    public void AgentSubjects_DoNotContainLegacyAgentPrefix()
    {
        var (pub, sub) = BuildAgentSubjectLists(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var all = pub.Concat(sub).ToList();

        Assert.That(all.Any(subject => subject.StartsWith("agent.", StringComparison.OrdinalIgnoreCase)), Is.False,
            "Nenhum subject deve usar o prefixo legado agent.{id}.*.");
    }

    [Test]
    public void SameAgent_DifferentTenant_ProducesDifferentSubjects()
    {
        // Mesmo agentId mas clientes diferentes devem gerar subjects completamente distintos
        var sharedAgentId = Guid.NewGuid();
        var clientA = Guid.NewGuid();
        var siteA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteB = Guid.NewGuid();

        var subjectsA = AgentSubjectSet(clientA, siteA, sharedAgentId);
        var subjectsB = AgentSubjectSet(clientB, siteB, sharedAgentId);
        var overlap = subjectsA.Intersect(subjectsB).ToArray();

        Assert.That(overlap, Is.EquivalentTo(new[]
        {
            "$JS.API.STREAM.NAMES",
            $"$JS.API.STREAM.INFO.{NatsSubjectBuilder.GlobalFanoutStreamName}",
            $"$JS.API.CONSUMER.INFO.{NatsSubjectBuilder.GlobalFanoutStreamName}.>",
            $"$JS.API.CONSUMER.CREATE.{NatsSubjectBuilder.GlobalFanoutStreamName}.>",
            $"$JS.API.CONSUMER.MSG.NEXT.{NatsSubjectBuilder.GlobalFanoutStreamName}.>",
            $"$JS.ACK.{NatsSubjectBuilder.GlobalFanoutStreamName}.>",
            "_INBOX.>",
            NatsSubjectBuilder.GlobalAgentsCommandSubject(),
            NatsSubjectBuilder.ServerPongSubject(),
        }),
            "Mesmo agentId em tenants distintos deve manter isolamento, exceto o canal global de fan-out.");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Grupo 2: Isolamento de ACLs emitidas por NatsCredentialsService (com fakes)
    // ─────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task AgentCredentials_PublishSubjects_BelongExclusivelyToThatAgent()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        var service = BuildCredentialsService(agentId, siteId, clientId);
        var creds = await service.IssueForAgentAsync(agentId);

        Assert.That(creds.PublishSubjects, Is.Not.Empty);
        // Formato canônico sem hífens (ex: remote.session.> usa {id:N})
        var agentIdNoHyphens = agentId.ToString("N");
        var clientIdNoHyphens = clientId.ToString("N");

        foreach (var s in creds.PublishSubjects)
        {
            Assert.That(s, Does.Not.Contain("DISCOVERY_FANOUT_COMMANDS.>"),
                $"Wildcard cross-tenant legado encontrado em '{s}'.");
            Assert.That(s, Does.Not.Contain("DISCOVERY_SUPPORT_CHAT.>"),
                $"Wildcard cross-tenant legado encontrado em '{s}'.");

            if (s.StartsWith("$JS.", StringComparison.Ordinal))
            {
                var isAllowedJs = s == "$JS.API.STREAM.NAMES"
                    || s.Contains(NatsSubjectBuilder.GlobalFanoutStreamName, StringComparison.Ordinal)
                    || s.Contains(clientIdNoHyphens, StringComparison.Ordinal);

                Assert.That(isAllowedJs, Is.True,
                    $"Subject JetStream '{s}' não está restrito ao tenant '{clientIdNoHyphens}' nem ao stream global.");
                continue;
            }

            Assert.That(
                s.Contains(agentId.ToString(), StringComparison.Ordinal)
                || s.Contains(agentIdNoHyphens, StringComparison.Ordinal),
                $"Publish subject '{s}' não contém o agentId correto.");
            Assert.That(
                s.Contains(clientId.ToString(), StringComparison.Ordinal)
                || s.Contains(clientIdNoHyphens, StringComparison.Ordinal),
                $"Publish subject '{s}' não contém o clientId correto.");
        }
    }

    [Test]
    public async Task AgentCredentials_ProvisionStreamsOnDemand_WhenProvisionerPresent()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var provisioner = new RecordingStreamProvisioner();

        var service = BuildCredentialsService(agentId, siteId, clientId, provisioner);
        await service.IssueForAgentAsync(agentId);
        await service.IssueUserJwtForAgentAsync(KeyPair.CreatePair(PrefixByte.User).GetPublicKey(), agentId);

        Assert.That(provisioner.FanoutClients, Is.EqualTo(new[] { clientId, clientId }));
        Assert.That(provisioner.SupportChatClients, Is.EqualTo(new[] { clientId, clientId }));
    }

    [Test]
    public async Task AgentCredentials_SubscribeSubjects_BelongExclusivelyToThatAgent()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        var service = BuildCredentialsService(agentId, siteId, clientId);
        var creds = await service.IssueForAgentAsync(agentId);

        var (_, expectedSubscribe) = BuildAgentSubjectLists(clientId, siteId, agentId);

        Assert.That(creds.SubscribeSubjects, Is.EquivalentTo(expectedSubscribe),
            "Subscribe subjects do JWT de agente devem refletir exatamente o conjunto canônico do próprio escopo.");
    }

    [Test]
    public async Task AgentCredentials_ContainNoLegacyUnscoped_AgentSubject()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        var service = BuildCredentialsService(agentId, siteId, clientId);
        var creds = await service.IssueForAgentAsync(agentId);

        var allSubjects = creds.PublishSubjects.Concat(creds.SubscribeSubjects);
        foreach (var s in allSubjects)
        {
            Assert.That(s, Does.Not.StartWith($"agent.{agentId}"),
                $"Subject legado 'agent.{{agentId}}' encontrado: '{s}'.");

            if (s.StartsWith("$JS.", StringComparison.Ordinal) || s.StartsWith("_INBOX.", StringComparison.Ordinal))
                continue;

            Assert.That(s, Does.StartWith("tenant."),
                $"Subject não canônico sem prefixo 'tenant.': '{s}'.");
        }
    }

    [Test]
    public async Task UserCredentials_ClientScoped_ContainsOnlyOwnClientSubject()
    {
        var ownClientId = Guid.NewGuid();
        var otherClientId = Guid.NewGuid();

        var scope = new UserScopeAccess
        {
            HasGlobalAccess = false,
            AllowedClientIds = [ownClientId],
        };

        var service = BuildCredentialsService(Guid.NewGuid(), Guid.NewGuid(), ownClientId);
        var creds = await service.IssueForUserAsync(Guid.NewGuid(), scope, ownClientId, null);

        Assert.That(creds.SubscribeSubjects, Has.Count.EqualTo(4));
        Assert.That(creds.SubscribeSubjects, Does.Contain($"tenant.{ownClientId}.site.*.dashboard.events"),
            "Credencial de client deve permitir assinatura de todos os sites do cliente.");
        Assert.That(creds.SubscribeSubjects, Does.Contain($"tenant.{ownClientId}.dashboard.events"),
            "Credencial de client deve manter o fallback por cliente.");
        Assert.That(creds.SubscribeSubjects, Does.Contain(NatsSubjectBuilder.ServerPongSubject()),
            "Credencial de usuário deve permitir receber o pong global do servidor.");
        Assert.That(creds.SubscribeSubjects, Does.Contain(NatsSubjectBuilder.BrandingUpdatedSubject()),
            "Credencial de usuário deve permitir receber atualizações globais de branding.");
        Assert.That(creds.SubscribeSubjects.Any(s => s.Contains(otherClientId.ToString())), Is.False,
            "Subjects do usuário não devem conter clientId de outro tenant.");
    }

    [Test]
    public async Task UserCredentials_SiteRequested_WithClientScope_IsAllowed()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();

        var scope = new UserScopeAccess
        {
            HasGlobalAccess = false,
            AllowedClientIds = [clientId],
        };

        var service = BuildCredentialsService(Guid.NewGuid(), siteId, clientId);
        var creds = await service.IssueForUserAsync(Guid.NewGuid(), scope, clientId, siteId);

        Assert.That(creds.SubscribeSubjects, Is.EquivalentTo(new[]
        {
            $"tenant.{clientId}.site.{siteId}.dashboard.events",
            NatsSubjectBuilder.ServerPongSubject(),
            NatsSubjectBuilder.BrandingUpdatedSubject(),
        }));
    }

    [Test]
    public async Task UserCredentials_GlobalAccess_SubjectsIncludeWildcardAndUnscoped()
    {
        var scope = new UserScopeAccess { HasGlobalAccess = true };

        var service = BuildCredentialsService(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var creds = await service.IssueForUserAsync(Guid.NewGuid(), scope, null, null);

        Assert.That(creds.SubscribeSubjects, Is.EquivalentTo(new[]
        {
            "tenant.*.site.*.dashboard.events",
            "tenant.*.dashboard.events",
            "tenant.unscoped.dashboard.events",
            NatsSubjectBuilder.ServerPongSubject(),
            NatsSubjectBuilder.BrandingUpdatedSubject(),
        }));
    }

    [Test]
    public async Task UserCredentials_GlobalRemoteDebugScope_IncludesRemoteDebugWildcard()
    {
        var dashboardScope = new UserScopeAccess { HasGlobalAccess = true };
        var remoteDebugScope = new UserScopeAccess { HasGlobalAccess = true };

        var service = BuildCredentialsService(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var creds = await service.IssueForUserAsync(Guid.NewGuid(), dashboardScope, null, null, default, remoteDebugScope);

        Assert.That(creds.SubscribeSubjects, Does.Contain("tenant.*.site.*.agent.*.remote-debug.log"));
        Assert.That(creds.PublishSubjects, Is.Empty,
            "Credencial de usuário deve permanecer somente subscribe mesmo com escopo de remote debug.");
    }

    [Test]
    public async Task UserCredentials_SiteRequested_WithRemoteDebugSiteScope_IncludesSiteRemoteDebugSubject()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();

        var dashboardScope = new UserScopeAccess
        {
            HasGlobalAccess = false,
            AllowedClientIds = [clientId],
        };
        var remoteDebugScope = new UserScopeAccess
        {
            HasGlobalAccess = false,
            AllowedSiteIds = [siteId],
        };

        var service = BuildCredentialsService(Guid.NewGuid(), siteId, clientId);
        var creds = await service.IssueForUserAsync(Guid.NewGuid(), dashboardScope, clientId, siteId, default, remoteDebugScope);

        Assert.That(creds.SubscribeSubjects, Does.Contain($"tenant.{clientId}.site.{siteId}.dashboard.events"));
        Assert.That(creds.SubscribeSubjects, Does.Contain($"tenant.{clientId}.site.{siteId}.agent.*.remote-debug.log"));
        Assert.That(creds.SubscribeSubjects, Does.Contain(NatsSubjectBuilder.ServerPongSubject()));
    }

    [Test]
    public async Task UserCredentials_TwoClients_BothSubjectsPresent_NoCrossContamination()
    {
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var scope = new UserScopeAccess
        {
            HasGlobalAccess = false,
            AllowedClientIds = [clientA, clientB],
        };

        var service = BuildCredentialsService(Guid.NewGuid(), Guid.NewGuid(), clientA);
        var creds = await service.IssueForUserAsync(Guid.NewGuid(), scope, null, null);

        var clientASubjects = creds.SubscribeSubjects.Where(s => s.Contains(clientA.ToString())).ToList();
        var clientBSubjects = creds.SubscribeSubjects.Where(s => s.Contains(clientB.ToString())).ToList();

        Assert.That(clientASubjects, Is.Not.Empty,
            "Credenciais devem conter subject do clientA.");
        Assert.That(clientBSubjects, Is.Not.Empty,
            "Credenciais devem conter subject do clientB.");

        // os subjects de A não mencionam B e vice-versa
        Assert.That(clientASubjects.Any(s => s.Contains(clientB.ToString())), Is.False,
            "Subject do clientA não deve referenciar clientB.");
        Assert.That(clientBSubjects.Any(s => s.Contains(clientA.ToString())), Is.False,
            "Subject do clientB não deve referenciar clientA.");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Grupo 3: RemoteDebugSessionManager — isolamento de sessão tenant-scoped
    // ─────────────────────────────────────────────────────────────────────────

    [Test]
    public void RemoteDebugSession_WrongAgent_IsRejected()
    {
        var manager = new RemoteDebugSessionManager(global::Microsoft.Extensions.Options.Options.Create(new global::Discovery.Core.Configuration.RemoteDebugOptions()), global::Microsoft.Extensions.Logging.Abstractions.NullLogger<RemoteDebugSessionManager>.Instance);
        var correctAgent = Guid.NewGuid();
        var otherAgent = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var session = manager.StartSession(correctAgent, userId, Guid.NewGuid(), Guid.NewGuid(), "debug", 10);

        Assert.That(manager.TryGetSessionForAgent(session.SessionId, otherAgent, out _), Is.False,
            "Um agente diferente não deve ter acesso à sessão de debug de outro agente.");
    }

    [Test]
    public void RemoteDebugSession_WrongUser_IsRejected()
    {
        var manager = new RemoteDebugSessionManager(global::Microsoft.Extensions.Options.Options.Create(new global::Discovery.Core.Configuration.RemoteDebugOptions()), global::Microsoft.Extensions.Logging.Abstractions.NullLogger<RemoteDebugSessionManager>.Instance);
        var agentId = Guid.NewGuid();
        var correctUser = Guid.NewGuid();
        var otherUser = Guid.NewGuid();

        var session = manager.StartSession(agentId, correctUser, Guid.NewGuid(), Guid.NewGuid(), "debug", 10);

        Assert.That(manager.TryGetSessionForUser(session.SessionId, otherUser, out _), Is.False,
            "Um usuário diferente não deve ter acesso à sessão de debug de outro usuário.");
    }

    [Test]
    public void RemoteDebugSession_NatsSubject_IsTenantScoped()
    {
        var manager = new RemoteDebugSessionManager(global::Microsoft.Extensions.Options.Options.Create(new global::Discovery.Core.Configuration.RemoteDebugOptions()), global::Microsoft.Extensions.Logging.Abstractions.NullLogger<RemoteDebugSessionManager>.Instance);
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agentId = Guid.NewGuid();

        var session = manager.StartSession(agentId, Guid.NewGuid(), clientId, siteId, "debug", 10);

        Assert.That(session.NatsSubject, Does.StartWith("tenant."),
            "O subject NATS da sessão deve usar o formato canônico tenant-scoped.");
        Assert.That(session.NatsSubject, Does.Contain(clientId.ToString()));
        Assert.That(session.NatsSubject, Does.Contain(siteId.ToString()));
        Assert.That(session.NatsSubject, Does.Contain(agentId.ToString()));
    }

    [Test]
    public void RemoteDebugSession_TwoAgents_SubjectsAreDistinct()
    {
        var manager = new RemoteDebugSessionManager(global::Microsoft.Extensions.Options.Options.Create(new global::Discovery.Core.Configuration.RemoteDebugOptions()), global::Microsoft.Extensions.Logging.Abstractions.NullLogger<RemoteDebugSessionManager>.Instance);
        var sessionA = manager.StartSession(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "debug", 10);
        var sessionB = manager.StartSession(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "debug", 10);

        Assert.That(sessionA.NatsSubject, Is.Not.EqualTo(sessionB.NatsSubject),
            "Sessões de agentes distintos devem ter subjects NATS distintos.");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static HashSet<string> AgentSubjectSet(Guid clientId, Guid siteId, Guid agentId)
    {
        var (pub, sub) = BuildAgentSubjectLists(clientId, siteId, agentId);
        return [.. pub, .. sub];
    }

    private static (List<string> Publish, List<string> Subscribe) BuildAgentSubjectLists(
        Guid clientId, Guid siteId, Guid agentId)
    {
        var tenantFanout = NatsSubjectBuilder.TenantFanoutStreamName(clientId);
        var globalFanout = NatsSubjectBuilder.GlobalFanoutStreamName;
        var tenantSupportChat = NatsSubjectBuilder.TenantSupportChatStreamName(clientId);

        // Espelha exatamente o que NatsCredentialsService.BuildAgentSubjects faz
        return (
            Publish:
            [
                NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, "heartbeat"),
                NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, "result"),
                NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, "hardware"),
                NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, "remote-debug.log"),
                NatsSubjectBuilder.RemoteDebugControlSubject(clientId, siteId, agentId),
                $"tenant.{clientId:N}.site.{siteId:N}.agent.{agentId:N}.remote.session.>",
                NatsSubjectBuilder.SupportChatAgentSubject(clientId, siteId, agentId),
                "$JS.API.STREAM.NAMES",
                $"$JS.API.STREAM.INFO.{tenantFanout}",
                $"$JS.API.CONSUMER.INFO.{tenantFanout}.>",
                $"$JS.API.CONSUMER.CREATE.{tenantFanout}.>",
                $"$JS.API.CONSUMER.MSG.NEXT.{tenantFanout}.>",
                $"$JS.ACK.{tenantFanout}.>",
                $"$JS.API.STREAM.INFO.{globalFanout}",
                $"$JS.API.CONSUMER.INFO.{globalFanout}.>",
                $"$JS.API.CONSUMER.CREATE.{globalFanout}.>",
                $"$JS.API.CONSUMER.MSG.NEXT.{globalFanout}.>",
                $"$JS.ACK.{globalFanout}.>",
                $"$JS.API.STREAM.INFO.{tenantSupportChat}",
                $"$JS.API.CONSUMER.INFO.{tenantSupportChat}.>",
                $"$JS.API.CONSUMER.CREATE.{tenantSupportChat}.>",
                $"$JS.API.CONSUMER.MSG.NEXT.{tenantSupportChat}.>",
                $"$JS.ACK.{tenantSupportChat}.>",
            ],
            Subscribe:
            [
                NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, "command"),
                NatsSubjectBuilder.SiteAgentsCommandSubject(clientId, siteId),
                NatsSubjectBuilder.ClientAgentsCommandSubject(clientId),
                NatsSubjectBuilder.GlobalAgentsCommandSubject(),
                NatsSubjectBuilder.ServerPongSubject(),
                NatsSubjectBuilder.AgentSubject(clientId, siteId, agentId, "sync.ping"),
                NatsSubjectBuilder.RemoteDebugControlSubject(clientId, siteId, agentId),
                NatsSubjectBuilder.SupportChatServerSubject(clientId, siteId, agentId),
                NatsSubjectBuilder.P2pClientEventsSubject(clientId),
#pragma warning disable CS0618 // Subject legado do P2P discovery: segue na lista canônica durante a transição com agents antigos (ver NatsCredentialsService).
                NatsSubjectBuilder.P2pSiteDiscoverySubject(clientId, siteId),
#pragma warning restore CS0618
                $"tenant.{clientId:N}.site.{siteId:N}.agent.{agentId:N}.remote.session.>",
                "_INBOX.>",
            ]);
    }

    private static NatsCredentialsService BuildCredentialsService(
        Guid agentId, Guid siteId, Guid clientId, INatsTenantStreamProvisioner? provisioner = null)
    {
        var agent = new Agent { Id = agentId, SiteId = siteId };
        var site = new Site { Id = siteId, ClientId = clientId };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Nats:AccountSeed"] = TestAccountSeed
            })
            .Build();

        return new NatsCredentialsService(
            agentRepository: new StubAgentRepository(agent),
            siteRepository: new StubSiteRepository(site),
            configurationService: new StubConfigurationService(),
            configuration: configuration,
            logger: NullLogger<NatsCredentialsService>.Instance,
            streamProvisioner: provisioner);
    }

    private sealed class RecordingStreamProvisioner : INatsTenantStreamProvisioner
    {
        public List<Guid> FanoutClients { get; } = [];
        public List<Guid> SupportChatClients { get; } = [];

        public Task EnsureGlobalFanoutStreamAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task EnsureTenantFanoutStreamAsync(Guid clientId, CancellationToken ct = default)
        {
            FanoutClients.Add(clientId);
            return Task.CompletedTask;
        }

        public Task EnsureTenantSupportChatStreamAsync(Guid clientId, CancellationToken ct = default)
        {
            SupportChatClients.Add(clientId);
            return Task.CompletedTask;
        }

        public Task MigrateLegacyWildcardStreamsAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    // ── Fakes inline ──────────────────────────────────────────────────────────

    private sealed class StubConfigurationService : IConfigurationService
    {
        public Task<ServerConfiguration> GetServerConfigAsync() =>
            Task.FromResult(new ServerConfiguration
            {
                NatsAuthEnabled = true,
                NatsAgentJwtTtlMinutes = 60,
                NatsUserJwtTtlMinutes = 60,
            });

        public Task<ServerConfiguration> PatchServerAsync(Dictionary<string, object> updates, string? updatedBy = null) => throw new NotImplementedException();
        public Task<ServerConfiguration> ResetServerAsync(string? resetBy = null) => throw new NotImplementedException();
        public Task<ClientConfiguration?> GetClientConfigAsync(Guid clientId) => throw new NotImplementedException();
        public Task<ClientConfiguration> CreateClientConfigAsync(Guid clientId, ClientConfiguration config, string? createdBy = null) => throw new NotImplementedException();
        public Task<ClientConfiguration> UpdateClientAsync(Guid clientId, ClientConfiguration config, string? updatedBy = null) => throw new NotImplementedException();
        public Task<ClientConfiguration> PatchClientAsync(Guid clientId, Dictionary<string, object> updates, string? updatedBy = null) => throw new NotImplementedException();
        public Task DeleteClientConfigAsync(Guid clientId, string? deletedBy = null) => throw new NotImplementedException();
        public Task ResetClientPropertyAsync(Guid clientId, string propertyName, string? resetBy = null) => throw new NotImplementedException();
        public Task<SiteConfiguration?> GetSiteConfigAsync(Guid siteId) => throw new NotImplementedException();
        public Task<SiteConfiguration> CreateSiteConfigAsync(Guid siteId, SiteConfiguration config, string? createdBy = null) => throw new NotImplementedException();
        public Task<SiteConfiguration> UpdateSiteAsync(Guid siteId, SiteConfiguration config, string? updatedBy = null) => throw new NotImplementedException();
        public Task<SiteConfiguration> PatchSiteAsync(Guid siteId, Dictionary<string, object> updates, string? updatedBy = null) => throw new NotImplementedException();
        public Task DeleteSiteConfigAsync(Guid siteId, string? deletedBy = null) => throw new NotImplementedException();
        public Task ResetSitePropertyAsync(Guid siteId, string propertyName, string? resetBy = null) => throw new NotImplementedException();
        public Task<(bool IsValid, string[] Errors)> ValidateAsync(object config) => throw new NotImplementedException();
        public Task<(bool IsValid, string[] Errors)> ValidateJsonAsync(string objectType, string json) => throw new NotImplementedException();
    }

    private sealed class StubAgentRepository(Agent agent) : IAgentRepository
    {
        public Task<Agent?> GetByIdAsync(Guid id) =>
            Task.FromResult(id == agent.Id ? (Agent?)agent : null);

        public Task<IReadOnlyList<Agent>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Agent>>(ids.Contains(agent.Id) ? [agent] : []);

        public Task<IEnumerable<Agent>> GetAllAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Agent>> GetBySiteIdAsync(Guid siteId) => throw new NotImplementedException();
        public Task<IEnumerable<Agent>> GetByClientIdAsync(Guid clientId) => throw new NotImplementedException();
        public Task<Agent> CreateAsync(Agent a) => throw new NotImplementedException();
        public Task UpdateAsync(Agent a) => throw new NotImplementedException();
        public Task UpdateStatusAsync(Guid id, Core.Enums.AgentStatus status, string? ipAddress) => throw new NotImplementedException();
        public Task ApproveZeroTouchAsync(Guid agentId) => throw new NotImplementedException();
        public Task SetPolicySyncAsync(Guid id, string fingerprint, DateTime syncedAt, CancellationToken ct = default) => throw new NotImplementedException();
        public Task SetMaintenanceAsync(Guid id, bool enabled, string? reason, Guid changedByUserId) => throw new NotImplementedException();
        public Task TransferSiteAsync(Guid agentId, Guid newSiteId) => throw new NotImplementedException();
        public Task DeleteAsync(Guid id) => throw new NotImplementedException();
        public Task<IReadOnlyList<Agent>> GetOnlineAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<Agent>> GetOnlineIncludingTrashedAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Agent?> GetByIdForDecommissionAsync(Guid id) => throw new NotSupportedException();
        public Task<IReadOnlyList<Agent>> FindByFingerprintAsync(string fingerprintHash, Guid clientId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class StubSiteRepository(Site site) : ISiteRepository
    {
        public Task<Site?> GetByIdAsync(Guid id) =>
            Task.FromResult(id == site.Id ? (Site?)site : null);

        public Task<IEnumerable<Site>> GetByClientIdAsync(Guid clientId, bool includeInactive = false) => throw new NotImplementedException();

        public Task<IEnumerable<Site>> GetByClientIdsAsync(IEnumerable<Guid> clientIds, bool includeInactive = false) => throw new NotImplementedException();

        public Task<IEnumerable<Site>> GetAllAsync(bool includeInactive = false) => throw new NotImplementedException();

        public Task<IEnumerable<Site>> GetByIdsAsync(IEnumerable<Guid> siteIds, bool includeInactive = false) => throw new NotImplementedException();

        public Task<Site> CreateAsync(Site s) => throw new NotImplementedException();
        public Task UpdateAsync(Site s) => throw new NotImplementedException();
        public Task DeleteAsync(Guid id) => throw new NotImplementedException();
    }

}
