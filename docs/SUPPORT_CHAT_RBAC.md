# Chat de suporte — RBAC dedicada e candidatos a apoio

## Permissões

- `SupportChat.View`: ler a conversa/participantes/listar o estado do chat.
- `SupportChat.Edit`: abrir/gerir a conversa, convidar/remover participantes, aceitar/recusar convites e operar chamadas de suporte.
- Todos os endpoints user-auth de `SupportChatController`, `TicketChatController`, `SupportChatParticipantsController` e `SupportCallController` usam `SupportChat.View/Edit` com `ScopeSource.AccessList`, como antes. Membership, ownership e a ACL do chamado (quando vinculado) continuam obrigatórias. Ações fora do chat nos demais controllers continuam em `Tickets.*`.
- A migração `M323_SeedSupportChatPermissions` cria as duas permissões. Para cada role que já tem `Tickets.View`/`Tickets.Edit`, copia a concessão para a permissão correspondente no mesmo role; os escopos ficam nas atribuições de grupo (Global/Cliente/Site) já existentes, portanto o acesso atual é preservado. O `Down` remove as concessões e as permissões do recurso. O prefixo de cache das permissões foi versionado (`perm:user:v2:`) para não reutilizar cache anterior à migração.

## Candidatos a apoio

`GET /api/v1/support-chat/sessions/{sessionId}/collaborator-candidates?query=<texto>&limit=<n>`

- Autenticação: JWT de usuário com `SupportChat.Edit` (`ScopeSource.AccessList`). Sem essa permissão: **403**. Também exige que o chamador seja **Owner ativo** da sessão e, se houver chamado vinculado, tenha ACL de edição do chamado; caso contrário **404** (mesma ocultação das demais rotas).
- **Não exige `Users.View`** e não consulta o endpoint administrativo de usuários.
- `query` é opcional (case-insensível) e pesquisa nome de exibição, username (`Login`) e email.
- `limit` é opcional: padrão 20, limitado a 1..50.
- Retorna um array JSON (pode ser vazio) apenas com identidade mínima:

```json
[
  {
    "id": "<guid>",
    "displayName": "Ana Silva",
    "email": "ana@cliente.test",
    "username": "ana.silva"
  }
]
```

- Candidatos são usuários **ativos** com `SupportChat.Edit` efetivo no escopo do chat: role ativa, grupo ativo e atribuição Global, Cliente do `session.clientId` ou Site do `session.siteId`. O próprio chamador é excluído.
- A projeção devolve somente `id`, `displayName`, `email` e `username`; não inclui senha, salt, hash, tokens ou roles.
- O convite em si continua nas rotas existentes de participantes e o aceite continua exigindo membership/convite e `SupportChat.Edit`. Usuários sem a permissão não aparecem como candidatos e, se convidados por outro caminho, recebem 403 ao aceitar.
