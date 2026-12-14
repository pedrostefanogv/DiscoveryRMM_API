using Discovery.Core.ValueObjects;

namespace Discovery.Tests;

/// <summary>
/// Contrato do BLOB de e-mail (M2): merge campo a campo na herança
/// Servidor → Cliente → Site, normalização de faixas e as regras de validação
/// que a tela usa para reprovar configuração insegura.
///
/// Os casos aqui são o CONTRATO congelado em
/// docs_planejamento/PLANO_EMAIL_SMTP_CONTRATO.md (seções 2 e 7): se algum
/// destes testes quebrar, o time inteiro precisa ser avisado antes do merge,
/// porque M3/M4/M5 dependem destas assinaturas e desta semântica.
/// </summary>
public class EmailSettingsMergerTests
{
    // ── Merge campo a campo ────────────────────────────────────────────────

    [Test]
    public void Merge_site_sobrescreve_somente_o_host()
    {
        var servidor = new EmailSettings
        {
            Enabled = true,
            Host = "smtp.empresa.com.br",
            Port = 587,
            Username = "alertas",
            Password = "segredo",
            FromAddress = "alertas@empresa.com.br",
            TimeoutSeconds = 45,
        };

        var site = new EmailSettingsOverride { Host = "smtp.filial.com.br" };

        var efetivo = EmailSettingsMerger.Merge(servidor, site);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Host, Is.EqualTo("smtp.filial.com.br"), "o site manda no host");
            // Tudo o resto tem que continuar vindo do servidor — é exatamente
            // isso que faz o override ser "campo a campo" e não "substitui tudo".
            Assert.That(efetivo.Port, Is.EqualTo(587));
            Assert.That(efetivo.Username, Is.EqualTo("alertas"));
            Assert.That(efetivo.Password, Is.EqualTo("segredo"));
            Assert.That(efetivo.FromAddress, Is.EqualTo("alertas@empresa.com.br"));
            Assert.That(efetivo.TimeoutSeconds, Is.EqualTo(45));
            Assert.That(efetivo.Enabled, Is.True);
        });
    }

    [Test]
    public void Merge_override_vazio_herda_tudo_do_servidor()
    {
        var servidor = new EmailSettings
        {
            Enabled = true,
            Host = "smtp.empresa.com.br",
            Port = 465,
            Security = EmailTransportSecurity.SslOnConnect,
            Username = "alertas",
            FromAddress = "alertas@empresa.com.br",
        };

        var efetivo = EmailSettingsMerger.Merge(servidor, new EmailSettingsOverride());

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Host, Is.EqualTo("smtp.empresa.com.br"));
            Assert.That(efetivo.Port, Is.EqualTo(465));
            Assert.That(efetivo.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
            Assert.That(efetivo.Username, Is.EqualTo("alertas"));
            Assert.That(efetivo.Enabled, Is.True);
        });
    }

    [Test]
    public void Merge_cliente_herda_a_porta_quando_so_troca_o_host()
    {
        // Cenário do aceite: o CLIENTE sobrescreve só o host e a PORTA tem que
        // continuar a do servidor. Sem isso, o cliente cairia no default 587 e
        // um servidor em 465 passaria a falhar silenciosamente.
        var servidor = new EmailSettings { Host = "smtp.empresa.com.br", Port = 465 };
        var cliente = new EmailSettingsOverride { Host = "smtp.cliente.com.br" };

        var efetivo = EmailSettingsMerger.Merge(servidor, cliente);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Host, Is.EqualTo("smtp.cliente.com.br"));
            Assert.That(efetivo.Port, Is.EqualTo(465), "porta veio do servidor");
            Assert.That(efetivo.Security, Is.EqualTo(EmailTransportSecurity.Auto));
        });
    }

    [Test]
    public void Merge_string_vazia_ou_so_espacos_herda()
    {
        // Campo em branco no console é "não informei", não "apague o de cima".
        var servidor = new EmailSettings
        {
            Host = "smtp.empresa.com.br",
            Username = "alertas",
            FromAddress = "alertas@empresa.com.br",
            FromName = "Alertas RMM",
        };

        var cliente = new EmailSettingsOverride
        {
            Host = "   ",
            Username = string.Empty,
            FromAddress = "",
            FromName = "  ",
        };

        var efetivo = EmailSettingsMerger.Merge(servidor, cliente);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Host, Is.EqualTo("smtp.empresa.com.br"));
            Assert.That(efetivo.Username, Is.EqualTo("alertas"));
            Assert.That(efetivo.FromAddress, Is.EqualTo("alertas@empresa.com.br"));
            Assert.That(efetivo.FromName, Is.EqualTo("Alertas RMM"));
        });
    }

    [Test]
    public void Merge_enabled_false_explicito_sobrepoe_true_de_baixo()
    {
        // O caso que justifica o bool? no override: com bool puro, "false" seria
        // indistinguível de "não informado" e desligar num site seria impossível.
        var servidor = new EmailSettings { Enabled = true, Host = "smtp.empresa.com.br" };
        var site = new EmailSettingsOverride { Enabled = false };

        var efetivo = EmailSettingsMerger.Merge(servidor, site);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Enabled, Is.False, "desligado no site sobrepõe ligado no servidor");
            Assert.That(efetivo.Host, Is.EqualTo("smtp.empresa.com.br"), "mas o resto continua herdado");
        });
    }

    [Test]
    public void Merge_enabled_null_herda_o_valor_de_baixo()
    {
        var servidor = new EmailSettings { Enabled = true };

        var efetivo = EmailSettingsMerger.Merge(servidor, new EmailSettingsOverride { Enabled = null });

        Assert.That(efetivo.Enabled, Is.True);
    }

    [Test]
    public void Merge_porta_e_timeout_zerados_herdam()
    {
        var servidor = new EmailSettings { Port = 2525, TimeoutSeconds = 60 };
        var cliente = new EmailSettingsOverride { Port = 0, TimeoutSeconds = -1 };

        var efetivo = EmailSettingsMerger.Merge(servidor, cliente);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Port, Is.EqualTo(2525));
            Assert.That(efetivo.TimeoutSeconds, Is.EqualTo(60));
        });
    }

    [Test]
    public void Merge_seguranca_definida_no_override_vence()
    {
        var servidor = new EmailSettings { Port = 587, Security = EmailTransportSecurity.Auto };
        var site = new EmailSettingsOverride
        {
            Port = 465,
            Security = EmailTransportSecurity.SslOnConnect,
        };

        var efetivo = EmailSettingsMerger.Merge(servidor, site);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Port, Is.EqualTo(465));
            Assert.That(efetivo.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
        });
    }

    [Test]
    public void Merge_servidor_e_override_nulos_devolvem_defaults()
    {
        var efetivo = EmailSettingsMerger.Merge(null, (EmailSettingsOverride?)null);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Enabled, Is.False);
            Assert.That(efetivo.Host, Is.Null);
            Assert.That(efetivo.Port, Is.EqualTo(587));
            Assert.That(efetivo.Security, Is.EqualTo(EmailTransportSecurity.Auto));
            Assert.That(efetivo.TimeoutSeconds, Is.EqualTo(30));
        });
    }

    [Test]
    public void Merge_aceita_a_sobrecarga_com_EmailSettings()
    {
        // Sobrecarga mantida para os testes e para quem já tem o override
        // materializado como EmailSettings.
        var servidor = new EmailSettings { Host = "smtp.empresa.com.br", Port = 587 };
        var cliente = new EmailSettings { Host = "smtp.filial.com.br" };

        var efetivo = EmailSettingsMerger.Merge(servidor, cliente);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Host, Is.EqualTo("smtp.filial.com.br"));
            Assert.That(efetivo.Port, Is.EqualTo(587), "porta default do override = não informada, herda");
        });
    }

    // ── Normalização ───────────────────────────────────────────────────────

    [Test]
    public void Normalize_apara_host_e_minusculiza_o_dominio_do_remetente()
    {
        var efetivo = EmailSettingsMerger.Normalize(new EmailSettings
        {
            Host = "  SMTP.Empresa.COM.BR  ",
            FromAddress = "  Alertas@Empresa.COM.BR ",
        });

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Host, Is.EqualTo("smtp.empresa.com.br"));
            Assert.That(efetivo.FromAddress, Is.EqualTo("alertas@empresa.com.br"));
        });
    }

    [Test]
    public void Normalize_troca_porta_zerada_pelo_default_e_prende_a_faixa()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EmailSettingsMerger.Normalize(new EmailSettings { Port = 0 }).Port, Is.EqualTo(587));
            Assert.That(EmailSettingsMerger.Normalize(new EmailSettings { Port = 70000 }).Port, Is.EqualTo(65535));
            Assert.That(EmailSettingsMerger.Normalize(new EmailSettings { Port = -5 }).Port, Is.EqualTo(587));
        });
    }

    [Test]
    public void Normalize_prende_o_timeout_na_faixa_de_5_a_120()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EmailSettingsMerger.Normalize(new EmailSettings { TimeoutSeconds = 1 }).TimeoutSeconds, Is.EqualTo(5));
            Assert.That(EmailSettingsMerger.Normalize(new EmailSettings { TimeoutSeconds = 999 }).TimeoutSeconds, Is.EqualTo(120));
            Assert.That(EmailSettingsMerger.Normalize(new EmailSettings { TimeoutSeconds = 0 }).TimeoutSeconds, Is.EqualTo(30));
        });
    }

    [Test]
    public void Normalize_security_none_liga_allow_insecure_para_o_round_trip()
    {
        // Normalize apenas mantém o objeto coerente; reprovar é papel do validador.
        var efetivo = EmailSettingsMerger.Normalize(new EmailSettings
        {
            Host = "localhost",
            Security = EmailTransportSecurity.None,
        });

        Assert.That(efetivo.AllowInsecureTransport, Is.True);
    }

    [Test]
    public void Normalize_de_nulo_devolve_defaults()
    {
        var efetivo = EmailSettingsMerger.Normalize(null);

        Assert.Multiple(() =>
        {
            Assert.That(efetivo.Port, Is.EqualTo(587));
            Assert.That(efetivo.TimeoutSeconds, Is.EqualTo(30));
            Assert.That(efetivo.Enabled, Is.False);
        });
    }

    // ── DescribeTransport (texto da UI) ────────────────────────────────────

    [TestCase(587, EmailTransportSecurity.StartTls, "STARTTLS obrigatório (587)")]
    [TestCase(465, EmailTransportSecurity.SslOnConnect, "SSL/TLS direto (465)")]
    [TestCase(587, EmailTransportSecurity.StartTlsWhenAvailable, "STARTTLS quando disponível (587)")]
    [TestCase(25, EmailTransportSecurity.None, "SEM TLS (inseguro, 25)")]
    public void DescribeTransport_texto_humano(int port, EmailTransportSecurity security, string esperado)
    {
        var texto = EmailSettingsMerger.DescribeTransport(new EmailSettings { Port = port, Security = security });

        Assert.That(texto, Is.EqualTo(esperado));
    }

    [Test]
    public void DescribeTransport_auto_resolve_pela_porta()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                EmailSettingsMerger.DescribeTransport(new EmailSettings { Port = 465, Security = EmailTransportSecurity.Auto }),
                Is.EqualTo("SSL/TLS direto (465)"));
            Assert.That(
                EmailSettingsMerger.DescribeTransport(new EmailSettings { Port = 587, Security = EmailTransportSecurity.Auto }),
                Is.EqualTo("Automático pelo servidor (587)"));
        });
    }

    // ── Validação ──────────────────────────────────────────────────────────

    [Test]
    public void Validate_reprova_enabled_sem_host()
    {
        var (isValid, errors) = EmailSettingsValidator.Validate(new EmailSettings { Enabled = true, Host = null });

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.False);
            Assert.That(errors, Has.Some.Contains("servidor SMTP"));
        });
    }

    [Test]
    public void Validate_reprova_porta_fora_da_faixa()
    {
        var (isValid, errors) = EmailSettingsValidator.Validate(new EmailSettings { Port = 70000 });

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.False);
            Assert.That(errors, Has.Some.Contains("Porta SMTP inválida"));
        });
    }

    [Test]
    public void Validate_reprova_usuario_sem_senha()
    {
        var (isValid, errors) = EmailSettingsValidator.Validate(new EmailSettings
        {
            Host = "smtp.empresa.com.br",
            Username = "alertas",
            Password = null,
        });

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.False);
            Assert.That(errors, Has.Some.Contains("sem a senha"));
        });
    }

    [Test]
    public void Validate_aceita_usuario_com_token_de_api_sem_senha()
    {
        // XOAUTH2 não usa senha: exigir senha aqui bloquearia OAuth2.
        var (isValid, _) = EmailSettingsValidator.Validate(new EmailSettings
        {
            Host = "smtp.gmail.com",
            Username = "alertas@empresa.com.br",
            ApiToken = "token",
        });

        Assert.That(isValid, Is.True);
    }

    [Test]
    public void Validate_security_none_sem_allow_insecure_reprova()
    {
        var (isValid, errors) = EmailSettingsValidator.Validate(new EmailSettings
        {
            Host = "127.0.0.1",
            Security = EmailTransportSecurity.None,
            AllowInsecureTransport = false,
        });

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.False);
            Assert.That(errors, Has.Some.Contains("Permitir transporte inseguro"));
        });
    }

    [Test]
    public void Validate_security_none_com_allow_insecure_mas_host_publico_reprova()
    {
        // A trava que impede o "só para testar aqui" de virar produção.
        var (isValid, errors) = EmailSettingsValidator.Validate(new EmailSettings
        {
            Host = "smtp.empresa.com.br",
            Security = EmailTransportSecurity.None,
            AllowInsecureTransport = true,
        });

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.False);
            Assert.That(errors, Has.Some.Contains("não é local"));
        });
    }

    [TestCase("localhost")]
    [TestCase("127.0.0.1")]
    [TestCase("::1")]
    [TestCase("mail.servidor.local")]
    [TestCase("192.168.1.50")]
    [TestCase("10.0.0.7")]
    [TestCase("172.16.5.4")]
    public void Validate_aceita_security_none_em_host_local(string host)
    {
        var (isValid, errors) = EmailSettingsValidator.Validate(new EmailSettings
        {
            Host = host,
            Security = EmailTransportSecurity.None,
            AllowInsecureTransport = true,
        });

        Assert.That(isValid, Is.True, $"host local '{host}' deveria ser aceito; erros: {string.Join(" | ", errors)}");
    }

    [TestCase("smtp.empresa.com.br")]
    [TestCase("8.8.8.8")]
    [TestCase("172.32.0.1")]
    public void IsLocalOrPrivateHost_reprova_host_publico(string host)
    {
        Assert.That(EmailSettingsValidator.IsLocalOrPrivateHost(host), Is.False);
    }

    [Test]
    public void Validate_reprova_from_address_invalido()
    {
        var (isValid, errors) = EmailSettingsValidator.Validate(new EmailSettings
        {
            Host = "smtp.empresa.com.br",
            FromAddress = "isso-nao-e-email",
        });

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.False);
            Assert.That(errors, Has.Some.Contains("remetente"));
        });
    }

    [Test]
    public void Validate_aceita_from_address_ausente()
    {
        // FromAddress é opcional: ausente não é erro (o default vem do campo escalar).
        var (isValid, _) = EmailSettingsValidator.Validate(new EmailSettings { Host = "smtp.empresa.com.br" });

        Assert.That(isValid, Is.True);
    }

    [Test]
    public void Validate_reprova_timeout_fora_da_faixa()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EmailSettingsValidator.Validate(new EmailSettings { TimeoutSeconds = 1 }).IsValid, Is.False);
            Assert.That(EmailSettingsValidator.Validate(new EmailSettings { TimeoutSeconds = 300 }).IsValid, Is.False);
            Assert.That(EmailSettingsValidator.Validate(new EmailSettings { TimeoutSeconds = 5 }).IsValid, Is.True);
            Assert.That(EmailSettingsValidator.Validate(new EmailSettings { TimeoutSeconds = 120 }).IsValid, Is.True);
        });
    }

    [Test]
    public void Validate_reprova_porta_465_com_starttls()
    {
        var (isValid, errors) = EmailSettingsValidator.Validate(new EmailSettings
        {
            Host = "smtp.empresa.com.br",
            Port = 465,
            Security = EmailTransportSecurity.StartTls,
        });

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.False);
            Assert.That(errors, Has.Some.Contains("465"));
        });
    }

    [Test]
    public void Validate_porta_587_com_ssl_on_connect_e_apenas_aviso()
    {
        var settings = new EmailSettings
        {
            Host = "smtp.empresa.com.br",
            Port = 587,
            Security = EmailTransportSecurity.SslOnConnect,
        };

        var (isValid, _) = EmailSettingsValidator.Validate(settings);

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.True, "configuração incomum mas funcional não pode bloquear o salvamento");
            Assert.That(EmailSettingsValidator.Warnings(settings), Has.Some.Contains("587"));
        });
    }

    [Test]
    public void Validate_configuracao_boa_e_valida_sem_avisos()
    {
        var settings = new EmailSettings
        {
            Enabled = true,
            Host = "smtp.empresa.com.br",
            Port = 587,
            Security = EmailTransportSecurity.StartTls,
            Username = "alertas@empresa.com.br",
            Password = "segredo",
            FromAddress = "alertas@empresa.com.br",
            FromName = "Alertas RMM",
            TimeoutSeconds = 30,
        };

        var (isValid, errors) = EmailSettingsValidator.Validate(settings);

        Assert.Multiple(() =>
        {
            Assert.That(isValid, Is.True, string.Join(" | ", errors));
            Assert.That(EmailSettingsValidator.Warnings(settings), Is.Empty);
        });
    }

    [Test]
    public void Validate_de_nulo_e_valido_porque_nao_ha_o_que_apontar()
    {
        Assert.That(EmailSettingsValidator.Validate(null).IsValid, Is.True);
    }

    // ── Catálogo: endereços, destinatários de teste e rate limit ───────────

    [TestCase("alertas@empresa.com.br", true)]
    [TestCase("a.b+c@sub.empresa.com.br", true)]
    [TestCase("sem-arroba", false)]
    [TestCase("@empresa.com.br", false)]
    [TestCase("a@b", false)]
    [TestCase("a@@empresa.com.br", false)]
    [TestCase("a@empresa.c0m", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void IsValidSenderAddress_confere_o_formato(string? endereco, bool esperado)
    {
        Assert.That(EmailSettingsCatalog.IsValidSenderAddress(endereco), Is.EqualTo(esperado));
    }

    [Test]
    public void NormalizeRecipients_limpa_deduplica_e_descarta_invalidos()
    {
        var lista = EmailSettingsCatalog.NormalizeRecipients(
            " teste@empresa.com.br , lixo ; TESTE@empresa.com.br\n segundo@empresa.com.br ");

        Assert.Multiple(() =>
        {
            Assert.That(lista, Has.Count.EqualTo(2), "duplicado (case-insensitive) e inválido saem");
            Assert.That(lista[0], Is.EqualTo("teste@empresa.com.br"));
            Assert.That(lista[1], Is.EqualTo("segundo@empresa.com.br"));
        });
    }

    [Test]
    public void NormalizeRecipients_de_vazio_devolve_lista_vazia()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EmailSettingsCatalog.NormalizeRecipients(null), Is.Empty);
            Assert.That(EmailSettingsCatalog.NormalizeRecipients("   "), Is.Empty);
        });
    }

    [TestCase(0, 0)]
    [TestCase(-10, 0)]
    [TestCase(30, 30)]
    [TestCase(600, 600)]
    [TestCase(9999, 600)]
    public void NormalizeRateLimit_zero_ou_negativo_significa_sem_limite(int entrada, int esperado)
    {
        Assert.That(EmailSettingsCatalog.NormalizeRateLimit(entrada), Is.EqualTo(esperado));
    }

    // ── Persistência segura (segredos fora do JSONB) ───────────────────────

    [Test]
    public void ToPersistedJson_nunca_grava_senha_nem_token()
    {
        // O GET de configuração projeta a entidade inteira e o export copia o
        // blob: segredo no JSONB vazaria pelos dois caminhos.
        var json = EmailSettingsCatalog.ToPersistedJson(new EmailSettings
        {
            Host = "smtp.empresa.com.br",
            Username = "alertas@empresa.com.br",
            Password = "super-secreta",
            ApiToken = "token-oauth",
        });

        Assert.Multiple(() =>
        {
            Assert.That(json, Does.Not.Contain("super-secreta"));
            Assert.That(json, Does.Not.Contain("token-oauth"));
            Assert.That(json, Does.Contain("smtp.empresa.com.br"), "o resto do blob continua sendo gravado");
        });
    }

    [Test]
    public void FromPersistedJson_faz_round_trip_do_blob()
    {
        var original = new EmailSettings
        {
            Enabled = true,
            Host = "smtp.empresa.com.br",
            Port = 465,
            Security = EmailTransportSecurity.SslOnConnect,
            Username = "alertas",
            FromAddress = "alertas@empresa.com.br",
            TimeoutSeconds = 45,
        };

        var lido = EmailSettingsCatalog.FromPersistedJson(EmailSettingsCatalog.ToPersistedJson(original));

        Assert.Multiple(() =>
        {
            Assert.That(lido.Host, Is.EqualTo(original.Host));
            Assert.That(lido.Port, Is.EqualTo(465));
            Assert.That(lido.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
            Assert.That(lido.Enabled, Is.True);
            Assert.That(lido.TimeoutSeconds, Is.EqualTo(45));
            Assert.That(lido.Password, Is.Null, "segredo não volta do blob (ele mora na coluna cifrada)");
        });
    }

    [Test]
    public void FromPersistedJson_com_json_invalido_devolve_defaults()
    {
        // Blob corrompido no banco não pode derrubar a resolução de configuração.
        var lido = EmailSettingsCatalog.FromPersistedJson("{isso não é json");

        Assert.Multiple(() =>
        {
            Assert.That(lido.Port, Is.EqualTo(587));
            Assert.That(lido.Host, Is.Null);
        });
    }

    [Test]
    public void OverrideFromPersistedJson_de_nulo_devolve_null_para_herdar_tudo()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EmailSettingsCatalog.OverrideFromPersistedJson(null), Is.Null);
            Assert.That(EmailSettingsCatalog.OverrideFromPersistedJson(""), Is.Null);
            Assert.That(EmailSettingsCatalog.OverrideFromPersistedJson("  "), Is.Null);
        });
    }

    [Test]
    public void OverrideFromPersistedJson_le_apenas_o_que_foi_sobrescrito()
    {
        var json = EmailSettingsCatalog.ToPersistedJson(new EmailSettingsOverride { Host = "smtp.filial.com.br" });

        var ov = EmailSettingsCatalog.OverrideFromPersistedJson(json);

        Assert.Multiple(() =>
        {
            Assert.That(ov, Is.Not.Null);
            Assert.That(ov!.Host, Is.EqualTo("smtp.filial.com.br"));
            Assert.That(ov.Port, Is.Null, "porta ausente no JSON = herda");
            Assert.That(ov.Enabled, Is.Null);
        });
    }

    [Test]
    public void FromPersistedJson_aceita_enum_security_como_string_e_como_numero()
    {
        const string jsonStringEnum = """
            {"host": "smtp.purelymail.com", "port": 465, "enabled": true, "security": "SslOnConnect", "username": "tupa@pstefano.com.br", "fromAddress": "tupa@pstefano.com.br"}
            """;
        const string jsonNumericEnum = """
            {"host": "smtp.purelymail.com", "port": 465, "enabled": true, "security": 3, "username": "tupa@pstefano.com.br", "fromAddress": "tupa@pstefano.com.br"}
            """;

        var fromString = EmailSettingsCatalog.FromPersistedJson(jsonStringEnum);
        var fromNumber = EmailSettingsCatalog.FromPersistedJson(jsonNumericEnum);

        Assert.Multiple(() =>
        {
            Assert.That(fromString.Host, Is.EqualTo("smtp.purelymail.com"));
            Assert.That(fromString.Port, Is.EqualTo(465));
            Assert.That(fromString.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
            Assert.That(fromString.Enabled, Is.True);
            Assert.That(fromString.FromAddress, Is.EqualTo("tupa@pstefano.com.br"));

            Assert.That(fromNumber.Host, Is.EqualTo("smtp.purelymail.com"));
            Assert.That(fromNumber.Security, Is.EqualTo(EmailTransportSecurity.SslOnConnect));
        });
    }

    [Test]
    public void OverrideFromPersistedJson_aceita_enum_security_como_string()
    {
        var ov = EmailSettingsCatalog.OverrideFromPersistedJson("""{"security": "StartTls", "port": 587}""");

        Assert.Multiple(() =>
        {
            Assert.That(ov, Is.Not.Null);
            Assert.That(ov!.Security, Is.EqualTo(EmailTransportSecurity.StartTls));
            Assert.That(ov.Port, Is.EqualTo(587));
        });
    }

    // ── EmailOptions (defaults do appsettings) ────────────────────────────

    [Test]
    public void EmailOptions_tem_os_defaults_do_contrato()
    {
        var options = new Discovery.Core.Configuration.EmailOptions();

        Assert.Multiple(() =>
        {
            Assert.That(options.AllowPlainHttpAutodiscover, Is.False, "fail-closed: não aceita http simples por padrão");
            Assert.That(options.AutoconfigTotalTimeoutSeconds, Is.EqualTo(12));
            Assert.That(options.AutoconfigStepTimeoutSeconds, Is.EqualTo(4));
            Assert.That(options.DropDirectory, Is.Null);
            Assert.That(options.MaxDropFiles, Is.EqualTo(500));
            Assert.That(options.SmtpConnectTimeoutSeconds, Is.EqualTo(30));
        });
    }

    [Test]
    public void EmailOptions_ResolveDropDirectory_usa_default_sob_a_raiz_de_conteudo()
    {
        var options = new Discovery.Core.Configuration.EmailOptions { ContentRoot = @"C:\app" };

        var esperado = Path.Combine(@"C:\app", "App_Data", "email-drop");

        Assert.That(options.ResolveDropDirectory(), Is.EqualTo(esperado));
    }

    [Test]
    public void EmailOptions_ResolveDropDirectory_respeita_caminho_absoluto_e_relativo()
    {
        var absoluto = new Discovery.Core.Configuration.EmailOptions { DropDirectory = @"D:\caixa" };
        var relativo = new Discovery.Core.Configuration.EmailOptions
        {
            ContentRoot = @"C:\app",
            DropDirectory = "outbox",
        };

        Assert.Multiple(() =>
        {
            Assert.That(absoluto.ResolveDropDirectory(), Is.EqualTo(@"D:\caixa"));
            Assert.That(relativo.ResolveDropDirectory(), Is.EqualTo(Path.GetFullPath(Path.Combine(@"C:\app", "outbox"))));
        });
    }
}
