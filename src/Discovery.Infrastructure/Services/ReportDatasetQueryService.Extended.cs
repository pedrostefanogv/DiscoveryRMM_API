using System.Text.Json;
using Discovery.Core.Enums;
using Discovery.Core.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

public partial class ReportDatasetQueryService
{
    private async Task<ReportQueryResult> QueryTicketWorklogsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var ticketId = GetGuid(filters, "ticketId");
        var userId = GetGuid(filters, "userId");
        var isBillable = GetBool(filters, "isBillable");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from w in _db.TicketWorklogs.AsNoTracking()
            join t in _db.Tickets.AsNoTracking().Where(x => x.DeletedAt == null) on w.TicketId equals t.Id
            join c in _db.Clients.AsNoTracking() on t.ClientId equals c.Id into clientJoin
            from c in clientJoin.DefaultIfEmpty()
            join st in _db.Sites.AsNoTracking() on t.SiteId equals st.Id into siteJoin
            from st in siteJoin.DefaultIfEmpty()
            join u in _db.Users.AsNoTracking() on w.UserId equals u.Id into userJoin
            from u in userJoin.DefaultIfEmpty()
            select new { w, t, c, st, u };

        if (clientId.HasValue) query = query.Where(x => x.t.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.t.SiteId == siteId.Value);
        if (ticketId.HasValue) query = query.Where(x => x.w.TicketId == ticketId.Value);
        if (userId.HasValue) query = query.Where(x => x.w.UserId == userId.Value);
        if (isBillable.HasValue) query = query.Where(x => x.w.IsBillable == isBillable.Value);
        if (from.HasValue) query = query.Where(x => x.w.WorkDate >= from.Value);
        if (to.HasValue) query = query.Where(x => x.w.WorkDate <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.w.WorkDate).ThenByDescending(x => x.w.CreatedAt)
            : query.OrderBy(x => x.w.WorkDate).ThenBy(x => x.w.CreatedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.w.Id,
                ["ticketId"] = x.t.Id,
                ["ticketTitle"] = x.t.Title,
                ["clientId"] = x.t.ClientId,
                ["clientName"] = x.c != null ? x.c.Name : string.Empty,
                ["siteId"] = x.t.SiteId,
                ["siteName"] = x.st != null ? x.st.Name : null,
                ["userId"] = x.w.UserId,
                ["userName"] = x.u != null ? (!string.IsNullOrWhiteSpace(x.u.FullName) ? x.u.FullName : x.u.Login) : x.w.UserId.ToString(),
                ["minutes"] = x.w.Minutes,
                ["description"] = x.w.Description,
                ["isBillable"] = x.w.IsBillable,
                ["workDate"] = x.w.WorkDate,
                ["createdAt"] = x.w.CreatedAt
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "ticketId", "ticketTitle", "clientId", "clientName", "siteId", "siteName", "userId", "userName", "minutes", "description", "isBillable", "workDate", "createdAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryAiCostUsageAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var agentId = GetGuid(filters, "agentId");
        var sessionId = GetGuid(filters, "sessionId");
        var role = GetString(filters, "role");
        var modelVersion = GetString(filters, "modelVersion");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from m in _db.AiChatMessages.AsNoTracking()
            join s in _db.AiChatSessions.AsNoTracking().Where(x => x.DeletedAt == null) on m.SessionId equals s.Id
            join c in _db.Clients.AsNoTracking() on s.ClientId equals c.Id into cliJoin
            from c in cliJoin.DefaultIfEmpty()
            join st in _db.Sites.AsNoTracking() on s.SiteId equals st.Id into stJoin
            from st in stJoin.DefaultIfEmpty()
            join ag in _db.Agents.AsNoTracking() on s.AgentId equals ag.Id into agJoin
            from ag in agJoin.DefaultIfEmpty()
            select new { m, s, c, st, ag };

        if (clientId.HasValue) query = query.Where(x => x.s.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.s.SiteId == siteId.Value);
        if (agentId.HasValue) query = query.Where(x => x.s.AgentId == agentId.Value);
        if (sessionId.HasValue) query = query.Where(x => x.m.SessionId == sessionId.Value);
        if (!string.IsNullOrWhiteSpace(role)) query = query.Where(x => x.m.Role == role.Trim());
        if (!string.IsNullOrWhiteSpace(modelVersion)) query = query.Where(x => x.m.ModelVersion == modelVersion.Trim());
        if (from.HasValue) query = query.Where(x => x.m.CreatedAt >= from.Value);
        if (to.HasValue) query = query.Where(x => x.m.CreatedAt <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.m.CreatedAt)
            : query.OrderBy(x => x.m.CreatedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.m.Id,
                ["sessionId"] = x.m.SessionId,
                ["clientId"] = x.s.ClientId,
                ["clientName"] = x.c != null ? x.c.Name : null,
                ["siteId"] = x.s.SiteId,
                ["siteName"] = x.st != null ? x.st.Name : null,
                ["agentId"] = x.s.AgentId,
                ["agentHostname"] = x.ag != null ? (x.ag.DisplayName ?? x.ag.Hostname) : null,
                ["role"] = x.m.Role,
                ["modelVersion"] = x.m.ModelVersion,
                ["tokensUsed"] = x.m.TokensUsed,
                ["latencyMs"] = x.m.LatencyMs,
                ["toolName"] = x.m.ToolName,
                ["feedbackScore"] = x.m.FeedbackScore,
                ["createdAt"] = x.m.CreatedAt
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "sessionId", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "role", "modelVersion", "tokensUsed", "latencyMs", "toolName", "feedbackScore", "createdAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryTechnicianMetricsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var userId = GetGuid(filters, "userId");
        var windowDays = GetInt(filters, "windowDays");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var columns = new[]
        {
            "id", "userId", "clientId", "clientName", "userName", "windowDays", "computedAt",
            "assignedTotal", "resolvedTotal", "openNow", "avgFirstResponseMinutes",
            "avgResolutionMinutes", "p90ResolutionMinutes", "slaBreachRate",
            "reopenRate", "csatAverage", "csatRatedCount", "difficultyAverage"
        };

        var query =
            from m in _db.TechnicianMetricsSnapshots.AsNoTracking()
            join u in _db.Users.AsNoTracking() on m.UserId equals u.Id into userJoin
            from u in userJoin.DefaultIfEmpty()
            join c in _db.Clients.AsNoTracking() on m.ClientId equals c.Id into cliJoin
            from c in cliJoin.DefaultIfEmpty()
            select new { m, u, c };

        if (userId.HasValue) query = query.Where(x => x.m.UserId == userId.Value);
        if (windowDays.HasValue) query = query.Where(x => x.m.WindowDays == windowDays.Value);
        if (from.HasValue) query = query.Where(x => x.m.ComputedAt >= from.Value);
        if (to.HasValue) query = query.Where(x => x.m.ComputedAt <= to.Value);

        // Segregação multi-tenant real: quando filtrado por cliente, usa APENAS
        // snapshots do próprio cliente (sem expor métricas globais de outros clientes).
        if (clientId.HasValue)
            query = query.Where(x => x.m.ClientId == clientId.Value);
        else
            query = query.Where(x => x.m.ClientId == null);

        query = descending
            ? query.OrderByDescending(x => x.m.ComputedAt)
            : query.OrderBy(x => x.m.ComputedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.m.Id,
                ["userId"] = x.m.UserId,
                ["clientId"] = x.m.ClientId,
                ["clientName"] = x.c != null ? x.c.Name : "Global",
                ["userName"] = x.u != null ? (!string.IsNullOrWhiteSpace(x.u.FullName) ? x.u.FullName : x.u.Login) : x.m.UserId.ToString(),
                ["windowDays"] = x.m.WindowDays,
                ["computedAt"] = x.m.ComputedAt,
                ["assignedTotal"] = x.m.AssignedTotal,
                ["resolvedTotal"] = x.m.ResolvedTotal,
                ["openNow"] = x.m.OpenNow,
                ["avgFirstResponseMinutes"] = x.m.AvgFirstResponseMinutes,
                ["avgResolutionMinutes"] = x.m.AvgResolutionMinutes,
                ["p90ResolutionMinutes"] = x.m.P90ResolutionMinutes,
                ["slaBreachRate"] = x.m.SlaBreachRate,
                ["reopenRate"] = x.m.ReopenRate,
                ["csatAverage"] = x.m.CsatAverage,
                ["csatRatedCount"] = x.m.CsatRatedCount,
                ["difficultyAverage"] = x.m.DifficultyAverage
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = columns,
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryRemoteSessionsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var agentId = GetGuid(filters, "agentId");
        var userId = GetGuid(filters, "userId");
        var ticketId = GetGuid(filters, "ticketId");
        var status = GetString(filters, "status");
        var kind = GetString(filters, "kind");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from rs in _db.RemoteSessions.AsNoTracking()
            join ag in _db.Agents.AsNoTracking() on rs.AgentId equals ag.Id
            join st in _db.Sites.AsNoTracking() on ag.SiteId equals st.Id
            join cli in _db.Clients.AsNoTracking() on st.ClientId equals cli.Id
            join u in _db.Users.AsNoTracking() on rs.UserId equals u.Id into userJoin
            from u in userJoin.DefaultIfEmpty()
            where ag.DeletedAt == null
            select new { rs, ag, st, cli, u };

        if (clientId.HasValue) query = query.Where(x => x.st.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.st.Id == siteId.Value);
        if (agentId.HasValue) query = query.Where(x => x.rs.AgentId == agentId.Value);
        if (userId.HasValue) query = query.Where(x => x.rs.UserId == userId.Value);
        if (ticketId.HasValue) query = query.Where(x => x.rs.TicketId == ticketId.Value);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.rs.Status == status.Trim());
        if (!string.IsNullOrWhiteSpace(kind))
        {
            if (Enum.TryParse<RemoteSessionKind>(kind.Trim(), ignoreCase: true, out var kindEnum))
                query = query.Where(x => x.rs.Kind == kindEnum);
            else
                return new ReportQueryResult { Columns = ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "userId", "userName", "ticketId", "kind", "status", "qualityProfile", "codec", "recordingEnabled", "consentRequired", "consentOutcome", "consentPolicySource", "durationSeconds", "framesSent", "bytesSent", "startedAt", "closedAt"], Rows = [] };
        }
        if (from.HasValue) query = query.Where(x => x.rs.StartedAt >= from.Value);
        if (to.HasValue) query = query.Where(x => x.rs.StartedAt <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.rs.StartedAt)
            : query.OrderBy(x => x.rs.StartedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.rs.Id,
                ["clientId"] = x.st.ClientId,
                ["clientName"] = x.cli.Name,
                ["siteId"] = x.st.Id,
                ["siteName"] = x.st.Name,
                ["agentId"] = x.ag.Id,
                ["agentHostname"] = x.ag.Hostname,
                ["userId"] = x.rs.UserId,
                ["userName"] = x.u != null ? (!string.IsNullOrWhiteSpace(x.u.FullName) ? x.u.FullName : x.u.Login) : x.rs.UserId.ToString(),
                ["ticketId"] = x.rs.TicketId,
                ["kind"] = x.rs.Kind.ToString(),
                ["status"] = x.rs.Status,
                ["qualityProfile"] = x.rs.QualityProfile.ToString(),
                ["codec"] = x.rs.Codec.ToString(),
                ["recordingEnabled"] = x.rs.RecordingEnabled,
                ["consentRequired"] = x.rs.ConsentRequired,
                ["consentOutcome"] = x.rs.ConsentOutcome,
                ["consentPolicySource"] = x.rs.ConsentPolicySource,
                ["durationSeconds"] = x.rs.DurationSeconds,
                ["framesSent"] = x.rs.FramesSent,
                ["bytesSent"] = x.rs.BytesSent,
                ["startedAt"] = x.rs.StartedAt,
                ["closedAt"] = x.rs.ClosedAt
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "userId", "userName", "ticketId", "kind", "status", "qualityProfile", "codec", "recordingEnabled", "consentRequired", "consentOutcome", "consentPolicySource", "durationSeconds", "framesSent", "bytesSent", "startedAt", "closedAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryTicketCsatAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var departmentId = GetGuid(filters, "departmentId");
        var assignedToUserId = GetGuid(filters, "assignedToUserId");
        var minRating = GetInt(filters, "minRating");
        var maxRating = GetInt(filters, "maxRating");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from t in _db.Tickets.AsNoTracking().Where(x => x.DeletedAt == null && x.Rating != null)
            join c in _db.Clients.AsNoTracking() on t.ClientId equals c.Id into clientJoin
            from c in clientJoin.DefaultIfEmpty()
            join st in _db.Sites.AsNoTracking() on t.SiteId equals st.Id into siteJoin
            from st in siteJoin.DefaultIfEmpty()
            join ag in _db.Agents.AsNoTracking() on t.AgentId equals ag.Id into agentJoin
            from ag in agentJoin.DefaultIfEmpty()
            join dep in _db.Departments.AsNoTracking() on t.DepartmentId equals dep.Id into depJoin
            from dep in depJoin.DefaultIfEmpty()
            join u in _db.Users.AsNoTracking() on t.AssignedToUserId equals u.Id into userJoin
            from u in userJoin.DefaultIfEmpty()
            select new { t, c, st, ag, dep, u };

        if (clientId.HasValue) query = query.Where(x => x.t.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.t.SiteId == siteId.Value);
        if (departmentId.HasValue) query = query.Where(x => x.t.DepartmentId == departmentId.Value);
        if (assignedToUserId.HasValue) query = query.Where(x => x.t.AssignedToUserId == assignedToUserId.Value);
        if (minRating.HasValue) query = query.Where(x => x.t.Rating >= minRating.Value);
        if (maxRating.HasValue) query = query.Where(x => x.t.Rating <= maxRating.Value);
        if (from.HasValue) query = query.Where(x => x.t.RatedAt >= from.Value);
        if (to.HasValue) query = query.Where(x => x.t.RatedAt <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.t.RatedAt).ThenByDescending(x => x.t.CreatedAt)
            : query.OrderBy(x => x.t.RatedAt).ThenBy(x => x.t.CreatedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.t.Id,
                ["ticketId"] = x.t.Id,
                ["clientId"] = x.t.ClientId,
                ["clientName"] = x.c != null ? x.c.Name : string.Empty,
                ["siteId"] = x.t.SiteId,
                ["siteName"] = x.st != null ? x.st.Name : null,
                ["agentId"] = x.t.AgentId,
                ["agentHostname"] = x.ag != null ? (x.ag.DisplayName ?? x.ag.Hostname) : null,
                ["departmentId"] = x.t.DepartmentId,
                ["departmentName"] = x.dep != null ? x.dep.Name : null,
                ["assignedToUserId"] = x.t.AssignedToUserId,
                ["assignedToUserName"] = x.u != null ? (!string.IsNullOrWhiteSpace(x.u.FullName) ? x.u.FullName : x.u.Login) : null,
                ["title"] = x.t.Title,
                ["priority"] = x.t.Priority.ToString(),
                ["rating"] = x.t.Rating,
                ["ratingFeedback"] = x.t.RatingFeedback,
                ["ratedBy"] = x.t.RatedBy,
                ["ratedAt"] = x.t.RatedAt,
                ["createdAt"] = x.t.CreatedAt,
                ["closedAt"] = x.t.ClosedAt
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "ticketId", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "departmentId", "departmentName", "assignedToUserId", "assignedToUserName", "title", "priority", "rating", "ratingFeedback", "ratedBy", "ratedAt", "createdAt", "closedAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryAgentBatteriesAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var agentId = GetGuid(filters, "agentId");
        var health = GetString(filters, "health");
        var charging = GetBool(filters, "charging");
        var descending = GetSortDescending(filters, defaultValue: false);

        var sourceRows = await LoadComponentSourceRowsAsync(clientId, siteId, agentId, cancellationToken);

        var flattened = sourceRows
            .SelectMany(row => (row.Components?.Batteries ?? []).Select(battery => new { row, battery }));

        if (!string.IsNullOrWhiteSpace(health))
            flattened = flattened.Where(x => string.Equals(x.battery.Health, health.Trim(), StringComparison.OrdinalIgnoreCase));
        if (charging.HasValue)
            flattened = flattened.Where(x => x.battery.Charging == charging.Value);

        flattened = descending
            ? flattened.OrderByDescending(x => x.row.AgentHostname).ThenByDescending(x => x.battery.PercentRemaining)
            : flattened.OrderBy(x => x.row.AgentHostname).ThenBy(x => x.battery.PercentRemaining);

        var rows = flattened
            .Take(limit)
            .Select(x =>
            {
                decimal? healthPercent = x.battery.DesignedCapacityMAh > 0 && x.battery.MaxCapacityMAh > 0
                    ? decimal.Round((decimal)x.battery.MaxCapacityMAh * 100m / x.battery.DesignedCapacityMAh, 1)
                    : null;

                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["clientName"] = x.row.ClientName,
                    ["siteName"] = x.row.SiteName,
                    ["agentId"] = x.row.AgentId,
                    ["agentHostname"] = x.row.AgentHostname,
                    ["manufacturer"] = x.battery.Manufacturer,
                    ["model"] = x.battery.Model,
                    ["serialNumber"] = x.battery.SerialNumber,
                    ["chemistry"] = x.battery.Chemistry,
                    ["state"] = x.battery.State,
                    ["present"] = x.battery.Present,
                    ["onAc"] = x.battery.OnAC,
                    ["charging"] = x.battery.Charging,
                    ["charged"] = x.battery.Charged,
                    ["percentRemaining"] = x.battery.PercentRemaining,
                    ["designedCapacityMAh"] = x.battery.DesignedCapacityMAh,
                    ["maxCapacityMAh"] = x.battery.MaxCapacityMAh,
                    ["currentCapacityMAh"] = x.battery.CurrentCapacityMAh,
                    ["healthPercent"] = healthPercent,
                    ["health"] = x.battery.Health,
                    ["cycleCount"] = x.battery.CycleCount,
                    ["minutesUntilEmpty"] = x.battery.MinutesUntilEmpty,
                    ["minutesToCharge"] = x.battery.MinutesToCharge,
                    ["collectedAt"] = x.battery.CollectedAt
                };
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["clientName", "siteName", "agentId", "agentHostname", "manufacturer", "model", "serialNumber", "chemistry", "state", "present", "onAc", "charging", "charged", "percentRemaining", "designedCapacityMAh", "maxCapacityMAh", "currentCapacityMAh", "healthPercent", "health", "cycleCount", "minutesUntilEmpty", "minutesToCharge", "collectedAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QuerySensorRollupsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var agentId = GetGuid(filters, "agentId");
        var sensorId = GetGuid(filters, "sensorId");
        var channel = GetString(filters, "channel");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from r in _db.AgentSensorRollups.AsNoTracking()
            join ag in _db.Agents.AsNoTracking() on r.AgentId equals ag.Id
            join st in _db.Sites.AsNoTracking() on ag.SiteId equals st.Id
            join cli in _db.Clients.AsNoTracking() on st.ClientId equals cli.Id
            join sd in _db.SensorDefinitions.AsNoTracking() on r.SensorId equals sd.Id into sdJoin
            from sd in sdJoin.DefaultIfEmpty()
            where ag.DeletedAt == null
            select new { r, ag, st, cli, sd };

        if (clientId.HasValue) query = query.Where(x => x.st.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.st.Id == siteId.Value);
        if (agentId.HasValue) query = query.Where(x => x.r.AgentId == agentId.Value);
        if (sensorId.HasValue) query = query.Where(x => x.r.SensorId == sensorId.Value);
        if (!string.IsNullOrWhiteSpace(channel)) query = query.Where(x => x.r.Channel == channel.Trim());
        if (from.HasValue) query = query.Where(x => x.r.BucketStart >= from.Value);
        if (to.HasValue) query = query.Where(x => x.r.BucketStart <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.r.BucketStart)
            : query.OrderBy(x => x.r.BucketStart);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.r.Id,
                ["clientId"] = x.st.ClientId,
                ["clientName"] = x.cli.Name,
                ["siteId"] = x.st.Id,
                ["siteName"] = x.st.Name,
                ["agentId"] = x.ag.Id,
                ["agentHostname"] = x.ag.Hostname,
                ["sensorId"] = x.r.SensorId,
                ["sensorName"] = x.sd != null ? x.sd.Name : null,
                ["targetKey"] = x.r.TargetKey,
                ["channel"] = x.r.Channel,
                ["bucketStart"] = x.r.BucketStart,
                ["avg"] = x.r.Avg,
                ["min"] = x.r.Min,
                ["max"] = x.r.Max,
                ["last"] = x.r.Last,
                ["samples"] = x.r.Samples,
                ["failures"] = x.r.Failures,
                ["worstStatus"] = Enum.IsDefined(typeof(SensorStatus), x.r.WorstStatus)
                    ? ((SensorStatus)x.r.WorstStatus).ToString()
                    : x.r.WorstStatus.ToString()
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "sensorId", "sensorName", "targetKey", "channel", "bucketStart", "avg", "min", "max", "last", "samples", "failures", "worstStatus"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QuerySensorEventsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var agentId = GetGuid(filters, "agentId");
        var sensorId = GetGuid(filters, "sensorId");
        var status = GetString(filters, "status");
        var severity = GetString(filters, "severity");
        var kind = GetString(filters, "kind");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from e in _db.AgentSensorEvents.AsNoTracking()
            join ag in _db.Agents.AsNoTracking() on e.AgentId equals ag.Id
            join st in _db.Sites.AsNoTracking() on ag.SiteId equals st.Id
            join cli in _db.Clients.AsNoTracking() on st.ClientId equals cli.Id
            join sd in _db.SensorDefinitions.AsNoTracking() on e.SensorId equals sd.Id into sdJoin
            from sd in sdJoin.DefaultIfEmpty()
            where ag.DeletedAt == null
            select new { e, ag, st, cli, sd };

        if (clientId.HasValue) query = query.Where(x => x.st.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.st.Id == siteId.Value);
        if (agentId.HasValue) query = query.Where(x => x.e.AgentId == agentId.Value);
        if (sensorId.HasValue) query = query.Where(x => x.e.SensorId == sensorId.Value);
        string[] sensorEventColumns = ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "sensorId", "sensorName", "targetKey", "runId", "kind", "status", "severity", "previousStatus", "previousSeverity", "message", "exitCode", "occurredAt", "createdAt"];
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (Enum.TryParse<SensorStatus>(status.Trim(), ignoreCase: true, out var statusEnum))
                query = query.Where(x => x.e.Status == statusEnum);
            else
                return new ReportQueryResult { Columns = sensorEventColumns, Rows = [] };
        }
        if (!string.IsNullOrWhiteSpace(severity))
        {
            if (Enum.TryParse<SensorSeverity>(severity.Trim(), ignoreCase: true, out var severityEnum))
                query = query.Where(x => x.e.Severity == severityEnum);
            else
                return new ReportQueryResult { Columns = sensorEventColumns, Rows = [] };
        }
        if (!string.IsNullOrWhiteSpace(kind))
        {
            if (Enum.TryParse<SensorEventKind>(kind.Trim(), ignoreCase: true, out var kindEnum))
                query = query.Where(x => x.e.Kind == kindEnum);
            else
                return new ReportQueryResult { Columns = sensorEventColumns, Rows = [] };
        }
        if (from.HasValue) query = query.Where(x => x.e.OccurredAt >= from.Value);
        if (to.HasValue) query = query.Where(x => x.e.OccurredAt <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.e.OccurredAt)
            : query.OrderBy(x => x.e.OccurredAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.e.Id,
                ["clientId"] = x.st.ClientId,
                ["clientName"] = x.cli.Name,
                ["siteId"] = x.st.Id,
                ["siteName"] = x.st.Name,
                ["agentId"] = x.ag.Id,
                ["agentHostname"] = x.ag.Hostname,
                ["sensorId"] = x.e.SensorId,
                ["sensorName"] = x.sd != null ? x.sd.Name : null,
                ["targetKey"] = x.e.TargetKey,
                ["runId"] = x.e.RunId,
                ["kind"] = x.e.Kind.ToString(),
                ["status"] = x.e.Status.ToString(),
                ["severity"] = x.e.Severity?.ToString(),
                ["previousStatus"] = x.e.PreviousStatus?.ToString(),
                ["previousSeverity"] = x.e.PreviousSeverity?.ToString(),
                ["message"] = x.e.Message,
                ["exitCode"] = x.e.ExitCode,
                ["occurredAt"] = x.e.OccurredAt,
                ["createdAt"] = x.e.CreatedAt
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "sensorId", "sensorName", "targetKey", "runId", "kind", "status", "severity", "previousStatus", "previousSeverity", "message", "exitCode", "occurredAt", "createdAt"],
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryAutoTicketExecutionsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var agentId = GetGuid(filters, "agentId");
        var ruleId = GetGuid(filters, "ruleId");
        var decision = GetString(filters, "decision");
        var dedupHit = GetBool(filters, "dedupHit");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from ex in _db.AutoTicketRuleExecutions.AsNoTracking()
            join rule in _db.AutoTicketRules.AsNoTracking() on ex.RuleId equals rule.Id into ruleJoin
            from rule in ruleJoin.DefaultIfEmpty()
            join ag in _db.Agents.AsNoTracking() on ex.AgentId equals ag.Id into agJoin
            from ag in agJoin.DefaultIfEmpty()
            join st in _db.Sites.AsNoTracking() on (ag != null ? ag.SiteId : (Guid?)null) equals st.Id into stJoin
            from st in stJoin.DefaultIfEmpty()
            join cli in _db.Clients.AsNoTracking() on (st != null ? st.ClientId : (Guid?)null) equals cli.Id into cliJoin
            from cli in cliJoin.DefaultIfEmpty()
            select new
            {
                ex,
                RuleName = rule != null ? rule.Name : null,
                ClientId = st != null ? (Guid?)st.ClientId : null,
                ClientName = cli != null ? cli.Name : null,
                SiteId = st != null ? (Guid?)st.Id : null,
                SiteName = st != null ? st.Name : null,
                AgentHostname = ag != null ? (ag.DisplayName ?? ag.Hostname) : null
            };

        if (clientId.HasValue) query = query.Where(x => x.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.SiteId == siteId.Value);
        if (agentId.HasValue) query = query.Where(x => x.ex.AgentId == agentId.Value);
        if (ruleId.HasValue) query = query.Where(x => x.ex.RuleId == ruleId.Value);
        string[] autoTicketColumns = ["id", "ruleId", "ruleName", "monitoringEventId", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "decision", "reason", "createdTicketId", "dedupKey", "dedupHit", "evaluatedAt"];
        if (!string.IsNullOrWhiteSpace(decision))
        {
            if (Enum.TryParse<AutoTicketDecision>(decision.Trim(), ignoreCase: true, out var decisionEnum))
                query = query.Where(x => x.ex.Decision == decisionEnum);
            else
                return new ReportQueryResult { Columns = autoTicketColumns, Rows = [] };
        }
        if (dedupHit.HasValue) query = query.Where(x => x.ex.DedupHit == dedupHit.Value);
        if (from.HasValue) query = query.Where(x => x.ex.EvaluatedAt >= from.Value);
        if (to.HasValue) query = query.Where(x => x.ex.EvaluatedAt <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.ex.EvaluatedAt)
            : query.OrderBy(x => x.ex.EvaluatedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.ex.Id,
                ["ruleId"] = x.ex.RuleId,
                ["ruleName"] = x.RuleName,
                ["monitoringEventId"] = x.ex.MonitoringEventId,
                ["clientId"] = x.ClientId,
                ["clientName"] = x.ClientName,
                ["siteId"] = x.SiteId,
                ["siteName"] = x.SiteName,
                ["agentId"] = x.ex.AgentId,
                ["agentHostname"] = x.AgentHostname,
                ["decision"] = x.ex.Decision.ToString(),
                ["reason"] = x.ex.Reason,
                ["createdTicketId"] = x.ex.CreatedTicketId,
                ["dedupKey"] = x.ex.DedupKey,
                ["dedupHit"] = x.ex.DedupHit,
                ["evaluatedAt"] = x.ex.EvaluatedAt
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = autoTicketColumns,
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryTicketApprovalsAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var ticketId = GetGuid(filters, "ticketId");
        var status = GetString(filters, "status");
        var approverUserId = GetGuid(filters, "approverUserId");
        var from = GetDateTime(filters, "from");
        var to = GetDateTime(filters, "to");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from a in _db.TicketApprovals.AsNoTracking()
            join t in _db.Tickets.AsNoTracking().Where(x => x.DeletedAt == null) on a.TicketId equals t.Id
            join c in _db.Clients.AsNoTracking() on t.ClientId equals c.Id into cliJoin
            from c in cliJoin.DefaultIfEmpty()
            join st in _db.Sites.AsNoTracking() on t.SiteId equals st.Id into stJoin
            from st in stJoin.DefaultIfEmpty()
            join au in _db.Users.AsNoTracking() on a.ApproverUserId equals au.Id into auJoin
            from au in auJoin.DefaultIfEmpty()
            join du in _db.Users.AsNoTracking() on a.DecidedByUserId equals du.Id into duJoin
            from du in duJoin.DefaultIfEmpty()
            select new { a, t, c, st, au, du };

        if (clientId.HasValue) query = query.Where(x => x.t.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.t.SiteId == siteId.Value);
        if (ticketId.HasValue) query = query.Where(x => x.a.TicketId == ticketId.Value);
        if (approverUserId.HasValue) query = query.Where(x => x.a.ApproverUserId == approverUserId.Value);
        string[] ticketApprovalColumns = ["id", "ticketId", "ticketTitle", "clientId", "clientName", "siteId", "siteName", "title", "reason", "status", "requestedByUserId", "approverUserId", "approverUserName", "decidedByUserId", "decidedByUserName", "decisionComment", "pauseSla", "blockCloseUntilApproved", "createdAt", "decidedAt"];
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (Enum.TryParse<TicketApprovalStatus>(status.Trim(), ignoreCase: true, out var statusEnum))
                query = query.Where(x => x.a.Status == statusEnum);
            else
                return new ReportQueryResult { Columns = ticketApprovalColumns, Rows = [] };
        }
        if (from.HasValue) query = query.Where(x => x.a.CreatedAt >= from.Value);
        if (to.HasValue) query = query.Where(x => x.a.CreatedAt <= to.Value);

        query = descending
            ? query.OrderByDescending(x => x.a.CreatedAt)
            : query.OrderBy(x => x.a.CreatedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.a.Id,
                ["ticketId"] = x.t.Id,
                ["ticketTitle"] = x.t.Title,
                ["clientId"] = x.t.ClientId,
                ["clientName"] = x.c != null ? x.c.Name : string.Empty,
                ["siteId"] = x.t.SiteId,
                ["siteName"] = x.st != null ? x.st.Name : null,
                ["title"] = x.a.Title,
                ["reason"] = x.a.Reason,
                ["status"] = x.a.Status.ToString(),
                ["requestedByUserId"] = x.a.RequestedByUserId,
                ["approverUserId"] = x.a.ApproverUserId,
                ["approverUserName"] = x.au != null ? (!string.IsNullOrWhiteSpace(x.au.FullName) ? x.au.FullName : x.au.Login) : null,
                ["decidedByUserId"] = x.a.DecidedByUserId,
                ["decidedByUserName"] = x.du != null ? (!string.IsNullOrWhiteSpace(x.du.FullName) ? x.du.FullName : x.du.Login) : null,
                ["decisionComment"] = x.a.DecisionComment,
                ["pauseSla"] = x.a.PauseSla,
                ["blockCloseUntilApproved"] = x.a.BlockCloseUntilApproved,
                ["createdAt"] = x.a.CreatedAt,
                ["decidedAt"] = x.a.DecidedAt
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ticketApprovalColumns,
            Rows = rows
        };
    }

    private async Task<ReportQueryResult> QueryPatchPoliciesAsync(Guid? clientId, JsonElement filters, CancellationToken cancellationToken)
    {
        var limit = GetLimit(filters);
        var siteId = GetGuid(filters, "siteId");
        var scopeType = GetString(filters, "scopeType");
        var enforcementMode = GetString(filters, "enforcementMode");
        var autoInstallEnabled = GetBool(filters, "autoInstallEnabled");
        var descending = GetSortDescending(filters, defaultValue: true);

        var query =
            from p in _db.PatchPolicies.AsNoTracking()
            join cli in _db.Clients.AsNoTracking() on p.ClientId equals cli.Id into cliJoin
            from cli in cliJoin.DefaultIfEmpty()
            join st in _db.Sites.AsNoTracking() on p.SiteId equals st.Id into stJoin
            from st in stJoin.DefaultIfEmpty()
            select new { p, ClientName = cli != null ? cli.Name : null, SiteName = st != null ? st.Name : null };

        if (clientId.HasValue) query = query.Where(x => x.p.ClientId == clientId.Value);
        if (siteId.HasValue) query = query.Where(x => x.p.SiteId == siteId.Value);
        string[] patchPolicyColumns = ["id", "scopeType", "scopeId", "clientId", "clientName", "siteId", "siteName", "enforcementMode", "autoApproveClassifications", "autoApproveSeverities", "autoInstallEnabled", "rebootPolicy", "rebootAllowed", "deferralDays", "deadlineDays", "sources", "allowThirdPartyApps", "maxInstallsPerRun", "hideDeniedUpdates", "updatedBy", "createdAt", "updatedAt"];
        if (!string.IsNullOrWhiteSpace(scopeType))
        {
            if (Enum.TryParse<PatchApprovalScopeType>(scopeType.Trim(), ignoreCase: true, out var scopeEnum))
                query = query.Where(x => x.p.ScopeType == scopeEnum);
            else
                return new ReportQueryResult { Columns = patchPolicyColumns, Rows = [] };
        }
        if (!string.IsNullOrWhiteSpace(enforcementMode))
        {
            if (Enum.TryParse<PatchEnforcementMode>(enforcementMode.Trim(), ignoreCase: true, out var modeEnum))
                query = query.Where(x => x.p.EnforcementMode == modeEnum);
            else
                return new ReportQueryResult { Columns = patchPolicyColumns, Rows = [] };
        }
        if (autoInstallEnabled.HasValue) query = query.Where(x => x.p.AutoInstallEnabled == autoInstallEnabled.Value);

        query = descending
            ? query.OrderByDescending(x => x.p.UpdatedAt)
            : query.OrderBy(x => x.p.ScopeType).ThenBy(x => x.p.UpdatedAt);

        var rowsRaw = await query.Take(limit).ToListAsync(cancellationToken);

        var rows = rowsRaw
            .Select(x => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["id"] = x.p.Id,
                ["scopeType"] = x.p.ScopeType.ToString(),
                ["scopeId"] = x.p.ScopeId,
                ["clientId"] = x.p.ClientId,
                ["clientName"] = x.ClientName,
                ["siteId"] = x.p.SiteId,
                ["siteName"] = x.SiteName,
                ["enforcementMode"] = x.p.EnforcementMode.ToString(),
                ["autoApproveClassifications"] = x.p.AutoApproveClassifications,
                ["autoApproveSeverities"] = x.p.AutoApproveSeverities,
                ["autoInstallEnabled"] = x.p.AutoInstallEnabled,
                ["rebootPolicy"] = x.p.RebootPolicy.ToString(),
                ["rebootAllowed"] = x.p.RebootAllowed,
                ["deferralDays"] = x.p.DeferralDays,
                ["deadlineDays"] = x.p.DeadlineDays,
                ["sources"] = x.p.Sources,
                ["allowThirdPartyApps"] = x.p.AllowThirdPartyApps,
                ["maxInstallsPerRun"] = x.p.MaxInstallsPerRun,
                ["hideDeniedUpdates"] = x.p.HideDeniedUpdates,
                ["updatedBy"] = x.p.UpdatedBy,
                ["createdAt"] = x.p.CreatedAt,
                ["updatedAt"] = x.p.UpdatedAt
            })
            .ToList();

        return new ReportQueryResult
        {
            Columns = ["id", "scopeType", "scopeId", "clientId", "clientName", "siteId", "siteName", "enforcementMode", "autoApproveClassifications", "autoApproveSeverities", "autoInstallEnabled", "rebootPolicy", "rebootAllowed", "deferralDays", "deadlineDays", "sources", "allowThirdPartyApps", "maxInstallsPerRun", "hideDeniedUpdates", "updatedBy", "createdAt", "updatedAt"],
            Rows = rows
        };
    }
}
