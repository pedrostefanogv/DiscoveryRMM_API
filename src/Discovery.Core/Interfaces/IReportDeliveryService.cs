using Discovery.Core.Entities;

namespace Discovery.Core.Interfaces;

/// <summary>
/// Dispatches configurable post-completion deliveries (email with attachment/secure_link/both
/// or signed webhook) for scheduled report executions and records audit rows in report_deliveries.
/// </summary>
public interface IReportDeliveryService
{
    Task DeliverScheduledReportAsync(ReportExecution execution, ReportTemplate template, CancellationToken cancellationToken = default);
}
