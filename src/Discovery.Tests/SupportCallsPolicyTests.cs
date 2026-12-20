using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Discovery.Tests;

/// <summary>
/// Política herdável de chamadas de voz/vídeo do suporte: default global
/// desligado, override nos dois sentidos em Cliente/Site, origem preservada e
/// contenção emergencial global vencendo qualquer override.
/// </summary>
[TestFixture]
public class SupportCallsPolicyTests
{
    [Test]
    public void Defaults_da_politica_sao_fail_closed()
    {
        var server = new ServerConfiguration();
        Assert.Multiple(() =>
        {
            Assert.That(server.SupportCallsEnabled, Is.False);
            Assert.That(server.SupportCallsEmergencyDisabled, Is.False);
            Assert.That(new ClientConfiguration().SupportCallsEnabled, Is.Null);
            Assert.That(new SiteConfiguration().SupportCallsEnabled, Is.Null);
        });
    }

    [Test]
    public async Task Global_desligado_e_sem_override_fica_indisponivel_com_origem_global()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: false, emergency: false, clientEnabled: null, siteEnabled: null);
        var resolver = BuildResolver(db);

        var resolved = await resolver.ResolveForSiteAsync(siteId);
        var availability = await new SupportCallsPolicyGate(resolver).GetAvailabilityAsync(null, siteId);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.SupportCallsEnabled, Is.False);
            Assert.That(resolved.SupportCallsEmergencyDisabled, Is.False);
            Assert.That(resolved.SupportCallsAvailable, Is.False);
            Assert.That(resolved.Inheritance["SupportCallsEnabled"], Is.EqualTo((int)ConfigurationPriorityType.Global));
            Assert.That(availability.Available, Is.False);
            Assert.That(availability.Reason, Is.EqualTo(SupportCallsAvailability.PolicyDisabledReason));
            Assert.That(availability.PolicySource, Is.EqualTo(ConfigurationPriorityType.Global));
        });
    }

    [Test]
    public async Task Cliente_ativa_com_global_desligado_e_origem_e_cliente()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: false, emergency: false, clientEnabled: true, siteEnabled: null);
        var resolver = BuildResolver(db);

        var resolved = await resolver.ResolveForSiteAsync(siteId);
        var availability = await new SupportCallsPolicyGate(resolver).GetAvailabilityAsync(null, siteId);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.SupportCallsEnabled, Is.True);
            Assert.That(resolved.SupportCallsAvailable, Is.True);
            Assert.That(resolved.Inheritance["SupportCallsEnabled"], Is.EqualTo((int)ConfigurationPriorityType.Client));
            Assert.That(availability.Available, Is.True);
            Assert.That(availability.PolicySource, Is.EqualTo(ConfigurationPriorityType.Client));
            Assert.That(availability.Reason, Is.EqualTo(SupportCallsAvailability.AvailableReason));
        });
    }

    [Test]
    public async Task Cliente_desativa_com_global_ligado()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: true, emergency: false, clientEnabled: false, siteEnabled: null);
        var resolved = await BuildResolver(db).ResolveForSiteAsync(siteId);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.SupportCallsEnabled, Is.False);
            Assert.That(resolved.SupportCallsAvailable, Is.False);
            Assert.That(resolved.Inheritance["SupportCallsEnabled"], Is.EqualTo((int)ConfigurationPriorityType.Client));
        });
    }

    [Test]
    public async Task Site_prevalece_sobre_cliente_e_servidor()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: false, emergency: false, clientEnabled: false, siteEnabled: true);
        var resolved = await BuildResolver(db).ResolveForSiteAsync(siteId);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.SupportCallsEnabled, Is.True);
            Assert.That(resolved.SupportCallsAvailable, Is.True);
            Assert.That(resolved.Inheritance["SupportCallsEnabled"], Is.EqualTo((int)ConfigurationPriorityType.Site));
        });
    }

    [Test]
    public async Task Ausencia_em_cliente_e_site_herda_o_servidor()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: true, emergency: false, clientEnabled: null, siteEnabled: null);
        var resolved = await BuildResolver(db).ResolveForSiteAsync(siteId);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.SupportCallsEnabled, Is.True);
            Assert.That(resolved.SupportCallsAvailable, Is.True);
            Assert.That(resolved.Inheritance["SupportCallsEnabled"], Is.EqualTo((int)ConfigurationPriorityType.Global));
        });
    }

    [Test]
    public async Task Contencao_emergencial_vence_override_de_cliente_e_site()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: false, emergency: true, clientEnabled: true, siteEnabled: true);
        var resolver = BuildResolver(db);
        var resolved = await resolver.ResolveForSiteAsync(siteId);
        var availability = await new SupportCallsPolicyGate(resolver).GetAvailabilityAsync(null, siteId);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.SupportCallsEnabled, Is.True, "o override permanece registrado, mas não disponível");
            Assert.That(resolved.SupportCallsEmergencyDisabled, Is.True);
            Assert.That(resolved.SupportCallsAvailable, Is.False);
            Assert.That(availability.Available, Is.False);
            Assert.That(availability.EmergencyDisabled, Is.True);
            Assert.That(availability.Reason, Is.EqualTo(SupportCallsAvailability.EmergencyDisabledReason));
            Assert.That(availability.PolicySource, Is.EqualTo(ConfigurationPriorityType.Site));
        });
    }

    [Test]
    public async Task Gate_recusa_com_erro_explicito_quando_politica_desligada()
    {
        await using var db = CreateDb();
        await SeedAsync(db, serverEnabled: false, emergency: false, clientEnabled: null, siteEnabled: null);
        var gate = new SupportCallsPolicyGate(BuildResolver(db));

        var error = (await Assert.ThrowsAsync<SupportCallsUnavailableException>(
            async () => await gate.EnsureAvailableAsync(Guid.NewGuid(), null)))!;

        Assert.That(error.Availability.Reason, Is.EqualTo(SupportCallsAvailability.PolicyDisabledReason));
    }

    [Test]
    public async Task Gate_aceita_cliente_ativado_e_resolve_sem_site()
    {
        await using var db = CreateDb();
        var (clientId, _) = await SeedWithClientAsync(db, serverEnabled: false, emergency: false, clientEnabled: true, siteEnabled: null);
        var gate = new SupportCallsPolicyGate(BuildResolver(db));

        var availability = await gate.GetAvailabilityAsync(clientId, null);
        Assert.Multiple(() =>
        {
            Assert.That(availability.Available, Is.True);
            Assert.That(availability.PolicySource, Is.EqualTo(ConfigurationPriorityType.Client));
        });
    }

    [Test]
    public async Task Gate_recusa_emergencia_global_mesmo_com_override()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: false, emergency: true, clientEnabled: true, siteEnabled: null);
        var gate = new SupportCallsPolicyGate(BuildResolver(db));

        var error = (await Assert.ThrowsAsync<SupportCallsUnavailableException>(
            async () => await gate.EnsureAvailableAsync(null, siteId)))!;

        Assert.That(error.Availability.Reason, Is.EqualTo(SupportCallsAvailability.EmergencyDisabledReason));
    }

    [Test]
    public async Task ResolveForServerAsync_respeita_padrao_global()
    {
        await using var db = CreateDb();
        db.ServerConfigurations.Add(new ServerConfiguration
        {
            Id = IdGenerator.NewId(),
            SupportCallsEnabled = false,
            SupportCallsEmergencyDisabled = false,
        });
        await db.SaveChangesAsync();

        var resolved = await BuildResolver(db).ResolveForServerAsync();

        Assert.Multiple(() =>
        {
            Assert.That(resolved.SupportCallsEnabled, Is.False);
            Assert.That(resolved.SupportCallsAvailable, Is.False);
            Assert.That(resolved.Inheritance["SupportCallsEnabled"], Is.EqualTo((int)ConfigurationPriorityType.Global));
        });
    }

    [Test]
    public async Task Repositorios_de_cliente_e_site_persistem_override()
    {
        await using var db = CreateDb();
        var (clientId, siteId) = await SeedWithClientAsync(db, serverEnabled: false, emergency: false, clientEnabled: null, siteEnabled: null);

        await new ClientConfigurationRepository(db).UpdateAsync(new ClientConfiguration
        {
            ClientId = clientId,
            SupportCallsEnabled = true,
        });
        await new SiteConfigurationRepository(db).UpdateAsync(new SiteConfiguration
        {
            SiteId = siteId,
            ClientId = clientId,
            SupportCallsEnabled = false,
        });
        db.ChangeTracker.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(db.ClientConfigurations.AsNoTracking().Single(c => c.ClientId == clientId).SupportCallsEnabled, Is.True);
            Assert.That(db.SiteConfigurations.AsNoTracking().Single(s => s.SiteId == siteId).SupportCallsEnabled, Is.False);
        });
    }

    [Test]
    public void Catalogo_inclui_a_politica_e_emergencia_nao_e_sobrescrevivel()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ConfigurationFieldCatalog.ManagedFields, Does.Contain("SupportCallsEnabled"));
            Assert.That(ConfigurationFieldCatalog.ManagedFields, Does.Contain("SupportCallsEmergencyDisabled"));
            Assert.That(typeof(ClientConfiguration).GetProperty("SupportCallsEmergencyDisabled"), Is.Null,
                "a contenção emergencial não pode ser sobrescrita por cliente");
            Assert.That(typeof(SiteConfiguration).GetProperty("SupportCallsEmergencyDisabled"), Is.Null,
                "a contenção emergencial não pode ser sobrescrita por site");
        });
    }

    [Test]
    public async Task Capabilities_WebRtcGlobalDesligado_FicaIndisponivelComMotivoWebrtcDisabled()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: true, emergency: false, clientEnabled: null, siteEnabled: null,
            serverWebRtcFlag: false, serverWebRtcPolicyJson: WebRtcPolicyJson());
        var caps = await new SupportCallsPolicyGate(BuildResolver(db)).GetCapabilitiesAsync(null, siteId);

        Assert.Multiple(() =>
        {
            Assert.That(caps.CallsEnabled, Is.True);
            Assert.That(caps.WebRtcEnabled, Is.False);
            Assert.That(caps.CallAvailable, Is.False);
            Assert.That(caps.CallUnavailableReason, Is.EqualTo("webrtc_disabled"));
            Assert.That(caps.CallsSource, Is.EqualTo("Global"));
            Assert.That(caps.WebRtcSource, Is.EqualTo("Global"));
        });
    }

    [Test]
    public async Task Capabilities_ClienteLigaWebRtcSobrescrevendoGlobal_EBloqueiaGet_NoSite()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: true, emergency: false, clientEnabled: null, siteEnabled: null,
            serverWebRtcFlag: false, clientWebRtcFlag: true, serverWebRtcPolicyJson: WebRtcPolicyJson());
        var caps = await new SupportCallsPolicyGate(BuildResolver(db)).GetCapabilitiesAsync(null, siteId);

        Assert.Multiple(() =>
        {
            Assert.That(caps.WebRtcEnabled, Is.True);
            Assert.That(caps.CallAvailable, Is.True);
            Assert.That(caps.CallUnavailableReason, Is.EqualTo(SupportCallsAvailability.AvailableReason));
            Assert.That(caps.WebRtcSource, Is.EqualTo("Client"));
            Assert.That(caps.WebRtcPolicy!.Ice.TurnUrls, Has.Some.Contains("turn.exemplo.test"));
        });

        await using var db2 = CreateDb();
        var siteId2 = await SeedAsync(db2, serverEnabled: true, emergency: false, clientEnabled: null, siteEnabled: null,
            serverWebRtcFlag: false, clientWebRtcFlag: true, siteWebRtcFlag: false, serverWebRtcPolicyJson: WebRtcPolicyJson());
        var disabled = await new SupportCallsPolicyGate(BuildResolver(db2)).GetCapabilitiesAsync(null, siteId2);
        Assert.Multiple(() =>
        {
            Assert.That(disabled.WebRtcEnabled, Is.False);
            Assert.That(disabled.CallUnavailableReason, Is.EqualTo("webrtc_disabled"));
            Assert.That(disabled.WebRtcSource, Is.EqualTo("Site"));
        });
    }

    [Test]
    public async Task Capabilities_PoliticaDeChamadasDesligada_TemPrecedenciaSobreWebRtc()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: false, emergency: false, clientEnabled: null, siteEnabled: null,
            serverWebRtcFlag: true, serverWebRtcPolicyJson: WebRtcPolicyJson());
        var caps = await new SupportCallsPolicyGate(BuildResolver(db)).GetCapabilitiesAsync(null, siteId);

        Assert.Multiple(() =>
        {
            Assert.That(caps.WebRtcEnabled, Is.True);
            Assert.That(caps.CallsEnabled, Is.False);
            Assert.That(caps.CallAvailable, Is.False);
            Assert.That(caps.CallUnavailableReason, Is.EqualTo("calls_disabled"));
        });
    }

    [Test]
    public async Task Capabilities_FlagWebRtcLigadaComPolicyDesligada_ReportaOrigemDaPolicy()
    {
        await using var db = CreateDb();
        var siteId = await SeedAsync(db, serverEnabled: true, emergency: false, clientEnabled: null, siteEnabled: null,
            serverWebRtcFlag: false, clientWebRtcFlag: true, serverWebRtcPolicyJson: new RemoteAccessWebRtcPolicy().ToJson());
        var caps = await new SupportCallsPolicyGate(BuildResolver(db)).GetCapabilitiesAsync(null, siteId);

        Assert.Multiple(() =>
        {
            Assert.That(caps.WebRtcEnabled, Is.False, "flag ligada no cliente não vence a policy blob Enabled=false");
            Assert.That(caps.CallUnavailableReason, Is.EqualTo("webrtc_disabled"));
            Assert.That(caps.WebRtcSource, Is.EqualTo("Global"), "a origem efetiva é a da policy que bloqueou, não a do flag Client");
        });
    }

    private static string WebRtcPolicyJson()
        => new RemoteAccessWebRtcPolicy
        {
            Enabled = true,
            Ice = new WebRtcIceOptions { StunUrls = ["stun:stun.exemplo.test:3478"], TurnUrls = ["turn:turn.exemplo.test:3478"] }
        }.ToJson();

    private static async Task<Guid> SeedAsync(
        DiscoveryDbContext db, bool serverEnabled, bool emergency, bool? clientEnabled, bool? siteEnabled,
        bool serverWebRtcFlag = false, bool? clientWebRtcFlag = null, bool? siteWebRtcFlag = null, string? serverWebRtcPolicyJson = null)
    {
        var (_, siteId) = await SeedWithClientAsync(db, serverEnabled, emergency, clientEnabled, siteEnabled,
            serverWebRtcFlag, clientWebRtcFlag, siteWebRtcFlag, serverWebRtcPolicyJson);
        return siteId;
    }

    private static async Task<(Guid ClientId, Guid SiteId)> SeedWithClientAsync(
        DiscoveryDbContext db, bool serverEnabled, bool emergency, bool? clientEnabled, bool? siteEnabled,
        bool serverWebRtcFlag = false, bool? clientWebRtcFlag = null, bool? siteWebRtcFlag = null, string? serverWebRtcPolicyJson = null)
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        db.ServerConfigurations.Add(new ServerConfiguration
        {
            Id = IdGenerator.NewId(),
            SupportCallsEnabled = serverEnabled,
            SupportCallsEmergencyDisabled = emergency,
            RemoteAccessWebRtcEnabled = serverWebRtcFlag,
            RemoteAccessWebRtcPolicyJson = serverWebRtcPolicyJson ?? "{}",
        });
        db.ClientConfigurations.Add(new ClientConfiguration
        {
            Id = IdGenerator.NewId(),
            ClientId = clientId,
            SupportCallsEnabled = clientEnabled,
            RemoteAccessWebRtcEnabled = clientWebRtcFlag,
        });
        db.Sites.Add(new Site { Id = siteId, ClientId = clientId, Name = "Site de teste" });
        db.SiteConfigurations.Add(new SiteConfiguration
        {
            Id = IdGenerator.NewId(),
            SiteId = siteId,
            ClientId = clientId,
            SupportCallsEnabled = siteEnabled,
            RemoteAccessWebRtcEnabled = siteWebRtcFlag,
        });
        await db.SaveChangesAsync();
        return (clientId, siteId);
    }

    private static DiscoveryDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"support-calls-policy-{Guid.NewGuid():N}")
            .Options;
        return new ReducedDbContext(options);
    }

    private static ConfigurationResolver BuildResolver(DiscoveryDbContext db)
    {
        var redis = new NoopRedisService();
        var emptyConfiguration = new ConfigurationBuilder().Build();
        return new ConfigurationResolver(
            new ServerConfigurationRepository(db, redis, emptyConfiguration),
            new ClientConfigurationRepository(db),
            new SiteConfigurationRepository(db),
            new SiteRepository(db),
            redis,
            new NoopSecretProtector());
    }

    private sealed class ReducedDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowed = new HashSet<Type>
            {
                typeof(ServerConfiguration), typeof(ClientConfiguration), typeof(SiteConfiguration),
                typeof(Client), typeof(Site),
            };
            foreach (var entityType in typeof(Client).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null &&
                                        type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(type => !allowed.Contains(type)))
            {
                modelBuilder.Ignore(entityType);
            }
        }
    }

    private sealed class NoopRedisService : IRedisService
    {
        public bool IsConnected => false;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);
        public Task<long> IncrementAsync(string key) => Task.FromResult(0L);
        public Task<long> IncrementByAsync(string key, long amount) => Task.FromResult(0L);
        public Task SetAsync(string key, string value, int expirySeconds = 3600) => Task.CompletedTask;
        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(false);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(-1);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task DeleteByPrefixAsync(string prefix) => Task.CompletedTask;
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds = 3600) => Task.FromResult(true);
    }

    private sealed class NoopSecretProtector : ISecretProtector
    {
        public bool IsEnabled => false;
        public string Protect(string plainText) => plainText;
        public string Unprotect(string cipherText) => cipherText;
        public string UnprotectOrSelf(string? value) => value ?? string.Empty;
        public bool IsProtected(string? value) => false;
    }
}
