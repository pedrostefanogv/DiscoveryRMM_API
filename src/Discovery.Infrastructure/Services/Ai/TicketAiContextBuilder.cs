using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Entities;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services.Tickets;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services.Ai;

public sealed record TicketAiContextResult(
    string UserMessage,
    string Nonce,
    string SourceContentHash,
    int NonDeletedCommentCount,
    int TotalCharCount,
    DateTimeOffset LastActivityAtUtc,
    bool IsInjectionSuspected,
    IReadOnlyList<string> InjectionSignals);

/// <summary>
/// Constrói de forma determinística e segura o contexto de um chamado para
/// prompts de IA (resumo executivo, triagem, resposta sugerida e rascunho de KB).
/// - Aplica <see cref="EmailPromptInjectionGuard"/> em título, descrição, snapshot e comentários.
/// - Encapsula conteúdo não confiável em &lt;ticket_context nonce="..."&gt;.
/// - Injeta dados de máquina/SO apenas quando <see cref="Ticket.AgentId"/> estiver preenchido.
/// - Guarda DbSets opcionais com <c>db.Model.FindEntityType(...) is not null</c> para testes InMemory parciais.
/// </summary>
public sealed class TicketAiContextBuilder(DiscoveryDbContext db)
{
    public async Task<TicketAiContextResult> BuildAsync(
        Ticket ticket,
        bool includeInternalNotes,
        bool includeDepartments,
        int maxContextChars,
        CancellationToken ct = default)
    {
        var signals = new List<string>();
        var isInjectionSuspected = false;

        string InspectAndClean(string? raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            var (cleaned, suspiciousUnicode) = EmailPromptInjectionGuard.StripInvisibleUnicode(raw);
            var assessment = EmailPromptInjectionGuard.Analyze(cleaned, false, suspiciousUnicode);
            if (assessment.IsSuspicious)
            {
                isInjectionSuspected = true;
                foreach (var signal in assessment.Signals)
                {
                    if (!signals.Contains(signal, StringComparer.Ordinal))
                        signals.Add(signal);
                }
            }
            return cleaned;
        }

        var cleanTitle = InspectAndClean(ticket.Title);
        var cleanDescription = InspectAndClean(ticket.Description);
        var cleanSnapshot = InspectAndClean(ticket.SubmissionSnapshotMarkdown);
        var cleanCategory = InspectAndClean(ticket.Category);

        // Comentários não-excluídos (filtrando notas internas quando desabilitado)
        var commentItems = new List<(Guid Id, DateTimeOffset CreatedAtUtc, bool IsInternal, string Author, string CleanContent)>();
        var totalCommentChars = 0;

        if (db.Model.FindEntityType(typeof(TicketComment)) is not null)
        {
            var query = db.TicketComments.AsNoTracking()
                .Where(c => c.TicketId == ticket.Id && c.DeletedAt == null);

            if (!includeInternalNotes)
                query = query.Where(c => !c.IsInternal);

            var rawComments = await query
                .OrderBy(c => c.CreatedAt)
                .ThenBy(c => c.Id)
                .Select(c => new { c.Id, c.CreatedAt, c.IsInternal, c.Author, c.Content })
                .ToListAsync(ct);

            foreach (var c in rawComments)
            {
                var cleanedBody = InspectAndClean(c.Content);
                var cleanedAuthor = InspectAndClean(c.Author);
                totalCommentChars += cleanedBody.Length;
                commentItems.Add((c.Id, ToUtcOffset(c.CreatedAt), c.IsInternal, cleanedAuthor, cleanedBody));
            }
        }

        // Contexto de máquina: SOMENTE quando ticket.AgentId.HasValue
        string? agentSummaryLine = null;
        string? agentCanonical = null;
        if (ticket.AgentId.HasValue && ticket.AgentId.Value != Guid.Empty
            && db.Model.FindEntityType(typeof(Agent)) is not null)
        {
            var agent = await db.Agents.AsNoTracking()
                .Where(a => a.Id == ticket.AgentId.Value)
                .Select(a => new { a.Id, a.Hostname, a.OperatingSystem, a.OsVersion, a.Status })
                .FirstOrDefaultAsync(ct);

            if (agent is not null)
            {
                var osText = string.Join(" ", new[] { agent.OperatingSystem, agent.OsVersion }
                    .Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
                var cleanHostname = InspectAndClean(agent.Hostname);
                var cleanOs = InspectAndClean(osText);
                agentSummaryLine = string.IsNullOrEmpty(cleanOs)
                    ? $"Agente vinculado: Hostname={cleanHostname} | Status={agent.Status}"
                    : $"Agente vinculado: Hostname={cleanHostname} | SO={cleanOs} | Status={agent.Status}";
                agentCanonical = $"{agent.Id:D}|{cleanHostname}|{cleanOs}|{agent.Status}";
            }
        }

        // Departamentos válidos (apenas quando solicitado, ex.: triagem)
        List<string>? departments = null;
        if (includeDepartments && db.Model.FindEntityType(typeof(Department)) is not null)
        {
            departments = await db.Departments.AsNoTracking()
                .Where(d => d.IsActive && (d.ClientId == null || d.ClientId == ticket.ClientId))
                .OrderBy(d => d.Name)
                .Take(20)
                .Select(d => d.Name)
                .ToListAsync(ct);
        }

        var lastActivityAtUtc = ToUtcOffset(ticket.CreatedAt);
        foreach (var c in commentItems)
        {
            if (c.CreatedAtUtc > lastActivityAtUtc)
                lastActivityAtUtc = c.CreatedAtUtc;
        }

        var sourceContentHash = ComputeSourceHash(
            cleanTitle,
            cleanDescription,
            cleanCategory,
            ticket.Priority.ToString(),
            cleanSnapshot,
            includeInternalNotes,
            agentCanonical,
            commentItems);

        var nonce = Guid.NewGuid().ToString("N")[..12];
        var inner = BuildInnerContext(
            ticket,
            cleanTitle,
            cleanDescription,
            cleanCategory,
            cleanSnapshot,
            agentSummaryLine,
            commentItems,
            departments,
            maxContextChars,
            nonce);

        var userMessage = $"<ticket_context nonce=\"{nonce}\">\n{inner}\n</ticket_context>";

        return new TicketAiContextResult(
            UserMessage: userMessage,
            Nonce: nonce,
            SourceContentHash: sourceContentHash,
            NonDeletedCommentCount: commentItems.Count,
            TotalCharCount: cleanDescription.Length + totalCommentChars,
            LastActivityAtUtc: lastActivityAtUtc,
            IsInjectionSuspected: isInjectionSuspected,
            InjectionSignals: signals);
    }

    private static string BuildInnerContext(
        Ticket ticket,
        string cleanTitle,
        string cleanDescription,
        string cleanCategory,
        string cleanSnapshot,
        string? agentSummaryLine,
        List<(Guid Id, DateTimeOffset CreatedAtUtc, bool IsInternal, string Author, string CleanContent)> commentItems,
        List<string>? departments,
        int maxContextChars,
        string nonce)
    {
        const string tag = "ticket_context";
        var sb = new StringBuilder();
        sb.AppendLine($"Título: {EmailPromptInjectionGuard.EscapeForDelimiter(cleanTitle, tag)}");
        sb.AppendLine($"Descrição: {EmailPromptInjectionGuard.EscapeForDelimiter(cleanDescription, tag)}");
        sb.AppendLine($"Categoria: {(string.IsNullOrWhiteSpace(cleanCategory) ? "N/A" : EmailPromptInjectionGuard.EscapeForDelimiter(cleanCategory, tag))}");
        sb.AppendLine($"Prioridade: {ticket.Priority}");
        if (ticket.SlaExpiresAt.HasValue)
            sb.AppendLine($"Prazo SLA (UTC): {ticket.SlaExpiresAt.Value:yyyy-MM-dd HH:mm}");
        if (!string.IsNullOrWhiteSpace(cleanSnapshot))
            sb.AppendLine($"Formulário de abertura:\n{EmailPromptInjectionGuard.EscapeForDelimiter(cleanSnapshot, tag)}");
        if (!string.IsNullOrWhiteSpace(agentSummaryLine))
            sb.AppendLine(EmailPromptInjectionGuard.EscapeForDelimiter(agentSummaryLine, tag));

        if (commentItems.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Histórico de comentários (mais antigos primeiro):");
            foreach (var c in commentItems)
            {
                var scope = c.IsInternal ? "[Nota interna]" : "[Público]";
                var author = string.IsNullOrWhiteSpace(c.Author) ? "Sistema" : EmailPromptInjectionGuard.EscapeForDelimiter(c.Author, tag);
                var body = c.CleanContent.Length > 1000 ? c.CleanContent[..1000] + "..." : c.CleanContent;
                body = EmailPromptInjectionGuard.EscapeForDelimiter(body, tag);
                sb.AppendLine($"- {c.CreatedAtUtc:yyyy-MM-dd HH:mm} UTC {scope} ({author}): {body}");
            }
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("Histórico de comentários: Nenhum comentário registrado até o momento.");
        }

        if (departments is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine($"Departamentos válidos: {EmailPromptInjectionGuard.EscapeForDelimiter(string.Join(", ", departments), tag)}");
        }

        var inner = sb.ToString().TrimEnd();
        var wrapperOverhead = $"<ticket_context nonce=\"{nonce}\">\n\n</ticket_context>".Length;
        if (maxContextChars > wrapperOverhead + 64 && inner.Length + wrapperOverhead > maxContextChars)
        {
            var maxInner = Math.Max(64, maxContextChars - wrapperOverhead - 3);
            inner = inner[..maxInner] + "...";
        }

        return inner;
    }

    private static string ComputeSourceHash(
        string title,
        string description,
        string category,
        string priority,
        string snapshot,
        bool includeInternalNotes,
        string? agentCanonical,
        List<(Guid Id, DateTimeOffset CreatedAtUtc, bool IsInternal, string Author, string CleanContent)> comments)
    {
        var sb = new StringBuilder();
        sb.Append("title=").AppendLine(title);
        sb.Append("desc=").AppendLine(description);
        sb.Append("cat=").AppendLine(category);
        sb.Append("prio=").AppendLine(priority);
        sb.Append("snap=").AppendLine(snapshot);
        sb.Append("internal=").AppendLine(includeInternalNotes ? "1" : "0");
        if (!string.IsNullOrEmpty(agentCanonical))
            sb.Append("agent=").AppendLine(agentCanonical);

        foreach (var c in comments)
        {
            sb.Append("comment=")
              .Append(c.Id.ToString("D")).Append('|')
              .Append(c.CreatedAtUtc.ToUnixTimeMilliseconds()).Append('|')
              .Append(c.IsInternal ? '1' : '0').Append('|')
              .AppendLine(c.CleanContent);
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static DateTimeOffset ToUtcOffset(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : dt.ToUniversalTime();
        return new DateTimeOffset(utc);
    }
}
