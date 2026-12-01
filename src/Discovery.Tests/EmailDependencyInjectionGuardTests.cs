using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Discovery.Tests;

/// <summary>
/// Guarda de composição do subsistema de e-mail: monta o grafo REAL de serviços
/// (os mesmos tipos que o Program.cs registra) e resolve cada um.
///
/// Um erro de registro (construtor que não casa, dependência esquecida) hoje só
/// apareceria no boot da API em produção. Aqui ele falha no CI, junto do resto.
/// </summary>
public class EmailDependencyInjectionGuardTests
{
    [Test]
    public void O_grafo_de_servicos_de_email_e_resolvivel()
    {
        var services = new ServiceCollection();

        var redis = new EmailDiGuardRedis();
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase("email-di-" + Guid.NewGuid().ToString("N")).Options;

        // O host real registra logging (builder.Services.AddLogging() implícito do
        // WebApplicationBuilder); o container mínimo do teste precisa disso para os
        // construtores que pedem ILogger<T>.
        services.AddLogging();

        services.AddSingleton<ISecretProtector, EmailDiGuardProtector>();
        services.AddSingleton<IRedisService>(redis);
        services.AddScoped(_ => new EmailDiGuardDb(options));
        services.AddScoped<IServerConfigurationRepository>(sp => new ServerConfigurationRepository(
            sp.GetRequiredService<EmailDiGuardDb>(), redis, new ConfigurationBuilder().Build()));
        services.AddScoped<IClientConfigurationRepository>(sp => new ClientConfigurationRepository(sp.GetRequiredService<EmailDiGuardDb>()));
        services.AddScoped<ISiteConfigurationRepository>(sp => new SiteConfigurationRepository(sp.GetRequiredService<EmailDiGuardDb>()));
        services.AddScoped<ISiteRepository>(sp => new SiteRepository(sp.GetRequiredService<EmailDiGuardDb>()));
        services.AddMemoryCache();
        services.Configure<EmailOptions>(o => o.ContentRoot = Path.GetTempPath());

        // Os MESMOS registros de e-mail do Program.cs.
        services.AddScoped<SmtpEmailSender>();
        services.AddScoped<FileDropEmailSender>();
        services.AddScoped<EmailTemplateRenderer>();
        services.AddScoped<EmailRateLimiter>();
        services.AddScoped<EmailSenderRouter>();
        services.AddScoped<EmailSecretCodec>();
        services.AddScoped<IEmailTemplateRenderer>(sp => sp.GetRequiredService<EmailTemplateRenderer>());
        services.AddScoped<IEmailSender>(sp => sp.GetRequiredService<EmailSenderRouter>());
        services.AddScoped<IEmailSettingsResolver, ConfigurationResolver>();
        services.AddScoped<IEmailDeliveryPolicy>(sp =>
            EmailDeliveryPolicyResolver.FromPolicy(EmailDeliveryPolicyResolver.FailSafe("server")));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        Assert.Multiple(() =>
        {
            Assert.That(scope.ServiceProvider.GetService<IEmailSender>(), Is.Not.Null,
                "IEmailSender é o roteador e é o contrato que o dispatcher de notificações consome");
            Assert.That(scope.ServiceProvider.GetService<IEmailTemplateRenderer>(), Is.Not.Null);
            Assert.That(scope.ServiceProvider.GetService<IEmailDeliveryPolicy>(), Is.Not.Null);
            Assert.That(scope.ServiceProvider.GetService<EmailSecretCodec>(), Is.Not.Null);
            Assert.That(scope.ServiceProvider.GetService<FileDropEmailSender>(), Is.Not.Null,
                "o endpoint de caixa de saída resolve este serviço diretamente");
            Assert.That(scope.ServiceProvider.GetService<IEmailSettingsResolver>(), Is.Not.Null,
                "consumidores não-HTTP dependem desta interface");
        });

        // A política de falha nunca pode liberar envio real por acidente.
        var policy = scope.ServiceProvider.GetRequiredService<IEmailDeliveryPolicy>();
        Assert.That(policy.TestModeEnabled, Is.True, "fail-safe nasce com test-mode LIGADO");
        Assert.That(policy.RateLimitPerMinute, Is.GreaterThan(0));
    }

    [Test]
    public void Politica_de_entrega_herda_teste_e_limite_do_escopo_mais_especifico()
    {
        var server = new ServerConfiguration { EmailTestModeEnabled = true, EmailTestRecipients = "srv@x.com", EmailRateLimitPerMinute = 30 };
        var client = new ClientConfiguration { EmailTestModeEnabled = false, EmailTestRecipients = "cli@x.com", EmailRateLimitPerMinute = 10 };

        var serverPolicy = EmailDeliveryPolicyResolver.Build(server, null, null, "server");
        var clientPolicy = EmailDeliveryPolicyResolver.Build(server, client, null, "client:1");

        Assert.Multiple(() =>
        {
            Assert.That(serverPolicy.TestModeEnabled, Is.True);
            Assert.That(serverPolicy.TestRecipients, Is.EqualTo(new[] { "srv@x.com" }));
            Assert.That(serverPolicy.RateLimitPerMinute, Is.EqualTo(30));

            Assert.That(clientPolicy.TestModeEnabled, Is.False, "o cliente desliga o test-mode que nasce ligado");
            Assert.That(clientPolicy.TestRecipients, Is.EqualTo(new[] { "cli@x.com" }));
            Assert.That(clientPolicy.RateLimitPerMinute, Is.EqualTo(10));
            Assert.That(clientPolicy.ScopeKey, Is.EqualTo("client:1"), "o escopo entra na chave do rate limit");
        });
    }
}

public sealed class EmailDiGuardRedis : IRedisService
{
    public bool IsConnected => false;
    public Task<string?> GetAsync(string k) => Task.FromResult<string?>(null);
    public Task<long> IncrementAsync(string k) => Task.FromResult(0L);
    public Task<long> IncrementByAsync(string k, long a) => Task.FromResult(0L);
    public Task SetAsync(string k, string v, int e = 3600) => Task.CompletedTask;
    public Task<bool> SetExpiryAsync(string k, int e) => Task.FromResult(false);
    public Task<int> GetTtlSecondsAsync(string k) => Task.FromResult(-1);
    public Task DeleteAsync(string k) => Task.CompletedTask;
    public Task DeleteByPrefixAsync(string p) => Task.CompletedTask;
    public Task PublishAsync(string c, string m) => Task.CompletedTask;
    public Task SubscribeAsync(string c, Action<string,string> h) => Task.CompletedTask;
    public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string p, int m = 10000) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    public Task<bool> SetIfNotExistsAsync(string k, string v, int e) => Task.FromResult(true);
}

public sealed class EmailDiGuardProtector : ISecretProtector
{
    public bool IsEnabled => true;
    public bool IsProtected(string? v) => v?.StartsWith("enc:v1:") == true;
    public string Protect(string p) => IsProtected(p) ? p : "enc:v1:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(p));
    public string Unprotect(string p) => IsProtected(p) ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(p[7..])) : p;
    public string UnprotectOrSelf(string? v) => string.IsNullOrEmpty(v) ? string.Empty : Unprotect(v);
}

public sealed class EmailDiGuardDb(DbContextOptions<DiscoveryDbContext> o) : DiscoveryDbContext(o)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        var allowed = new HashSet<Type> { typeof(ServerConfiguration), typeof(ClientConfiguration), typeof(SiteConfiguration), typeof(Client), typeof(Site) };
        foreach (var t in typeof(Client).Assembly.GetTypes().Where(x => x.IsClass && x.Namespace != null && x.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal)).Where(x => !allowed.Contains(x)))
            mb.Ignore(t);
        mb.Entity<ServerConfiguration>(e => { e.ToTable("server_configurations"); e.HasKey(c => c.Id); });
        mb.Entity<ClientConfiguration>(e => { e.ToTable("client_configurations"); e.HasKey(c => c.Id); });
        mb.Entity<SiteConfiguration>(e => { e.ToTable("site_configurations"); e.HasKey(c => c.Id); });
        mb.Entity<Client>(e => e.HasKey(i => i.Id));
        mb.Entity<Site>(e => e.HasKey(i => i.Id));
    }
}
