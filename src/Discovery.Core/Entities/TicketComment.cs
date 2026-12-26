namespace Discovery.Core.Entities;

public class TicketComment
{
    public Guid Id { get; set; }
    public Guid TicketId { get; set; }
    public string Author { get; set; } = string.Empty;
    public Guid? AuthorClientUserId { get; set; }
    public string Content { get; set; } = string.Empty;
    public bool IsInternal { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Soft delete: o comentário excluído continua LEGÍVEL no histórico (o
    /// conteúdo permanece) mas fica visivelmente marcado como excluído.
    /// </summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>Quem excluiu: usuário do console ("nome") ou agente ("agent:{id}").</summary>
    public string? DeletedBy { get; set; }

    /// <summary>Canal de origem: "console" | "portal" | "agent" | "email_inbound" | "magic_link".</summary>
    public string SourceChannel { get; set; } = "console";

    /// <summary>Message-ID externo (RFC 5322) para idempotência na importação de e-mails.</summary>
    public string? ExternalMessageId { get; set; }

    /// <summary>Texto determinístico sanitizado original (preservado quando IA limpa o texto).</summary>
    public string? RawSanitizedContent { get; set; }

    /// <summary>Metadados estruturados da análise de IA e flags de prompt injection (JSONB).</summary>
    public string? AiAnalysisJson { get; set; }

    public bool IsDeleted => DeletedAt.HasValue;
}
