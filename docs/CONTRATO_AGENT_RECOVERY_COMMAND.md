# Contrato — Comando `recovery` (Recuperação de fábrica do agent)

**Data:** 2026-11-29
**Relacionado:** ação **Recovery** do console (menu de contexto + menu "Ações" do detalhe)
**Status:** Contrato do agent implementado; API e console integrados

---

## 1. Quando o servidor envia

O operador dispara **Recovery** no console. O servidor publica o comando no subject
canônico do agent:

```
tenant.{clientId}.site.{siteId}.agent.{agentId}.command
```

Endpoint dedicado (não é um verbo de `poweraction`):

```
POST /api/v1/agents/{id}/recovery
```

| Item | Valor |
|---|---|
| Permissão | `Agents.Execute` (`ScopeSource.AccessList`) |
| Corpo | **opcional** |
| Resposta | `202 Accepted` |

## 2. Payload do comando

```json
{
  "CommandId": "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
  "CommandType": "recovery",
  "Payload": {
    "requestedBy": "operador@dominio",
    "reason": "agente travado após update",
    "includeTempCache": true,
    "restartService": true
  }
}
```

| Campo | Tipo | Obrigatório | Descrição |
| --- | --- | --- | --- |
| `requestedBy` | string | não | Auditoria: quem pediu. Vazio ⇒ `console`. |
| `reason` | string | não | Auditoria: justificativa textual. |
| `includeTempCache` | bool | não | Limpa também o cache de artefatos P2P e o staging temporário. **Default `true`**. |
| `restartService` | bool | não | Reinicia o serviço ao final para recarregar tudo. **Default `true`**. |

**Todos os campos são opcionais de propósito.** O caminho de omissão é o mais seguro
(limpar tudo + reiniciar o serviço). Além disso, o dispatcher **lança
`InvalidOperationException`** em falha de validação — o que viraria HTTP 500 no
endpoint. Sem campo obrigatório, o validador só recusa por **tipo errado**, e o
endpoint responde 400 quando isso acontece.

Os flags são **estritos**: uma string `"true"`/`"false"` é recusada. Aceitá-la faria
o agent aplicar um default diferente do que o operador pediu — o operador acharia
que limpou o cache P2P quando não limpou.

## 3. Comportamento do agent

O handler (SYSTEM) executa, nesta ordem:

1. **Gate de elevação.** Sem processo elevado ⇒ `exitCode=1` e **nada** é removido.
2. **Gate de modo serviço.** Na UI companion (não-SYSTEM) ⇒ `exitCode=1`; não há
   como reiniciar o serviço a partir dela.
3. **Idempotência por processo** (CAS). Reentrega concorrente é ignorada.
4. **Validação do payload.** Tipo errado ⇒ `exitCode=2`, sem tocar em disco.
5. **Snapshot do `config.json`** — cópia byte-a-byte **antes** de qualquer remoção,
   com validação **fail-closed**: exige **servidor E token**. Faltando qualquer um,
   aborta com `exitCode=1` e **nada** é removido. Sem o token o agent perde o canal
   com a API de forma irreversível na máquina.
6. **Marcador persistente** do pedido (30 dias), para o caso de o processo morrer
   entre a limpeza e o reinício.
7. **Liberação dos handles locais** (`logs.db`, `discovery.db`). No Windows,
   `RemoveAll` sobre arquivo aberto falha com `ERROR_SHARING_VIOLATION`.
8. **Limpeza:**
   - **Removido** em `%ProgramData%\Discovery`: `discovery.db` (+ `-wal`/`-shm`),
     `logs/`, `mtls/`, `p2p/`, `WebView2/`, `debug_config.json`, `chat_config.json`,
     `chat_logs.jsonl`, `p2p_peer_cache.json`, `installer.json` (legado) e qualquer
     outro arquivo/diretório da raiz que **não** seja o `config.json`.
   - **Limpo** em `%WINDIR%\Temp\Discovery` (quando `includeTempCache`): cache de
     artefatos P2P (`P2P_Temp`, com `.partial`/`.parts`/`.importing` e instaladores
     retidos) e o staging temporário.
9. **Restauração do `config.json`** byte-a-byte, com escrita atômica e ACL restrita
   (`SYSTEM`/`Administrators`).
10. **Resposta no NATS** (`exitCode=0` + JSON auditável) **antes** de reiniciar.
11. **Reinício do serviço** por processo **destacado** (`CREATE_BREAKAWAY_FROM_JOB` +
    `DETACHED_PROCESS`), que executa `sc stop` → espera → `sc start`. Não usa
    `sysctrl`: o guard de serviços **recusa** parar `discoveryagent` de propósito, e
    `svc.Control(STOP)` é síncrono dentro do próprio serviço.

### O que é preservado

**Apenas** o `%ProgramData%\Discovery\config.json`, regravado sem alteração de
conteúdo. Ele contém o **token de comunicação com a API** (`authToken`/
`authTokenDpapi` ou o `deployToken` de instalação) e o **endereço do servidor**
(`serverapi`/`serverUrl`, mais NATS/TLS). O agent reautentica sem novo provisionamento.

### O que é recriado no boot seguinte

- `discovery.db` — cache descartável por decisão do dono do produto.
- `logs.db`/`chat.db` — histórico local **perdido** (comportamento esperado).
- `mtls/` — identidade re-emitida pelo loop de enrollment (retry 1 min → 6 h se a CA
  estiver indisponível).
- `p2p/` — nova identidade libp2p; a malha reconcilia o `peer.ID` pelo `RegisterStrict`.

## 4. Contrato de saída

`ExitCode` no contrato do `agentconn`:

| Code | Significado |
| --- | --- |
| `0` | Limpeza aplicada e reinício agendado. |
| `1` | Falha de execução (não elevado; fora do modo serviço; `config.json` ausente/ilegível/sem token ou sem servidor; falha ao gravar o `config.json`). |
| `2` | Payload inválido (tipo errado em `includeTempCache`/`restartService`). |

O `Output` é um JSON auditável:

```json
{
  "status": "ok",
  "removed": 12,
  "tempCleared": true,
  "restartService": true,
  "configPreserved": true,
  "message": "configuracao local removida; servico DiscoveryAgent sera reiniciado"
}
```

`status` é `"partial"` e ganha `failures: [...]` quando algum item não pôde ser
removido (por exemplo, arquivo ainda em uso). O comando **nunca** reporta sucesso
silencioso de uma limpeza incompleta.

## 5. Resposta da API

```json
{
  "agentId": "...",
  "commandType": "recovery",
  "sent": true,
  "queued": false,
  "message": "Comando de recuperação enviado ao agente."
}
```

- `sent = true`: publicado no transporte **e** o agent estava alcançável.
- `queued = true`: persistido como `Pending`; entregue quando o agent reconectar.

O console **precisa** distinguir os dois — tratar ambos como sucesso prometeria uma
recuperação que ainda não começou.

## 6. Reentrega e ciclo de vida

| Aspecto | Comportamento |
| --- | --- |
| Reentrega | Normal (o comando **não** entra na lista de comandos de energia). A guarda de energia **não** se aplica: um reinício que falhou precisa ser retentado. |
| Expiração | **Isento**, como `DecommissionAgent`. Um agent offline precisa receber Recovery ao reconectar. |
| Dedupe no agent | **Não terminal**, nem no sucesso: o handler responde antes de o serviço reiniciar, então um resultado cacheado impediria a nova tentativa. |
| Confirmação antecipada | **Não** se aplica (é exclusiva de comandos que derrubam a máquina). |
| Agent na lixeira | **Não** recebe Recovery (a reentrega só permite `DecommissionAgent`). |
| Retomada no startup | `resumeAgentRecoveryIfPending` **apenas reinicia** o serviço; **nunca** repete a limpeza (o `config.json` já foi restaurado). |

## 7. Observabilidade

Logs do agent (prefixo `[recovery]`):

```
[recovery] pedido recebido (requestedBy="..." reason="..." includeTempCache=true restartService=true) dataDir=...
[recovery] limpeza concluida (N item(ns)); reinicio do servico agendado em 5s
[recovery] falha ao reiniciar o servico: ...
```

No console, o desfecho real aparece no **histórico de comandos** do agent
(`CommandType` serializado como `"Recovery"` — nome do enum, não o wire value).

## 8. Não-objetivos

- **Não** desinstala o agent (isso é `decommissionagent`).
- **Não** reinicia o sistema operacional — apenas o serviço do agent.
- **Não** apaga o diretório de instalação nem o `uninstall.exe`.
- **Não** toca em `%LOCALAPPDATA%\Discovery` (WebView2 e logs da UI, por usuário).
- **Não** remove o registro do agent no servidor.
