using Discovery.Core.DTOs;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Orquestra o agendamento assíncrono (com debounce/cooldown), geração sob demanda
/// e processamento em lote de resumos executivos de chamados.
/// </summary>
public interface ITicketExecutiveSummaryService
{
    Task ScheduleOnActivityAsync(Guid ticketId, bool isClosingEvent, CancellationToken ct = default);
    Task<TicketExecutiveSummaryDto?> GetSummaryAsync(Guid ticketId, CancellationToken ct = default);
    Task<TicketExecutiveSummaryDto> GenerateAndPersistAsync(Guid ticketId, bool force, CancellationToken ct = default);
    Task<int> ProcessDueBatchAsync(int batchSize, CancellationToken ct = default);
}
