using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// Adiciona as colunas do subsistema de envio de e-mail (SMTP) em
/// <c>server_configurations</c>, <c>client_configurations</c> e
/// <c>site_configurations</c>.
///
/// Desenho: a configuração é um BLOB JSON herdável Servidor → Cliente → Site
/// (mesmo molde de <c>background_processing_settings_json</c>), mas os campos
/// ESCALARES que controlam comportamento (kill switch, modo de teste, rate
/// limit...) têm coluna própria. O motivo é o mesmo do resto do produto: só o
/// que é coluna aparece para o console de locks/herança e para o
/// ConfigurationPatchValidator, que rejeita chave sem propriedade correspondente.
///
/// Segredos ficam FORA do JSONB, em colunas <c>*_encrypted</c>: o GET de
/// configuração projeta a entidade inteira para o browser e o export/import
/// copia o blob como está — qualquer segredo dentro do JSON vazaria pelos dois
/// caminhos (e em qualquer log de blob).
///
/// Nullability: no SERVIDOR as colunas escalares são NOT NULL com default (ele é
/// a base da herança); em CLIENTE/SITE são NULLABLE, porque NULL é o que
/// significa "herda do nível acima". As três colunas de credencial são NULLABLE
/// em todos os níveis (não ter segredo é o estado normal).
/// </summary>
[Migration(20270130_309)]
public class M309_AddEmailSettings : Migration
{
    private static readonly string[] ScalarColumns =
    [
        "email_enabled",
        "email_settings_json",
        "email_test_mode_enabled",
        "email_test_recipients",
        "email_default_from_address",
        "email_rate_limit_per_minute",
        "email_allow_insecure_transport",
    ];

    private static readonly string[] SecretColumns =
    [
        "email_username_encrypted",
        "email_password_encrypted",
        "email_api_token_encrypted",
    ];

    public override void Up()
    {
        AddServerColumns();
        AddInheritableColumns("client_configurations");
        AddInheritableColumns("site_configurations");
    }

    public override void Down()
    {
        RemoveColumns("server_configurations");
        RemoveColumns("client_configurations");
        RemoveColumns("site_configurations");
    }

    /// <summary>Servidor: escalares NOT NULL com default; segredos opcionais.</summary>
    private void AddServerColumns()
    {
        const string table = "server_configurations";
        if (!Schema.Table(table).Exists())
            return;

        if (!Schema.Table(table).Column("email_enabled").Exists())
            Alter.Table(table).AddColumn("email_enabled").AsBoolean().NotNullable().WithDefaultValue(false);

        // jsonb e não text: permite consultar/validar o blob no banco e segue o
        // padrão das demais colunas de configuração em JSON.
        if (!Schema.Table(table).Column("email_settings_json").Exists())
            Alter.Table(table).AddColumn("email_settings_json").AsCustom("jsonb").NotNullable().WithDefaultValue("'{}'");

        // Nasce LIGADO de propósito (decisão de produto): com o modo de teste
        // ligado, nenhum e-mail sai para um cliente real até alguém desligá-lo
        // conscientemente.
        if (!Schema.Table(table).Column("email_test_mode_enabled").Exists())
            Alter.Table(table).AddColumn("email_test_mode_enabled").AsBoolean().NotNullable().WithDefaultValue(true);

        if (!Schema.Table(table).Column("email_test_recipients").Exists())
            Alter.Table(table).AddColumn("email_test_recipients").AsString(2000).NotNullable().WithDefaultValue(string.Empty);

        if (!Schema.Table(table).Column("email_default_from_address").Exists())
            Alter.Table(table).AddColumn("email_default_from_address").AsString(320).NotNullable().WithDefaultValue(string.Empty);

        if (!Schema.Table(table).Column("email_rate_limit_per_minute").Exists())
            Alter.Table(table).AddColumn("email_rate_limit_per_minute").AsInt32().NotNullable().WithDefaultValue(30);

        if (!Schema.Table(table).Column("email_allow_insecure_transport").Exists())
            Alter.Table(table).AddColumn("email_allow_insecure_transport").AsBoolean().NotNullable().WithDefaultValue(false);

        AddSecretColumns(table);
    }

    /// <summary>Cliente/Site: tudo NULLABLE — NULL é o que significa "herda".</summary>
    private void AddInheritableColumns(string table)
    {
        if (!Schema.Table(table).Exists())
            return;

        if (!Schema.Table(table).Column("email_enabled").Exists())
            Alter.Table(table).AddColumn("email_enabled").AsBoolean().Nullable();

        if (!Schema.Table(table).Column("email_settings_json").Exists())
            Alter.Table(table).AddColumn("email_settings_json").AsCustom("jsonb").Nullable();

        if (!Schema.Table(table).Column("email_test_mode_enabled").Exists())
            Alter.Table(table).AddColumn("email_test_mode_enabled").AsBoolean().Nullable();

        if (!Schema.Table(table).Column("email_test_recipients").Exists())
            Alter.Table(table).AddColumn("email_test_recipients").AsString(2000).Nullable();

        if (!Schema.Table(table).Column("email_default_from_address").Exists())
            Alter.Table(table).AddColumn("email_default_from_address").AsString(320).Nullable();

        if (!Schema.Table(table).Column("email_rate_limit_per_minute").Exists())
            Alter.Table(table).AddColumn("email_rate_limit_per_minute").AsInt32().Nullable();

        if (!Schema.Table(table).Column("email_allow_insecure_transport").Exists())
            Alter.Table(table).AddColumn("email_allow_insecure_transport").AsBoolean().Nullable();

        AddSecretColumns(table);
    }

    /// <summary>Segredos cifrados (ISecretProtector): opcionais em todos os níveis.</summary>
    private void AddSecretColumns(string table)
    {
        foreach (var column in SecretColumns)
        {
            if (!Schema.Table(table).Column(column).Exists())
                Alter.Table(table).AddColumn(column).AsCustom("text").Nullable();
        }
    }

    /// <summary>
    /// Remove na ordem inversa da criação. Checa .Exists() antes de cada DROP
    /// pelo mesmo motivo do Up(): a migração precisa rodar sobre bancos que já
    /// têm (ou já não têm) parte das colunas.
    /// </summary>
    private void RemoveColumns(string table)
    {
        if (!Schema.Table(table).Exists())
            return;

        foreach (var column in SecretColumns)
        {
            if (Schema.Table(table).Column(column).Exists())
                Delete.Column(column).FromTable(table);
        }

        foreach (var column in ScalarColumns)
        {
            if (Schema.Table(table).Column(column).Exists())
                Delete.Column(column).FromTable(table);
        }
    }
}
