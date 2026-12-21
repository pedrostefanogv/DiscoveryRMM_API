using Discovery.Core.DTOs;
using Discovery.Core.Entities;

namespace Discovery.Core.Interfaces;

public interface ITicketRepository
{
    Task<Ticket?> GetByIdAsync(Guid id);
    Task<IEnumerable<Ticket>> GetByClientIdAsync(Guid clientId, Guid? workflowStateId = null);
    Task<IEnumerable<Ticket>> GetByAgentIdAsync(Guid agentId, Guid? workflowStateId = null);
    Task<IEnumerable<Ticket>> GetByAgentOrClientUserAsync(
        Guid agentId,
        Guid? clientUserId,
        Guid? workflowStateId = null,
        CancellationToken ct = default)
        => GetByAgentIdAsync(agentId, workflowStateId);
    Task<IEnumerable<Ticket>> GetAllAsync(TicketFilterQuery filter);
    Task<IReadOnlyList<Ticket>> GetAllPageAsync(TicketFilterQuery filter);
    Task<Ticket> CreateAsync(Ticket ticket);
    Task UpdateAsync(Ticket ticket);
    Task DeleteAsync(Guid id);

    /// <summary>
    /// Restaura um chamado da lixeira (limpa <c>DeletedAt</c>). Par da
    /// <see cref="DeleteAsync"/>: a exclusão é reversível e precisa de um caminho
    /// de volta, senão vira perda definitiva na prática.
    /// </summary>
    Task RestoreAsync(Guid id);

    /// <summary>
    /// Busca o chamado INCLUINDO os da lixeira. Necessário porque
    /// <see cref="GetByIdAsync"/> filtra <c>DeletedAt == null</c> — sem esta
    /// variante, o handler de restauração não enxergaria o próprio registro.
    /// </summary>
    Task<Ticket?> GetByIdIncludingDeletedAsync(Guid id);
    Task<IEnumerable<TicketComment>> GetCommentsAsync(Guid ticketId);

    /// <summary>Pagina comentários usando cursor (CreatedAt + Id).</summary>
    Task<IReadOnlyList<TicketComment>> GetCommentsPageAsync(Guid ticketId, string? cursor, int limit);

    Task<TicketComment> AddCommentAsync(TicketComment comment);
    
    /// <summary>
    /// Obtém todos os tickets abertos (não fechados) que possuem SLA configurado.
    /// Usado pelo SLA Monitoring Background Service.
    /// </summary>
    Task<List<Ticket>> GetOpenTicketsWithSlaAsync(int limit = 2000);

    /// <summary>
    /// Chamados abertos de um departamento que ainda estão sem perfil de
    /// workflow. Usado pelo backfill de SLA (perfil criado/reativado depois do
    /// chamado não pode deixá-lo definitivamente "Sem SLA definido").
    /// </summary>
    Task<List<Ticket>> GetOpenWithoutProfileByDepartmentAsync(Guid departmentId, int limit = 500);

    /// <summary>Atualiza campos de SLA hold (pausa/retomada) no ticket.</summary>
    Task UpdateSlaHoldAsync(Guid id, DateTime? slaHoldStartedAt, int slaPausedSeconds);

    /// <summary>
    /// Inicia o hold de SLA apenas se o chamado estiver aberto e ainda não estiver em hold.
    /// </summary>
    Task<bool> TryStartSlaHoldAsync(Guid id, DateTime holdStartedAt, CancellationToken ct = default);

    /// <summary>
    /// Retoma o hold de SLA somando o delta de segundos pausados atomicamente,
    /// apenas se <c>SlaHoldStartedAt</c> ainda corresponder ao valor esperado.
    /// </summary>
    Task<bool> TryResumeSlaHoldAsync(Guid id, DateTime expectedHoldStartedAt, int elapsedSecondsDelta, CancellationToken ct = default);

    /// <summary>
    /// Persiste a transição de estado e o ajuste de SLA-hold ATOMICAMENTE
    /// (um único ExecuteUpdate), eliminando a corrida com close/reabertura.
    /// </summary>
    Task UpdateWorkflowStateWithSlaHoldAsync(Guid id, Guid workflowStateId, DateTime? closedAt, DateTime? slaHoldStartedAt, int slaPausedSecondsDelta, bool updateSlaHold);

    /// <summary>Registra o momento da primeira resposta do atribuído.</summary>
    Task UpdateFirstRespondedAtAsync(Guid id, DateTime firstRespondedAt);

    /// <summary>KPI: contagens e métricas agrupadas para o dashboard de chamados.</summary>
    Task<TicketKpiResult> GetKpiAsync(Guid? clientId, Guid? departmentId, DateTime? since);

    /// <summary>
    /// KPI com os mesmos filtros da listagem e ACL. OBRIGATÓRIO implementar:
    /// uma implementação que ignore filtros/ACL fura a row-level security.
    /// </summary>
    Task<TicketKpiResult> GetKpiAsync(TicketFilterQuery filter);
}
