using Discovery.Core.Cqrs.Tickets.Dtos;
using Discovery.Core.Cqrs.Tickets.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Implementação de ITicketQueryService usando EF Core com AsNoTracking.
/// Para queries de alta performance (Dashboard), usar Dapper diretamente.
/// </summary>
public sealed class TicketQueryService : ITicketQueryService
{
    /// <summary>EntityType dos anexos de nível COMENTÁRIO (conversa) na tabela attachments.</summary>
    private const string CommentEntityType = "TicketComment";

    private readonly DiscoveryDbContext _db;

    public TicketQueryService(DiscoveryDbContext db)
    {
        _db = db;
    }

    public async Task<CursorPageDto<TicketListItemDto>> ListTicketsAsync(
        TicketFilterQuery filter, CancellationToken ct = default)
    {
        var f = filter;
        var query = _db.Tickets.AsNoTracking().Where(t => t.DeletedAt == null);

        if (f.ClientId.HasValue) query = query.Where(t => t.ClientId == f.ClientId.Value);
        if (f.SiteId.HasValue) query = query.Where(t => t.SiteId == f.SiteId.Value);
        if (f.AgentId.HasValue) query = query.Where(t => t.AgentId == f.AgentId.Value);
        if (f.DepartmentId.HasValue) query = query.Where(t => t.DepartmentId == f.DepartmentId.Value);
        if (f.WorkflowStateId.HasValue) query = query.Where(t => t.WorkflowStateId == f.WorkflowStateId.Value);
        if (f.WorkflowProfileId.HasValue) query = query.Where(t => t.WorkflowProfileId == f.WorkflowProfileId.Value);
        if (f.AssignedToUserId.HasValue) query = query.Where(t => t.AssignedToUserId == f.AssignedToUserId.Value);
        if (f.Priority.HasValue) query = query.Where(t => t.Priority == f.Priority.Value);
        if (f.TemplateId.HasValue) query = query.Where(t => t.TemplateId == f.TemplateId.Value);
        // Respostas do mini questionário (chave/valor, exato ou "contém").
        query = query.WhereHasAnswer(_db.TicketAnswers, f.AnswerKey, f.AnswerValue, f.AnswerMatch);
        if (f.SlaBreached.HasValue) query = query.Where(t => t.SlaBreached == f.SlaBreached.Value);
        if (f.IsClosed.HasValue)
            query = f.IsClosed.Value
                ? query.Where(t => t.ClosedAt != null)
                : query.Where(t => t.ClosedAt == null);

        // Row-level security (mesmo padrão de TicketRepository.GetAllPageAsync/LogRepository).
        if (!f.HasGlobalAccess)
        {
            var allowedClientIds = (f.AllowedClientIds ?? []).Distinct().ToArray();
            var allowedSiteIds = (f.AllowedSiteIds ?? []).Distinct().ToArray();
            if (allowedClientIds.Length == 0 && allowedSiteIds.Length == 0)
            {
                var emptyLimit = Math.Clamp(f.Limit, 1, 200);
                return new CursorPageDto<TicketListItemDto>(Array.Empty<TicketListItemDto>(), 0, f.Cursor, null, false, emptyLimit);
            }

            query = query.Where(t =>
                allowedClientIds.Contains(t.ClientId) ||
                (t.SiteId.HasValue && allowedSiteIds.Contains(t.SiteId.Value)));
        }

        if (!string.IsNullOrWhiteSpace(f.Text))
        {
            // Busca ampla: título, descrição, categoria e respostas do questionário.
            query = query.WhereMatchesText(_db.TicketAnswers, f.Text.Trim());
        }
        // O cursor é Base64 "ticks|guidN" (EncodeCreatedAtCursor). O código antigo
        // tentava Guid.TryParse direto no Base64 e sempre falhava → paginação
        // regressava para a primeira página.
        if (CursorPaginationHelper.TryDecodeCreatedAtCursor(f.Cursor, out var cursorCreatedAt, out var cursorId))
            query = CursorPaginationHelper.ApplyCreatedAtCursor(query, cursorCreatedAt, cursorId, t => t.CreatedAt, t => t.Id);

        var hasClientUsersModel = _db.Model.FindEntityType(typeof(Discovery.Core.Entities.Portal.ClientUser)) is not null;
        var limit = Math.Clamp(f.Limit, 1, 200);
        var items = hasClientUsersModel
            ? await (
                from t in query
                join cu in _db.ClientUsers.AsNoTracking() on t.RequesterClientUserId equals cu.Id into cuJoin
                from cu in cuJoin.DefaultIfEmpty()
                orderby t.CreatedAt descending, t.Id descending
                select new TicketListItemDto(
                    t.Id, t.ClientId, t.SiteId, t.Title, t.Priority,
                    t.WorkflowStateId, t.AssignedToUserId, t.SlaBreached, t.CreatedAt, t.ClosedAt,
                    t.TemplateId, t.TemplateName, t.DepartmentId, t.SlaHoldStartedAt != null,
                    t.RequesterClientUserId,
                    cu != null ? (!string.IsNullOrWhiteSpace(cu.FullName) ? cu.FullName : cu.Email) : null,
                    t.RequesterAuthMethod))
                .Take(limit + 1)
                .ToListAsync(ct)
            : await query
                .OrderByDescending(t => t.CreatedAt)
                .ThenByDescending(t => t.Id)
                .Take(limit + 1)
                .Select(t => new TicketListItemDto(
                    t.Id, t.ClientId, t.SiteId, t.Title, t.Priority,
                    t.WorkflowStateId, t.AssignedToUserId, t.SlaBreached, t.CreatedAt, t.ClosedAt,
                    t.TemplateId, t.TemplateName, t.DepartmentId, t.SlaHoldStartedAt != null,
                    t.RequesterClientUserId,
                    null,
                    t.RequesterAuthMethod))
                .ToListAsync(ct);

        var hm = items.Count > limit;
        var pg = hm ? items.Take(limit).ToList() : items;
        var nc = hm && pg.Count > 0
            ? CursorPaginationHelper.EncodeCreatedAtCursor(pg[^1].CreatedAt, pg[^1].Id)
            : null;

        return new CursorPageDto<TicketListItemDto>(pg, pg.Count, f.Cursor, nc, hm, limit);
    }

    public async Task<TicketDetailDto?> GetTicketByIdAsync(Guid id, CancellationToken ct = default)
    {
        var t = await _db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct);
        if (t is null) return null;

        string? clientUserName = null;
        string? clientUserEmail = null;
        if (t.RequesterClientUserId.HasValue
            && _db.Model.FindEntityType(typeof(Discovery.Core.Entities.Portal.ClientUser)) is not null)
        {
            var cu = await _db.ClientUsers.AsNoTracking()
                .Where(u => u.Id == t.RequesterClientUserId.Value)
                .Select(u => new { u.FullName, u.Email })
                .FirstOrDefaultAsync(ct);
            if (cu is not null)
            {
                clientUserName = !string.IsNullOrWhiteSpace(cu.FullName) ? cu.FullName : cu.Email;
                clientUserEmail = cu.Email;
            }
        }

        return new TicketDetailDto(t.Id, t.ClientId, t.SiteId, t.AgentId, t.Title,
            t.Description, t.Category, t.Priority, t.WorkflowStateId, t.AssignedToUserId,
            t.SlaExpiresAt, t.SlaBreached, t.CreatedAt, t.UpdatedAt, t.ClosedAt, t.DaysOpen,
            t.Rating, t.RatingFeedback, t.RatedAt, t.RatedBy, t.SubmissionSnapshotMarkdown, t.TemplateId, t.TemplateName,
            t.RequesterUserId, t.DepartmentId, t.WorkflowProfileId,
            t.RequesterClientUserId, clientUserName, clientUserEmail, t.RequesterAuthMethod);
    }

    public async Task<IReadOnlyList<TicketAnswerDto>> GetAnswersAsync(Guid ticketId, CancellationToken ct = default)
    {
        return await _db.TicketAnswers
            .AsNoTracking()
            .Where(a => a.TicketId == ticketId)
            // Ordem das perguntas definida no template (fallback: chave).
            .OrderBy(a => a.SortOrder).ThenBy(a => a.QuestionKey)
            .Select(a => new TicketAnswerDto(a.QuestionKey, a.QuestionLabel, a.ValueText, a.ValueJson, a.CreatedAt))
            .ToListAsync(ct);
    }

    public async Task<CursorPageDto<TicketCommentDto>> GetCommentsAsync(
        Guid ticketId, string? cursor, int limit, bool includeInternal = false, CancellationToken ct = default)
    {
        var ticketInfo = await _db.Tickets.AsNoTracking()
            .Where(t => t.Id == ticketId)
            .Select(t => new { t.Id, t.RequesterClientUserId, t.RequesterAuthMethod })
            .FirstOrDefaultAsync(ct);
        if (ticketInfo is null)
            return new CursorPageDto<TicketCommentDto>(Array.Empty<TicketCommentDto>(), 0, cursor, null, false, limit);

        var cq = _db.TicketComments.AsNoTracking().Where(c => c.TicketId == ticketId);
        // Notas internas: visíveis somente para quem pode editar o chamado.
        if (!includeInternal)
            cq = cq.Where(c => !c.IsInternal);
        if (!string.IsNullOrWhiteSpace(cursor)
            && CursorPaginationHelper.TryDecodeCreatedAtCursor(cursor, out var ca, out var ci))
            cq = cq.Where(c => c.CreatedAt < ca || (c.CreatedAt == ca && c.Id.CompareTo(ci) < 0));

        limit = Math.Clamp(limit, 1, 200);
        var items = await cq.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id)
            .Take(limit + 1)
            .Select(c => new TicketCommentDto(
                c.Id, c.Author, c.Content, c.IsInternal, c.CreatedAt, c.DeletedAt, c.DeletedBy, null,
                c.AuthorClientUserId,
                c.AuthorClientUserId != null && c.AuthorClientUserId == ticketInfo.RequesterClientUserId
                    ? ticketInfo.RequesterAuthMethod
                    : null,
                c.SourceChannel,
                c.AiAnalysisJson))
            .ToListAsync(ct);

        var hm = items.Count > limit;
        var pg = hm ? items.Take(limit).ToList() : items;
        var nc = hm && pg.Count > 0
            ? CursorPaginationHelper.EncodeCreatedAtCursor(pg[^1].CreatedAt, pg[^1].Id)
            : null;

        // Anexos do nível comentário: UMA consulta para toda a página (sem N+1).
        if (pg.Count > 0)
        {
            var commentIds = pg.Select(c => c.Id).ToList();
            var rows = await _db.Attachments.AsNoTracking()
                .Where(a => a.EntityType == CommentEntityType
                    && a.DeletedAt == null
                    && commentIds.Contains(a.EntityId))
                .OrderBy(a => a.CreatedAt)
                .Select(a => new { a.Id, a.EntityId, a.FileName, a.ContentType, a.SizeBytes, a.UploadedBy, a.CreatedAt })
                .ToListAsync(ct);

            var byComment = rows
                .GroupBy(a => a.EntityId)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<TicketCommentAttachmentDto>)group
                        .Select(a => new TicketCommentAttachmentDto(
                            a.Id, a.FileName, a.ContentType, a.SizeBytes, a.UploadedBy, a.CreatedAt))
                        .ToList());

            for (var i = 0; i < pg.Count; i++)
            {
                if (byComment.TryGetValue(pg[i].Id, out var list))
                    pg[i] = pg[i] with { Attachments = list };
            }
        }

        return new CursorPageDto<TicketCommentDto>(pg, pg.Count, cursor, nc, hm, limit);
    }
}
