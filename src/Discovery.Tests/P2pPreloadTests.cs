using System.Reflection;
using System.Text.Json;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Agents.P2p.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Discovery.Tests;

[TestFixture]
public class P2pPreloadTests
{
    [Test]
    public void ArtifactIdHelper_MatchesGoCanonicalRules()
    {
        Assert.That(P2pArtifactIdHelper.WingetArtifactId("AnyDesk.AnyDesk"), Is.EqualTo("winget:anydeskanydesk"));
        Assert.That(P2pArtifactIdHelper.WingetArtifactId("7zip.7zip"), Is.EqualTo("winget:7zip7zip"));
        Assert.That(P2pArtifactIdHelper.CustomArtifactId("My-App", "v2.1.0"), Is.EqualTo("custom:myapp:v2.1.0"));
        Assert.That(P2pArtifactIdHelper.CustomArtifactId("My-App", "2.1.0"), Is.EqualTo("custom:myapp:v2.1.0"));
        Assert.That(P2pArtifactIdHelper.CustomArtifactId("My-App", null), Is.EqualTo("custom:myapp"));

        var (id1, syn1) = P2pArtifactIdHelper.ResolveArtifactPresenceId("winget:anydeskanydesk");
        var (id2, syn2) = P2pArtifactIdHelper.ResolveArtifactPresenceId("winget:anydeskanydesk");
        Assert.That(syn1, Is.True);
        Assert.That(syn2, Is.True);
        Assert.That(id1, Is.Not.EqualTo(Guid.Empty));
        Assert.That(id1, Is.EqualTo(id2));
    }

    [Test]
    public void TryNormalizeP2pPreload_SupportsCustomForceAndCancelWithoutPackages()
    {
        using var customDoc = JsonDocument.Parse("""
        {
          "action": "preload",
          "packages": [
            { "packageId": "custom-erp", "installationType": "custom", "version": "1.2.3", "force": true }
          ]
        }
        """);
        var okCustom = RemoteSessionPayloadValidator.TryNormalizeP2pPreload(customDoc.RootElement, out _, out var errCustom);
        Assert.That(okCustom, Is.True, errCustom);

        using var cancelDoc = JsonDocument.Parse("""{ "action": "cancel", "packages": [] }""");
        var okCancel = RemoteSessionPayloadValidator.TryNormalizeP2pPreload(cancelDoc.RootElement, out _, out var errCancel);
        Assert.That(okCancel, Is.True, errCancel);

        using var invalidTypeDoc = JsonDocument.Parse("""
        {
          "action": "preload",
          "packages": [{ "packageId": "foo", "installationType": "msi" }]
        }
        """);
        var okInvalid = RemoteSessionPayloadValidator.TryNormalizeP2pPreload(invalidTypeDoc.RootElement, out _, out _);
        Assert.That(okInvalid, Is.False);
    }

    [Test]
    public async Task RequestP2pPreloadHandler_EnrichesCustomPackageMetadata()
    {
        var agentId = Guid.NewGuid();
        var dispatchedList = new List<AgentCommand>();

        var agentRepo = StubProxy<IAgentRepository>.Create(method => method.Name switch
        {
            nameof(IAgentRepository.GetByIdAsync) => Task.FromResult<Agent?>(new Agent { Id = agentId, Hostname = "PC-01", SiteId = Guid.NewGuid() }),
            _ => throw new NotImplementedException(method.Name)
        });

        var dispatcher = StubProxy<IAgentCommandDispatcher>.Create((method, args) =>
        {
            if (method.Name == nameof(IAgentCommandDispatcher.DispatchAsync))
            {
                var cmd = (AgentCommand)args![0]!;
                dispatchedList.Add(cmd);
                return Task.FromResult(cmd);
            }
            throw new NotImplementedException(method.Name);
        });

        var customPkg = new AppPackage
        {
            PackageId = "erp-setup",
            InstallationType = AppInstallationType.Custom,
            Version = "3.4.0",
            FileObjectKey = "custom/erp-setup.exe",
            FileName = "erp-setup.exe",
            FileChecksum = "abc123",
            FileSizeBytes = 1024
        };
        var appRepo = StubProxy<IAppPackageRepository>.Create(method => method.Name switch
        {
            nameof(IAppPackageRepository.GetByInstallationTypeAndPackageIdsAsync) => Task.FromResult<IReadOnlyList<AppPackage>>([customPkg]),
            _ => throw new NotImplementedException(method.Name)
        });

        var handler = new RequestP2pPreloadCommandHandler(agentRepo, dispatcher, appRepo);
        var result = await handler.Handle(new RequestP2pPreloadCommand(
            agentId,
            [new PreloadPackageRequest("erp-setup", "UpdateOrInstallPackage", "custom", null, Force: true)],
            "preload"), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(dispatchedList, Has.Count.EqualTo(1));
        var dispatched = dispatchedList[0];
        Assert.That(dispatched.CommandType, Is.EqualTo(CommandType.P2pPreload));

        using var doc = JsonDocument.Parse(dispatched.Payload!);
        var pkg = doc.RootElement.GetProperty("packages")[0];
        Assert.That(pkg.GetProperty("installationType").GetString(), Is.EqualTo("custom"));
        Assert.That(pkg.GetProperty("version").GetString(), Is.EqualTo("3.4.0"));
        Assert.That(pkg.GetProperty("fileUrl").GetString(), Is.EqualTo("/api/v1/agent-auth/me/app-store/custom/erp-setup/file"));
        Assert.That(pkg.GetProperty("force").GetBoolean(), Is.True);
    }

    [Test]
    public async Task RequestP2pPreloadForScopeHandler_QueuesOfflineAndSkipsMaintenance()
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var agents = new List<Agent>
        {
            new() { Id = Guid.NewGuid(), Hostname = "PC-ONLINE", SiteId = siteId, Status = AgentStatus.Online, LastSeenAt = DateTime.UtcNow },
            new() { Id = Guid.NewGuid(), Hostname = "PC-OFFLINE", SiteId = siteId, Status = AgentStatus.Offline, LastSeenAt = DateTime.UtcNow.AddHours(-1) },
            new() { Id = Guid.NewGuid(), Hostname = "PC-MAINT", SiteId = siteId, Status = AgentStatus.Online, MaintenanceEnabled = true, LastSeenAt = DateTime.UtcNow }
        };

        var agentRepo = StubProxy<IAgentRepository>.Create(method => method.Name switch
        {
            nameof(IAgentRepository.GetBySiteIdAsync) => Task.FromResult<IEnumerable<Agent>>(agents),
            _ => throw new NotImplementedException(method.Name)
        });
        var siteRepo = StubProxy<ISiteRepository>.Create(method => method.Name switch
        {
            nameof(ISiteRepository.GetByIdAsync) => Task.FromResult<Site?>(new Site { Id = siteId, ClientId = clientId, Name = "Matriz" }),
            _ => throw new NotImplementedException(method.Name)
        });
        var clientRepo = StubProxy<IClientRepository>.Create(_ => throw new NotImplementedException());
        var labelRepo = StubProxy<IAgentLabelRepository>.Create(_ => throw new NotImplementedException());
        var appRepo = StubProxy<IAppPackageRepository>.Create(method => method.Name switch
        {
            nameof(IAppPackageRepository.GetByInstallationTypeAndPackageIdsAsync) => Task.FromResult<IReadOnlyList<AppPackage>>([]),
            _ => throw new NotImplementedException(method.Name)
        });

        var dispatchedList = new List<AgentCommand>();
        var dispatcher = StubProxy<IAgentCommandDispatcher>.Create((method, args) =>
        {
            if (method.Name == nameof(IAgentCommandDispatcher.DispatchAsync))
            {
                var cmd = (AgentCommand)args![0]!;
                dispatchedList.Add(cmd);
                return Task.FromResult(cmd);
            }
            throw new NotImplementedException(method.Name);
        });
        var monitor = new StaticOptionsMonitor<NatsCommandRedeliveryOptions>(new NatsCommandRedeliveryOptions { Enabled = true });

        var handler = new RequestP2pPreloadForScopeCommandHandler(
            agentRepo, siteRepo, clientRepo, labelRepo, dispatcher, appRepo, monitor);

        var res = await handler.Handle(new RequestP2pPreloadForScopeCommand(
            clientId, siteId, null, null, null,
            [new PreloadPackageRequest("7zip.7zip", "InstallPackage", "winget")],
            "preload"), CancellationToken.None);

        Assert.That(res.IsSuccess, Is.True, res.Errors.FirstOrDefault()?.Message);
        Assert.That(res.Value.Dispatched, Is.EqualTo(1));
        Assert.That(res.Value.Queued, Is.EqualTo(1));
        Assert.That(res.Value.SkippedMaintenance, Is.EqualTo(1));
        Assert.That(res.Value.Items.Count, Is.EqualTo(3));
        Assert.That(dispatchedList, Has.Count.EqualTo(2));
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    public class StubProxy<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?>? _handler;

        public static T Create(Func<MethodInfo, object?> handler)
            => Create((m, _) => handler(m));

        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            var proxy = Create<T, StubProxy<T>>();
            ((StubProxy<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => _handler!(targetMethod!, args);
    }
}
