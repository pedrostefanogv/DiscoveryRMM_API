# Chamadas de suporte — sinalização, lease e TURN

Este é o contrato backend da chamada de voz/vídeo do chat. Ele complementa o chat escrito; não usa o stream JetStream `supportchat` para SDP/ICE.

## Ativação e mídia

- A chamada exige **duas políticas resolvidas no mesmo escopo**: `SupportCallsEnabled` (Servidor → Cliente → Site, com contenção emergencial global) **e WebRTC efetivo** (`RemoteAccessWebRtcEnabled` + `RemoteAccessWebRtcPolicy.Enabled`). Desligado em qualquer uma retorna 409 `calls_disabled` ou `webrtc_disabled` no início/convite/aceite/ingresso.
- ICE/TURN têm **fonte única** na política `RemoteAccessWebRtc` já usada pelo acesso remoto. O construtor compartilhado (`IWebRtcIceServerBuilder`) usa usuário/credencial estáticos da política quando existem, senão HMAC-SHA1 coturn REST com `expiry:{participantId:N}` e o segredo de `RemoteAccess:Nats:JwtSigningKey`. Não há seção `SupportCalls:Turn*`.
- `POST /calls/{callId}/join` devolve `iceServers` montados dessa política. Sem TURN configurado o retorno pode conter só STUN (tentativa direta); não há fallback de mídia para NATS. Falha de ICE/WebRTC é erro de conexão no cliente, não troca de transporte.

## Capabilities no estado atual

`GET /api/v1/support-chat/sessions/{sessionId}/calls/current` e `GET /api/v1/agent-auth/me/support-chat/calls/current` mantêm `hasCall`/`call` e acrescentam `capabilities` (sempre preenchido; C# nullable só por compatibilidade):

```json
{
  "hasCall": false,
  "call": null,
  "capabilities": {
    "webRtcEnabled": true,
    "callsEnabled": true,
    "emergencyDisabled": false,
    "callAvailable": true,
    "callUnavailableReason": "available",
    "webRtcSource": "Client",
    "callsSource": "Global"
  }
}
```

- `callAvailable = callsEnabled && webRtcEnabled && !emergencyDisabled`. O frontend deve usar esse booleano para mostrar Ligar/Entrar.
- `callUnavailableReason`: `available` | `calls_disabled` | `webrtc_disabled` | `emergency_disabled` (precedência: emergência > chamadas > WebRTC).
- `webRtcSource` é a origem da decisão **efetiva** do WebRTC: se a policy `RemoteAccessWebRtcPolicy.Enabled=false`, reporta a origem dessa policy (`RemoteAccessWebRtcPolicyJson`), mesmo que a flag `RemoteAccessWebRtcEnabled` esteja ligada em outro escopo; com a policy ligada, reporta a origem do flag. `callsSource` é a origem de `SupportCallsEnabled`. Valores: `Global`, `Client`, `Site`, `Block`.
- No `current` do agent, quando existe chamada aberta, as capabilities são resolvidas pelo `clientId/siteId` **persistidos na chamada** (o mesmo escopo de Join/Heartbeat). Só sem chamada aberta usa o site atual do agent.

## Rotas

Atendente (JWT de usuário + `SupportChat.View/Edit`; sessão vinculada a chamado também exige ACL do chamado):

- `POST /api/v1/support-chat/sessions/{sessionId}/calls` — inicia toque (Owner ativo).
- `GET  /api/v1/support-chat/sessions/{sessionId}/calls/current`
- `GET  /api/v1/support-chat/calls/invites/pending`
- `POST /api/v1/support-chat/calls/{callId}/participants` — convida colaborador ativo do chat (Host ativo).
- `POST /api/v1/support-chat/calls/{callId}/join` — aceita convite de guest e devolve lease/geração/ICE/NATS.
- `POST /api/v1/support-chat/calls/{callId}/decline` — o **próprio convidado Guest** recusa o convite (não é `/leave`).
- `POST /api/v1/support-chat/calls/{callId}/heartbeat` — corpo `{ "generation": n }`.
- `POST /api/v1/support-chat/calls/{callId}/leave`
- `POST /api/v1/support-chat/calls/{callId}/end` — Host/Owner atual ou encerramento por outro participante autorizado.

Agent (`X-Agent-ID` + token `mdz_`; rotas `AllowAnonymous` com identidade de agent já autenticada pelo middleware):

- `GET  /api/v1/agent-auth/me/support-chat/calls/current`
- `POST /api/v1/agent-auth/me/support-chat/calls/start` — a pessoa atendida inicia a chamada; o Owner ativo é convidado como Host.
- `POST /api/v1/agent-auth/me/support-chat/calls/{callId}/accept`
- `POST /api/v1/agent-auth/me/support-chat/calls/{callId}/decline`
- `POST /api/v1/agent-auth/me/support-chat/calls/{callId}/join`
- `POST /api/v1/agent-auth/me/support-chat/calls/{callId}/heartbeat` — corpo `{ "generation": n }`.
- `POST /api/v1/agent-auth/me/support-chat/calls/{callId}/leave`
- `POST /api/v1/agent-auth/me/support-chat/calls/{callId}/end`

## Join: o que o console e o agent recebem

Além de `call` (roster/status/version), `participantId`, `role`, `generation`, `leaseExpiresAt` e `iceServers`, o retorno contém `signal`:

```json
{
  "jwt": "<JWT de usuário NATS>",
  "nkeySeed": "<seed NKey do usuário efêmero>",
  "publicKey": "<public key>",
  "expiresAtUtc": "2026-12-19T...Z",
  "publishSubjects": ["tenant.{c}.site.{s}.agent.{a}.supportcall.{call}.{participantId}.out"],
  "subscribeSubjects": ["tenant.{c}.site.{s}.agent.{a}.supportcall.{call}.*.out"],
  "outboundSubject": "...{participantId}.out",
  "inboundSubject": "...{call}.*.out"
}
```

- `jwt` + `nkeySeed` são uma credencial NATS **core** de curta duração (padrão 10 min), emitida para aquele participante. O seed é segredo: não logar, não persistir e não colocar em URL.
- Os IDs em subjects são GUID `N`; o call/participant são imutáveis. O participante só pode publicar no próprio `.out` (atribuição pelo subject, não pelo corpo) e assina os `.out` da mesma chamada.
- Os mensagens de sinalização (offer/answer/candidate, generation, negotiationId) devem ser JSON pequenos e não são persistidos. Use NATS core, nunca JetStream/supportchat.
- Credenciais da chamada não incluem subjects de chat, acesso remoto, comandos ou outras chamadas.

### Chamada iniciada pelo Agent

`POST /api/v1/agent-auth/me/support-chat/calls/start` (sem body; `X-Agent-ID` + token `mdz_` como as demais rotas do agent) usa a sessão **atual** do agent (`chats.GetCurrentForAgentAsync`), exige transição `Active` e o `AgentId` da sessão igual ao autenticado. Se já houver chamada aberta na sessão, é idempotente e devolve o mesmo DTO de chamada (sem nova notificação). Aplica o mesmo gate de `SupportCalls` + WebRTC; desligado retorna 409 `calls_disabled`/`webrtc_disabled`. Sem Owner ativo na sessão: 409 `no_active_owner`; sessão pendente/inexistente: 409 `session_not_active` / 404 `session_not_found`.

Na criação: `Status=Active`, `InitiatedByUserId=ownerUserId`, `AcceptedAt=StartedAt=now`, mesmos `ClientId/SiteId/TicketId` da sessão. Participantes: **Host = Owner ativo com status Invited** (pode entrar via `JoinAsync`/`POST .../{callId}/join` sem aceite prévio) e **EndUser = agent com status Active**. O Owner recebe notificação best-effort `support_call_requested` (RecipientUserId = owner) com título "Pessoa atendida quer iniciar uma chamada", instruindo a entrar no chat; payload `{ callId, sessionId, agentId, iniciadoPor: "agent" }`. O agent iniciador pode seguir direto para o join normal e obter lease/ICE/NATS.

O EndUser nasce com lease inicial (`now + max(15, JoinLeaseSeconds)`; padrão 120 s). Se o agent não fizer join, a manutenção (`ExpireStaleAsync`) encerra a chamada com `lease_expired` — não fica Active para sempre. O mesmo lease inicial é dado ao EndUser em `AcceptAsync` (aceitar sem conseguir entrar não deixa a chamada presa). O convite do Host tem prazo de aceitação: `RingExpiresAt`/`Host.ExpiresAt = now + InviteTtlMinutes` (padrão 30 min). Se o Host continuar `Invited` após esse prazo (mesmo com o EndUser ativo e renovando lease), `ExpireStaleAsync` encerra a chamada com `host_invite_expired` e expira o Host; um join tardio do Host também retorna 409 `host_invite_expired`. No fluxo Owner-inicia o Host já nasce `Active`, portanto esse prazo não o atinge.

### Recusa de convite do Guest

`POST /api/v1/support-chat/calls/{callId}/decline` usa a mesma autorização `SupportChat.Edit` + ACL/estado de chamada das demais rotas do atendente. Só o usuário vinculado ao participante de papel `Guest` e status `Invited` pode recusar. Efeito: participante vira `Declined`, `declinedAt` é preenchido, `expiresAt`/lease são limpos, a versão da chamada sobe e o Host ativo recebe notificação best-effort `support_call_declined` (payload com `scope: "guest_invite"`). A chamada continua ativa e os demais participantes não são afetados; `leftAt` permanece nulo. Repetir a recusa com o participante já `Declined` é idempotente e não incrementa versão nem notifica de novo. Códigos de conflito: `not_guest_invite` (não é o convidado), `invite_not_pending` (já entrou/saiu/expirou), `invite_expired`, `call_ended`, `concurrent_update`.

Reconvidar um Guest anteriormente `Declined` limpa `declinedAt` (e o Join também limpa defensivamente), para que o participante reativado não carregue uma recusa antiga.

## Lease e heartbeat

- O `join` incrementa `generation` e cria um lease de 120 s. Heartbeat com a geração atual renova o lease; geração antiga recebe `stale_generation`; lease vencido recebe `lease_expired` e exige novo join.
- A manutenção expira chamadas `Ringing` vencidas (`ring_timeout`), retira convidados com lease vencido (`Left`) sem derrubar uma chamada ainda válida, e encerra a chamada se o lease da pessoa atendida expirar (`lease_expired`).
- Ela também encerra (`host_invite_expired`) chamada Active cujo Host ainda está `Invited` quando o prazo `RingExpiresAt` do convite de início pelo agent vence.
- Encerrar o chat, remover colaborador e a manutenção encerram/retiram o participante. Transferir a responsabilidade da conversa não encerra a chamada: o novo Owner é promovido a Host (ou vira Host convidado, se ainda não estava na malha).
- Não há heartbeat de sinalização NATS/WebRTC dentro do servidor: o cliente deve fechar mídia e parar de publicar quando receber erro de lease/geração.

## Notificações

Eventos best-effort no `INotificationService`: `support_call_ringing` (agent), `support_call_requested` (Owner, chamada iniciada pelo agent), `support_call_invite` (convidado), `support_call_accepted`, `support_call_declined` (iniciador) e `support_call_removed`. O payload leva IDs; não contém credenciais ou mídia.

## Contenção, inatividade e concorrência

- Com `SupportCallsEmergencyDisabled` global, o job de manutenção encerra todas as chamadas ativas (`emergency_disabled`), limpa leases e o heartbeat passa a recusar imediatamente. Overrides de Cliente/Site não vencem essa contenção.
- Uma sessão de chat com chamada aberta não é encerrada por inatividade do texto; o fechamento do chamado continua encerrando a sessão e a chamada.
- `InviteGuestAsync` aplica a política de chamadas + WebRTC antes de qualquer escrita ou notificação.
- `SupportCalls` guarda só tempos/limites (toque, convite, lease, TTL NATS, máximo de participantes); não há validação/credencial TURN duplicada. No Join, ICE (política WebRTC) e credencial NATS são montados antes de persistir lease/geração.
- Corridas nos endpoints de iniciar/aceitar/entrar/convidar retornam 409 (`call_concurrency` ou `concurrent_update`) em vez de 500. Sem alteração de subjects ou geração.
