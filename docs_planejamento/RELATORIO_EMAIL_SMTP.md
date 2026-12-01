# E-mail (SMTP) — subsistema de envio e configuração herdável

**Data:** 2026-11-30 · **Escopo desta entrega:** apenas ENVIO + CONFIGURAÇÃO.
Recuperação de senha, OTP/2FA, alertas e notificações virão depois e consomem
`IEmailSender` — nada mais precisa ser reescrito quando chegarem.

---

## 1. Resposta curta

O sistema **não tinha** envio de e-mail de verdade: existia um único uso de
`System.Net.Mail.SmtpClient` (obsoleto, SYSLIB0014, com `#pragma` para calar o
aviso) dentro do despachante de notificações, sem TLS configurável, sem
timeout por operação, sem retry, sem teste de conexão e sem nenhuma tela de
configuração.

Agora existe um subsistema completo: configuração **herdável** Servidor →
Cliente → Site, **descoberta automática** do servidor do provedor, envio por
**MailKit**, credenciais **cifradas e write-only**, **modo de teste** e uma
**caixa de saída em arquivo** para inspeção.

## 2. Bibliotecas — escolha e por quê

| Pacote | Versão | Licença | Motivo |
|---|---|---|---|
| **MailKit** | 5.0.0 | MIT | Único cliente SMTP moderno mantido ativamente; TFM `net10.0` explícito; STARTTLS estrito, OAuth2 (XOAUTH2/OAUTHBEARER), `CancellationToken` em tudo. |
| **MimeKit.Core** | 5.0.0 (transitivo) | MIT | Monta/parseia MIME. Sem BouncyCastle (o MailKit 5 só o traz no pacote de criptografia, que não usamos). |
| **DnsClient.NET** | 1.8.0 | Apache-2.0 | MX/SRV/TXT para a descoberta e para SPF/DKIM/DMARC. Zero CVE. |

**Descartados:** `System.Net.Mail.SmtpClient` (a própria Microsoft manda usar
MailKit; sem TLS estrito, sem OAuth2, sem cancelamento), FluentEmail (~3 anos
sem release), NETCore.MailKit (wrapper estagnado), Postal (**unlisted** no
NuGet), SDKs SendGrid/Azure (APIs proprietárias, não resolvem SMTP arbitrário).
**Não existe** pacote oficial Microsoft de SMTP moderno.

**CVEs verificados:** MailKit < 4.16.0 tinha CVE-2026-41319 (*STARTTLS response
injection*, permitia downgrade de SASL por MitM); MimeKit ≤ 4.15.0 tinha
CVE-2026-30227 (CRLF injection → SMTP command injection). Ambos corrigidos, e
estamos em 5.0.0. Nenhum advisory aberto.

> Licenças: ver [NOTA_LICENCAS_EMAIL.md](NOTA_LICENCAS_EMAIL.md) — em especial a
> decisão de **não** introduzir SQLite (a migração do SQLite para o ECOSYS/EUPL
> foi considerada e evitada; o histórico usa PostgreSQL ou arquivos `.eml`).

## 3. Descoberta automática

Ao informar o e-mail do operador, a cadeia abaixo roda em ordem (orçamento total
12 s, 4 s por passo), e CADA passo é devolvido para a tela mostrar o que foi
tentado:

1. **Tabela de provedores conhecidos** (Gmail, Microsoft 365/Outlook, Yahoo,
   iCloud, Zoho, UOL, Terra, BOL, KingHost, Locaweb, Hostinger…).
2. **DNS MX** — identifica Google Workspace/Microsoft 365 em domínio próprio.
3. **Re-execução sobre o MX** (`%MXFULLDOMAIN%`/`%MXBASEDOMAIN%`) — é o que
   descobre provedores que **não** seguem `smtp.<domínio>` (Locaweb usa
   `smtplw.com.br`).
4. **DNS SRV** `_submissions._tcp` (465, implicit TLS — RFC 8314 §5.1),
   `_submission._tcp` (587, RFC 6186), `_smtps._tcp`, `_smtp._tcp`. Prefere
   implicit TLS mesmo com prioridade pior (RFC 8314 §4.5.2).
5. **Thunderbird autoconfig** — `/.well-known/mail-v1.xml` (draft 01),
   `/.well-known/autoconfig/mail/config-v1.1.xml`, `/mail/config-v1.1.xml` e o
   ISPDB `autoconfig.thunderbird.net` (**confirmado ativo em 2026-11-30**).
6. **Microsoft Autodiscover (POX)** — 4 endpoints, `Content-Type: text/xml`,
   `EMailAddress` antes de `AcceptableResponseSchema`, `<SPA>on</SPA>`
   descartado (é NTLM), `RedirectAddr` nunca seguido.
7. **Heurística** `smtp.`/`mail.<domínio>` com validação TCP real (banner 220)
   e handshake TLS — **jamais** inferindo TLS pelo nome do host (a UOL prova
   isso: `smtps.uol.com.br` na 587 com STARTTLS).

Tudo falha **fechado**: porta 25 sem TLS, `socketType plain` ou certificado que
não valida ⇒ `Found=false` com explicação, nunca uma sugestão insegura.

## 4. Configuração herdável

Campos (colunas próprias para aparecerem no console de locks/herança e passarem
pelo `ConfigurationPatchValidator`): `EmailEnabled`, `EmailSettingsJson`,
`EmailTestModeEnabled`, `EmailTestRecipients`, `EmailDefaultFromAddress`,
`EmailRateLimitPerMinute`, `EmailAllowInsecureTransport`.

No Servidor são NOT NULL com default; em Cliente/Site **NULLABLE** — `null`
significa literalmente "herda". O blob é mesclado **campo a campo**
(`EmailSettingsMerger`), e um override gravado em Cliente/Site contém **somente
os campos que o operador mexeu** (ver "bugs corrigidos", item 1).

Segredos ficam **fora** do JSONB, em `email_username_encrypted`,
`email_password_encrypted`, `email_api_token_encrypted`, cifradas com
`ISecretProtector` (`enc:v1:`, AES-GCM) e `[JsonIgnore]` — o console recebe
apenas `emailPasswordConfigured: true/false`.

## 5. Endpoints

`POST server/email/autoconfig` · `POST server/email/test-connection` ·
`POST server/email/test-send` · `POST server/email/verify-domain` (SPF/DKIM/DMARC) ·
`GET server/email/outbox` · `POST clients/{id}/email/autoconfig` ·
`POST sites/{id}/email/autoconfig` — todos com permissão espelhando os vizinhos,
rate limit por usuário nos que testam credencial, e sem devolver segredo nenhum.
O `draft` opcional permite testar antes de salvar e **nunca** é persistido.

## 6. Bugs encontrados e corrigidos na revisão final

| # | Bug | Impacto | Correção |
|---|---|---|---|
| 1 | Override parcial materializava defaults | Cliente que só queria trocar o host **desligava o e-mail** e forçava porta 587 sobre o servidor | Override gravado só com os campos presentes (`BuildEmailOverrideJson`) |
| 2 | Kill switch em AND com o blob | Ligar a coluna não ligava nada (o blob raramente declara `enabled`) — operador salvava e nada mudava | A coluna é a fonte de verdade, como no incidente ChatAIEnabled |
| 3 | **Modo de teste com lista vazia enviava para o destinatário REAL** | O produto nasce com test-mode ligado e lista vazia ⇒ todo reset de senha/OTP sairia para o usuário final, contrariando a promessa do modo de teste | Envio **abortado** com erro explicativo (`TryApplyTestMode`); 4 testes de regressão novos |
| 4 | `Task.Run` sobre provedor DI *scoped* | O `DbContext` (não thread-safe) passava a ser usado em outro thread — "A second operation was started on this context" | Resolvedor **preguiçoso e assíncrono**; a carga acontece por `await` no roteador |
| 5 | Origem errada no mapa de herança | Console mostraria "Global" para a seção de e-mail | `EmailSettingsJson => "EmailSettings"` no `GetInheritanceSource` |

Também corrigidos pelos próprios autores: `NormalizeHost` destruía o IPv6
`::1` (reprovava `Security=None` no loopback de laboratório); o parser
Autodiscover só lia a forma 2006 e devolvia `null` na forma `<Settings>`;
`RootDomain` devolvia `co.uk` no lugar de `empresa.co.uk`.

## 7. Verificação

- `dotnet build Discovery.slnx` → **0 erros, 0 avisos**.
- `dotnet test` → **3884 aprovados, 6 falhas PRÉ-EXISTENTES** (provadas alheias a
  esta entrega: catálogo de abas do agent, testes de reflexão "persiste toda
  propriedade", `FileAccessLog` no purge, paridade de god-class refactor,
  conflito **M295/M296** de migração e `SupportChatSummaryService`). Nenhuma
  falha nova.
- **224 testes** cobrem especificamente o subsistema de e-mail.
- Portal: `typecheck` limpo, `eslint` limpo, **2807 testes** verdes, build de
  produção OK.
- Auditoria de segurança por varredura: **zero** ocorrências de callback que
  aceita certificado inválido, de `ProtocolLogger` (que loga o AUTH) e de senha
  em log; `AllowAutoRedirect=true` ausente (redirects seguidos à mão com
  revalidação de host).

## 8. O que NÃO dá para descobrir automaticamente

1. **Senha/app password** — nenhum protocolo devolve credencial (Gmail/iCloud
   com 2FA exigem senha de aplicativo).
2. **OAuth2** — o autoconfig anuncia suporte, mas exige registrar app no
   Google/Entra ID. **Sem isso, o Microsoft 365 fica inutilizável quando a
   autenticação básica for desligada** — é a decisão pendente mais urgente.
3. **Seletor DKIM** — não é adivinhável; a tela aceita o seletor manualmente.
4. **Se a conta realmente pode enviar** — por isso existe o "enviar teste", que
   não é o mesmo que "conectar".
