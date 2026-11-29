using FluentMigrator;

namespace Discovery.Migrations.Migrations;

/// <summary>
/// REVERTE o DEFAULT do teto global de chamadas de tools MCP para
/// <c>0</c> = SEM LIMITE e migra a frota existente de 20 para 0.
///
/// ═══════════════════════════════════════════════════════════════════════════
/// MUDANÇA DE CONTRATO — 2026-11-28 — "instalação padrão SEM limite"
/// ═══════════════════════════════════════════════════════════════════════════
/// Pedido literal do usuário:
///   "vamos deixar sem limites de tools por minuto, no caso na instalação padrão
///    sem limites; se quiser limitar, poder fazer isso na configuração do
///    servidor e etc, podem ser herdado sobrescrito e etc."
///
/// A M287 (20270120_287) criou <c>server_configurations.mcp_tool_calls_per_minute</c>
/// como <c>NOT NULL DEFAULT 20</c> e o núcleo C# já foi ajustado para
/// <see cref="Discovery.Core.Configuration.McpToolRateLimitCatalog.UnlimitedCallsPerMinute"/>
/// (<c>0</c>): hoje 0 é um valor LEGÍTIMO e o DEFAULT do produto. O banco ficou
/// para trás — e é o banco que decide o valor de uma instalação existente.
///
/// A M287 NÃO é reescrita de propósito: ela já foi aplicada nas bases e
/// reescrever uma migration aplicada faz o FluentMigrator pular o arquivo novo
/// (a Version já está no VersionInfo), deixando a frota sem a correção. Esta
/// migration é o passo ADITIVO que conserta o schema já materializado.
///
/// ═══════════════════════════════════════════════════════════════════════════
/// DECISÃO DOCUMENTADA — o backfill 20 -> 0 (e por que ele é seguro)
/// ═══════════════════════════════════════════════════════════════════════════
/// Um operador que escolheu 20 DE PROPÓSITO é, pela leitura do banco,
/// indistinguível de um que nunca tocou no campo: o default antigo era
/// exatamente 20, e esta migration é SQL puro (não tem como consultar a trilha
/// de auditoria para separar os dois casos — <c>configuration_audits</c> não é
/// uma fonte confiável por registro e a política é uma linha singleton).
///
/// As duas opções eram:
///   (a) migrar 20 -> 0 e dizer CLARAMENTE que quem quiser 20 precisa
///       reconfigurar — atende ao pedido explícito "instalação padrão sem
///       limites" para TODA a frota;
///   (b) preservar o 20 existente e mudar só o DEFAULT — a frota inteira
///       continuaria limitada a 20/min, exatamente o oposto do pedido.
///
/// ESCOLHA: (a). O pedido do usuário é sobre a INSTALAÇÃO, não sobre um
/// registro isolado, e "instalação padrão sem limites" só é verdade quando as
/// bases existentes também passam a não limitar. Quem tiver escolhido 20 de
/// propósito deve reconfigurar na tela de configuração do servidor (ou num
/// cliente/site, usando a herança/override 1..600) — o caminho de LIMITAR
/// continua intacto: basta digitar 1..600 e o valor é preservado tal e qual.
///
/// Efeito colateral aceito e documentado: um servidor que rodava com o teto de
/// 20/min passa a rodar sem teto global depois do upgrade. O teto global é um
/// PISO herdável (nunca aumenta o limite de uma tool), então o que muda é
/// apenas a ausência de um teto que quase ninguém configurou manualmente — o
/// rate limit POR TOOL (mcp_tool_policies.max_calls_per_minute) não é tocado
/// por esta migration e continua valendo para quem o configurou.
///
/// O que esta migration altera:
///   1. <c>ALTER COLUMN ... SET DEFAULT 0</c> — novas linhas/inserts nascem
///      SEM LIMITE (alinhado ao default da entidade ServerConfiguration);
///   2. <c>UPDATE ... SET ... = 0 WHERE ... = 20</c> — backfill deliberado e
///      restrito ao valor 20 (o único que coincide com o DEFAULT antigo). Uma
///      linha que já esteja em 1..600 (fora o 20) ou em 0 NÃO é tocada, então
///      reexecutar é idempotente e limites explícitos diferentes de 20
///      sobrevivem intactos.
///
/// Só o lado SERVIDOR é alterado: <c>client_configurations</c> e
/// <c>site_configurations</c> continuam NULLABLE (null = herda o nível acima),
/// que é justamente o mecanismo de herança/override preservado.
///
/// NÃO há mudança de validação aqui: <c>ConfigurationService.CheckRange</c> já
/// aceita 0 desde 2026-11-28 (era o "0 não é aceito pela validação da API" do
/// XML doc da M287, hoje FALSO). Este arquivo corrige o BANCO, não a API.
///
/// ATENÇÃO: o corpo é Postgres-específico (ALTER COLUMN / UPDATE). O mesmo
/// padrão de <c>IfDatabase("Postgres")</c> usado na M298 protege os provedores
/// alternativos usados pelos testes.
/// </summary>
[Migration(20270130_307)]
public class M307_ResetMcpToolCallsPerMinuteDefaultToUnlimited : Migration
{
    private const string Table = "server_configurations";
    private const string Column = "mcp_tool_calls_per_minute";

    /// <summary>
    /// DEFAULT novo: <c>0</c> = SEM LIMITE (McpToolRateLimitCatalog.UnlimitedCallsPerMinute).
    /// A migration é SQL puro e não referencia tipos de Infrastructure/Core.
    /// </summary>
    private const int UnlimitedCallsPerMinute = 0;

    /// <summary>
    /// DEFAULT antigo da M287 — o valor de "nunca configurado" que o backfill
    /// precisa converter. É também o único valor que o UPDATE toca.
    /// </summary>
    private const int LegacyDefaultCallsPerMinute = 20;

    public override void Up()
    {
        if (!Schema.Table(Table).Column(Column).Exists())
        {
            // Base que ainda não recebeu a M287: a coluna não existe e não há
            // nada a consertar — a M287 (que roda antes, versão menor) cria a
            // coluna; se por algum motivo ela não rodou, criar aqui com o
            // default NOVO evita materializar o 20 que esta migration remove.
            Alter.Table(Table)
                .AddColumn(Column).AsInt32().NotNullable().WithDefaultValue(UnlimitedCallsPerMinute);

            return;
        }

        // 1) DEFAULT novo = 0 (sem limite) para toda linha nova/insert.
        IfDatabase("Postgres").Execute.Sql($"""
            ALTER TABLE {Table} ALTER COLUMN {Column} SET DEFAULT {UnlimitedCallsPerMinute};
            """);

        // 2) Backfill deliberado: 20 (default antigo de "nunca configurado") -> 0.
        //    Restrito ao valor 20: um limite explícito de 1..600 (fora o 20) e o
        //    próprio 0 não são tocados, então reexecutar não altera nada.
        IfDatabase("Postgres").Execute.Sql($"""
            UPDATE {Table}
               SET {Column} = {UnlimitedCallsPerMinute}
             WHERE {Column} = {LegacyDefaultCallsPerMinute};
            """);
    }

    /// <summary>
    /// Reverte para o estado da M287: DEFAULT 20. O backfill NÃO é revertido —
    /// as linhas em 0 são indistinguíveis de "o operador escolheu sem limite" e
    /// reescrevê-las para 20 reintroduziria um teto que ninguém configurou,
    /// exatamente o defeito que esta migration corrige. O Down() restaura
    /// apenas o contrato de schema (novos inserts voltam a nascer em 20).
    /// </summary>
    public override void Down()
    {
        if (!Schema.Table(Table).Column(Column).Exists()) return;

        IfDatabase("Postgres").Execute.Sql($"""
            ALTER TABLE {Table} ALTER COLUMN {Column} SET DEFAULT {LegacyDefaultCallsPerMinute};
            """);
    }
}
