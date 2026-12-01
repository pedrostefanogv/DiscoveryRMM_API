# Nota legal — dependências do subsistema de e-mail (SEND LOG)

Levantamento feito pelo lead em 2026-11-30 para a entrega de **envio de e-mail +
configuração** do Discovery RMM.

## Decisão

Para esta entrega o **registro de envios** NÃO usa SQLite. O histórico fica em
**arquivos `.eml` no FileDrop** (pasta configurável), que é I/O próprio do
sistema operacional, sem dependência nova e sem discussão de licença.

Motivo de registrar isso aqui: a alternativa natural para um "log de envios"
consultável seria `Microsoft.Data.Sqlite` + `Microsoft.EntityFrameworkCore.Sqlite`,
ambos sob **MIT**. Mas, ao mesmo tempo, a Microsoft anunciou a integração do
**SQLite ECOSYS** (o projeto do SQLite mantido pela *Consortium*, sob **EUPL
v1.2** — licença com copyleft) para uma versão futura do SQLite. Se/quando ela
chegar ao pacote que consumimos, a decisão de adotar precisa de revisão explícita
(a EUPL não é compatível com uso proprietário fechado do jeito que a MIT é).

Conclusão prática: **não introduzir SQLite agora**, nem por conveniência. Se
depois for necessário um log consultável, as opções são:

1. Tabela no PostgreSQL já existente (nenhuma dependência nova; preferível).
2. Arquivos `.eml` + índice (o que esta entrega faz).
3. SQLite só após parecer jurídico sobre a licença do pacote que estivermos
   referenciando naquele momento.

Nenhuma licença nova entra nesta entrega além de **MailKit/MimeKit (MIT)** e
**DnsClient.NET (MIT)**.
