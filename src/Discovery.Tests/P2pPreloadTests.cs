using System.Reflection;
using System.Text.Json;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Agents.P2p.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Cqrs.Agents.CommandHandlers;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
        var siteId = Guid.NewGuid();
        var dispatchedList = new List<AgentCommand>();

        var agentRepo = StubProxy<IAgentRepository>.Create(method => method.Name switch
        {
            nameof(IAgentRepository.GetByIdAsync) => Task.FromResult<Agent?>(new Agent { Id = agentId, Hostname = "PC-01", SiteId = siteId }),
            _ => throw new NotImplementedException(method.Name)
        });
        var siteRepo = StubProxy<ISiteRepository>.Create(method => method.Name switch
        {
            nameof(ISiteRepository.GetByIdAsync) => Task.FromResult<Site?>(new Site { Id = siteId, ClientId = Guid.NewGuid(), Name = "Matriz" }),
            _ => throw new NotImplementedException(method.Name)
        });
        var scope = new F02ScopeContextStub(new UserScopeAccess { HasGlobalAccess = true });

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

        var handler = new RequestP2pPreloadCommandHandler(agentRepo, dispatcher, siteRepo, scope, appRepo);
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

    [Test]
    public void TryNormalizeP2pPreload_SupportsPinUnpinAndRespectMaintenanceWindow()
    {
        using var pinDoc = JsonDocument.Parse("""
        {
          "action": "pin",
          "packages": [{ "packageId": "AnyDesk.AnyDesk", "pin": true, "respectMaintenanceWindow": true }]
        }
        """);
        Assert.That(RemoteSessionPayloadValidator.TryNormalizeP2pPreload(pinDoc.RootElement, out _, out var errPin), Is.True, errPin);

        using var unpinDoc = JsonDocument.Parse("""
        {
          "action": "unpin",
          "packages": [{ "packageId": "AnyDesk.AnyDesk" }]
        }
        """);
        Assert.That(RemoteSessionPayloadValidator.TryNormalizeP2pPreload(unpinDoc.RootElement, out _, out var errUnpin), Is.True, errUnpin);
    }

    [Test]
    public async Task P2pCampaign_SaveListReadinessAndRetryPendingOnly()
    {
        var dbOpts = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"p2p-campaign-test-{Guid.NewGuid():N}")
            .Options;
        await using var db = new P2pTestDbContext(dbOpts);

        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var cachedAgentId = Guid.NewGuid();
        var pendingAgentId = Guid.NewGuid();
        var agents = new List<Agent>
        {
            new() { Id = cachedAgentId, Hostname = "PC-CACHED", SiteId = siteId, Status = AgentStatus.Online, LastSeenAt = DateTime.UtcNow },
            new() { Id = pendingAgentId, Hostname = "PC-PENDING", SiteId = siteId, Status = AgentStatus.Online, LastSeenAt = DateTime.UtcNow }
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
        var labelRepo = StubProxy<IAgentLabelRepository>.Create(method => method.Name switch
        {
            nameof(IAgentLabelRepository.GetByAgentIdsAsync) => Task.FromResult<IReadOnlyList<AgentLabel>>([
                new AgentLabel { AgentId = cachedAgentId, Label = "financeiro" },
                new AgentLabel { AgentId = pendingAgentId, Label = "financeiro" }
            ]),
            _ => throw new NotImplementedException(method.Name)
        });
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

        var scopeHandler = new RequestP2pPreloadForScopeCommandHandler(
            agentRepo, siteRepo, clientRepo, labelRepo, dispatcher, appRepo, monitor, db: db);

        var dispatchRes = await scopeHandler.Handle(new RequestP2pPreloadForScopeCommand(
            clientId, siteId, null, null, null,
            [new PreloadPackageRequest("7zip.7zip", "InstallPackage", "winget", Pin: true, RespectMaintenanceWindow: true)],
            "preload",
            SaveAsCampaign: true,
            CampaignName: "Rollout 7zip",
            ReadinessThresholdPercent: 50,
            PinArtifact: true,
            RespectMaintenanceWindow: true), CancellationToken.None);

        Assert.That(dispatchRes.IsSuccess, Is.True);
        Assert.That(db.P2pPreloadCampaigns.Count(), Is.EqualTo(1));

        var (presenceId, isSyn) = P2pArtifactIdHelper.ResolveArtifactPresenceId(P2pArtifactIdHelper.WingetArtifactId("7zip.7zip"));
        db.P2pArtifactPresences.Add(new P2pArtifactPresence
        {
            ArtifactId = presenceId,
            AgentId = cachedAgentId,
            SiteId = siteId,
            ClientId = clientId,
            ArtifactName = "7zip.msi",
            IdIsSynthetic = isSyn,
            LastSeenAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var listHandler = new ListP2pPreloadCampaignsQueryHandler(db, agentRepo, siteRepo, labelRepo);
        var listRes = await listHandler.Handle(new ListP2pPreloadCampaignsQuery(), CancellationToken.None);
        Assert.That(listRes.IsSuccess, Is.True);
        Assert.That(listRes.Value, Has.Count.EqualTo(1));
        Assert.That(listRes.Value[0].CachedCount, Is.EqualTo(1));
        Assert.That(listRes.Value[0].PendingCount, Is.EqualTo(1));
        Assert.That(listRes.Value[0].ThresholdReached, Is.True);
        Assert.That(listRes.Value[0].Status, Is.EqualTo("ready"));

        dispatchedList.Clear();
        var retryHandler = new RetryPendingP2pCampaignCommandHandler(db, agentRepo, labelRepo, dispatcher, appRepo, monitor);
        var retryRes = await retryHandler.Handle(new RetryPendingP2pCampaignCommand(listRes.Value[0].Id), CancellationToken.None);
        Assert.That(retryRes.IsSuccess, Is.True);
        Assert.That(retryRes.Value.TotalAgents, Is.EqualTo(1));
        Assert.That(dispatchedList, Has.Count.EqualTo(1));
        Assert.That(dispatchedList[0].AgentId, Is.EqualTo(pendingAgentId));

        // Editar campanha: alterar nome, limiar para 90% (deixa de ser ready e volta a active), flags e tags
        var updateHandler = new UpdateP2pPreloadCampaignCommandHandler(db, agentRepo, labelRepo);
        var updateRes = await updateHandler.Handle(new UpdateP2pPreloadCampaignCommand(
            listRes.Value[0].Id,
            Name: "Rollout 7zip Atualizado",
            ActionType: "UpdateOrInstallPackage",
            ForceCache: false,
            PinArtifact: false,
            RespectMaintenanceWindow: false,
            ReadinessThresholdPercent: 90,
            IncludeTags: ["financeiro"],
            ExcludeTags: ["servidor"]), CancellationToken.None);

        Assert.That(updateRes.IsSuccess, Is.True);
        Assert.That(updateRes.Value.Name, Is.EqualTo("Rollout 7zip Atualizado"));
        Assert.That(updateRes.Value.ReadinessThresholdPercent, Is.EqualTo(90));
        Assert.That(updateRes.Value.ThresholdReached, Is.False);
        Assert.That(updateRes.Value.Status, Is.EqualTo("active"));
        Assert.That(updateRes.Value.IncludeTags, Is.EqualTo(new[] { "financeiro" }));
        Assert.That(updateRes.Value.ExcludeTags, Is.EqualTo(new[] { "servidor" }));

        // Cancelada não pode ser editada
        var cancelHandler = new CancelP2pPreloadCampaignCommandHandler(db);
        await cancelHandler.Handle(new CancelP2pPreloadCampaignCommand(listRes.Value[0].Id), CancellationToken.None);
        var blockedUpdate = await updateHandler.Handle(new UpdateP2pPreloadCampaignCommand(
            listRes.Value[0].Id, Name: "Tentativa"), CancellationToken.None);
        Assert.That(blockedUpdate.IsSuccess, Is.False);
    }

    [Test]
    public async Task AutomationTaskService_MergeApplicableCampaigns_IncludesGlobalAndFiltersByTags()
    {
        var dbOpts = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"p2p-merge-test-{Guid.NewGuid():N}")
            .Options;
        await using var db = new P2pTestDbContext(dbOpts);

        var agentId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var agent = new Agent { Id = agentId, Hostname = "PC-GLOBAL", SiteId = siteId };
        var site = new Site { Id = siteId, ClientId = clientId, Name = "Matriz" };

        db.P2pPreloadCampaigns.AddRange(
            new P2pPreloadCampaign
            {
                Id = Guid.NewGuid(),
                Name = "Rollout Google Chrome",
                PackageId = "Google.Chrome",
                InstallationType = "winget",
                Version = "159.0",
                ScopeType = "global",
                PinArtifact = true,
                RespectMaintenanceWindow = true,
                Status = "active",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            },
            new P2pPreloadCampaign
            {
                Id = Guid.NewGuid(),
                Name = "Somente Servidores",
                PackageId = "Server.Tool",
                InstallationType = "winget",
                ScopeType = "global",
                IncludeTagsJson = """["servidor"]""",
                Status = "active",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        var labelRepo = StubProxy<IAgentLabelRepository>.Create(method => method.Name switch
        {
            nameof(IAgentLabelRepository.GetByAgentIdAsync) => Task.FromResult<IReadOnlyList<AgentLabel>>([
                new AgentLabel { AgentId = agentId, Label = "notebook" }
            ]),
            _ => throw new NotImplementedException(method.Name)
        });

        var svc = new AutomationTaskService(
            StubProxy<IAutomationTaskRepository>.Create(_ => throw new NotImplementedException()),
            StubProxy<IAutomationTaskAuditRepository>.Create(_ => throw new NotImplementedException()),
            StubProxy<IAutomationScriptRepository>.Create(_ => throw new NotImplementedException()),
            StubProxy<IAgentRepository>.Create(_ => throw new NotImplementedException()),
            StubProxy<ISiteRepository>.Create(_ => throw new NotImplementedException()),
            StubProxy<IClientRepository>.Create(_ => throw new NotImplementedException()),
            labelRepo,
            StubProxy<ILoggingService>.Create(_ => throw new NotImplementedException()),
            StubProxy<ICustomFieldService>.Create(_ => throw new NotImplementedException()),
            StubProxy<IServiceScopeFactory>.Create(_ => throw new NotImplementedException()),
            NullLogger<AutomationTaskService>.Instance);

        var preload = new List<Discovery.Core.DTOs.AgentPreloadPackageDto>
        {
            new() { PackageId = "AnyDesk.AnyDesk", ActionType = AutomationTaskActionType.UpdateOrInstallPackage, Source = "policy" }
        };

        await svc.MergeApplicableCampaignsAsync(agent, site, preload, db, CancellationToken.None);

        Assert.That(preload, Has.Count.EqualTo(2));
        var chrome = preload.First(p => p.PackageId == "Google.Chrome");
        Assert.That(chrome.Source, Is.EqualTo("campaign"));
        Assert.That(chrome.CampaignName, Is.EqualTo("Rollout Google Chrome"));
        Assert.That(chrome.ScopeType, Is.EqualTo("global"));
        Assert.That(chrome.PinArtifact, Is.True);
        Assert.That(chrome.RespectMaintenanceWindow, Is.True);
        Assert.That(preload.Any(p => p.PackageId == "Server.Tool"), Is.False);
    }

    [Test]
    public async Task P2pCampaign_DeletedLinkedTaskReopensAndDeleteCampaignWorks()
    {
        var dbOpts = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"p2p-lifecycle-test-{Guid.NewGuid():N}")
            .Options;
        await using var db = new P2pTestDbContext(dbOpts);

        var deletedTaskId = Guid.NewGuid();
        var campId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var siteId = Guid.NewGuid();

        db.AutomationTaskDefinitions.Add(new AutomationTaskDefinition
        {
            Id = deletedTaskId,
            Name = "Rollout Firefox",
            DeletedAt = DateTime.UtcNow
        });
        db.P2pPreloadCampaigns.Add(new P2pPreloadCampaign
        {
            Id = campId,
            Name = "Rollout Firefox",
            PackageId = "mozilla.firefox.br",
            InstallationType = "winget",
            ScopeType = "global",
            Status = "converted",
            LinkedTaskId = deletedTaskId,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        db.AgentCommands.Add(new AgentCommand
        {
            Id = Guid.NewGuid(),
            AgentId = agentId,
            CommandType = CommandType.P2pPreload,
            Payload = """{"action":"preload","packages":[{"packageId":"mozilla.firefox.br"}]}""",
            Status = CommandStatus.Failed,
            ErrorMessage = "p2ppreload: payload invalido",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var agentRepo = StubProxy<IAgentRepository>.Create(method => method.Name switch
        {
            nameof(IAgentRepository.GetAllAsync) => Task.FromResult<IEnumerable<Agent>>([
                new Agent { Id = agentId, Hostname = "PC-01", SiteId = siteId, Status = AgentStatus.Online }
            ]),
            nameof(IAgentRepository.GetByIdsAsync) => Task.FromResult<IReadOnlyList<Agent>>([
                new Agent { Id = agentId, Hostname = "PC-01", SiteId = siteId, Status = AgentStatus.Online }
            ]),
            _ => throw new NotImplementedException(method.Name)
        });
        var siteRepo = StubProxy<ISiteRepository>.Create(_ => throw new NotImplementedException());
        var labelRepo = StubProxy<IAgentLabelRepository>.Create(_ => throw new NotImplementedException());

        // Listagem detecta política excluída e reabre campanha
        var listHandler = new ListP2pPreloadCampaignsQueryHandler(db, agentRepo, siteRepo, labelRepo);
        var listRes = await listHandler.Handle(new ListP2pPreloadCampaignsQuery(), CancellationToken.None);
        Assert.That(listRes.IsSuccess, Is.True);
        Assert.That(listRes.Value[0].LinkedTaskDeleted, Is.True);
        Assert.That(listRes.Value[0].Status, Is.EqualTo("active"));

        // Edição volta a funcionar
        var updateHandler = new UpdateP2pPreloadCampaignCommandHandler(db, agentRepo, labelRepo);
        var updateRes = await updateHandler.Handle(new UpdateP2pPreloadCampaignCommand(campId, Name: "Firefox Editado"), CancellationToken.None);
        Assert.That(updateRes.IsSuccess, Is.True);
        Assert.That(updateRes.Value.Name, Is.EqualTo("Firefox Editado"));

        // Retry de pendentes em campanha convertida cuja política foi excluída também funciona
        var campRetryId = Guid.NewGuid();
        db.P2pPreloadCampaigns.Add(new P2pPreloadCampaign
        {
            Id = campRetryId,
            Name = "Rollout Retry",
            PackageId = "mozilla.firefox.br",
            InstallationType = "winget",
            ScopeType = "global",
            Status = "converted",
            LinkedTaskId = deletedTaskId,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var dispatchedRetry = new List<AgentCommand>();
        var dispatcher = StubProxy<IAgentCommandDispatcher>.Create((method, args) =>
        {
            if (method.Name == nameof(IAgentCommandDispatcher.DispatchAsync))
            {
                var c = (AgentCommand)args![0]!;
                dispatchedRetry.Add(c);
                return Task.FromResult(c);
            }
            throw new NotImplementedException(method.Name);
        });
        var appRepo = StubProxy<IAppPackageRepository>.Create(_ => throw new NotImplementedException());
        var monitor = new StaticOptionsMonitor<NatsCommandRedeliveryOptions>(new NatsCommandRedeliveryOptions { Enabled = true });
        var retryHandler = new RetryPendingP2pCampaignCommandHandler(db, agentRepo, labelRepo, dispatcher, appRepo, monitor);
        var retryRes = await retryHandler.Handle(new RetryPendingP2pCampaignCommand(campRetryId), CancellationToken.None);
        Assert.That(retryRes.IsSuccess, Is.True);
        Assert.That(dispatchedRetry, Has.Count.EqualTo(1));

        // Histórico de disparos P2P
        var histHandler = new ListP2pPreloadHistoryQueryHandler(db, agentRepo, siteRepo);
        var histRes = await histHandler.Handle(new ListP2pPreloadHistoryQuery(), CancellationToken.None);
        Assert.That(histRes.IsSuccess, Is.True);
        Assert.That(histRes.Value, Has.Count.EqualTo(1));
        Assert.That(histRes.Value[0].PackageIds, Is.EqualTo(new[] { "mozilla.firefox.br" }));
        Assert.That(histRes.Value[0].Status, Is.EqualTo("Failed"));

        // Exclusão de campanha
        var delHandler = new DeleteP2pPreloadCampaignCommandHandler(db);
        var delRes = await delHandler.Handle(new DeleteP2pPreloadCampaignCommand(campId), CancellationToken.None);
        Assert.That(delRes.IsSuccess, Is.True);
        Assert.That(db.P2pPreloadCampaigns.Any(c => c.Id == campId), Is.False);
    }

    [Test]
    public async Task P2pSaveAsCampaign_AgentIds_OnlyPersistsAccessibleAgents()
    {
        var dbOpts = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"p2p-campaign-scope-{Guid.NewGuid():N}").Options;
        await using var db = new P2pTestDbContext(dbOpts);
        var clientA = Guid.NewGuid(); var clientB = Guid.NewGuid();
        var siteA = Guid.NewGuid(); var siteB = Guid.NewGuid();
        var agentA = new Agent { Id = Guid.NewGuid(), SiteId = siteA, Hostname = "PC-A", Status = AgentStatus.Online };
        var agentB = new Agent { Id = Guid.NewGuid(), SiteId = siteB, Hostname = "PC-B", Status = AgentStatus.Online };
        var agentRepo = StubProxy<IAgentRepository>.Create(method => method.Name switch
        {
            nameof(IAgentRepository.GetByIdsAsync) => Task.FromResult<IReadOnlyList<Agent>>([agentA, agentB]),
            _ => throw new NotImplementedException(method.Name)
        });
        var siteRepo = StubProxy<ISiteRepository>.Create((method, args) => method.Name switch
        {
            nameof(ISiteRepository.GetByIdAsync) => Task.FromResult<Site?>(
                (Guid)args![0]! == siteA
                    ? new Site { Id = siteA, ClientId = clientA, Name = "A" }
                    : (Guid)args![0]! == siteB
                        ? new Site { Id = siteB, ClientId = clientB, Name = "B" }
                        : null),
            _ => throw new NotImplementedException(method.Name)
        });
        var dispatched = new List<AgentCommand>();
        var dispatcher = StubProxy<IAgentCommandDispatcher>.Create((method, args) =>
        {
            if (method.Name == nameof(IAgentCommandDispatcher.DispatchAsync))
            {
                var cmd = (AgentCommand)args![0]!;
                dispatched.Add(cmd);
                return Task.FromResult(cmd);
            }
            throw new NotImplementedException(method.Name);
        });
        var monitor = new StaticOptionsMonitor<NatsCommandRedeliveryOptions>(new NatsCommandRedeliveryOptions { Enabled = true });
        var handler = new RequestP2pPreloadForScopeCommandHandler(
            agentRepo, siteRepo, F02NullProxy<IClientRepository>.Create(),
            F02NullProxy<IAgentLabelRepository>.Create(), dispatcher,
            F02NullProxy<IAppPackageRepository>.Create(), monitor,
            scopeContext: new F02ScopeContextStub(new UserScopeAccess { AllowedClientIds = [clientA] }),
            db: db);

        var result = await handler.Handle(new RequestP2pPreloadForScopeCommand(
            null, null, [agentA.Id, agentB.Id], null, null,
            [new PreloadPackageRequest("7zip.7zip", "InstallPackage", "winget")],
            "preload", SaveAsCampaign: true, CampaignName: "Seleção A"), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True, result.Errors.FirstOrDefault()?.Message);
        Assert.That(dispatched.Select(c => c.AgentId), Is.EquivalentTo(new[] { agentA.Id }));
        var campaign = db.P2pPreloadCampaigns.Single();
        Assert.That(campaign.ClientId, Is.Null);
        Assert.That(campaign.SiteId, Is.Null);
        Assert.That(JsonSerializer.Deserialize<List<Guid>>(campaign.AgentIdsJson!), Is.EquivalentTo(new[] { agentA.Id }));
    }

    private sealed class P2pTestDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowedTypes = new HashSet<Type>
            {
                typeof(P2pPreloadCampaign),
                typeof(P2pArtifactPresence),
                typeof(AutomationTaskDefinition),
                typeof(AgentCommand)
            };

            foreach (var entityType in typeof(P2pPreloadCampaign).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null &&
                                        type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(type => !allowedTypes.Contains(type)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<P2pArtifactPresence>(entity =>
                entity.HasKey(item => new { item.ArtifactId, item.AgentId }));
            modelBuilder.Entity<P2pPreloadCampaign>(entity => entity.HasKey(item => item.Id));
            modelBuilder.Entity<AutomationTaskDefinition>(entity => entity.HasKey(item => item.Id));
            modelBuilder.Entity<AgentCommand>(entity => entity.HasKey(item => item.Id));
        }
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
