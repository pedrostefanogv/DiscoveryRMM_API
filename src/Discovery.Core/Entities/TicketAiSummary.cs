namespace Discovery.Core.Entities;

/// <summary>
/// Resumo executivo persistido (1:1 por chamado) gerado por IA, com metadados
/// de frescor, agendamento com debounce/cooldown e preparação para indexação RAG.
/// </summary>
public class TicketAiSummary
{
    public Guid TicketId { get; set; }
    public Guid ClientId { get; set; }
    public Guid? SiteId { get; set; }
    public Guid? DepartmentId { get; set; }
    public string? Category { get; set; }
    public string SummaryKind { get; set; } = "ongoing";
    public string? SummaryMarkdown { get; set; }
    public string? SourceContentHash { get; set; }
    public DateTimeOffset? SourceLastActivityAtUtc { get; set; }
    public int SourceCommentCount { get; set; }
    public bool IncludesInternalNotes { get; set; } = true;
    public string Status { get; set; } = "pending";
    public string? LastError { get; set; }
    public string? ModelVersion { get; set; }
    public int TokensUsed { get; set; }
    public string? PromptVersionHash { get; set; }
    public int Version { get; set; } = 1;
    public bool RagReady { get; set; }
    public DateTimeOffset? RagIndexedAtUtc { get; set; }
    public DateTimeOffset? GeneratedAtUtc { get; set; }
    public DateTimeOffset? NextRunAfterUtc { get; set; }
    public DateTimeOffset? MaxRunAtUtc { get; set; }
    public DateTimeOffset? CooldownUntilUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
