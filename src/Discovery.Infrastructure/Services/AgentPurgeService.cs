using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Exclusão definitiva de um agente. Remove todas as linhas que referenciam o
/// agente em uma única transação e preserva histórico (chamados/logs)
/// desvinculando <c>agent_id</c> em vez de apagar.
///
/// A ordem importa: primeiro os dados próprios do agente (folhas), depois as
/// referências históricas que devem sobreviver e, por último, a linha em
/// <c>agents</c>. Se uma tabela futura referenciar <c>agents</c> sem FK para
/// esta lista, o DELETE final falha com violação de FK e a transação é
/// desfeita — o handler converte esse erro em mensagem clara.
/// </summary>
public class AgentPurgeService : IAgentPurgeService
{
    private readonly DiscoveryDbContext _db;
    private readonly IHeartbeatCacheService _heartbeatCache;
    private readonly IRecordingStorageCleanupService _recordingCleanup;

    public AgentPurgeService(
        DiscoveryDbContext db,
        IHeartbeatCacheService heartbeatCache,
        IRecordingStorageCleanupService recordingCleanup)
    {
        _db = db;
        _heartbeatCache = heartbeatCache;
        _recordingCleanup = recordingCleanup;
    }

    /// <summary>
    /// Tabelas cujas linhas pertencem ao agente e devem ser apagadas.
    /// Inclui tabelas sem FK (p2p/monitoramento) que ficariam órfãs.
    /// </summary>
    private static readonly string[] AgentOwnedTables =
    [
        "agent_commands",
        "agent_tokens",
        "agent_hardware_info",
        // Hardware detalhado legado/por convenção do EF (M052 removeu as
        // tabelas singulares e as _infos nunca existiram em migrations).
        // Mantidas por completude: a execução só toca nas que existirem.
        "disk_info",
        "network_adapter_info",
        "memory_module_info",
        "disk_infos",
        "network_adapter_infos",
        "printer_infos",
        "listening_port_infos",
        "agent_software_inventory",
        "agent_labels",
        "agent_label_rule_matches",
        "agent_label_change_logs",
        "agent_label_suppressions",
        "ai_chat_jobs",
        "ai_chat_sessions",
        "mcp_tool_policies",
        "app_approval_rules",
        "automation_execution_reports",
        "automation_task_definitions",
        "sync_ping_deliveries",
        "agent_update_events",
        "p2p_agent_telemetry",
        "p2p_artifact_presence",
        "agent_monitoring_events",
        // Sensores: filhos antes da definição (FK em cascata); definições com
        // agent_id pertencem ao agente e não devem sobreviver à purga.
        "agent_sensor_samples",
        "agent_sensor_rollups",
        "agent_sensor_events",
        "agent_sensor_states",
        "sensor_definitions",
        // Antes de remote_sessions: a gravação de terminal referencia a sessão.
        "remote_terminal_recordings",
        "remote_sessions",
        "entity_notes",
        // Gerenciador de patches: inventário, snapshot, aprovações/auditoria
        // agent-scoped e estado de enforcement no SO.
        "agent_windows_updates",
        "agent_windows_update_snapshots",
        "patch_approvals",
        "patch_approval_audits",
        "patch_os_states",
        "patch_package_pins",
        // Inventário de Windows Server (M273): snapshot corrente do host, sem
        // valor histórico após a exclusão do agente. O guard
        // PurgeTableLists_CoverEveryMappedAgentReference exige que toda tabela
        // com agent_id esteja listada aqui ou em DetachedTables.
        "agent_windows_roles",
        "agent_raid_controllers",
        "agent_virtual_machines",
        "agent_clusters",
        "agent_storage_pools",
        "agent_rds_sessions",
        // Chamadas de suporte (M321): metadados operacionais ligados ao agent
        // não sobrevivem à purga. Os participantes saem por cascata de support_calls,
        // mas ficam listados para o guard de cobertura das tabelas com agent_id.
        "support_call_participants",
        "support_calls",
    ];

    /// <summary>
    /// Referências históricas que devem continuar legíveis após a exclusão do
    /// agente — apenas desvinculadas (<c>agent_id = NULL</c>).
    /// </summary>
    private static readonly string[] DetachedTables =
    [
        "tickets",
        "logs",
        "assets",
        "auto_ticket_rule_executions",
        // Livro de sugestões da IA: é auditoria histórica ("a IA acertou?").
        // Sobrevive à exclusão do agente, apenas desvinculada.
        "auto_ticket_suggestions",
        "ticket_remote_sessions",
        "app_approval_audits",
        // Histórico do chat de suporte: sobrevive à exclusão do agente; a
        // sessão fica com agent_id = NULL (o registro do chamado permanece).
        "ticket_chat_sessions",
        // Auditoria de downloads/upload de arquivos: sobrevive à exclusão do
        // agent (a coluna agent_id é nullable) para não perder evidências de
        // acesso; apenas desvincula.
        "file_access_logs",
        // Trilha de auditoria de execuções MCP (M292): é evidência de
        // segurança/compliance — quem acionou qual tool, quando, com que status
        // e erro. Apagar junto com o agente destruiria a evidência; desvincular
        // preserva o histórico e o contexto de tenant (client_id/site_id
        // continuam preenchidos). A coluna agent_id é nullable e NÃO tem FK, por
        // isso o agente purgado sairia deixando linhas órfãs se ficássemos sem
        // tratamento — o guard PurgeTableLists_CoverEveryMappedAgentReference
        // existe exatamente para forçar esta decisão.
        "mcp_tool_audit_logs",
        // Sessões de usuário final do Portal vinculadas ao agente (M325):
        // agent_id é nullable (ON DELETE SET NULL). Ao purgar o agente,
        // revogamos a sessão e desvinculamos agent_id = NULL.
        "client_user_sessions",
    ];

    public async Task PurgeAsync(Guid agentId, CancellationToken ct = default)
    {
        // Primeiro os arquivos (as linhas ainda existem para localizá-los).
        // Best-effort: uma falha de storage não impede a exclusão do agente.
        await _recordingCleanup.DeleteForAgentAsync(agentId, ct);

        // PurgeAgentCommandHandler roda dentro do TransactionBehavior do pipeline
        // MediatR: reutiliza a transação ambiente em vez de abrir outra na mesma
        // conexão (Npgsql: "The connection is already in a transaction").
        await using var transaction = _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        var parameters = new object[] { agentId };

        // Só executa DML nas tabelas que realmente existem. Usa to_regclass (e não
        // information_schema) porque ele resolve pelo search_path exatamente como
        // os DELETE/UPDATE sem schema abaixo. Necessário porque a M052 removeu
        // disk_info/network_adapter_info/memory_module_info e o EF ainda mapeia
        // entidades para disk_infos/network_adapter_infos/printer_infos/...
        // Lista em linha (constantes internas, sem entrada de usuário) — evita
        // depender de binding de array de parâmetro no SqlQueryRaw.
        var candidates = AgentOwnedTables.Concat(DetachedTables).Distinct().ToArray();
        var arrayLiteral = string.Join(",", candidates.Select(table => "'" + table + "'"));
#pragma warning disable EF1003 // array de identificadores constantes, sem entrada externa
        var existingTables = (await _db.Database
                .SqlQueryRaw<string>(
                    "SELECT t AS \"Value\" FROM unnest(ARRAY[" + arrayLiteral + "]::text[]) AS t " +
                    "WHERE to_regclass(t) IS NOT NULL")
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
#pragma warning restore EF1003

        // Nomes de tabela vêm de constantes do próprio serviço (não de entrada do
        // usuário); o valor do agente vai como parâmetro ({0}).
#pragma warning disable EF1003 // identificador de tabela não pode ser parametrizado
        foreach (var table in AgentOwnedTables.Where(existingTables.Contains))
        {
            await _db.Database.ExecuteSqlRawAsync(
                "DELETE FROM " + table + " WHERE agent_id = {0}",
                parameters,
                ct);
        }

        foreach (var table in DetachedTables.Where(existingTables.Contains))
        {
            if (string.Equals(table, "client_user_sessions", StringComparison.Ordinal))
            {
                await _db.Database.ExecuteSqlRawAsync(
                    "UPDATE client_user_sessions SET revoked_at = COALESCE(revoked_at, NOW()), refresh_token_grace_period_until = NULL, agent_id = NULL WHERE agent_id = {0}",
                    parameters,
                    ct);
                continue;
            }

            await _db.Database.ExecuteSqlRawAsync(
                "UPDATE " + table + " SET agent_id = NULL WHERE agent_id = {0}",
                parameters,
                ct);
        }
#pragma warning restore EF1003

        await _db.Database.ExecuteSqlRawAsync(
            "DELETE FROM agents WHERE id = {0}",
            parameters,
            ct);

        if (transaction is not null)
            await transaction.CommitAsync(ct);

        // Best-effort: o cache de heartbeat (Redis) não deve sobreviver ao agente,
        // mas uma falha aqui não pode marcar como falha uma exclusão já commitada.
        try
        {
            await _heartbeatCache.RemoveHeartbeatAsync(agentId, CancellationToken.None);
        }
        catch
        {
            // Cache expira sozinho; o próximo get trata o agente como offline.
        }
    }
}
