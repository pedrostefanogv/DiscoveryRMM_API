# Chamadas de suporte — sinalização, lease e TURN

Este é o contrato backend da chamada de voz/vídeo do chat. Ele complementa o chat escrito; não usa o stream JetStream `supportchat` para SDP/ICE.

## Ativação e mídia

- A ativação continua vindo de `ISupportCallsPolicyGate` (Servidor → Cliente → Site, com contenção global).
- O TURN é obrigatório e próprio: seção `SupportCalls` (`TurnUrls`, `TurnSharedSecret`, `StunUrls` opcionais). `TurnSharedSecret` nunca deve ser a chave de JWT do NATS nem uma credencial longa de acesso remoto.
- `POST /calls/{callId}/join` devolve `iceServers` com STUN e TURN efêmero (HMAC-SHA1 no formato coturn REST, `expiry:callId.participantId`). Sem TURN, início/aceite/ingresso falham com `turn_unavailable`; não há fallback para NATS.

## Rotas

Atendente (JWT de usuário + `Tickets.View/Edit`; sessão vinculada a chamado também exige ACL do chamado):

- `POST /api/v1/support-chat/sessions/{sessionId}/calls` — inicia toque (Owner ativo).
- `GET  /api/v1/support-chat/sessions/{sessionId}/calls/current`
- `GET  /api/v1/support-chat/calls/invites/pending`
- `POST /api/v1/support-chat/calls/{callId}/participants` — convida colaborador ativo do chat (Host ativo).
- `POST /api/v1/support-chat/calls/{callId}/join` — aceita convite de guest e devolve lease/geração/ICE/NATS.
- `POST /api/v1/support-chat/calls/{callId}/heartbeat` — corpo `{ "generation": n }`.
- `POST /api/v1/support-chat/calls/{callId}/leave`
- `POST /api/v1/support-chat/calls/{callId}/end` — Host/Owner atual ou encerramento por outro participante autorizado.

Agent (`X-Agent-ID` + token `mdz_`; rotas `AllowAnonymous` com identidade de agent já autenticada pelo middleware):

- `GET  /api/v1/agent-auth/me/support-chat/calls/current`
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

## Lease e heartbeat

- O `join` incrementa `generation` e cria um lease de 120 s. Heartbeat com a geração atual renova o lease; geração antiga recebe `stale_generation`; lease vencido recebe `lease_expired` e exige novo join.
- A manutenção expira chamadas `Ringing` vencidas (`ring_timeout`), retira convidados com lease vencido (`Left`) sem derrubar uma chamada ainda válida, e encerra a chamada se o lease da pessoa atendida expirar (`lease_expired`).
- Encerrar o chat, remover colaborador e a manutenção encerram/retiram o participante. Transferir a responsabilidade da conversa não encerra a chamada: o novo Owner é promovido a Host (ou vira Host convidado, se ainda não estava na malha).
- Não há heartbeat de sinalização NATS/WebRTC dentro do servidor: o cliente deve fechar mídia e parar de publicar quando receber erro de lease/geração.

## Notificações

Eventos best-effort no `INotificationService`: `support_call_ringing` (agent), `support_call_invite` (convidado), `support_call_accepted`, `support_call_declined` (iniciador) e `support_call_removed`. O payload leva IDs; não contém credenciais ou mídia.

## Contenção, inatividade e concorrência

- Com `SupportCallsEmergencyDisabled` global, o job de manutenção encerra todas as chamadas ativas (`emergency_disabled`), limpa leases e o heartbeat passa a recusar imediatamente. Overrides de Cliente/Site não vencem essa contenção.
- Uma sessão de chat com chamada aberta não é encerrada por inatividade do texto; o fechamento do chamado continua encerrando a sessão e a chamada.
- `InviteGuestAsync` aplica política e disponibilidade de TURN antes de qualquer escrita ou notificação.
- `TurnUrls`/`TurnSharedSecret` são validados no startup quando presentes (URLs `turn:`/`turns:`, TTLs e limites); ausência de TURN é permitida no boot, mas bloqueia início/aceite/ingresso com `turn_unavailable`. No Join, ICE e credencial NATS são montados antes de persistir lease/geração.
- Corridas nos endpoints de iniciar/aceitar/entrar/convidar retornam 409 (`call_concurrency` ou `concurrent_update`) em vez de 500. Sem alteração de subjects ou geração.
