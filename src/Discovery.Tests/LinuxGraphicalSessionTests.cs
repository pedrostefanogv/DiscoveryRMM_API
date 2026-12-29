using System.Reflection;
using System.Text.Json;
using Discovery.Api.Cqrs.RemoteSessions.CommandHandlers;
using Discovery.Api.Services;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.Agents.Crud.Queries;
using Discovery.Core.Cqrs.RemoteSessions.Commands;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Enums;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Identity;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Cqrs.Agents.QueryHandlers;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

[TestFixture]
public class LinuxGraphicalSessionTests
{
    [TestCase("x11", "x11")]
    [TestCase("X11", "x11")]
    [TestCase("  Wayland  ", "wayland")]
    [TestCase("wayland", "wayland")]
    [TestCase("mir", null)]
    [TestCase("", null)]
    [TestCase("   ", null)]
    [TestCase(null, null)]
    public void NormalizeDisplayServer_ShouldNormalizeValidValuesAndNullifyOthers(string? raw, string? expected)
    {
        Assert.That(HeartbeatCacheService.NormalizeDisplayServer(raw), Is.EqualTo(expected));
    }

    [Test]
    public void AgentHeartbeat_And_AgentQueryHelper_ShouldMapGraphicalSessionAndPreserveWhenOmitted()
    {
        var agentId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var desktopJson = $$"""
        {
          "agentId": "{{agentId}}",
          "hasGraphicalSession": true,
          "displayServer": "Wayland"
        }
        """;
        var hb = JsonSerializer.Deserialize<AgentHeartbeat>(desktopJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.That(hb, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(hb!.HasGraphicalSession, Is.True);
            Assert.That(hb.DisplayServer, Is.EqualTo("Wayland"));
        });

        var entity = new Agent
        {
            Id = agentId,
            SiteId = siteId,
            Hostname = "zorin-desktop-01",
            OperatingSystem = "Zorin OS 18",
            Status = AgentStatus.Online,
            HasGraphicalSession = true,
            DisplayServer = "x11"
        };

        // Heartbeat sem o campo (agente antigo): preserva valor persistido no AgentDto
        var oldEntry = new HeartbeatCacheEntry
        {
            AgentId = agentId,
            LastHeartbeatAt = DateTime.UtcNow,
            HasGraphicalSession = null,
            DisplayServer = null
        };
        var dtoPreserved = AgentQueryHelper.MapToDto(entity, oldEntry);
        Assert.Multiple(() =>
        {
            Assert.That(dtoPreserved.HasGraphicalSession, Is.True);
            Assert.That(dtoPreserved.DisplayServer, Is.EqualTo("x11"));
        });

        // Heartbeat com hasGraphicalSession=true, displayServer="wayland": atualiza DTO
        var waylandEntry = new HeartbeatCacheEntry
        {
            AgentId = agentId,
            LastHeartbeatAt = DateTime.UtcNow,
            HasGraphicalSession = true,
            DisplayServer = "wayland"
        };
        var dtoUpdated = AgentQueryHelper.MapToDto(entity, waylandEntry);
        Assert.Multiple(() =>
        {
            Assert.That(dtoUpdated.HasGraphicalSession, Is.True);
            Assert.That(dtoUpdated.DisplayServer, Is.EqualTo("wayland"));
        });

        // Heartbeat com hasGraphicalSession=false: limpa DisplayServer no DTO e em HeartbeatMetricsDto
        var headlessEntry = new HeartbeatCacheEntry
        {
            AgentId = agentId,
            LastHeartbeatAt = DateTime.UtcNow,
            HasGraphicalSession = false,
            DisplayServer = "x11"
        };
        var dtoHeadless = AgentQueryHelper.MapToDto(entity, headlessEntry);
        Assert.Multiple(() =>
        {
            Assert.That(dtoHeadless.HasGraphicalSession, Is.False);
            Assert.That(dtoHeadless.DisplayServer, Is.Null);
            Assert.That(dtoHeadless.HeartbeatMetrics, Is.Not.Null);
            Assert.That(dtoHeadless.HeartbeatMetrics!.HasGraphicalSession, Is.False);
            Assert.That(dtoHeadless.HeartbeatMetrics.DisplayServer, Is.Null);
        });
    }

    [Test]
    public async Task HeartbeatCacheService_ShouldPersistGraphicalSessionAndPreserveWhenNull()
    {
        var agentId = Guid.NewGuid();
        var updates = new List<(Guid Id, bool HasGraphical, string? DisplayServer)>();
        var redisStore = new Dictionary<string, string>();

        var repo = StubProxy<IAgentRepository>.Create((method, args) =>
        {
            if (method.Name == nameof(IAgentRepository.UpdateGraphicalSessionAsync))
            {
                updates.Add(((Guid)args![0]!, (bool)args[1]!, (string?)args[2]));
                return Task.CompletedTask;
            }
            return DefaultFor(method);
        });

        var redis = StubProxy<IRedisService>.Create((method, args) => method.Name switch
        {
            "get_IsConnected" => true,
            nameof(IRedisService.GetAsync) => Task.FromResult(redisStore.GetValueOrDefault((string)args![0]!)),
            nameof(IRedisService.SetAsync) => StoreValue(redisStore, (string)args![0]!, (string)args[1]!),
            nameof(IRedisService.SetIfNotExistsAsync) => StoreIfAbsent(redisStore, (string)args![0]!, (string)args[1]!),
            nameof(IRedisService.DeleteAsync) => RemoveKey(redisStore, (string)args![0]!),
            _ => DefaultFor(method)
        });

        var services = new ServiceCollection();
        services.AddScoped<IAgentRepository>(_ => repo);
        await using var sp = services.BuildServiceProvider();
        var cache = new HeartbeatCacheService(
            redis,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<HeartbeatCacheService>.Instance);

        // 1. Primeiro heartbeat de agente antigo (null): não sobrescreve graphical session no DB
        await cache.SetHeartbeatAsync(new AgentHeartbeat(agentId, HasGraphicalSession: null, DisplayServer: null), AgentStatus.Online);
        Assert.That(updates, Is.Empty);

        // 2. Heartbeat informa sessão Wayland (caixa mista): normaliza e persiste
        await cache.SetHeartbeatAsync(new AgentHeartbeat(agentId, HasGraphicalSession: true, DisplayServer: "Wayland"), AgentStatus.Online);
        Assert.That(updates, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(updates[0].HasGraphical, Is.True);
            Assert.That(updates[0].DisplayServer, Is.EqualTo("wayland"));
        });

        // 3. Mesmo valor repetido: não gera escrita redundante no DB
        await cache.SetHeartbeatAsync(new AgentHeartbeat(agentId, HasGraphicalSession: true, DisplayServer: "wayland"), AgentStatus.Online);
        Assert.That(updates, Has.Count.EqualTo(1));

        // 4. Transição para headless: persiste false + null
        await cache.SetHeartbeatAsync(new AgentHeartbeat(agentId, HasGraphicalSession: false, DisplayServer: "wayland"), AgentStatus.Online);
        Assert.That(updates, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(updates[1].HasGraphical, Is.False);
            Assert.That(updates[1].DisplayServer, Is.Null);
        });

        // 5. RemoveHeartbeatAsync limpa _lastGraphicalSession: reconexão com mesmo valor volta a persistir
        await cache.RemoveHeartbeatAsync(agentId);
        await cache.SetHeartbeatAsync(new AgentHeartbeat(agentId, HasGraphicalSession: false, DisplayServer: null), AgentStatus.Online);
        Assert.That(updates, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(updates[2].HasGraphical, Is.False);
            Assert.That(updates[2].DisplayServer, Is.Null);
        });
    }

    [Test]
    public async Task AgentRepository_UpdateAsync_ShouldNotOverwriteGraphicalSessionColumns()
    {
        var dbOptions = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"agent-repo-graphical-{Guid.NewGuid():N}")
            .Options;

        var agentId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        await using (var seedDb = new AgentOnlyTestDbContext(dbOptions))
        {
            seedDb.Agents.Add(new Agent
            {
                Id = agentId,
                SiteId = siteId,
                Hostname = "zorin-desktop-01",
                OperatingSystem = "Zorin OS 18",
                HasGraphicalSession = true,
                DisplayServer = "wayland"
            });
            await seedDb.SaveChangesAsync();
        }

        await using (var updateDb = new AgentOnlyTestDbContext(dbOptions))
        {
            var repo = new AgentRepository(updateDb);
            // Simula snapshot antigo de hardware/CRUD com HasGraphicalSession=false, DisplayServer=null
            var staleSnapshot = new Agent
            {
                Id = agentId,
                SiteId = siteId,
                Hostname = "zorin-desktop-01-renamed",
                OperatingSystem = "Zorin OS 18",
                HasGraphicalSession = false,
                DisplayServer = null
            };
            await repo.UpdateAsync(staleSnapshot);
        }

        await using var verifyDb = new AgentOnlyTestDbContext(dbOptions);
        var persisted = await verifyDb.Agents.SingleAsync(a => a.Id == agentId);
        Assert.Multiple(() =>
        {
            Assert.That(persisted.Hostname, Is.EqualTo("zorin-desktop-01-renamed"));
            Assert.That(persisted.HasGraphicalSession, Is.True);
            Assert.That(persisted.DisplayServer, Is.EqualTo("wayland"));
        });
    }

    private sealed class AgentOnlyTestDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            foreach (var entityType in typeof(Agent).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null
                             && type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(type => type != typeof(Agent)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<Agent>(entity => entity.HasKey(a => a.Id));
        }
    }

    [Test]
    public async Task GetAgentByIdQueryHandler_ShouldOverlayLiveRedisGraphicalSession()
    {
        var agentId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var persistedAgent = new Agent
        {
            Id = agentId,
            SiteId = siteId,
            Hostname = "linux-workstation",
            OperatingSystem = "Ubuntu 24.04 LTS",
            Status = AgentStatus.Online,
            LastSeenAt = DateTime.UtcNow,
            HasGraphicalSession = false,
            DisplayServer = null
        };

        var agentRepo = StubProxy<IAgentRepository>.Create((m, _) => m.Name switch
        {
            nameof(IAgentRepository.GetByIdAsync) => Task.FromResult<Agent?>(persistedAgent),
            _ => DefaultFor(m)
        });
        var siteRepo = StubProxy<ISiteRepository>.Create((m, _) => m.Name switch
        {
            nameof(ISiteRepository.GetByIdAsync) => Task.FromResult<Site?>(new Site { Id = siteId, ClientId = clientId, Name = "Matriz" }),
            _ => DefaultFor(m)
        });
        var scopeContext = StubProxy<IScopeContext>.Create((m, _) => m.Name switch
        {
            nameof(IScopeContext.GetAccessAsync) => Task.FromResult<UserScopeAccess?>(new UserScopeAccess { HasGlobalAccess = true }),
            _ => DefaultFor(m)
        });
        var configResolver = StubProxy<IConfigurationResolver>.Create((m, _) => m.Name switch
        {
            nameof(IConfigurationResolver.ResolveForSiteAsync) => Task.FromResult(new ResolvedConfiguration { AgentOnlineGraceSeconds = 60 }),
            _ => DefaultFor(m)
        });

        HeartbeatCacheEntry? liveEntry = new HeartbeatCacheEntry
        {
            AgentId = agentId,
            LastHeartbeatAt = DateTime.UtcNow,
            HasGraphicalSession = true,
            DisplayServer = "wayland"
        };
        var hbCache = StubProxy<IHeartbeatCacheService>.Create((m, _) => m.Name switch
        {
            nameof(IHeartbeatCacheService.GetHeartbeatAsync) => Task.FromResult(liveEntry),
            _ => DefaultFor(m)
        });

        var hardwareRepo = StubProxy<IAgentHardwareRepository>.Create((m, _) => m.Name switch
        {
            nameof(IAgentHardwareRepository.GetByAgentIdsAsync) => Task.FromResult<IReadOnlyDictionary<Guid, AgentHardwareInfo>>(new Dictionary<Guid, AgentHardwareInfo>()),
            _ => DefaultFor(m)
        });
        var handler = new GetAgentByIdQueryHandler(agentRepo, hardwareRepo, hbCache, configResolver, siteRepo, scopeContext);

        // Live Redis tem sessão gráfica ativa (Wayland) sobrescrevendo DB false
        var activeRes = await handler.Handle(new GetAgentByIdQuery(agentId), CancellationToken.None);
        Assert.That(activeRes.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(activeRes.Value!.HasGraphicalSession, Is.True);
            Assert.That(activeRes.Value.DisplayServer, Is.EqualTo("wayland"));
        });

        // Live Redis muda para false (com displayServer residual): deve limpar DisplayServer para null
        persistedAgent.HasGraphicalSession = true;
        persistedAgent.DisplayServer = "x11";
        liveEntry = new HeartbeatCacheEntry
        {
            AgentId = agentId,
            LastHeartbeatAt = DateTime.UtcNow,
            HasGraphicalSession = false,
            DisplayServer = "x11"
        };
        var headlessRes = await handler.Handle(new GetAgentByIdQuery(agentId), CancellationToken.None);
        Assert.That(headlessRes.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(headlessRes.Value!.HasGraphicalSession, Is.False);
            Assert.That(headlessRes.Value.DisplayServer, Is.Null);
        });
    }

    [Test]
    public async Task StartRemoteSession_ShouldPreferLiveRedisHeartbeatGraphicalSessionOverDb()
    {
        // Caso 1: DB diz headless (false), mas Redis ao vivo diz graphical=true -> permite Screen
        var agentDbFalse = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            Hostname = "ubuntu-desktop-live",
            OperatingSystem = "Ubuntu 24.04 LTS",
            AgentVersion = "2.5.0",
            HasGraphicalSession = false,
            DisplayServer = null
        };
        var liveTrueCache = StubProxy<IHeartbeatCacheService>.Create((m, _) => m.Name switch
        {
            nameof(IHeartbeatCacheService.GetHeartbeatAsync) => Task.FromResult<HeartbeatCacheEntry?>(new HeartbeatCacheEntry
            {
                AgentId = agentDbFalse.Id,
                LastHeartbeatAt = DateTime.UtcNow,
                HasGraphicalSession = true,
                DisplayServer = "x11"
            }),
            _ => DefaultFor(m)
        });
        var handlerAllow = BuildStartHandler(agentDbFalse, consentMode: RemoteConsentMode.Prompt, heartbeatCache: liveTrueCache);
        var allowRes = await handlerAllow.Handle(NewStartCommand(agentDbFalse, RemoteSessionKind.Screen), CancellationToken.None);
        Assert.That(allowRes.IsSuccess, Is.True, allowRes.Errors.FirstOrDefault()?.Message);

        // Caso 2: DB diz desktop (true), mas Redis ao vivo diz graphical=false -> rejeita Screen
        var agentDbTrue = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            Hostname = "ubuntu-desktop-logout",
            OperatingSystem = "Ubuntu 24.04 LTS",
            AgentVersion = "2.5.0",
            HasGraphicalSession = true,
            DisplayServer = "wayland"
        };
        var liveFalseCache = StubProxy<IHeartbeatCacheService>.Create((m, _) => m.Name switch
        {
            nameof(IHeartbeatCacheService.GetHeartbeatAsync) => Task.FromResult<HeartbeatCacheEntry?>(new HeartbeatCacheEntry
            {
                AgentId = agentDbTrue.Id,
                LastHeartbeatAt = DateTime.UtcNow,
                HasGraphicalSession = false,
                DisplayServer = null
            }),
            _ => DefaultFor(m)
        });
        var handlerReject = BuildStartHandler(agentDbTrue, consentMode: RemoteConsentMode.Prompt, heartbeatCache: liveFalseCache);
        var rejectRes = await handlerReject.Handle(NewStartCommand(agentDbTrue, RemoteSessionKind.Screen), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(rejectRes.IsSuccess, Is.False);
            Assert.That(rejectRes.Errors[0].Code, Is.EqualTo("Validation"));
        });
    }

    [TestCase("macOS 15.1", false)]
    [TestCase("Mac OS X 10.15", false)]
    [TestCase("Darwin 23.6.0", false)]
    [TestCase("Oracle Solaris 11.4", false)]
    [TestCase("SunOS 5.11", false)]
    [TestCase("FreeBSD 14.1", false)]
    [TestCase("OpenBSD 7.6", false)]
    [TestCase("NetBSD 10.0", false)]
    [TestCase("Windows 11 Pro (arch64)", false)]
    [TestCase("Oracle DB Appliance", false)]
    [TestCase("CustomOS arch64", false)]
    [TestCase("VoidOS Firmware", false)]
    [TestCase("MintyOS", false)]
    [TestCase("AlmaOS", false)]
    [TestCase("Oracle Linux 9.4", true)]
    [TestCase("Arch Linux", true)]
    [TestCase("AlmaLinux 9.4", true)]
    [TestCase("Void Linux", true)]
    [TestCase("Linux Mint 22", true)]
    [TestCase("arch", true)]
    [TestCase("void", true)]
    [TestCase("mint", true)]
    [TestCase("alma", true)]
    [TestCase("Kubuntu 24.04", true)]
    [TestCase("Xubuntu 24.04", true)]
    [TestCase("Lubuntu 24.04", true)]
    [TestCase("Zorin OS 18", true)]
    public void AutomationOsGuard_IsLinuxOperatingSystem_ShouldAvoidFalsePositivesAndDetectLinux(string os, bool expected)
    {
        Assert.That(AutomationOsGuard.IsLinuxOperatingSystem(os), Is.EqualTo(expected));
    }

    [Test]
    public async Task StartRemoteSession_LinuxHeadless_ShouldRejectScreenAndAll()
    {
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            Hostname = "ubuntu-srv-01",
            OperatingSystem = "Ubuntu 24.04 LTS",
            AgentVersion = "2.5.0",
            HasGraphicalSession = false,
            DisplayServer = null
        };
        var handler = BuildStartHandler(agent, consentMode: RemoteConsentMode.Prompt);

        foreach (var kind in new[] { RemoteSessionKind.Screen, RemoteSessionKind.All })
        {
            var result = await handler.Handle(NewStartCommand(agent, kind), CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(result.IsSuccess, Is.False, $"Kind={kind} deveria ser rejeitado em Linux headless");
                Assert.That(result.Errors, Is.Not.Empty);
                Assert.That(result.Errors[0].Code, Is.EqualTo("Validation"));
                Assert.That(result.Errors[0].Message, Is.EqualTo("Este host Linux não possui sessão gráfica ativa; use Terminal, Arquivos ou Proxy."));
            });
        }
    }

    [Test]
    public async Task StartRemoteSession_LinuxDesktop_ShouldAllowScreenAndActivateConsentFlow()
    {
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            Hostname = "zorin-desktop-01",
            OperatingSystem = "Zorin OS 18",
            AgentVersion = "2.5.0",
            HasGraphicalSession = true,
            DisplayServer = "wayland"
        };
        var handler = BuildStartHandler(agent, consentMode: RemoteConsentMode.Prompt);

        var result = await handler.Handle(NewStartCommand(agent, RemoteSessionKind.Screen), CancellationToken.None);
        Assert.That(result.IsSuccess, Is.True, result.Errors.FirstOrDefault()?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.ConsentRequired, Is.True);
            Assert.That(result.Value.ConsentStatus, Is.EqualTo("pending"));
            Assert.That(result.Value.ConsentDeadlineAtUtc, Is.Not.Null);
            Assert.That(result.Value.ViewerCredentials, Is.Null, "Não deve emitir credenciais enquanto consentimento está pendente");
        });
    }

    private static StartRemoteSessionCommand NewStartCommand(Agent agent, RemoteSessionKind kind) => new(
        Kind: kind,
        Transport: RemoteTransport.Nats,
        Quality: QualityProfile.High,
        Codec: RemoteCodec.Jpeg,
        AgentId: agent.Id,
        UserId: Guid.NewGuid(),
        TenantId: Guid.NewGuid(),
        SiteId: agent.SiteId,
        DurationMinutes: 30,
        Force: false);

    private static StartRemoteSessionCommandHandler BuildStartHandler(
        Agent agent,
        RemoteConsentMode consentMode,
        IHeartbeatCacheService? heartbeatCache = null)
    {
        var clientId = Guid.NewGuid();
        var site = new Site { Id = agent.SiteId, ClientId = clientId, Name = "Matriz" };
        var client = new Client { Id = clientId, Name = "Cliente Teste" };

        var agentRepo = StubProxy<IAgentRepository>.Create((m, args) => m.Name switch
        {
            nameof(IAgentRepository.GetByIdAsync) => Task.FromResult<Agent?>((Guid)args![0]! == agent.Id ? agent : null),
            _ => DefaultFor(m)
        });

        var siteRepo = StubProxy<ISiteRepository>.Create((m, args) => m.Name switch
        {
            nameof(ISiteRepository.GetByIdAsync) => Task.FromResult<Site?>((Guid)args![0]! == site.Id ? site : null),
            _ => DefaultFor(m)
        });

        var clientRepo = StubProxy<IClientRepository>.Create((m, _) => m.Name switch
        {
            nameof(IClientRepository.GetByIdAsync) => Task.FromResult<Client?>(client),
            _ => DefaultFor(m)
        });

        var userRepo = StubProxy<IUserRepository>.Create((m, args) => m.Name switch
        {
            nameof(IUserRepository.GetByIdAsync) => Task.FromResult<User?>(new User { Id = (Guid)args![0]!, Login = "tech", FullName = "Técnico Teste" }),
            _ => DefaultFor(m)
        });

        var sessionManager = StubProxy<IRemoteSessionManager>.Create((m, args) =>
        {
            if (m.Name == nameof(IRemoteSessionManager.CreateSessionAsync))
            {
                var now = DateTime.UtcNow;
                var requireConsent = (bool)args![11]!;
                return Task.FromResult(new RemoteSession
                {
                    Id = (Guid?)args[14] ?? Guid.NewGuid(),
                    AgentId = (Guid)args[0]!,
                    UserId = (Guid)args[1]!,
                    TenantId = (Guid)args[2]!,
                    SiteId = (Guid)args[3]!,
                    Kind = (RemoteSessionKind)args[4]!,
                    Transport = (RemoteTransport)args[5]!,
                    QualityProfile = (QualityProfile)args[6]!,
                    Codec = (RemoteCodec)args[7]!,
                    NatsSubject = (string)args[8]!,
                    Status = requireConsent ? RemoteSessionStatus.PendingConsent : RemoteSessionStatus.Active,
                    StartedAt = now,
                    ExpiresAt = now.AddMinutes(30),
                    ConsentRequired = requireConsent,
                    ConsentDeadlineAt = (DateTime?)args[12],
                    ConsentPolicySource = (string?)args[13]
                });
            }
            return DefaultFor(m);
        });

        var dispatcher = StubProxy<IAgentCommandDispatcher>.Create((m, _) => DefaultFor(m));
        var configService = StubProxy<IConfigurationService>.Create((m, _) => m.Name switch
        {
            nameof(IConfigurationService.GetServerConfigAsync) => Task.FromResult(new ServerConfiguration { NatsWebSocketExternalUrl = "wss://rmm.example.com/nats/" }),
            _ => DefaultFor(m)
        });
        var credsService = StubProxy<INatsCredentialsService>.Create((m, _) => DefaultFor(m));
        var consentResolver = StubProxy<IRemoteConsentPolicyResolver>.Create((m, _) => m.Name switch
        {
            nameof(IRemoteConsentPolicyResolver.ResolveAsync) => Task.FromResult(new RemoteConsentPolicy
            {
                Mode = consentMode,
                TimeoutSeconds = 60,
                TimeoutAction = RemoteConsentTimeoutAction.Deny,
                ShowBanner = true,
                Message = "{operator} solicita acesso remoto a {agent}."
            }),
            _ => DefaultFor(m)
        });
        var scopeContext = StubProxy<IScopeContext>.Create((m, _) => m.Name switch
        {
            nameof(IScopeContext.GetAccessAsync) => Task.FromResult<UserScopeAccess?>(new UserScopeAccess { HasGlobalAccess = true }),
            "get_UserId" => Guid.NewGuid(),
            _ => DefaultFor(m)
        });
        var configResolver = StubProxy<IConfigurationResolver>.Create((m, args) =>
        {
            if (m.Name == nameof(IConfigurationResolver.GetEffectiveValueAsync)
                && args is [_, string prop, _]
                && prop == nameof(ServerConfiguration.RemoteAccessEnabled))
            {
                return m.ReturnType == typeof(Task<bool?>)
                    ? Task.FromResult<bool?>(true)
                    : Task.FromResult(true);
            }
            return DefaultFor(m);
        });

        return new StartRemoteSessionCommandHandler(
            agentRepo,
            siteRepo,
            sessionManager,
            dispatcher,
            new SpecialCommandPayloadValidator(),
            configService,
            credsService,
            consentResolver,
            userRepo,
            clientRepo,
            Options.Create(new RemoteAccessOptions { Enabled = true }),
            scopeContext,
            configResolver,
            NullLogger<StartRemoteSessionCommandHandler>.Instance,
            heartbeatCache: heartbeatCache);
    }

    private static Task StoreValue(Dictionary<string, string> store, string key, string value)
    {
        store[key] = value;
        return Task.CompletedTask;
    }

    private static Task<bool> StoreIfAbsent(Dictionary<string, string> store, string key, string value)
    {
        if (store.ContainsKey(key)) return Task.FromResult(false);
        store[key] = value;
        return Task.FromResult(true);
    }

    private static Task RemoveKey(Dictionary<string, string> store, string key)
    {
        store.Remove(key);
        return Task.CompletedTask;
    }

    private static object? DefaultFor(MethodInfo method)
    {
        var rt = method.ReturnType;
        if (rt == typeof(void)) return null;
        if (rt == typeof(Task)) return Task.CompletedTask;
        if (rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = rt.GetGenericArguments()[0];
            var def = inner.IsValueType ? Activator.CreateInstance(inner) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [def]);
        }
        return rt.IsValueType ? Activator.CreateInstance(rt) : null;
    }

    private class StubProxy<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> _handler = (_, _) => null;

        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            var proxy = Create<T, StubProxy<T>>();
            ((StubProxy<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => _handler(targetMethod!, args);
    }
}
