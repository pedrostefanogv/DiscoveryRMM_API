using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Discovery.Infrastructure.Services.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Discovery.Tests;

/// <summary>
/// Integração do subsistema de e-mail no caminho de CONFIGURAÇÃO (M5):
/// herança servidor → cliente → site do EmailSettingsJson, semântica write-only
/// dos segredos, cifragem em repouso e o kill switch sobrepondo o nível de cima.
///
/// Estes testes cobrem o que os testes de unidade do M2/M4 não alcançam: o
/// caminho REAL de PATCH (ConfigurationService) gravando jsonb + colunas cifradas
/// e o caminho REAL de resolução (ConfigurationResolver) lendo de volta com
/// herança. É onde os erros de integração aparecem — merge que não roda, segredo
/// que entra no blob, cache que não é invalidado.
/// </summary>
public class EmailConfigurationIntegrationTests
{
    // ── Herança servidor → cliente → site ──────────────────────────────

    [Test]
    public async Task Heranca_do_blob_de_email_combina_servidor_cliente_e_site_campo_a_campo()
    {
        await using var db = CreateDb();
        var (siteId, clientId) = await SeedHierarchyAsync(db);

        var service = BuildConfigurationService(db);

        // SERVIDOR: host, porta e remetente.
        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.servidor.com","port":587,"fromAddress":"ti@servidor.com","enabled":true}""",
            ["EmailEnabled"] = true,
        });

        // CLIENTE: só troca o host — o resto tem de continuar vindo do servidor.
        await service.PatchClientAsync(clientId, new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.cliente.com"}""",
        });

        // SITE: só troca a porta.
        await service.PatchSiteAsync(siteId, new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"port":2525}""",
        });

        var resolver = BuildResolver(db);
        var resolved = await resolver.ResolveForSiteAsync(siteId);
        var site = resolved.Email;

        Assert.Multiple(() =>
        {
            Assert.That(site.Host, Is.EqualTo("smtp.cliente.com"), "host vem do cliente (override mais específico)");
            Assert.That(site.Port, Is.EqualTo(2525), "porta vem do site");
            Assert.That(site.FromAddress, Is.EqualTo("ti@servidor.com"), "remetente sobrevive ao merge (não foi redeclarado)");
            Assert.That(site.Enabled, Is.True, "kill switch ligado no servidor e não desligado abaixo");
            Assert.That(resolved.EmailEnabled, Is.True, "o booleano resolvido acompanha o efetivo");
        });
    }

    [Test]
    public async Task Enabled_false_no_site_sobrepoe_true_no_servidor()
    {
        await using var db = CreateDb();
        var (siteId, _) = await SeedHierarchyAsync(db);
        var service = BuildConfigurationService(db);

        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.servidor.com","enabled":true}""",
            ["EmailEnabled"] = true,
        });

        // false EXPLÍCITO no site: é a razão de o campo ser bool? no escopo de
        // baixo. Com bool puro, false seria indistinguível de "não informado" e o
        // site nunca conseguiria desligar o que o servidor ligou.
        await service.PatchSiteAsync(siteId, new Dictionary<string, object>
        {
            ["EmailEnabled"] = false,
        });

        var resolver = BuildResolver(db);
        var resolved = await resolver.ResolveForSiteAsync(siteId);

        Assert.That(resolved.Email.Enabled, Is.False, "o site desligou o envio que o servidor havia ligado");
        Assert.That(resolved.EmailEnabled, Is.False, "o booleano resolvido também fica desligado");

        // O servidor continua ligado: desligar no site não pode afetar o global.
        var server = await resolver.ResolveServerAsync();
        Assert.That(server.Enabled, Is.True);
    }

    [Test]
    public async Task Heranca_expoe_a_origem_do_bloco_de_email()
    {
        await using var db = CreateDb();
        var (siteId, clientId) = await SeedHierarchyAsync(db);
        var service = BuildConfigurationService(db);

        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.servidor.com"}""",
        });
        await service.PatchClientAsync(clientId, new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.cliente.com"}""",
        });

        var resolver = BuildResolver(db);
        var resolved = await resolver.ResolveForSiteAsync(siteId);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.Inheritance, Does.ContainKey("EmailSettings"),
                "o console lê a origem do bloco por esta chave");
            Assert.That(resolved.Inheritance["EmailSettings"], Is.EqualTo((int)Discovery.Core.Enums.ConfigurationPriorityType.Client),
                "o bloco veio do cliente, que foi o nível mais específico a defini-lo");
            Assert.That(resolved.Email.Host, Is.EqualTo("smtp.cliente.com"));
        });
    }

    // ── Segredo write-only ─────────────────────────────────────────────

    [Test]
    public async Task Segredo_write_only_e_preservado_quando_o_console_reenvia_a_mascara()
    {
        var dbName = $"email-config-{Guid.NewGuid():N}";

        await using (var db = CreateDb(dbName))
        {
            await BuildConfigurationService(db).PatchServerAsync(new Dictionary<string, object>
            {
                ["EmailSettingsJson"] = """{"host":"smtp.x.com","username":"ti@x.com"}""",
                ["EmailPasswordEncrypted"] = "senha-original",
            });
        }

        await using (var db = CreateDb(dbName))
        {
            var afterFirst = await db.ServerConfigurations.AsNoTracking().SingleAsync();
            Assert.That(afterFirst.EmailPasswordEncrypted, Is.Not.Null.And.Not.Empty);

            // O console NÃO conhece a senha (o GET não a devolve). Ao salvar qualquer
            // outro campo do formulário ele reenvia a máscara. Isso NÃO pode apagar a
            // credencial — era o bug clássico de campo write-only.
            await BuildConfigurationService(db).PatchServerAsync(new Dictionary<string, object>
            {
                ["EmailPasswordEncrypted"] = "********",
                ["EmailTestRecipients"] = "ti@x.com",
            });
        }

        await using var finalDb = CreateDb(dbName);
        var afterSecond = await finalDb.ServerConfigurations.AsNoTracking().SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Unprotect(afterSecond.EmailPasswordEncrypted), Is.EqualTo("senha-original"),
                "a senha original continua valendo");
            Assert.That(afterSecond.EmailTestRecipients, Is.EqualTo("ti@x.com"),
                "o outro campo do mesmo patch foi salvo normalmente");
        });
    }

    [Test]
    public async Task Segredo_write_only_aceita_as_duas_formas_de_mascara()
    {
        var dbName = $"email-config-{Guid.NewGuid():N}";

        await PatchPasswordTwiceAsync(dbName, "token-original", isToken: true, second: "••••••••");

        await using var db = CreateDb(dbName);
        var saved = await db.ServerConfigurations.AsNoTracking().SingleAsync();
        Assert.That(Unprotect(saved.EmailApiTokenEncrypted), Is.EqualTo("token-original"));
    }

    [Test]
    public async Task Valor_vazio_no_patch_mantem_o_segredo_atual()
    {
        var dbName = $"email-config-{Guid.NewGuid():N}";

        await PatchPasswordTwiceAsync(dbName, "senha-original", isToken: false, second: string.Empty);

        await using var db = CreateDb(dbName);
        var saved = await db.ServerConfigurations.AsNoTracking().SingleAsync();
        Assert.That(Unprotect(saved.EmailPasswordEncrypted), Is.EqualTo("senha-original"),
            "segredo de e-mail é write-only puro: vazio mantém, não limpa");
    }

    [Test]
    public async Task Valor_novo_substitui_o_segredo_anterior()
    {
        var dbName = $"email-config-{Guid.NewGuid():N}";

        await PatchPasswordTwiceAsync(dbName, "senha-antiga", isToken: false, second: "senha-nova");

        await using var db = CreateDb(dbName);
        var saved = await db.ServerConfigurations.AsNoTracking().SingleAsync();
        Assert.That(Unprotect(saved.EmailPasswordEncrypted), Is.EqualTo("senha-nova"));
    }

    /// <summary>
    /// Aplica dois patches de segredo em sequência, cada um no seu DbContext.
    ///
    /// Por que contextos separados: no DI real cada request tem o seu escopo. Aqui,
    /// reusar o MESMO contexto faz a entidade já trackeada colidir na segunda
    /// gravação (IdentityMap.ThrowIdentityConflict), o que é artefato do teste e
    /// não do código — o objetivo é exercitar a regra write-only, não a semântica
    /// de tracking do EF.
    /// </summary>
    private static async Task PatchPasswordTwiceAsync(string dbName, string first, bool isToken, string second)
    {
        var field = isToken ? "EmailApiTokenEncrypted" : "EmailPasswordEncrypted";

        await using (var db = CreateDb(dbName))
        {
            await BuildConfigurationService(db).PatchServerAsync(new Dictionary<string, object>
            {
                [field] = first,
            });
        }

        await using (var db = CreateDb(dbName))
        {
            await BuildConfigurationService(db).PatchServerAsync(new Dictionary<string, object>
            {
                [field] = second,
            });
        }
    }

    // ── Cifragem em repouso ────────────────────────────────────────────

    [Test]
    public async Task Segredos_ficam_cifrados_em_repouso_nos_tres_niveis()
    {
        await using var db = CreateDb();
        var (siteId, clientId) = await SeedHierarchyAsync(db);
        var service = BuildConfigurationService(db);

        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailPasswordEncrypted"] = "senha-servidor",
            ["EmailApiTokenEncrypted"] = "token-servidor",
        });
        await service.PatchClientAsync(clientId, new Dictionary<string, object>
        {
            ["EmailPasswordEncrypted"] = "senha-cliente",
        });
        await service.PatchSiteAsync(siteId, new Dictionary<string, object>
        {
            ["EmailPasswordEncrypted"] = "senha-site",
        });

        var server = await db.ServerConfigurations.AsNoTracking().SingleAsync();
        var client = await db.ClientConfigurations.AsNoTracking().SingleAsync(c => c.ClientId == clientId);
        var site = await db.SiteConfigurations.AsNoTracking().SingleAsync(s => s.SiteId == siteId);

        Assert.Multiple(() =>
        {
            Assert.That(server.EmailPasswordEncrypted, Does.StartWith("enc:v1:"), "senha do servidor cifrada em repouso");
            Assert.That(server.EmailApiTokenEncrypted, Does.StartWith("enc:v1:"), "token do servidor cifrado em repouso");
            Assert.That(client.EmailPasswordEncrypted, Does.StartWith("enc:v1:"), "senha do cliente cifrada em repouso");
            Assert.That(site.EmailPasswordEncrypted, Does.StartWith("enc:v1:"), "senha do site cifrada em repouso");

            // O BLOB nunca pode conter segredo: ele é projetado inteiro para o
            // browser no GET e copiado no export/import.
            Assert.That(server.EmailSettingsJson, Does.Not.Contain("senha-servidor"));
        });
    }

    [Test]
    public async Task Blob_persistido_nao_guarda_segredo_mesmo_se_o_console_o_enviar()
    {
        await using var db = CreateDb();
        var service = BuildConfigurationService(db);

        // Um cliente HTTP malicioso (ou um build antigo do console) pode mandar a
        // senha DENTRO do JSON. O blob é a superfície que vaza no GET e no export,
        // então o valor precisa ser descartado na gravação — e ir só para a coluna
        // cifrada, que é write-only.
        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.x.com","password":"senha-no-blob","apiToken":"token-no-blob"}""",
        });

        var saved = await db.ServerConfigurations.AsNoTracking().SingleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(saved.EmailSettingsJson, Does.Not.Contain("senha-no-blob"));
            Assert.That(saved.EmailSettingsJson, Does.Not.Contain("token-no-blob"));
            Assert.That(saved.EmailSettingsJson, Does.Contain("smtp.x.com"), "o resto da configuração é preservado");
        });
    }

    // ── Resolução dos segredos para o envio ────────────────────────────

    [Test]
    public async Task Resolver_entrega_os_segredos_do_nivel_mais_especifico_ja_descriptografados()
    {
        await using var db = CreateDb();
        var (siteId, clientId) = await SeedHierarchyAsync(db);
        var service = BuildConfigurationService(db);

        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.servidor.com","username":"srv@x.com"}""",
            ["EmailPasswordEncrypted"] = "senha-servidor",
        });
        await service.PatchClientAsync(clientId, new Dictionary<string, object>
        {
            ["EmailPasswordEncrypted"] = "senha-cliente",
        });

        var resolver = BuildResolver(db);

        // Cast explícito para a interface de e-mail: ConfigurationResolver implementa
        // as DUAS (IConfigurationResolver e IEmailSettingsResolver) e
        // ResolveForSiteAsync existe nas duas com tipos de retorno diferentes —
        // sem o cast o compilador escolhe a sobrecarga que devolve
        // ResolvedConfiguration, não EmailSettings.
        IEmailSettingsResolver emailResolver = resolver;
        var serverSettings = await emailResolver.ResolveServerAsync();
        var clientSettings = await emailResolver.ResolveForClientAsync(clientId);
        var siteSettings = await emailResolver.ResolveForSiteAsync(siteId);

        Assert.Multiple(() =>
        {
            Assert.That(serverSettings.Password, Is.EqualTo("senha-servidor"), "servidor usa a própria senha, em claro para o envio");
            Assert.That(clientSettings.Password, Is.EqualTo("senha-cliente"), "o cliente substitui a senha do servidor");
            Assert.That(siteSettings.Password, Is.EqualTo("senha-cliente"), "o site herda a senha do cliente (não tem a própria)");
            Assert.That(siteSettings.Host, Is.EqualTo("smtp.servidor.com"), "host continua vindo do servidor");
        });
    }

    [Test]
    public async Task Configuracao_resolvida_expoe_o_bloco_de_email_para_o_payload()
    {
        await using var db = CreateDb();
        var (siteId, _) = await SeedHierarchyAsync(db);
        var service = BuildConfigurationService(db);

        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.servidor.com","port":2525}""",
            ["EmailEnabled"] = true,
            ["EmailTestRecipients"] = "ti@x.com,qa@x.com",
        });

        var resolver = BuildResolver(db);
        var resolved = await resolver.ResolveForSiteAsync(siteId);

        Assert.Multiple(() =>
        {
            // O payload do agent lê o bloco por aqui — daí o campo existir em
            // ResolvedConfiguration e não só a resolução interna.
            Assert.That(resolved.Email.Host, Is.EqualTo("smtp.servidor.com"));
            Assert.That(resolved.Email.Port, Is.EqualTo(2525));
            Assert.That(resolved.EmailEnabled, Is.True);
        });
    }

    [Test]
    public async Task Configuracao_invalida_e_recusada_antes_de_gravar()
    {
        await using var db = CreateDb();
        var service = BuildConfigurationService(db);

        // Usuário sem senha: o servidor recusaria o AUTH e o operador veria um
        // "falha de autenticação" genérico muito depois. O salvamento é recusado
        // aqui, com mensagem que diz o que falta.
        var ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.PatchServerAsync(new Dictionary<string, object>
            {
                ["EmailSettingsJson"] = """{"enabled":true,"host":"smtp.x.com","username":"ti@x.com"}""",
                ["EmailEnabled"] = true,
            }));

        Assert.That(ex.Message, Does.Contain("senha"));

        var saved = await db.ServerConfigurations.AsNoTracking().SingleOrDefaultAsync();
        Assert.That(saved?.EmailEnabled ?? false, Is.False, "nada foi gravado");
    }

    [Test]
    public async Task Escopo_sem_configuracao_de_email_continua_salvando()
    {
        await using var db = CreateDb();
        var (siteId, clientId) = await SeedHierarchyAsync(db);
        var service = BuildConfigurationService(db);

        // Cliente/site que ainda não configurou e-mail (herda tudo) não pode ser
        // bloqueado pela validação de um campo que ele nem tocou.
        await service.PatchClientAsync(clientId, new Dictionary<string, object> { ["DiscoveryEnabled"] = true });
        await service.PatchSiteAsync(siteId, new Dictionary<string, object> { ["DiscoveryEnabled"] = false });

        var client = await db.ClientConfigurations.AsNoTracking().SingleAsync(c => c.ClientId == clientId);
        Assert.That(client.DiscoveryEnabled, Is.True);
    }

    // ── Rascunho nunca é persistido ────────────────────────────────────

    [Test]
    public async Task CodigoDeSegredo_nunca_cifra_valor_vazio_nem_cifra_duas_vezes()
    {
        var codec = new EmailSecretCodec(new EncV1TestSecretProtector());

        Assert.Multiple(() =>
        {
            Assert.That(codec.Protect(null), Is.Null);
            Assert.That(codec.Protect("   "), Is.Null, "vazio é 'sem segredo', não string cifrada de vazio");

            var once = codec.Protect("senha");
            Assert.That(once, Does.StartWith("enc:v1:"));
            // Cifrar de novo o que já está cifrado corromperia o valor (e o
            // sintoma só apareceria no AUTH do SMTP, longe da causa).
            Assert.That(codec.Protect(once), Is.EqualTo(once));

            Assert.That(codec.Unprotect(once), Is.EqualTo("senha"));
            Assert.That(codec.Unprotect("texto-claro-legado"), Is.EqualTo("texto-claro-legado"),
                "tolerante a valor gravado antes da criptografia existir");
        });
    }

    [Test]
    public async Task PatchServer_PasswordInsideEmailSettingsJson_ExtractsAndEncryptsToColumnAndStripsFromJson()
    {
        await using var db = CreateDb();
        var service = BuildConfigurationService(db);

        var saved = await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailSettingsJson"] = """{"host":"smtp.purelymail.com","port":465,"username":"u@x.com","password":"segredo-no-blob","enabled":true}""",
        });

        Assert.Multiple(() =>
        {
            Assert.That(saved.EmailPasswordEncrypted, Does.StartWith("enc:v1:"));
            Assert.That(Unprotect(saved.EmailPasswordEncrypted), Is.EqualTo("segredo-no-blob"));
            Assert.That(saved.EmailSettingsJson, Does.Not.Contain("segredo-no-blob"));
        });
    }

    [Test]
    public async Task ServerConfigurationRepository_WithRedisCache_PreservesJsonIgnoreEmailSecretsAcrossReadsAndPatches()
    {
        await using var db = CreateDb();
        var redis = new InMemoryRedisService();
        var protector = new EncV1TestSecretProtector();
        var serverRepo = new ServerConfigurationRepository(db, redis, EmptyConfiguration());
        var clientRepo = new ClientConfigurationRepository(db);
        var siteRepo = new SiteConfigurationRepository(db);
        var siteEntityRepo = new SiteRepository(db);

        var service = new ConfigurationService(
            serverRepo,
            clientRepo,
            siteRepo,
            siteEntityRepo,
            new NoopAuditService(),
            new CapturingResolver(),
            protector,
            redis,
            new NoopNatsValidator());

        var resolver = new ConfigurationResolver(
            serverRepo,
            clientRepo,
            siteRepo,
            siteEntityRepo,
            redis,
            protector);

        // 1. Grava SMTP com senha cifrada (popula o cache do Redis)
        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailEnabled"] = true,
            ["EmailSettingsJson"] = """{"host":"smtp.purelymail.com","port":465,"security":"SslOnConnect","username":"tupa@pstefano.com.br","fromAddress":"tupa@pstefano.com.br","enabled":true}""",
            ["EmailPasswordEncrypted"] = "senha-secreta-smtp",
        });

        // 2. Segunda leitura bate no Redis e precisa preservar os segredos [JsonIgnore]
        var cachedConfig = await service.GetServerConfigAsync();
        var resolved = await resolver.ResolveServerAsync();
        Assert.Multiple(() =>
        {
            Assert.That(cachedConfig.EmailPasswordEncrypted, Does.StartWith("enc:v1:"));
            Assert.That(resolved.Password, Is.EqualTo("senha-secreta-smtp"));
        });

        // 3. Patch subsequente em outro campo (em um novo escopo de DbContext/request) NÃO pode apagar EmailPasswordEncrypted no banco
        db.ChangeTracker.Clear();
        await service.PatchServerAsync(new Dictionary<string, object>
        {
            ["EmailRateLimitPerMinute"] = 45,
        });

        var persisted = await db.ServerConfigurations.AsNoTracking().FirstAsync();
        var resolvedAfterPatch = await resolver.ResolveServerAsync();
        Assert.Multiple(() =>
        {
            Assert.That(persisted.EmailPasswordEncrypted, Does.StartWith("enc:v1:"));
            Assert.That(Unprotect(persisted.EmailPasswordEncrypted), Is.EqualTo("senha-secreta-smtp"));
            Assert.That(resolvedAfterPatch.Password, Is.EqualTo("senha-secreta-smtp"));
            Assert.That(persisted.EmailRateLimitPerMinute, Is.EqualTo(45));
        });
    }

    // ── Infraestrutura dos testes ──────────────────────────────────────

    private static async Task<(Guid SiteId, Guid ClientId)> SeedHierarchyAsync(DiscoveryDbContext db)
    {
        var clientId = Guid.NewGuid();
        var siteId = Guid.NewGuid();

        db.Clients.Add(new Client { Id = clientId, Name = "Cliente Teste" });
        db.Sites.Add(new Site { Id = siteId, ClientId = clientId, Name = "Site Teste" });
        await db.SaveChangesAsync();

        return (siteId, clientId);
    }

    private static string? Unprotect(string? value)
        => value is null ? null : new EncV1TestSecretProtector().UnprotectOrSelf(value);

    private static DiscoveryDbContext CreateDb() => CreateDb($"email-config-{Guid.NewGuid():N}");

    private static DiscoveryDbContext CreateDb(string name)
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new EmailConfigurationDbContext(options);
    }

    private static IConfiguration EmptyConfiguration() => new ConfigurationBuilder().Build();

    /// <summary>
    /// ConfigurationService REAL (não um stub): o objetivo destes testes é
    /// exercitar o caminho de PATCH de verdade — merge write-only, cifragem,
    /// validação e montagem do blob.
    /// </summary>
    private static ConfigurationService BuildConfigurationService(DiscoveryDbContext db)
    {
        var redis = new NoopRedisService();
        return new ConfigurationService(
            new ServerConfigurationRepository(db, redis, EmptyConfiguration()),
            new ClientConfigurationRepository(db),
            new SiteConfigurationRepository(db),
            new SiteRepository(db),
            new NoopAuditService(),
            new CapturingResolver(),
            new EncV1TestSecretProtector(),
            redis,
            new NoopNatsValidator());
    }

    /// <summary>ConfigurationResolver REAL, para exercitar a herança de verdade.</summary>
    private static ConfigurationResolver BuildResolver(DiscoveryDbContext db)
    {
        var redis = new NoopRedisService();
        return new ConfigurationResolver(
            new ServerConfigurationRepository(db, redis, EmptyConfiguration()),
            new ClientConfigurationRepository(db),
            new SiteConfigurationRepository(db),
            new SiteRepository(db),
            redis,
            new EncV1TestSecretProtector());
    }

    /// <summary>
    /// Protetor de teste que implementa o formato REAL do produto ("enc:v1:").
    ///
    /// Não é um no-op: os testes precisam verificar que o valor gravado está
    /// CIFRADO (é o aceite) e que o resolver o devolve em claro. Um no-op faria o
    /// teste passar sem provar nada sobre a cifragem em repouso.
    /// </summary>
    private sealed class EncV1TestSecretProtector : ISecretProtector
    {
        private const string Prefix = "enc:v1:";

        public bool IsEnabled => true;

        public bool IsProtected(string? value) =>
            value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

        public string Protect(string plaintext) =>
            IsProtected(plaintext) ? plaintext : Prefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext));

        public string Unprotect(string protectedValue) =>
            IsProtected(protectedValue)
                ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[Prefix.Length..]))
                : protectedValue;

        // Mesma tolerância do protetor real: valor sem prefixo volta como está,
        // em vez de lançar e derrubar a resolução de configuração.
        public string UnprotectOrSelf(string? value) =>
            string.IsNullOrEmpty(value) ? string.Empty : Unprotect(value);
    }

    /// <summary>
    /// Contexto reduzido: o modelo de produção mapeia o vetor do pgvector, que o
    /// provider InMemory não suporta. Mesmo padrão de ConfigurationServiceInheritanceTests.
    /// </summary>
    private sealed class EmailConfigurationDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowed = new HashSet<Type>
            {
                typeof(ServerConfiguration),
                typeof(ClientConfiguration),
                typeof(SiteConfiguration),
                typeof(Client),
                typeof(Site),
            };

            foreach (var entityType in typeof(Client).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null &&
                                        type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(type => !allowed.Contains(type)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<ServerConfiguration>(entity =>
            {
                entity.ToTable("server_configurations");
                entity.HasKey(config => config.Id);
            });
            modelBuilder.Entity<ClientConfiguration>(entity =>
            {
                entity.ToTable("client_configurations");
                entity.HasKey(config => config.Id);
            });
            modelBuilder.Entity<SiteConfiguration>(entity =>
            {
                entity.ToTable("site_configurations");
                entity.HasKey(config => config.Id);
            });
            modelBuilder.Entity<Client>(entity => entity.HasKey(item => item.Id));
            modelBuilder.Entity<Site>(entity => entity.HasKey(item => item.Id));
        }
    }

    private sealed class InMemoryRedisService : IRedisService
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);

        public bool IsConnected => true;
        public Task<string?> GetAsync(string key) => Task.FromResult(_store.GetValueOrDefault(key));
        public Task<long> IncrementAsync(string key) => Task.FromResult(0L);
        public Task<long> IncrementByAsync(string key, long amount) => Task.FromResult(0L);
        public Task SetAsync(string key, string value, int expirySeconds = 3600) { _store[key] = value; return Task.CompletedTask; }
        public Task<bool> SetExpiryAsync(string key, int expirySeconds) => Task.FromResult(true);
        public Task<int> GetTtlSecondsAsync(string key) => Task.FromResult(3600);
        public Task DeleteAsync(string key) { _store.Remove(key); return Task.CompletedTask; }
        public Task DeleteByPrefixAsync(string prefix)
        {
            foreach (var key in _store.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _store.Remove(key);
            return Task.CompletedTask;
        }
        public Task PublishAsync(string channel, string message) => Task.CompletedTask;
        public Task SubscribeAsync(string channel, Action<string, string> handler) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetKeysByPrefixAsync(string prefix, int maxResults = 10000)
            => Task.FromResult<IReadOnlyList<string>>(_store.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Take(maxResults).ToList());
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds) => Task.FromResult(_store.TryAdd(key, value));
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
        public Task<bool> SetIfNotExistsAsync(string key, string value, int expirySeconds) => Task.FromResult(true);
    }

    private sealed class NoopAuditService : IConfigurationAuditService
    {
        public Task LogChangeAsync(string entityType, Guid entityId, string fieldName,
            string? oldValue, string? newValue, string? reason = null, string? changedBy = null, string? ipAddress = null)
            => Task.CompletedTask;

        public Task<IEnumerable<ConfigurationAudit>> GetEntityHistoryAsync(string entityType, Guid entityId, int limit = 100)
            => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);

        public Task<IEnumerable<ConfigurationAudit>> GetRecentChangesAsync(int days = 90, int limit = 1000)
            => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);

        public Task<IEnumerable<ConfigurationAudit>> GetChangesByUserAsync(string username, int limit = 100)
            => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);

        public Task<IEnumerable<ConfigurationAudit>> GetFieldHistoryAsync(string entityType, Guid entityId, string fieldName)
            => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);

        public Task<IEnumerable<ConfigurationAudit>> GetAuditReportAsync(DateTime startDate, DateTime endDate)
            => Task.FromResult<IEnumerable<ConfigurationAudit>>([]);
    }

    /// <summary>
    /// Resolver usado pelo ConfigurationService apenas para ClearCache (o
    /// serviço invalida o cache depois de gravar). O teste de herança usa o
    /// resolver REAL, construído à parte.
    /// </summary>
    private sealed class CapturingResolver : IConfigurationResolver
    {
        public int ClearCacheCalls { get; private set; }

        public Task<ServerConfiguration> GetServerAsync() => throw new NotSupportedException();
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => throw new NotSupportedException();
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => throw new NotSupportedException();
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null) => throw new NotSupportedException();
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => throw new NotSupportedException();
        public Task<BrandingSettings> GetBrandingSettingsAsync() => throw new NotSupportedException();
        public Task<AIIntegrationSettings> GetAISettingsAsync() => throw new NotSupportedException();
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => throw new NotSupportedException();
        public Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ValidateInheritanceAsync() => throw new NotSupportedException();
        public void ClearCache() => ClearCacheCalls++;
    }

    private sealed class NoopNatsValidator : INatsConnectionValidator
    {
        public Task<(bool IsValid, string[] Errors)> ValidateConnectionAsync(
            string url, string? user, string? password, CancellationToken cancellationToken)
            => Task.FromResult((true, Array.Empty<string>()));
    }
}
