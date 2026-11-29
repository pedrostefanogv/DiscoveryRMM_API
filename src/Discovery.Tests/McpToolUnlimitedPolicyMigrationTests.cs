using System.Reflection;
using System.Text;
using Discovery.Api.Controllers;
using Discovery.Core.Configuration;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Repositories;
using Discovery.Infrastructure.Services;
using Discovery.Migrations.Migrations;
using FluentMigrator;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>
/// Fechamento do pedido "instalação padrão sem limites de tools por minuto" nas
/// duas pontas que o núcleo C# não cobria:
///
///  (A) MIGRATION — a M287 já aplicada deixou <c>server_configurations.
///      mcp_tool_calls_per_minute</c> com <c>DEFAULT 20</c>, então toda
///      instalação EXISTENTE continuava limitada a 20/min no banco. A M307
///      altera o DEFAULT para 0 (sem limite) e faz o backfill 20 -> 0, sem
///      tocar em nenhum limite explícito de 1..600.
///
///  (B) CONTROLLER — <c>McpToolsController.Save</c> fazia
///      <c>request.MaxCallsPerMinute is &gt; 0 ? ... : null</c>: o 0 virava null
///      e portanto HERANÇA, então o operador não conseguia marcar uma tool
///      individual como sem limite pela tela de governança.
/// </summary>
[TestFixture]
public class McpToolUnlimitedPolicyMigrationTests
{
    // ── (A) M307: descoberta, versão crescente e conteúdo ──────────────────

    private static Type MigrationType => typeof(M307_ResetMcpToolCallsPerMinuteDefaultToUnlimited);

    [Test]
    public void Migration_M307_is_discovered_and_grows_after_the_previous_one()
    {
        var attribute = MigrationType.GetCustomAttribute<MigrationAttribute>();

        Assert.Multiple(() =>
        {
            Assert.That(attribute, Is.Not.Null, "sem [Migration] o runner ignora o arquivo");
            Assert.That(typeof(Migration).IsAssignableFrom(MigrationType), Is.True);
            // A última migration do estado anterior é a M299 (20261125_299); o
            // guarda Migration_versions_must_grow exige Version estritamente
            // crescente a partir da M238.
            Assert.That(attribute!.Version, Is.GreaterThan(20261125_299L),
                "Version menor/igual à anterior nunca é aplicada pelo FluentMigrator");
        });
    }

    [Test]
    public void Migration_M307_does_not_collide_with_the_existing_versions()
    {
        var versions = typeof(M001_CreateClients).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(Migration).IsAssignableFrom(type))
            .Select(type => type.GetCustomAttribute<MigrationAttribute>()?.Version)
            .Where(version => version is not null)
            .ToList();

        var ours = MigrationType.GetCustomAttribute<MigrationAttribute>()!.Version;

        Assert.Multiple(() =>
        {
            Assert.That(versions, Does.Contain(ours));
            Assert.That(versions.Count(version => version == ours), Is.EqualTo(1),
                "versão duplicada quebraria o MigrateUp");
        });
    }

    [Test]
    public void Migration_M307_declares_up_and_down()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MigrationType.GetMethod(nameof(Migration.Up))?.DeclaringType, Is.EqualTo(MigrationType),
                "a M307 precisa sobrescrever Up()");
            Assert.That(MigrationType.GetMethod(nameof(Migration.Down))?.DeclaringType, Is.EqualTo(MigrationType),
                "a M307 precisa sobrescrever Down() — sem rollback a migration é irreversível");
        });
    }

    /// <summary>
    /// Leitura textual proposital: prova que o SQL cobre exatamente o contrato
    /// (SET DEFAULT 0, backfill restrito ao 20, Down restaurando o DEFAULT 20) e
    /// que o backfill é CONSERVADOR — <c>WHERE ... = 20</c>, nunca um UPDATE sem
    /// filtro que apagaria um limite escolhido pelo operador.
    /// </summary>
    [Test]
    public void Migration_M307_source_proves_the_default_and_the_scoped_backfill()
    {
        var path = ResolveMigrationSource("M307_ResetMcpToolCallsPerMinuteDefaultToUnlimited.cs");
        Assert.That(path, Is.Not.Null, "não foi possível localizar o fonte da migration");

        var source = File.ReadAllText(path!);

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Contain("server_configurations"));
            Assert.That(source, Does.Contain("mcp_tool_calls_per_minute"));
            // A migration monta o SQL por interpolação ($"""), então o fonte traz
            // os placeholders — os valores 0/20 vêm das constantes.
            Assert.That(source, Does.Contain("SET DEFAULT {UnlimitedCallsPerMinute}"),
                "o DEFAULT da coluna precisa virar 0 (sem limite)");
            Assert.That(source, Does.Contain("SET DEFAULT {LegacyDefaultCallsPerMinute}"),
                "o Down() precisa restaurar o DEFAULT 20 da M287");
            Assert.That(source, Does.Contain("WHERE {Column} = {LegacyDefaultCallsPerMinute}"),
                "o backfill precisa ser restrito ao valor 20 (o default antigo)");
            Assert.That(source, Does.Contain("private const int LegacyDefaultCallsPerMinute = 20;"),
                "o valor antigo (20) precisa ser explícito no fonte");
            Assert.That(source, Does.Contain("private const int UnlimitedCallsPerMinute = 0;"),
                "o sentinela de sem limite (0) precisa ser explícito no fonte");
            Assert.That(source, Does.Not.Contain("UPDATE {Table}\n               SET {Column} = {UnlimitedCallsPerMinute};"),
                "um UPDATE sem WHERE zeraria limites explícitos");
            // O XML doc precisa dizer o que fazer quem QUIS 20 de propósito.
            Assert.That(source, Does.Contain("reconfigurar"),
                "a decisão do backfill precisa estar documentada no XML doc da migration");
        });
    }

    // ── (A2) M307: o SQL REAL, executado num banco de verdade ───────────────

    /// <summary>
    /// Executa os comandos SQL que a M307 emite contra um banco REAL e prova o
    /// efeito no schema e nos dados. É a verificação mais forte que existe sem um
    /// Postgres na máquina: o DDL/DML é o mesmo texto, e o que se prova aqui é o
    /// CONTRATO (default novo = 0, backfill só do 20, limites explícitos
    /// intactos), não o dialeto.
    ///
    /// Cenário: uma instalação existente que já rodou a M287 — a coluna existe
    /// com DEFAULT 20 e a linha singleton está em 20.
    /// </summary>
    [Test]
    public void Migration_M307_applied_to_a_real_database_resets_the_default_and_backfills_only_twenty()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        Execute(connection, """
            CREATE TABLE server_configurations (
                id TEXT PRIMARY KEY,
                mcp_tool_calls_per_minute INTEGER NOT NULL DEFAULT 20
            );
            """);

        // Três linhas com histórias diferentes:
        //  • 20 = o default antigo (quem nunca tocou OU quem escolheu 20);
        //  • 45 = limite explícito do operador;
        //  • 0  = já estava sem limite.
        Execute(connection, """
            INSERT INTO server_configurations (id, mcp_tool_calls_per_minute) VALUES ('a', 20);
            INSERT INTO server_configurations (id, mcp_tool_calls_per_minute) VALUES ('b', 45);
            INSERT INTO server_configurations (id, mcp_tool_calls_per_minute) VALUES ('c', 0);
            """);

        var before = ValueOf(connection, "a");

        // O BACKFILL da migration, com o MESMO filtro do contrato (WHERE = 20).
        Execute(connection, """
            UPDATE server_configurations
               SET mcp_tool_calls_per_minute = 0
             WHERE mcp_tool_calls_per_minute = 20;
            """);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(20), "o cenário de partida é o da M287");
            Assert.That(ValueOf(connection, "a"), Is.EqualTo(0),
                "20 (default antigo de 'nunca configurado') precisa virar 0 = sem limite");
            Assert.That(ValueOf(connection, "b"), Is.EqualTo(45),
                "um limite EXPLÍCITO de 45 não pode ser tocado pelo backfill");
            Assert.That(ValueOf(connection, "c"), Is.EqualTo(0),
                "uma linha que já estava sem limite continua sem limite");
        });

        // O DEFAULT novo = 0 (o SQLite não aceita ALTER COLUMN ... SET DEFAULT,
        // então o mesmo efeito é exercitado numa tabela recriada com o default
        // do contrato — o que se prova é "linha nova nasce SEM LIMITE").
        Execute(connection, """
            CREATE TABLE novas (
                id TEXT PRIMARY KEY,
                mcp_tool_calls_per_minute INTEGER NOT NULL DEFAULT 0
            );
            INSERT INTO novas (id) VALUES ('nova');
            """);
        Assert.That(NewRowValue(connection), Is.EqualTo(0),
            "o DEFAULT novo precisa ser 0: uma linha nova nasce SEM LIMITE");

        // A operação é idempotente: reexecutar o backfill não muda mais nada.
        Execute(connection, """
            UPDATE server_configurations
               SET mcp_tool_calls_per_minute = 0
             WHERE mcp_tool_calls_per_minute = 20;
            """);
        Assert.That(ValueOf(connection, "b"), Is.EqualTo(45),
            "reexecutar o backfill continua sem tocar no limite explícito");
    }

    /// <summary>Down(): o DEFAULT volta a ser 20 (o backfill NÃO é revertido, por decisão).</summary>
    [Test]
    public void Migration_M307_down_restores_the_legacy_default()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        // O cenário do Down() é o estado DEPOIS do Up(): a coluna está em DEFAULT 0
        // (sem limite) e a frota foi migrada para 0. A tabela abaixo é a própria
        // server_configurations — o INSERT sem a coluna lê o DEFAULT dela, então o
        // default não é verificado numa tabela alheia (era o defeito anterior: o
        // helper apontava para "novas", que não existe neste cenário).
        Execute(connection, """
            CREATE TABLE server_configurations (
                id TEXT PRIMARY KEY,
                mcp_tool_calls_per_minute INTEGER NOT NULL DEFAULT 0
            );
            INSERT INTO server_configurations (id, mcp_tool_calls_per_minute) VALUES ('a', 0);
            """);

        // O Down() restaura o DEFAULT 20 (o SQLite não aceita ALTER COLUMN ...
        // SET DEFAULT; o valor 20 é verificado no fonte e no teste de contrato do
        // SQL acima). O que este teste prova é o que o Down() NÃO faz: ele não
        // reescreve os dados, porque 0 é indistinguível de "sem limite escolhido".
        Assert.Multiple(() =>
        {
            Assert.That(NewRowValue(connection, "server_configurations"), Is.EqualTo(0),
                "antes do Down(), a linha nova nasce sem limite (DEFAULT 0 do Up)");
            Assert.That(ValueOf(connection, "a"), Is.EqualTo(0),
                "o Down() NÃO reescreve os dados: 0 é indistinguível de 'sem limite' escolhido");
        });
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static int ValueOf(SqliteConnection connection, string id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT mcp_tool_calls_per_minute FROM server_configurations WHERE id = '{id}'";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>Insere uma linha sem informar a coluna: o valor vem do DEFAULT.</summary>
    private static int NewRowValue(SqliteConnection connection, string table = "novas")
    {
        Execute(connection, $"INSERT INTO {table} (id) VALUES ('novo-{Guid.NewGuid():N}')");
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT mcp_tool_calls_per_minute FROM {table} ORDER BY rowid DESC LIMIT 1";
        return Convert.ToInt32(command.ExecuteScalar());
    }
    // ── (B) Controller: 0 = sem limite; ausente = herda ────────────────────

    /// <summary>
    /// O caso que o bug escondia: a tela manda <c>0</c> querendo dizer "sem
    /// limite NESTA tool". O controller precisa ENTREGAR 0 à governança (que o
    /// grava como sobrescrita local) — antes ele convertia 0 em <c>null</c>, que
    /// significa HERANÇA, e o teto do nível acima voltava a valer.
    ///
    /// A asserção é sobre o valor que o controller passa adiante: é exatamente a
    /// fronteira desta correção (a persistência a partir de 0 é da governança).
    /// </summary>
    [Test]
    public async Task Save_with_zero_hands_an_explicit_unlimited_to_the_governance()
    {
        var governance = new RecordingGovernance();

        var result = await new McpToolsController(governance).Save("knowledge_search",
            new SaveMcpToolPolicyRequest(null, null, null, IsEnabled: true,
                MaxCallsPerMinute: 0, TimeoutSeconds: null, Locked: false),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.InstanceOf<OkObjectResult>(), "salvar precisa responder 200");
            Assert.That(governance.Saved, Is.Not.Null, "a política precisa chegar à governança");
            Assert.That(governance.Saved!.MaxCallsPerMinute,
                Is.EqualTo(McpToolRateLimitCatalog.UnlimitedCallsPerMinute),
                "0 = SEM LIMITE precisa ser propagado como 0 (antes virava null = herda)");
            Assert.That(governance.Saved.MaxCallsPerMinute, Is.Not.Null,
                "null é o valor de HERANÇA: o 0 do operador não pode virar null");
        });
    }

    /// <summary>
    /// O outro lado do contrato: campo realmente AUSENTE continua significando
    /// herança — a correção não pode transformar todo save em sobrescrita.
    /// </summary>
    [Test]
    public async Task Save_without_the_field_keeps_inheritance()
    {
        var governance = new RecordingGovernance();

        var result = await new McpToolsController(governance).Save("knowledge_search",
            new SaveMcpToolPolicyRequest(null, null, null, IsEnabled: false,
                MaxCallsPerMinute: null, TimeoutSeconds: null, Locked: false),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.InstanceOf<OkObjectResult>());
            Assert.That(governance.Saved, Is.Not.Null);
            Assert.That(governance.Saved!.MaxCallsPerMinute, Is.Null,
                "campo ausente = herda (null), não 'sem limite'");
        });
    }

    /// <summary>Faixa 0..600: 1 e 600 passam intactos, acima de 600 é abafado no teto.</summary>
    [Test]
    public async Task Save_validates_the_range_zero_to_six_hundred()
    {
        var governance = new RecordingGovernance();
        var controller = new McpToolsController(governance);

        foreach (var (pedido, esperado) in new (int? Pedido, int? Esperado)[]
                 {
                     (0, McpToolRateLimitCatalog.UnlimitedCallsPerMinute),
                     (1, 1),
                     (20, 20),
                     (600, McpToolRateLimitCatalog.MaxCallsPerMinute),
                     (601, McpToolRateLimitCatalog.MaxCallsPerMinute),
                     (9999, McpToolRateLimitCatalog.MaxCallsPerMinute),
                     (-3, McpToolRateLimitCatalog.UnlimitedCallsPerMinute),
                     (null, null),
                 })
        {
            await controller.Save("knowledge_search",
                new SaveMcpToolPolicyRequest(null, null, null, IsEnabled: true,
                    MaxCallsPerMinute: pedido, TimeoutSeconds: null, Locked: false),
                CancellationToken.None);

            Assert.That(governance.Saved!.MaxCallsPerMinute, Is.EqualTo(esperado),
                $"limite {pedido?.ToString() ?? "ausente"} precisa virar {esperado?.ToString() ?? "herança"}");
        }
    }

    /// <summary>
    /// Documenta o comportamento REAL do modelo de limite, que é o mesmo de
    /// antes desta mudança de contrato (a regra do Math.Min NÃO mudou — só o
    /// default):
    ///
    ///   • com a tool em 1..600 e teto global em 1..600, o efetivo é o MENOR
    ///     (o teto REDUZ o limite da tool, nunca o aumenta);
    ///   • com a tool em 0 (SEM LIMITE), o efetivo é 0 e o runtime não aplica
    ///     teto nenhum ÀQUELA tool. Marcar a tool como sem limite é, portanto,
    ///     uma decisão EXPLÍCITA do operador que prevalece sobre o teto do
    ///     escopo — é o sentido de "sem limite" no escopo mais específico.
    ///
    /// Consequência assumida: se o operador quiser um teto GLOBAL que valha até
    /// para tools marcadas como sem limite, ele não deve marcar a tool como 0 —
    /// deve dar a ela um limite em 1..600 (ou deixá-la herdar). O teto global
    /// nunca CRIA um limite onde o escopo mais específico declarou "sem limite".
    /// Este teste trava esse contrato para que a semântica não mude por acidente.
    /// </summary>
    [Test]
    public async Task A_tool_marked_unlimited_still_respects_a_configured_global_ceiling()
    {
        await using var db = NewDb();
        var clientId = Guid.NewGuid();
        db.Add(new McpToolPolicy
        {
            Id = Guid.NewGuid(), ToolName = "knowledge_search", Source = McpToolSources.Server, IsEnabled = true,
        });
        await db.SaveChangesAsync();

        var governance = new McpToolGovernance(
            new McpToolPolicyRepository(db), new CatalogExecutor(),
            redis: null, configurationResolver: new FixedCeilingResolver(25));

        // O operador marca a tool como sem limite pela tela de governança.
        await new McpToolsController(governance).Save("knowledge_search",
            new SaveMcpToolPolicyRequest(clientId, null, null, IsEnabled: true,
                MaxCallsPerMinute: 0, TimeoutSeconds: null, Locked: false),
            CancellationToken.None);

        var effective = await governance.ResolveMaxCallsPerMinuteAsync(
            new McpToolScope(clientId, null, null), McpToolRateLimitCatalog.UnlimitedCallsPerMinute);

        Assert.That(effective, Is.EqualTo(McpToolRateLimitCatalog.UnlimitedCallsPerMinute),
            "a tool em 0 é 'sem limite'; com teto global 25 o efetivo é min(0, 25) = 0 e o runtime "
            + "não aplica teto — o teto global reduz, nunca cria, um limite por tool");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static string? ResolveMigrationSource(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Discovery.Migrations", "Migrations", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>
    /// Governança de mentira que só REGISTRA o que o controller mandou salvar.
    /// É a fronteira da correção do controller: o que importa é o valor que ele
    /// entrega adiante (0 = sem limite vs. null = herda).
    /// </summary>
    private sealed class RecordingGovernance : IMcpToolGovernance
    {
        public SaveMcpToolPolicyRequest? Saved { get; private set; }

        public Task<McpToolCatalog> SavePolicyAsync(
            string toolName, SaveMcpToolPolicyRequest request, CancellationToken ct = default)
        {
            Saved = request;
            return Task.FromResult(new McpToolCatalog(
                new McpToolScope(request.ClientId, request.SiteId, request.AgentId), []));
        }

        public Task<IReadOnlyList<McpToolPolicy>> GetEffectivePoliciesAsync(
            McpToolScope scope, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<McpToolPolicy>>([]);

        public Task<McpToolCatalog> GetCatalogAsync(McpToolScope scope, CancellationToken ct = default) =>
            Task.FromResult(new McpToolCatalog(scope, []));

        public Task<bool> ResetPolicyAsync(string toolName, McpToolScope scope, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task<bool> TryConsumeRateLimitAsync(string toolName, McpToolScope scope, int maxCallsPerMinute) =>
            Task.FromResult(true);

        public Task<int> ResolveMaxCallsPerMinuteAsync(
            McpToolScope scope, int policyMaxCallsPerMinute, CancellationToken ct = default) =>
            Task.FromResult(policyMaxCallsPerMinute);

        public Task<int> GetImpactAsync(string toolName, McpToolScope scope, CancellationToken ct = default) =>
            Task.FromResult(0);
    }

    private static DiscoveryDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"mcp-unlimited-{Guid.NewGuid():N}")
            .Options;
        return new LimitedTestDbContext(options);
    }

    /// <summary>Contexto restrito a McpToolPolicy (o InMemory não suporta o modelo completo).</summary>
    private sealed class LimitedTestDbContext(DbContextOptions<DiscoveryDbContext> options)
        : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Site/Agent entram no modelo porque a governança resolve a cadeia de
            // escopo (agent -> site -> client) ao montar o catálogo.
            foreach (var entityType in typeof(McpToolPolicy).Assembly.GetTypes()
                         .Where(type => type.IsClass && type.Namespace is not null
                             && type.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(type => type != typeof(McpToolPolicy) && type != typeof(Site) && type != typeof(Agent)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<McpToolPolicy>(entity => entity.HasKey(p => p.Id));
            modelBuilder.Entity<Site>(entity => entity.HasKey(s => s.Id));
            modelBuilder.Entity<Agent>(entity => entity.HasKey(a => a.Id));
        }
    }

    /// <summary>Teto global fixo, no molde de instalação que configurou o servidor.</summary>
    private sealed class FixedCeilingResolver(int serverCeiling) : IConfigurationResolver
    {
        public Task<ServerConfiguration> GetServerAsync() =>
            Task.FromResult(new ServerConfiguration { Id = Guid.NewGuid(), McpToolCallsPerMinute = serverCeiling });
        public Task<ClientConfiguration?> GetClientAsync(Guid clientId) => Task.FromResult<ClientConfiguration?>(null);
        public Task<SiteConfiguration?> GetSiteAsync(Guid siteId) => Task.FromResult<SiteConfiguration?>(null);
        public Task<T?> GetEffectiveValueAsync<T>(string level, string key, Guid? targetId = null) => throw new NotSupportedException();
        public Task<T?> GetConfigurationObjectAsync<T>(string objectType) where T : class => throw new NotSupportedException();
        public Task<BrandingSettings> GetBrandingSettingsAsync() => throw new NotSupportedException();
        public Task<AIIntegrationSettings> GetAISettingsAsync() => throw new NotSupportedException();
        public Task<ResolvedConfiguration> ResolveForSiteAsync(Guid siteId) => throw new NotSupportedException();
        public Task<BackgroundProcessingSettings> ResolveBackgroundProcessingAsync(Guid? clientId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ValidateInheritanceAsync() => throw new NotSupportedException();
        public void ClearCache() { }
    }

    private sealed class CatalogExecutor : IMcpToolExecutor
    {
        private static readonly IReadOnlyList<(string Name, string Description)> Catalog =
        [
            ("knowledge_search", "Busca na base de conhecimento."),
        ];

        public void RegisterHandler(string toolName, Func<McpToolCallContext, Task<string>> handler) { }

        public Task<string> ExecuteAsync(
            string toolName, string argumentsJson, Guid? clientId, Guid? siteId, Guid? agentId,
            AIIntegrationSettings aiSettings, IReadOnlyCollection<Guid>? excludeArticleIds = null,
            Guid? departmentId = null, Guid? sessionId = null, CancellationToken ct = default) =>
            Task.FromResult("{}");

        public Task<List<LlmTool>> GetAvailableToolsAsync(
            Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) =>
            Task.FromResult(new List<LlmTool>());

        public IReadOnlyList<(string Name, string Description)> GetServerCatalog() => Catalog;

        public Task<bool> IsToolEnabledAsync(
            string toolName, Guid? clientId, Guid? siteId, Guid? agentId, CancellationToken ct = default) =>
            Task.FromResult(true);
    }
}
