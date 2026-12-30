using System.Text.Json;
using Discovery.Core.Enums;
using Discovery.Core.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

public partial class ReportDatasetQueryService
{
    private async Task<ReportQueryResult> QueryTicketsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var workflowStateId = GetGuid(filters, "workflowStateId");
        var templateId = GetGuid(filters, "templateId");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var orderBy = GetEnum(filters, "orderBy", TicketsOrderBy.Timestamp);
        var descending = GetSortDescending(filters, defaultValue: true);

        var query = _db.Tickets.AsNoTracking().Where(x => x.DeletedAt == null);

        if (clientId.HasValue)
            query = query.Where(x => x.ClientId == clientId.Value);

        if (siteId.HasValue)
            query = query.Where(x => x.SiteId == siteId.Value);
        if (workflowStateId.HasValue)
            query = query.Where(x => x.WorkflowStateId == workflowStateId.Value);
        if (templateId.HasValue)
            query = query.Where(x => x.TemplateId == templateId.Value);
        if (from.HasValue)
            query = query.Where(x => x.CreatedAt >= from.Value);
        if (to.HasValue)
            query = query.Where(x => x.CreatedAt <= to.Value);

        var orderedQuery = orderBy switch
        {
            TicketsOrderBy.Priority => descending
                ? query.OrderByDescending(x => x.Priority).ThenByDescending(x => x.CreatedAt)
                : query.OrderBy(x => x.Priority).ThenByDescending(x => x.CreatedAt),
            TicketsOrderBy.SlaBreached => descending
                ? query.OrderByDescending(x => x.SlaBreached).ThenByDescending(x => x.CreatedAt)
                : query.OrderBy(x => x.SlaBreached).ThenByDescending(x => x.CreatedAt),
            TicketsOrderBy.ClosedAt => descending
                ? query.OrderByDescending(x => x.ClosedAt).ThenByDescending(x => x.CreatedAt)
                : query.OrderBy(x => x.ClosedAt).ThenByDescending(x => x.CreatedAt),
            _ => descending
                ? query.OrderByDescending(x => x.CreatedAt)
                : query.OrderBy(x => x.CreatedAt)
        };

        var rowsRaw = await (
            from t in orderedQuery.Take(limit)
            join c in _db.Clients.AsNoTracking() on t.ClientId equals c.Id into cj
            from c in cj.DefaultIfEmpty()
            join s in _db.Sites.AsNoTracking() on t.SiteId equals s.Id into sj
            from s in sj.DefaultIfEmpty()
            join a in _db.Agents.AsNoTracking() on t.AgentId equals a.Id into aj
            from a in aj.DefaultIfEmpty()
            join d in _db.Departments.AsNoTracking() on t.DepartmentId equals d.Id into dj
            from d in dj.DefaultIfEmpty()
            join ws in _db.WorkflowStates.AsNoTracking() on t.WorkflowStateId equals ws.Id into wsj
            from ws in wsj.DefaultIfEmpty()
            join u in _db.Users.AsNoTracking() on t.AssignedToUserId equals u.Id into uj
            from u in uj.DefaultIfEmpty()
            select new
            {
                t.Id,
                t.ClientId,
                ClientName = c != null ? c.Name : null,
                t.SiteId,
                SiteName = s != null ? s.Name : null,
                t.AgentId,
                AgentHostname = a != null ? (a.DisplayName ?? a.Hostname) : null,
                t.DepartmentId,
                DepartmentName = d != null ? d.Name : null,
                t.Category,
                t.AssignedToUserId,
                AssignedToUserName = u != null ? (!string.IsNullOrWhiteSpace(u.FullName) ? u.FullName : u.Login) : null,
                t.Title,
                t.Priority,
                t.WorkflowStateId,
                WorkflowStateName = ws != null ? ws.Name : null,
                t.SlaExpiresAt,
                t.SlaFirstResponseExpiresAt,
                t.FirstRespondedAt,
                t.SlaPausedSeconds,
                t.SlaBreached,
                t.Rating,
                t.RatedAt,
                t.CreatedAt,
                t.ClosedAt,
                t.TemplateId,
                t.TemplateName
            })
            .ToListAsync(cancellationToken);

        var nowUtc = DateTime.UtcNow;

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.Id,
                ["clientId"] = x.ClientId,
                ["clientName"] = x.ClientName,
                ["siteId"] = x.SiteId,
                ["siteName"] = x.SiteName,
                ["agentId"] = x.AgentId,
                ["agentHostname"] = x.AgentHostname,
                ["departmentId"] = x.DepartmentId,
                ["departmentName"] = x.DepartmentName,
                ["category"] = x.Category,
                ["assignedToUserId"] = x.AssignedToUserId,
                ["assignedToUserName"] = x.AssignedToUserName,
                ["title"] = x.Title,
                ["priority"] = x.Priority.ToString(),
                ["workflowStateId"] = x.WorkflowStateId,
                ["workflowStateName"] = x.WorkflowStateName,
                ["slaExpiresAt"] = x.SlaExpiresAt,
                ["slaFirstResponseExpiresAt"] = x.SlaFirstResponseExpiresAt,
                ["firstRespondedAt"] = x.FirstRespondedAt,
                ["slaPausedSeconds"] = x.SlaPausedSeconds,
                ["slaBreached"] = x.SlaBreached,
                ["rating"] = x.Rating,
                ["ratedAt"] = x.RatedAt,
                ["agingBucket"] = ComputeAgingBucket(x.CreatedAt, x.ClosedAt, nowUtc),
                ["createdAt"] = x.CreatedAt,
                ["closedAt"] = x.ClosedAt,
                ["templateId"] = x.TemplateId,
                ["templateName"] = x.TemplateName
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "departmentId", "departmentName", "category", "assignedToUserId", "assignedToUserName", "title", "priority", "workflowStateId", "workflowStateName", "slaExpiresAt", "slaFirstResponseExpiresAt", "firstRespondedAt", "slaPausedSeconds", "slaBreached", "rating", "ratedAt", "agingBucket", "createdAt", "closedAt", "templateId", "templateName"],
            Rows = rows
        };
    }

    public static string ComputeAgingBucket(DateTime createdAt, DateTime? closedAt, DateTime nowUtc)
    {
        var end = closedAt ?? nowUtc;
        var days = (end - createdAt).TotalDays;
        if (days < 1) return "0-1d";
        if (days < 3) return "1-3d";
        if (days < 7) return "3-7d";
        if (days < 14) return "7-14d";
        if (days < 30) return "14-30d";
        return "30d+";
    }

    private async Task<ReportQueryResult> QueryTicketActivityAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var ticketId = GetGuid(filters, "ticketId");
        var action = GetString(filters, "action");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from log in _db.TicketActivityLogs.AsNoTracking()
            join ticket in _db.Tickets.AsNoTracking().Where(t => t.DeletedAt == null) on log.TicketId equals ticket.Id
            select new { log, ticket.ClientId, ticket.SiteId };

        if (clientId.HasValue) query = query.Where(x => x.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.SiteId == siteId.Value);
        if (ticketId.HasValue) query = query.Where(x => x.log.TicketId == ticketId.Value);
        if (!string.IsNullOrWhiteSpace(action))
        {
            if (Enum.TryParse<TicketActivityType>(action.Trim(), ignoreCase: true, out var actionEnum))
                query = query.Where(x => x.log.Type == actionEnum);
            else
                return new ReportQueryResult { Columns = ["id", "ticketId", "clientId", "action", "changedBy", "oldValue", "newValue", "createdAt"], Rows = [] };
        }
        if (from.HasValue) query = query.Where(x => x.log.CreatedAt >= from.Value);
        if (to.HasValue) query = query.Where(x => x.log.CreatedAt <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.log.CreatedAt)
            : query.OrderBy(x => x.log.CreatedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw.Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = x.log.Id, ["ticketId"] = x.log.TicketId, ["clientId"] = x.ClientId,
            ["action"] = x.log.Type.ToString(), ["changedBy"] = x.log.ChangedByUserId?.ToString(),
            ["oldValue"] = x.log.OldValue, ["newValue"] = x.log.NewValue,
            ["createdAt"] = x.log.CreatedAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "ticketId", "clientId", "action", "changedBy", "oldValue", "newValue", "createdAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryTicketEscalationsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var escalationLevel = GetInt(filters, "escalationLevel");
        var descending = GetSortDescending(filters, defaultValue: false);

        var query =
            from rule in _db.TicketEscalationRules.AsNoTracking()
            join profile in _db.WorkflowProfiles.AsNoTracking() on rule.WorkflowProfileId equals profile.Id into profiles
            from profile in profiles.DefaultIfEmpty()
            select new { rule, ClientId = profile != null ? profile.ClientId : (Guid?)null };

        if (clientId.HasValue)
            query = query.Where(x => x.ClientId == clientId.Value);
        if (escalationLevel.HasValue)
            query = query.Where(x => x.rule.EscalationLevel == escalationLevel.Value);

        query = descending
            ? query.OrderByDescending(x => x.rule.Name)
            : query.OrderBy(x => x.rule.Name);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw.Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = x.rule.Id, ["clientId"] = x.ClientId, ["name"] = x.rule.Name,
            ["escalationLevel"] = x.rule.EscalationLevel, ["isActive"] = x.rule.IsActive,
            ["createdAt"] = x.rule.CreatedAt, ["updatedAt"] = x.rule.UpdatedAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "name", "escalationLevel", "isActive", "createdAt", "updatedAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryTicketAnswersAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var templateId = GetGuid(filters, "templateId");
        var questionKey = GetString(filters, "questionKey");
        var valueText = GetString(filters, "valueText");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var tickets = _db.Tickets.AsNoTracking()
            .Where(t => t.DeletedAt == null)
            .Select(t => new { t.Id, t.Title, t.ClientId, t.SiteId, t.AgentId, t.TemplateName });

        var joined =
            from answer in _db.TicketAnswers.AsNoTracking().Where(a => !a.IsSensitive)
            join ticket in tickets on answer.TicketId equals ticket.Id
            select new { answer, ticket };

        if (clientId.HasValue) joined = joined.Where(x => x.ticket.ClientId == clientId.Value);
        if (siteId.HasValue) joined = joined.Where(x => x.ticket.SiteId == siteId.Value);
        if (templateId.HasValue) joined = joined.Where(x => x.answer.TemplateId == templateId.Value);
        if (!string.IsNullOrWhiteSpace(questionKey)) joined = joined.Where(x => x.answer.QuestionKey == questionKey);
        if (!string.IsNullOrWhiteSpace(valueText)) joined = joined.Where(x => x.answer.ValueText == valueText);
        if (from.HasValue) joined = joined.Where(x => x.answer.CreatedAt >= from.Value);
        if (to.HasValue) joined = joined.Where(x => x.answer.CreatedAt <= to.Value);

        joined = descending
            ? joined.OrderByDescending(x => x.answer.CreatedAt)
            : joined.OrderBy(x => x.answer.CreatedAt);

        var rowsRaw = await joined.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw.Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["ticketId"] = x.ticket.Id,
            ["ticketTitle"] = x.ticket.Title,
            ["clientId"] = x.ticket.ClientId,
            ["siteId"] = x.ticket.SiteId,
            ["agentId"] = x.ticket.AgentId,
            ["templateId"] = x.answer.TemplateId,
            ["templateName"] = x.ticket.TemplateName,
            ["questionKey"] = x.answer.QuestionKey,
            ["questionLabel"] = x.answer.QuestionLabel,
            ["valueText"] = x.answer.ValueText,
            ["createdAt"] = x.answer.CreatedAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["ticketId", "ticketTitle", "clientId", "siteId", "agentId", "templateId", "templateName", "questionKey", "questionLabel", "valueText", "createdAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryCustomFieldsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var entityName = GetString(filters, "entityName");
        var descending = GetSortDescending(filters, defaultValue: false);

        var query = _db.CustomFieldDefinitions.AsNoTracking().AsQueryable();
        if (clientId.HasValue)
        {
            var clientDeptIds = _db.Departments.AsNoTracking()
                .Where(d => d.ClientId == clientId.Value)
                .Select(d => d.Id);
            query = query.Where(x =>
                x.ScopeType == CustomFieldScopeType.Server ||
                (x.DepartmentId.HasValue && clientDeptIds.Contains(x.DepartmentId.Value)));
        }
        if (!string.IsNullOrWhiteSpace(entityName))
        {
            var normalized = entityName.Trim().ToLowerInvariant();
            if (Enum.TryParse<CustomFieldScopeType>(normalized, ignoreCase: true, out var scopeEnum))
                query = query.Where(x => x.ScopeType == scopeEnum);
        }

        query = descending
            ? query.OrderByDescending(x => x.Name)
            : query.OrderBy(x => x.ScopeType).ThenBy(x => x.Name);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw.Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = x.Id, ["clientId"] = (Guid?)null, ["entityName"] = x.ScopeType.ToString(),
            ["fieldName"] = x.Name, ["valueType"] = x.ValueType.ToString(),
            ["isRequired"] = x.IsRequired, ["isActive"] = x.IsActive,
            ["createdAt"] = x.CreatedAt, ["updatedAt"] = x.UpdatedAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "entityName", "fieldName", "valueType", "isRequired", "isActive", "createdAt", "updatedAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryKnowledgeBaseAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var status = GetString(filters, "status");
        var category = GetString(filters, "category");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query = _db.KnowledgeArticles.AsNoTracking().Where(x => x.DeletedAt == null).AsQueryable();
        if (clientId.HasValue) query = query.Where(x => x.ClientId == null || x.ClientId == clientId.Value);
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalizedStatus = status.Trim().ToLowerInvariant();
            query = query.Where(x => x.Status.ToLower() == normalizedStatus);
        }
        if (!string.IsNullOrWhiteSpace(category)) query = query.Where(x => x.Category == category);

        query = descending
            ? query.OrderByDescending(x => x.UpdatedAt)
            : query.OrderBy(x => x.Title);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw.Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["id"] = x.Id, ["clientId"] = x.ClientId, ["title"] = x.Title,
            ["category"] = x.Category, ["status"] = x.Status.ToString(),
            ["author"] = x.Author, ["updatedAt"] = x.UpdatedAt,
            ["createdAt"] = x.CreatedAt
        }).ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "title", "category", "status", "author", "updatedAt", "createdAt"],
            Rows = rows
        };
    }
}
