using System.Text.Json;
using Discovery.Core.Entities;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Tests;

/// <summary>
/// Regressão do 500 (22P02) no salvamento de configuração.
///
/// O banco recusa <c>""</c> em coluna <c>jsonb</c> ("invalid input syntax for
/// type json"). A correção dos DEFAULTS das entidades fechou o caminho que a
/// própria API percorria; estes testes cobrem o caminho de quem MANDA "" ou um
/// JSON malformado explicitamente no PATCH/PUT, que antes virava o mesmo 500
/// genérico sem dizer qual campo estava errado.
/// </summary>
public class ConfigurationJsonbGuardTests
{
    /// <summary>
    /// Espelha a lista do ConfigurationService. Um campo novo em coluna jsonb
    /// precisa entrar aqui para ser coberto pelo guard.
    /// </summary>
    private static readonly (string Field, object Config)[] Cases =
    [
        (nameof(ServerConfiguration.AutoTicketPolicyJson), new ServerConfiguration()),
        (nameof(ServerConfiguration.MaintenanceWindowJson), new ServerConfiguration()),
        (nameof(ServerConfiguration.McpToolPolicyJson), new ServerConfiguration()),
        (nameof(ServerConfiguration.EmailSettingsJson), new ServerConfiguration()),
        (nameof(ServerConfiguration.BackgroundProcessingSettingsJson), new ServerConfiguration()),
        (nameof(ServerConfiguration.SensorsSettingsJson), new ServerConfiguration()),
        (nameof(ServerConfiguration.TicketAttachmentSettingsJson), new ServerConfiguration()),
        (nameof(ServerConfiguration.TicketEmailSettingsJson), new ServerConfiguration()),
        (nameof(ServerConfiguration.EmailInboundSettingsJson), new ServerConfiguration()),
        (nameof(ClientConfiguration.AutoTicketPolicyJson), new ClientConfiguration()),
        (nameof(ClientConfiguration.MaintenanceWindowJson), new ClientConfiguration()),
        (nameof(ClientConfiguration.McpToolPolicyJson), new ClientConfiguration()),
        (nameof(ClientConfiguration.EmailSettingsJson), new ClientConfiguration()),
        (nameof(ClientConfiguration.BackgroundProcessingSettingsJson), new ClientConfiguration()),
        (nameof(ClientConfiguration.TicketEmailSettingsJson), new ClientConfiguration()),
        (nameof(ClientConfiguration.EmailInboundSettingsJson), new ClientConfiguration()),
        (nameof(SiteConfiguration.AutoTicketPolicyJson), new SiteConfiguration()),
        (nameof(SiteConfiguration.MaintenanceWindowJson), new SiteConfiguration()),
        (nameof(SiteConfiguration.McpToolPolicyJson), new SiteConfiguration()),
        (nameof(SiteConfiguration.EmailSettingsJson), new SiteConfiguration()),
        (nameof(SiteConfiguration.TicketEmailSettingsJson), new SiteConfiguration()),
        (nameof(SiteConfiguration.EmailInboundSettingsJson), new SiteConfiguration()),
    ];

    private static void Set(object config, string field, string? value)
        => config.GetType().GetProperty(field)!.SetValue(config, value);

    private static string? Get(object config, string field)
        => config.GetType().GetProperty(field)!.GetValue(config) as string;

    [Test]
    public void String_vazia_e_normalizada_para_null()
    {
        // "" e null significam a MESMA coisa ("herda") — converter evita o 22P02
        // sem perder informação.
        Assert.Multiple(() =>
        {
            foreach (var (field, prototype) in Cases)
            {
                var config = prototype.GetType().GetConstructor(Type.EmptyTypes)!.Invoke(null);
                Set(config, field, "");
                ConfigurationService.NormalizeAndValidateJsonbFields(config);

                Assert.That(Get(config, field), Is.Null,
                    $"{config.GetType().Name}.{field}: \"\" deveria virar null antes do INSERT");
            }
        });
    }

    [Test]
    public void Espacos_em_branco_tambem_sao_normalizados()
    {
        Assert.Multiple(() =>
        {
            foreach (var (field, prototype) in Cases)
            {
                var config = prototype.GetType().GetConstructor(Type.EmptyTypes)!.Invoke(null);
                Set(config, field, "   ");
                ConfigurationService.NormalizeAndValidateJsonbFields(config);

                Assert.That(Get(config, field), Is.Null, $"{field} com espaços deveria virar null");
            }
        });
    }

    [Test]
    public void Json_valido_e_preservado_sem_alteracao()
    {
        const string json = "{\"enabled\":true,\"startUtc\":\"03:00\"}";

        Assert.Multiple(() =>
        {
            foreach (var (field, prototype) in Cases)
            {
                var config = prototype.GetType().GetConstructor(Type.EmptyTypes)!.Invoke(null);
                Set(config, field, json);
                ConfigurationService.NormalizeAndValidateJsonbFields(config);

                Assert.That(Get(config, field), Is.EqualTo(json),
                    $"{field}: JSON válido não pode ser alterado pelo guard");
            }
        });
    }

    [Test]
    public void Json_malformado_e_recusado_com_o_nome_do_campo()
    {
        // Antes: o banco devolvia 22P02 e o operador via "Erro interno do
        // servidor". Agora vira ArgumentException (400) dizendo QUAL campo.
        Assert.Multiple(() =>
        {
            foreach (var (field, prototype) in Cases)
            {
                var config = prototype.GetType().GetConstructor(Type.EmptyTypes)!.Invoke(null);
                Set(config, field, "{enabled: ");

                var ex = Assert.Throws<ArgumentException>(
                    () => ConfigurationService.NormalizeAndValidateJsonbFields(config));

                Assert.That(ex!.Message, Does.Contain(field),
                    "a mensagem precisa nomear o campo para o operador corrigir");
            }
        });
    }

    [Test]
    public void Null_permanece_null()
    {
        Assert.Multiple(() =>
        {
            foreach (var (field, prototype) in Cases)
            {
                var config = prototype.GetType().GetConstructor(Type.EmptyTypes)!.Invoke(null);
                Set(config, field, null);
                ConfigurationService.NormalizeAndValidateJsonbFields(config);

                Assert.That(Get(config, field), Is.Null, $"{field}: null deve continuar null");
            }
        });
    }

    [Test]
    public void Normalizacao_nao_afeta_campo_de_outro_tipo()
    {
        // Guarda contra efeito colateral: o helper só toca os campos jsonb
        // listados. Uma propriedade string comum não pode ser zerada.
        var server = new ServerConfiguration
        {
            NatsServerHostInternal = "",
            ObjectStorageBucketName = ""
        };

        ConfigurationService.NormalizeAndValidateJsonbFields(server);

        Assert.Multiple(() =>
        {
            Assert.That(server.NatsServerHostInternal, Is.EqualTo(""));
            Assert.That(server.ObjectStorageBucketName, Is.EqualTo(""));
        });
    }

    [Test]
    public void Lista_do_guard_cobre_exatamente_os_campos_esperados()
    {
        // O guard só protege o que está na lista. Se um campo jsonb novo for
        // adicionado às entidades e esquecido aqui, ele volta a estourar 22P02
        // em produção — este teste falha para avisar.
        var expected = Cases.Select(c => c.Field).ToHashSet(StringComparer.Ordinal);

        Assert.That(
            ConfigurationService.JsonbHereditaryFields.ToHashSet(StringComparer.Ordinal),
            Is.EquivalentTo(expected),
            "a lista do guard e a dos testes precisam continuar idênticas");
    }

    [Test]
    public void Lista_cobre_todas_as_colunas_jsonb_declaradas_no_mapeamento()
    {
        // A fonte de verdade é o mapeamento do EF em
        // DiscoveryDbContext.Configurations.cs: toda propriedade mapeada com
        // HasColumnType("jsonb") precisa estar no guard, senão ela volta a
        // estourar 22P02 quando alguém mandar "" naquele campo.
        //
        // Lê o ARQUIVO de mapeamento em vez de construir o modelo: o provider
        // InMemory do EF não consegue materializar o modelo (há coluna pgvector
        // 'Vector'), e o que importa aqui é a declaração, não o runtime.
        var mappingPath = LocateMappingFile();
        var mapping = File.ReadAllText(mappingPath);

        var declared = System.Text.RegularExpressions.Regex
            .Matches(mapping, @"config\s*=>\s*config\.(\w+)\)[^;]*?HasColumnType\(""jsonb""\)")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.That(declared, Is.Not.Empty,
            "não foi possível extrair os campos jsonb de " + mappingPath);

        // Exceções conhecidas: o modelo do EF marca estes como jsonb, mas a
        // coluna REAL no Postgres é text (a migration não os converteu). Como
        // text aceita "", eles não pertencem à classe do 22P02 — e ambos ainda
        // nascem com "{}" (JSON válido). Ficam de fora do guard de propósito.
        string[] mappedAsJsonbButTextInDatabase =
        [
            nameof(ServerConfiguration.ReportingSettingsJson),
            nameof(ServerConfiguration.RetentionSettingsJson),
        ];

        var missing = declared
            .Where(name => !ConfigurationService.JsonbHereditaryFields.Contains(name, StringComparer.Ordinal))
            .Where(name => !mappedAsJsonbButTextInDatabase.Contains(name, StringComparer.Ordinal))
            .ToArray();

        Assert.That(missing, Is.Empty,
            "campos jsonb fora do guard voltam a estourar 22P02: " + string.Join(", ", missing));

        // Guarda da própria exceção: se algum dia a coluna virar jsonb de fato,
        // este teste avisa que a exceção deixou de ser válida.
        Assert.That(ConfigurationService.JsonbHereditaryFields,
            Has.None.EqualTo(nameof(ServerConfiguration.ReportingSettingsJson)),
            "ReportingSettingsJson só pode ficar fora do guard enquanto a coluna for text");
    }

    /// <summary>Sobe a partir do diretório de teste até achar o mapeamento do DbContext.</summary>
    private static string LocateMappingFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName, "src", "Discovery.Infrastructure", "Data", "Entities",
                "DiscoveryDbContext.Configurations.cs");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException("DiscoveryDbContext.Configurations.cs não encontrado.");
    }
}
