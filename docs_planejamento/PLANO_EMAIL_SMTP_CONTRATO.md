# Contrato — Subsistema de envio de e-mail (SMTP) do Discovery RMM

> Documento de contrato **congelado**. Os módulos M2..M6 do time implementam
> exatamente as assinaturas abaixo. Alterar algo aqui exige avisar todo o time.

Data: 2026-11-30 · Escopo desta entrega: **somente envio + configuração**
(recuperação de senha, OTP/2FA, alertas e notificações virão depois e apenas
consomem `IEmailSender`).

---

## 1. Objetivo

1. Enviar e-mail transacional pela API (outbound only, **sem** receber/ler caixa
   postal — IMAP/POP3 ficam fora de escopo).
2. Configuração **herdável** Servidor → Cliente → Site, no mesmo molde de
   `RemoteAccessWebRtcPolicyJson`/`BackgroundProcessingSettingsJson`.
3. Ao informar o e-mail do operador, **descobrir sozinho** host/porta/segurança
   (DNS MX/SRV, Thunderbird autoconfig, Microsoft Autodiscover, heurística).
4. Credenciais **cifradas em repouso** (`ISecretProtector`, `enc:v1:`) e
   **write-only** na API (nunca voltam para o browser).
5. Nada de "enviar e torcer": modo de teste (redireciona destinatários) e
   **caixa de saída em arquivo** (`.eml`) para inspeção quando o envio real
   está desligado.

Fora de escopo: receber e-mail, caixa de entrada, IMAP/POP3, webhooks de bounce,
campanhas/marketing em massa.

---

## 2. Enums e Value Objects (M2 é o dono)

`src/Discovery.Core/ValueObjects/EmailSettings.cs`

```csharp
namespace Discovery.Core.ValueObjects;

/// <summary>Segurança do transporte SMTP.</summary>
public enum EmailTransportSecurity
{
    /// <summary>Deixa o MailKit decidir pela porta (587→STARTTLS, 465→SSL direto).</summary>
    Auto = 0,
    /// <summary>Exige STARTTLS; aborta se o servidor não oferecer.</summary>
    StartTls = 1,
    /// <summary>Usa STARTTLS se oferecido; aceita texto claro se não (só com AllowInsecureTransport).</summary>
    StartTlsWhenAvailable = 2,
    /// <summary>SSL/TLS desde a conexão (porta 465).</summary>
    SslOnConnect = 3,
    /// <summary>Sem TLS. Exige AllowInsecureTransport = true.</summary>
    None = 4,
}

/// <summary>
/// Configuração de envio de e-mail. É um BLOB herdável: no nível Cliente/Site
/// todo campo é opcional e o vazio/nulo herda o nível acima (merge campo a
/// campo, ver <see cref="EmailSettingsMerger"/>).
/// NUNCA serializar com Password/ApiToken preenchidos para o browser.
/// </summary>
public sealed record EmailSettings
{
    public bool Enabled { get; init; }
    public string? Host { get; init; }
    public int Port { get; init; } = 587;
    public EmailTransportSecurity Security { get; init; } = EmailTransportSecurity.Auto;
    /// <summary>Permite explicitamente transporte sem TLS. Default false (fail-closed).</summary>
    public bool AllowInsecureTransport { get; init; }
    public string? Username { get; init; }
    /// <summary>Segredo. Em repouso fica em coluna separada e cifrada.</summary>
    public string? Password { get; init; }
    /// <summary>OAuth2/XOAUTH2 (opcional, futuro). Segredo, mesmo tratamento da senha.</summary>
    public string? ApiToken { get; init; }
    public string? FromAddress { get; init; }
    public string? FromName { get; init; }
    public string? ReplyTo { get; init; }
    public int TimeoutSeconds { get; init; } = 30;
    /// <summary>Rótulo do provedor detectado ("Gmail", "Microsoft 365", ...).</summary>
    public string? Provider { get; init; }
    /// <summary>Como foi descoberto ("known-provider", "mx", "srv", "thunderbird-autoconfig", ...).</summary>
    public string? DetectionSource { get; init; }
    public DateTimeOffset? DetectedAtUtc { get; init; }

    public static EmailSettings Default => new();
}
```

`EmailSettingsMerger.Merge(server, overrideSettings)`: para cada campo, se o
valor do override é **não-vazio/não-nulo**, ele vence; caso contrário herda o do
servidor. `Port`, `Security`, `TimeoutSeconds` são tratados como "informado"
quando presentes no JSON de origem (o override decodificado só traz o que estava
no JSON) — na prática o merger usa: override != null && override não é o valor
default *ou* veio explicitamente. Regra simples e determinística adotada:

- `Enabled`/`AllowInsecureTransport`: override é `bool?` no DTO de override
  (`EmailSettingsOverride`) — `null` herda.
- strings: `string.IsNullOrWhiteSpace(override.X) ? server.X : override.X`.
- `Port`: `override.Port <= 0 ? server.Port : override.Port`.
- `Security`: `override.Security == default(EmailTransportSecurity) &&
  override.Port <= 0 ? server.Security : override.Security` — ou seja, quem
  define porta ou segurança no override define segurança.
- `TimeoutSeconds`: `override.TimeoutSeconds <= 0 ? server.TimeoutSeconds : ...`.

> Implementação recomendada: criar `EmailSettingsOverride` (mesmos campos, mas
> `bool?`/`int?`/`EmailTransportSecurity?`) e desserializar o JSON de
> Cliente/Site nele. `EmailSettingsMerger.Merge(EmailSettings? server,
> EmailSettingsOverride? ov)` devolve `EmailSettings`. Manter também a
> sobrecarga `Merge(EmailSettings? server, EmailSettings? ov)` usada pelos testes.

`EmailSettingsCatalog`:
- `EmailSettingsCatalog.Defaults` → `EmailSettings.Default`
- `EmailSettingsCatalog.Normalize(EmailSettings?)` → `host`/`from`
  aparados e minúsculos no domínio, porta em 1..65535, timeout em 5..120,
  `Security = None` força `AllowInsecureTransport = true` **apenas** para
  round-trip (a validação é quem reprova).
- `EmailSettingsCatalog.DescribeTransport(EmailSettings)` → texto humano usado
  na UI: `"STARTTLS obrigatório (587)"`, `"SSL/TLS direto (465)"`, etc.

---

## 3. Catálogo de campos (M2)

Em `ConfigurationFieldCatalog.ManagedFields` (senão o campo não existe para o
console, locks e herança):

| Campo | Server | Client | Site | Default |
|---|---|---|---|---|
| `EmailEnabled` | bool | bool? | bool? | false |
| `EmailSettingsJson` | string (jsonb) | string? | string? | `{}` |
| `EmailTestModeEnabled` | bool | bool? | bool? | **true** |
| `EmailTestRecipients` | string | string? | string? | vazio |
| `EmailDefaultFromAddress` | string | string? | string? | vazio |
| `EmailRateLimitPerMinute` | int | int? | int? | 30 |
| `EmailAllowInsecureTransport` | bool | bool? | bool? | false |

Semântica: `EmailTestModeEnabled=true` ⇒ **todo** envio é redirecionado para
`EmailTestRecipients` com `[TESTE]` no assunto. Nasce **true** (nada sai para
cliente real sem alguém desligar de propósito).

## 4. Schema (M2)

Colunas em `server_configurations`, `client_configurations` e
`site_configurations` (mesmos nomes nas três):

| Coluna | Tipo | Server | Client/Site |
|---|---|---|---|
| `email_enabled` | boolean | NOT NULL default false | NULLABLE (null = herda) |
| `email_settings_json` | jsonb | NOT NULL default `'{}'` | NULLABLE |
| `email_test_mode_enabled` | boolean | NOT NULL default true | NULLABLE |
| `email_test_recipients` | varchar(2000) | NOT NULL default `''` | NULLABLE |
| `email_default_from_address` | varchar(320) | NOT NULL default `''` | NULLABLE |
| `email_rate_limit_per_minute` | integer | NOT NULL default 30 | NULLABLE |
| `email_allow_insecure_transport` | boolean | NOT NULL default false | NULLABLE |
| `email_username_encrypted` | text | NULLABLE | NULLABLE |
| `email_password_encrypted` | text | NULLABLE | NULLABLE |
| `email_api_token_encrypted` | text | NULLABLE | NULLABLE |

Migration **M309** (`M309_AddEmailSettings`, `[Migration(20270130_309)]`),
idempotente (`if (!Schema.Table(...).Column(...).Exists())`), com `Down()`
removendo tudo. Segredos ficam **fora** do JSONB justamente para não vazarem em
export/import e em qualquer log de blob.

---

## 5. Interfaces congeladas

```csharp
// Discovery.Core/Interfaces/IEmailSender.cs
public interface IEmailSender
{
    Task<EmailSendResult> SendAsync(EmailMessage message, EmailSettings settings, CancellationToken ct = default);
}

public sealed record EmailMessage(
    string To,
    string Subject,
    string? HtmlBody,
    string? TextBody,
    string? FromAddress = null,
    string? FromName = null,
    string? ReplyTo = null,
    string? ToDisplayName = null,
    IReadOnlyList<EmailAttachment>? Attachments = null,
    IReadOnlyDictionary<string, string>? Headers = null);

public sealed record EmailAttachment(string FileName, string ContentType, byte[] Content);

public sealed record EmailSendResult(bool Sent, string? Transport, string? MessageId, string? Error, bool Retryable);

// Discovery.Core/Interfaces/IEmailAutoconfigService.cs
public interface IEmailAutoconfigService
{
    Task<EmailAutoconfigResult> DetectAsync(string emailAddress, CancellationToken ct = default);
}

public sealed record EmailAutoconfigResult(
    bool Found, EmailSettings? Suggested, IReadOnlyList<EmailAutoconfigStep> Steps, string? Provider, string? Error);

public sealed record EmailAutoconfigStep(string Name, bool Success, string Detail, int ElapsedMs);

// Discovery.Core/Interfaces/IEmailSettingsResolver.cs  (M5)
public interface IEmailSettingsResolver
{
    Task<EmailSettings> ResolveServerAsync(CancellationToken ct = default);
    Task<EmailSettings> ResolveForClientAsync(Guid clientId, CancellationToken ct = default);
    Task<EmailSettings> ResolveForSiteAsync(Guid siteId, CancellationToken ct = default);
}
// Contrato: devolve o EmailSettings EFETIVO já com segredos descriptografados,
// test-mode/rate-limit/allow-insecure já aplicados dos campos escalares.
// Se EmailEnabled=false em qualquer nível, o resultado vem com Enabled=false.
```

---

## 6. Endpoints (M5)

Base: `api/v{version}/configurations`. Permissões espelham os vizinhos
(`RequirePermission(ResourceType.ServerConfig, …)`; site passa por
`EnsureSiteConfigAccessAsync`).

| Método | Rota | Corpo | Retorno |
|---|---|---|---|
| POST | `server/email/autoconfig` | `{ email }` | `EmailAutoconfigResult` |
| POST | `server/email/test-connection` | `{ draft? }` | `{ ok, transport, server, auth, error }` |
| POST | `server/email/test-send` | `{ to, draft? }` | `EmailSendResult` |
| POST | `server/email/verify-domain` | `{ fromAddress }` | `{ spf, dkim, dmarc, warnings[] }` |
| GET | `server/email/outbox?take=50` | — | lista de metadados + corpo |
| POST | `clients/{clientId}/email/autoconfig` | `{ email }` | `EmailAutoconfigResult` |
| POST | `sites/{siteId}/email/autoconfig` | `{ email }` | `EmailAutoconfigResult` |

Regras: nenhum endpoint devolve senha/token; `draft` (quando presente) permite
testar antes de salvar e **nunca** é persistido; endpoints de teste têm rate
limit por usuário.

---

## 7. Segurança (não negociável)

1. TLS validado pelo repositório de certificados do sistema, sempre. **Nenhum**
   caminho pode instalar callback que aceite certificado inválido — nem na
   descoberta, nem no envio.
2. `Security=None` só é aceito com `AllowInsecureTransport=true` **e** apenas
   para hosts locais/loopback (a validação reprova o resto com mensagem clara).
3. Segredos: cifrados em repouso, write-only na API, nunca em log, nunca em
   export/import.
4. `EmailTestModeEnabled` default **true**; redireciona e marca `[TESTE]`.
5. Rate limit fail-**closed**.
6. Descoberta não envia credenciais para nenhum host; apenas consulta DNS/HTTP
   públicos e valida o certificado do candidato.
7. Erro de servidor SMTP é sanitizado antes de chegar ao usuário (sem eco de
   `AUTH`/`username`).
