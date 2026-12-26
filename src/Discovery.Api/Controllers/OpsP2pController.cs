using Discovery.Api.Filters;
using Discovery.Core.Cqrs.AgentP2p.Queries;
using Discovery.Core.Cqrs.Agents.P2p.Commands;
using Discovery.Core.Enums.Identity;
using Mediator;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/ops/p2p")]
public class OpsP2pController(IMediator mediator) : ControllerBase
{
    /// <summary>Menor janela aceita (1h).</summary>
    internal const int MinWindowHours = 1;

    /// <summary>Maior janela aceita (30 dias) — cobre o seletor do dashboard.</summary>
    internal const int MaxWindowHours = 24 * 30;

    // Valores fora da faixa causavam OverflowException em TimeSpan.FromHours /
    // DateTime.AddHours (ex.: ?windowHours=2000000000 → HTTP 500). O clamp evita
    // o 500 e limita a janela consultada.
    internal static int NormalizeWindowHours(int windowHours) =>
        Math.Clamp(windowHours, MinWindowHours, MaxWindowHours);

    [HttpGet("overview")]
    public async Task<IActionResult> GetOverview(
        [FromQuery] string scope = "global", [FromQuery] Guid? tenantId = null, [FromQuery] Guid? siteId = null,
        [FromQuery] Guid? agentId = null, [FromQuery] int windowHours = 24, CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetP2pOverviewQuery(scope, tenantId, siteId, agentId, NormalizeWindowHours(windowHours)), ct);
        return result.ToActionResult();
    }

    [HttpGet("timeseries")]
    public async Task<IActionResult> GetTimeseries(
        [FromQuery] string scope = "global", [FromQuery] Guid? tenantId = null, [FromQuery] Guid? siteId = null,
        [FromQuery] Guid? agentId = null, [FromQuery] string metric = "peers", [FromQuery] int windowHours = 24,
        CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetP2pTimeseriesQuery(scope, tenantId, siteId, agentId, metric, NormalizeWindowHours(windowHours)), ct);
        return result.ToActionResult();
    }

    [HttpGet("agents/ranking")]
    public async Task<IActionResult> GetAgentRanking(
        [FromQuery] string scope = "global", [FromQuery] Guid? tenantId = null, [FromQuery] Guid? siteId = null,
        [FromQuery] int windowHours = 24, [FromQuery] string sortBy = "peers", CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetP2pAgentRankingQuery(scope, tenantId, siteId, NormalizeWindowHours(windowHours), sortBy), ct);
        return result.ToActionResult();
    }

    [HttpGet("seed-plan")]
    public async Task<IActionResult> GetSeedPlan(
        [FromQuery] string scope = "global", [FromQuery] Guid? tenantId = null, [FromQuery] Guid? siteId = null,
        CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetP2pSeedPlanQuery(scope, tenantId, siteId), ct);
        return result.ToActionResult();
    }

    [HttpGet("preload-status")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetPreloadStatus(
        [FromQuery] string packageId,
        [FromQuery] string? installationType = null,
        [FromQuery] string? version = null,
        [FromQuery] string scope = "global",
        [FromQuery] Guid? tenantId = null,
        [FromQuery] Guid? siteId = null,
        [FromQuery] Guid[]? agentIds = null,
        CancellationToken ct = default)
    {
        var result = await mediator.Send(
            new GetP2pPreloadStatusQuery(packageId, installationType, version, scope, tenantId, siteId, agentIds),
            ct);
        return result.ToActionResult();
    }

    public sealed record ConvertP2pCampaignRequest(
        string? PolicyName = null,
        bool TriggerImmediate = false,
        bool TriggerOnAgentCheckIn = true);

    public sealed record UpdateP2pCampaignRequest(
        string? Name = null,
        string? ActionType = null,
        bool? ForceCache = null,
        bool? PinArtifact = null,
        bool? RespectMaintenanceWindow = null,
        int? ReadinessThresholdPercent = null,
        IReadOnlyList<string>? IncludeTags = null,
        IReadOnlyList<string>? ExcludeTags = null);

    [HttpGet("campaigns")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListCampaigns(
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        var result = await mediator.Send(new ListP2pPreloadCampaignsQuery(clientId, siteId, status), ct);
        return result.ToActionResult();
    }

    [HttpGet("campaigns/{campaignId:guid}")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetCampaignDetail(Guid campaignId, CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetP2pCampaignDetailQuery(campaignId), ct);
        return result.ToActionResult();
    }

    [HttpDelete("campaigns/{campaignId:guid}")]
    [RequirePermission(ResourceType.Automation, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteCampaign(Guid campaignId, CancellationToken ct = default)
    {
        var result = await mediator.Send(new DeleteP2pPreloadCampaignCommand(campaignId), ct);
        return result.ToActionResult();
    }

    [HttpGet("preload-history")]
    [RequirePermission(ResourceType.Automation, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListPreloadHistory(
        [FromQuery] Guid? agentId = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        var result = await mediator.Send(new ListP2pPreloadHistoryQuery(agentId, limit), ct);
        return result.ToActionResult();
    }

    [HttpPut("campaigns/{campaignId:guid}")]
    [RequirePermission(ResourceType.Automation, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateCampaign(
        Guid campaignId,
        [FromBody] UpdateP2pCampaignRequest body,
        CancellationToken ct = default)
    {
        var result = await mediator.Send(new UpdateP2pPreloadCampaignCommand(
            campaignId,
            body.Name,
            body.ActionType,
            body.ForceCache,
            body.PinArtifact,
            body.RespectMaintenanceWindow,
            body.ReadinessThresholdPercent,
            body.IncludeTags,
            body.ExcludeTags), ct);
        return result.ToActionResult();
    }

    [HttpPost("campaigns/{campaignId:guid}/retry-pending")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RetryCampaignPending(Guid campaignId, CancellationToken ct = default)
    {
        var corr = Request.Headers.TryGetValue("X-Correlation-Id", out var vals) ? vals.FirstOrDefault() : null;
        var result = await mediator.Send(new RetryPendingP2pCampaignCommand(campaignId, corr), ct);
        return result.ToActionResult();
    }

    [HttpPost("campaigns/{campaignId:guid}/cancel")]
    [RequirePermission(ResourceType.Automation, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> CancelCampaign(Guid campaignId, CancellationToken ct = default)
    {
        var result = await mediator.Send(new CancelP2pPreloadCampaignCommand(campaignId), ct);
        return result.ToActionResult();
    }

    [HttpPost("campaigns/{campaignId:guid}/convert-to-policy")]
    [RequirePermission(ResourceType.Automation, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> ConvertCampaignToPolicy(
        Guid campaignId,
        [FromBody] ConvertP2pCampaignRequest? body = null,
        CancellationToken ct = default)
    {
        var corr = Request.Headers.TryGetValue("X-Correlation-Id", out var vals) ? vals.FirstOrDefault() : null;
        var changedBy = User?.Identity?.Name;
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var result = await mediator.Send(new ConvertP2pCampaignToPolicyCommand(
            campaignId,
            body?.PolicyName,
            body?.TriggerImmediate ?? false,
            body?.TriggerOnAgentCheckIn ?? true,
            changedBy,
            ip,
            corr), ct);
        return result.ToActionResult();
    }
}
