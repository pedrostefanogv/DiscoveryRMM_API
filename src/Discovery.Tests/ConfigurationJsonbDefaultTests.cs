using System.Text.Json;
using Discovery.Core.Entities;

namespace Discovery.Tests;

/// <summary>
/// Regressão do 500 no PRIMEIRO salvamento de configuração de Cliente/Site.
///
/// Contexto do defeito (produção, 2026-12-04): o PATCH de configuração de um
/// cliente/site que ainda NÃO tinha linha caía no caminho de CREATE, e o EF
/// gravava TODAS as colunas da entidade. Três colunas <c>jsonb</c> tinham
/// default <c>string.Empty</c> na entidade — e <c>""</c> NÃO é JSON válido.
/// O Postgres recusava o INSERT:
///
///   Npgsql.PostgresException 22P02: invalid input syntax for type json
///     at SiteConfigurationRepository.CreateAsync(...)
///     at ConfigurationService.PatchSiteAsync(...)
///
/// O operador via HTTP 500 ("Erro interno do servidor") ao salvar QUALQUER
/// campo pela primeira vez no escopo — não só a política de proxy. O escopo
/// Global escapava porque a linha do servidor já existia (caminho de UPDATE).
///
/// Estes testes NÃO dependem do Postgres: verificam a invariante que o banco
/// exige — todo default de campo persistido em <c>jsonb</c> precisa ser JSON
/// válido ou null. É exatamente o que teria pegado o bug antes do deploy.
/// </summary>
public class ConfigurationJsonbDefaultTests
{
    /// <summary>
    /// Campos das configurações persistidos em coluna <c>jsonb</c> (ver
    /// DiscoveryDbContext.Configurations.cs). Se um campo novo entrar nessa
    /// lista, inclua-o aqui: é o ponto único onde a invariante é checada.
    /// </summary>
    private static readonly string[] JsonbBackedFields =
    [
        nameof(ServerConfiguration.AutoTicketPolicyJson),
        nameof(ServerConfiguration.MaintenanceWindowJson),
        nameof(ServerConfiguration.McpToolPolicyJson),
        nameof(ServerConfiguration.EmailSettingsJson),
        nameof(ServerConfiguration.SensorsSettingsJson),
        nameof(ServerConfiguration.TicketAttachmentSettingsJson),
        nameof(ServerConfiguration.BackgroundProcessingSettingsJson),
        nameof(ClientConfiguration.AutoTicketPolicyJson),
        nameof(ClientConfiguration.MaintenanceWindowJson),
        nameof(ClientConfiguration.McpToolPolicyJson),
        nameof(ClientConfiguration.EmailSettingsJson),
        nameof(ClientConfiguration.BackgroundProcessingSettingsJson),
        nameof(SiteConfiguration.AutoTicketPolicyJson),
        nameof(SiteConfiguration.MaintenanceWindowJson),
        nameof(SiteConfiguration.McpToolPolicyJson),
        nameof(SiteConfiguration.EmailSettingsJson),
    ];

    private static object[] FreshInstances() =>
    [
        new ServerConfiguration(),
        new ClientConfiguration(),
        new SiteConfiguration(),
    ];

    [Test]
    public void Nenhum_campo_jsonb_nasce_com_string_vazia()
    {
        // A string vazia é o caso que QUEBRA o INSERT: jsonb rejeita "" com 22P02.
        // (null é aceito — significa "não definido/herda".)
        Assert.Multiple(() =>
        {
            foreach (var instance in FreshInstances())
            {
                var type = instance.GetType();
                foreach (var field in JsonbBackedFields)
                {
                    var prop = type.GetProperty(field);
                    if (prop is null)
                        continue; // o campo não existe neste nível (ex.: Sensors só no Server)

                    var value = prop.GetValue(instance) as string;

                    Assert.That(value, Is.Not.EqualTo(string.Empty),
                        $"{type.Name}.{field} nasce com string vazia; a coluna é jsonb e \"\" " +
                        "não é JSON válido — o INSERT da primeira configuração do escopo falha com 22P02.");
                }
            }
        });
    }

    [Test]
    public void Todo_default_nao_nulo_de_campo_jsonb_e_json_valido()
    {
        // Garante a invariante completa: além de não ser vazio, o default precisa
        // DESSERIALIZAR. Um default como "{oops" quebraria o INSERT igualmente.
        Assert.Multiple(() =>
        {
            foreach (var instance in FreshInstances())
            {
                var type = instance.GetType();
                foreach (var field in JsonbBackedFields)
                {
                    var prop = type.GetProperty(field);
                    if (prop is null)
                        continue;

                    if (prop.GetValue(instance) is not string value || string.IsNullOrEmpty(value))
                        continue; // null/vazio já coberto pelo teste acima

                    Assert.DoesNotThrow(() => JsonDocument.Parse(value),
                        $"{type.Name}.{field} tem default que não é JSON válido: {value}");
                }
            }
        });
    }

    [Test]
    public void Campos_jsonb_que_herdam_nascem_nulos()
    {
        // Contrato de herança: null = "este nível não define nada". Nascer com ""
        // (ou com um objeto vazio) faria o escopo PARECER configurado e sobrescrever
        // o nível superior em silêncio.
        Assert.Multiple(() =>
        {
            Assert.That(new ClientConfiguration().AutoTicketPolicyJson, Is.Null);
            Assert.That(new ClientConfiguration().MaintenanceWindowJson, Is.Null);
            Assert.That(new ClientConfiguration().McpToolPolicyJson, Is.Null);

            Assert.That(new SiteConfiguration().AutoTicketPolicyJson, Is.Null);
            Assert.That(new SiteConfiguration().MaintenanceWindowJson, Is.Null);
            Assert.That(new SiteConfiguration().McpToolPolicyJson, Is.Null);
        });
    }

    [Test]
    public void Campos_jsonb_com_default_real_continuam_validos()
    {
        // Guarda contra a correção "ampla demais": os campos do servidor que JÁ
        // nasciam com "{}" são válidos e NÃO devem virar null — o servidor precisa
        // de um objeto concreto para o merge de herança.
        Assert.Multiple(() =>
        {
            Assert.That(new ServerConfiguration().EmailSettingsJson, Is.EqualTo("{}"));
            Assert.That(new ServerConfiguration().SensorsSettingsJson, Is.EqualTo("{}"));
            Assert.That(new ServerConfiguration().TicketAttachmentSettingsJson, Is.EqualTo("{}"));
            Assert.That(new ServerConfiguration().BackgroundProcessingSettingsJson, Is.EqualTo("{}"));
        });
    }
}
