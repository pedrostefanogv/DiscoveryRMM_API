using System.Security.Claims;
using System.Security.Cryptography;
using Discovery.Api.Filters;
using Discovery.Core.Entities;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces.Auth;
using Discovery.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

/// <summary>
/// CMDB (Onda 2): CRUD de ativos não-gerenciados, QR Token opaco (192 bits) + rotação,
/// vínculo com chamados e dashboard de vencimentos.
/// </summary>
[ApiController]
[Route("api/v{version:apiVersion}/assets")]
[RequirePermission(ResourceType.Assets, ActionType.View, ScopeSource.AccessList)]
public sealed class AssetsController(
    DiscoveryDbContext db,
    IScopeContext scopeContext) : ControllerBase
{
    public sealed record UpsertAssetRequest(
        Guid ClientId,
        Guid? SiteId = null,
        string AssetTag = "",
        string Name = "",
        string Category = "Other",
        string Status = "Active",
        string? Manufacturer = null,
        string? Model = null,
        string? SerialNumber = null,
        string? AssignedToName = null,
        Guid? AssignedClientUserId = null,
        DateOnly? PurchaseDate = null,
        decimal? PurchaseCost = null,
        DateOnly? WarrantyExpiresAt = null,
        DateOnly? ExpiresAt = null,
        string? AlertDaysJson = null,
        bool AutoTicketOnExpiry = true,
        Guid? AgentId = null,
        Guid? NetworkDeviceId = null,
        string? Notes = null,
        string? MetadataJson = null);

    public sealed record LinkTicketRequest(Guid TicketId);

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        [FromQuery] string? category = null,
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        [FromQuery] int? expiringInDays = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.View);
        var query = db.Assets.AsNoTracking().Where(a => a.DeletedAt == null);

        if (!access.HasGlobalAccess)
            query = query.Where(a => access.AllowedClientIds.Contains(a.ClientId));
        if (clientId.HasValue)
            query = query.Where(a => a.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(a => a.SiteId == siteId.Value);
        if (!string.IsNullOrWhiteSpace(category))
            query = query.Where(a => a.Category == category);
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(a => a.Status == status);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(a =>
                a.Name.ToLower().Contains(term) ||
                a.AssetTag.ToLower().Contains(term) ||
                (a.SerialNumber != null && a.SerialNumber.ToLower().Contains(term)));
        }
        if (expiringInDays.HasValue)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var limit = today.AddDays(Math.Max(0, expiringInDays.Value));
            query = query.Where(a =>
                (a.ExpiresAt != null && a.ExpiresAt >= today && a.ExpiresAt <= limit) ||
                (a.WarrantyExpiresAt != null && a.WarrantyExpiresAt >= today && a.WarrantyExpiresAt <= limit));
        }

        var items = await query.OrderBy(a => a.Name).Take(500).ToListAsync(ct);
        var siteIds = items.Where(a => a.SiteId.HasValue).Select(a => a.SiteId!.Value).Distinct().ToList();
        var siteNames = siteIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Sites.AsNoTracking()
                .Where(s => siteIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        return Ok(items.Select(a => new
        {
            a.Id,
            a.ClientId,
            a.SiteId,
            siteName = a.SiteId.HasValue ? siteNames.GetValueOrDefault(a.SiteId.Value) : null,
            a.AssetTag,
            a.QrToken,
            a.Name,
            a.Category,
            a.Status,
            a.Manufacturer,
            a.Model,
            a.SerialNumber,
            a.AssignedToName,
            a.AssignedClientUserId,
            a.PurchaseDate,
            a.PurchaseCost,
            a.WarrantyExpiresAt,
            a.ExpiresAt,
            a.AlertDaysJson,
            a.AutoTicketOnExpiry,
            a.AgentId,
            a.NetworkDeviceId,
            a.Notes,
            a.MetadataJson,
            a.CreatedAt,
            a.UpdatedAt
        }));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct = default)
    {
        var asset = await db.Assets.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id && a.DeletedAt == null, ct);
        if (asset is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(asset.ClientId))
            return Forbid();

        var links = await db.AssetTicketLinks.AsNoTracking()
            .Where(l => l.AssetId == id)
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync(ct);

        return Ok(new { asset, ticketLinks = links });
    }

    [HttpGet("by-qr/{token}")]
    public async Task<IActionResult> GetByQrToken(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return BadRequest();

        var asset = await db.Assets.AsNoTracking()
            .FirstOrDefaultAsync(a => a.QrToken == token.Trim() && a.DeletedAt == null, ct);
        if (asset is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.View);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(asset.ClientId))
            return Forbid();

        return Ok(asset);
    }

    [HttpGet("expirations/summary")]
    public async Task<IActionResult> GetExpirationSummary(
        [FromQuery] Guid? clientId = null,
        [FromQuery] Guid? siteId = null,
        CancellationToken ct = default)
    {
        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.View);
        var query = db.Assets.AsNoTracking().Where(a => a.DeletedAt == null && a.Status != "Retired");
        if (!access.HasGlobalAccess)
            query = query.Where(a => access.AllowedClientIds.Contains(a.ClientId));
        if (clientId.HasValue)
            query = query.Where(a => a.ClientId == clientId.Value);
        if (siteId.HasValue)
            query = query.Where(a => a.SiteId == siteId.Value);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var d7 = today.AddDays(7);
        var d30 = today.AddDays(30);
        var d60 = today.AddDays(60);

        var assets = await query
            .Select(a => new { a.ExpiresAt, a.WarrantyExpiresAt })
            .ToListAsync(ct);

        var exp7 = assets.Count(a => (a.ExpiresAt >= today && a.ExpiresAt <= d7) || (a.WarrantyExpiresAt >= today && a.WarrantyExpiresAt <= d7));
        var exp30 = assets.Count(a => (a.ExpiresAt >= today && a.ExpiresAt <= d30) || (a.WarrantyExpiresAt >= today && a.WarrantyExpiresAt <= d30));
        var exp60 = assets.Count(a => (a.ExpiresAt >= today && a.ExpiresAt <= d60) || (a.WarrantyExpiresAt >= today && a.WarrantyExpiresAt <= d60));

        return Ok(new
        {
            totalAssets = assets.Count,
            expired = assets.Count(a => (a.ExpiresAt < today) || (a.WarrantyExpiresAt < today)),
            expiringIn7Days = exp7,
            expiringIn30Days = exp30,
            expiringIn60Days = exp60,
            dueIn7Days = exp7,
            dueIn30Days = exp30,
            dueIn60Days = exp60
        });
    }

    [HttpPost]
    [RequirePermission(ResourceType.Assets, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> Create([FromBody] UpsertAssetRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.AssetTag))
            return BadRequest(new { error = "AssetTag e Name são obrigatórios." });

        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.Create);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(request.ClientId))
            return Forbid();

        var now = DateTime.UtcNow;
        var asset = new Asset
        {
            Id = Guid.NewGuid(),
            ClientId = request.ClientId,
            SiteId = request.SiteId,
            AssetTag = request.AssetTag.Trim(),
            QrToken = GenerateQrToken(),
            Name = request.Name.Trim(),
            Category = string.IsNullOrWhiteSpace(request.Category) ? "Other" : request.Category.Trim(),
            Status = string.IsNullOrWhiteSpace(request.Status) ? "Active" : request.Status.Trim(),
            Manufacturer = request.Manufacturer?.Trim(),
            Model = request.Model?.Trim(),
            SerialNumber = request.SerialNumber?.Trim(),
            AssignedToName = request.AssignedToName?.Trim(),
            AssignedClientUserId = request.AssignedClientUserId,
            PurchaseDate = request.PurchaseDate,
            PurchaseCost = request.PurchaseCost,
            WarrantyExpiresAt = request.WarrantyExpiresAt,
            ExpiresAt = request.ExpiresAt,
            AlertDaysJson = string.IsNullOrWhiteSpace(request.AlertDaysJson) ? "[60,30,15,7]" : request.AlertDaysJson,
            AutoTicketOnExpiry = request.AutoTicketOnExpiry,
            AgentId = request.AgentId,
            NetworkDeviceId = request.NetworkDeviceId,
            Notes = request.Notes,
            MetadataJson = request.MetadataJson,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.Assets.Add(asset);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(GetById), new { id = asset.Id }, asset);
    }

    [HttpPut("{id:guid}")]
    [RequirePermission(ResourceType.Assets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpsertAssetRequest request, CancellationToken ct = default)
    {
        var asset = await db.Assets.FirstOrDefaultAsync(a => a.Id == id && a.DeletedAt == null, ct);
        if (asset is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(asset.ClientId))
            return Forbid();

        asset.SiteId = request.SiteId;
        asset.AssetTag = string.IsNullOrWhiteSpace(request.AssetTag) ? asset.AssetTag : request.AssetTag.Trim();
        asset.Name = string.IsNullOrWhiteSpace(request.Name) ? asset.Name : request.Name.Trim();
        asset.Category = string.IsNullOrWhiteSpace(request.Category) ? asset.Category : request.Category.Trim();
        asset.Status = string.IsNullOrWhiteSpace(request.Status) ? asset.Status : request.Status.Trim();
        asset.Manufacturer = request.Manufacturer?.Trim();
        asset.Model = request.Model?.Trim();
        asset.SerialNumber = request.SerialNumber?.Trim();
        asset.AssignedToName = request.AssignedToName?.Trim();
        asset.AssignedClientUserId = request.AssignedClientUserId ?? asset.AssignedClientUserId;
        asset.PurchaseDate = request.PurchaseDate ?? asset.PurchaseDate;
        asset.PurchaseCost = request.PurchaseCost ?? asset.PurchaseCost;
        asset.WarrantyExpiresAt = request.WarrantyExpiresAt;
        asset.ExpiresAt = request.ExpiresAt;
        if (!string.IsNullOrWhiteSpace(request.AlertDaysJson))
            asset.AlertDaysJson = request.AlertDaysJson;
        asset.AutoTicketOnExpiry = request.AutoTicketOnExpiry;
        asset.AgentId = request.AgentId ?? asset.AgentId;
        asset.NetworkDeviceId = request.NetworkDeviceId ?? asset.NetworkDeviceId;
        asset.Notes = request.Notes;
        asset.MetadataJson = request.MetadataJson ?? asset.MetadataJson;
        asset.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ok(asset);
    }

    [HttpPost("{id:guid}/rotate-qr")]
    [RequirePermission(ResourceType.Assets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> RotateQrToken(Guid id, CancellationToken ct = default)
    {
        var asset = await db.Assets.FirstOrDefaultAsync(a => a.Id == id && a.DeletedAt == null, ct);
        if (asset is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(asset.ClientId))
            return Forbid();

        asset.QrToken = GenerateQrToken();
        asset.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(new { asset.Id, asset.QrToken });
    }

    [HttpPost("{id:guid}/tickets")]
    [RequirePermission(ResourceType.Assets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> LinkTicket(Guid id, [FromBody] LinkTicketRequest request, CancellationToken ct = default)
    {
        var asset = await db.Assets.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id && a.DeletedAt == null, ct);
        if (asset is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(asset.ClientId))
            return Forbid();

        var ticket = await db.Tickets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == request.TicketId, ct);
        if (ticket is null || ticket.ClientId != asset.ClientId)
            return NotFound(new { error = "Chamado não encontrado para este cliente." });

        var exists = await db.AssetTicketLinks.AnyAsync(l => l.AssetId == id && l.TicketId == request.TicketId, ct);
        if (!exists)
        {
            var rawUid = User.FindFirstValue(ClaimTypes.NameIdentifier);
            Guid.TryParse(rawUid, out var uid);
            db.AssetTicketLinks.Add(new AssetTicketLink
            {
                Id = Guid.NewGuid(),
                AssetId = id,
                TicketId = request.TicketId,
                LinkedByUserId = uid == Guid.Empty ? null : uid,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }

        return Ok(new { linked = true });
    }

    [HttpDelete("{id:guid}/tickets/{ticketId:guid}")]
    [RequirePermission(ResourceType.Assets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UnlinkTicket(Guid id, Guid ticketId, CancellationToken ct = default)
    {
        var asset = await db.Assets.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id && a.DeletedAt == null, ct);
        if (asset is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.Edit);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(asset.ClientId))
            return Forbid();

        var link = await db.AssetTicketLinks.FirstOrDefaultAsync(l => l.AssetId == id && l.TicketId == ticketId, ct);
        if (link is not null)
        {
            db.AssetTicketLinks.Remove(link);
            await db.SaveChangesAsync(ct);
        }

        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Assets, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var asset = await db.Assets.FirstOrDefaultAsync(a => a.Id == id && a.DeletedAt == null, ct);
        if (asset is null)
            return NotFound();

        var access = await scopeContext.GetAccessAsync(ResourceType.Assets, ActionType.Delete);
        if (!access.HasGlobalAccess && !access.AllowedClientIds.Contains(asset.ClientId))
            return Forbid();

        asset.DeletedAt = DateTime.UtcNow;
        asset.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    public static string GenerateQrToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24); // 192 bits
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }
}
