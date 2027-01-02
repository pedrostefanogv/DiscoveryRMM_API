using Discovery.Core.Entities;
using Discovery.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

/// <summary>
/// Endpoint público de QR Code de ativos CMDB.
/// Respeita a política hierárquica Servidor → Cliente:
/// - AuthenticatedOnly (padrão): resposta uniforme { mode: "login_required" } sem vazar existência do ativo.
/// - PublicMinimalTicket (opt-in): expõe APENAS assetCodeDisplay (zero IP, serial, nome de cliente, notas ou custos).
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/v{version:apiVersion}/public/assets/qr")]
public sealed class PublicAssetQrController(DiscoveryDbContext db) : ControllerBase
{
    public sealed record PublicAssetTicketRequest(
        string RequesterName,
        string RequesterEmail,
        string Description,
        string? Title = null);

    [HttpGet("{token}")]
    [EnableRateLimiting("PublicAssetQrTicket")]
    public async Task<IActionResult> Resolve(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return Ok(new { mode = "login_required" });

        var asset = await db.Assets.AsNoTracking()
            .FirstOrDefaultAsync(a => a.QrToken == token.Trim() && a.DeletedAt == null, ct);

        if (asset is null)
            return Ok(new { mode = "login_required" });

        var serverConfig = await db.ServerConfigurations.AsNoTracking().FirstOrDefaultAsync(ct);
        var clientConfig = await db.ClientConfigurations.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClientId == asset.ClientId, ct);

        var effectiveMode = AssetQrPublicModes.ResolveEffective(
            clientConfig?.AssetQrPublicMode,
            serverConfig?.AssetQrPublicMode);

        if (!string.Equals(effectiveMode, AssetQrPublicModes.PublicMinimalTicket, StringComparison.OrdinalIgnoreCase))
            return Ok(new { mode = "login_required" });

        // Zero dados sensíveis expostos: apenas o código curto da etiqueta.
        return Ok(new
        {
            mode = "public_ticket",
            assetCodeDisplay = asset.AssetTag
        });
    }

    [HttpPost("{token}/ticket")]
    [EnableRateLimiting("PublicAssetQrTicket")]
    public async Task<IActionResult> OpenMinimalTicket(
        string token,
        [FromBody] PublicAssetTicketRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) ||
            string.IsNullOrWhiteSpace(request.RequesterName) ||
            string.IsNullOrWhiteSpace(request.RequesterEmail) ||
            string.IsNullOrWhiteSpace(request.Description))
        {
            return BadRequest(new { error = "Preencha nome, e-mail e descrição do problema." });
        }

        var asset = await db.Assets.AsNoTracking()
            .FirstOrDefaultAsync(a => a.QrToken == token.Trim() && a.DeletedAt == null, ct);

        if (asset is null)
            return StatusCode(StatusCodes.Status403Forbidden, new { mode = "login_required" });

        var serverConfig = await db.ServerConfigurations.AsNoTracking().FirstOrDefaultAsync(ct);
        var clientConfig = await db.ClientConfigurations.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClientId == asset.ClientId, ct);

        var effectiveMode = AssetQrPublicModes.ResolveEffective(
            clientConfig?.AssetQrPublicMode,
            serverConfig?.AssetQrPublicMode);

        if (!string.Equals(effectiveMode, AssetQrPublicModes.PublicMinimalTicket, StringComparison.OrdinalIgnoreCase))
            return StatusCode(StatusCodes.Status403Forbidden, new { mode = "login_required" });

        var title = string.IsNullOrWhiteSpace(request.Title)
            ? $"[QR {asset.AssetTag}] Solicitação de suporte"
            : $"[QR {asset.AssetTag}] {request.Title.Trim()}";

        var initialStateId = await db.WorkflowStates.AsNoTracking()
            .Where(s => s.IsInitial && (s.ClientId == asset.ClientId || s.ClientId == null))
            .OrderByDescending(s => s.ClientId != null)
            .Select(s => s.Id)
            .FirstOrDefaultAsync(ct);

        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            ClientId = asset.ClientId,
            SiteId = asset.SiteId,
            WorkflowStateId = initialStateId,
            Title = title,
            Description = $"{request.Description.Trim()}\n\nSolicitante: {request.RequesterName.Trim()} ({request.RequesterEmail.Trim()})",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        db.Tickets.Add(ticket);
        db.AssetTicketLinks.Add(new AssetTicketLink
        {
            Id = Guid.NewGuid(),
            AssetId = asset.Id,
            TicketId = ticket.Id,
            CreatedAt = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
        return StatusCode(StatusCodes.Status201Created, new
        {
            ticketId = ticket.Id,
            ticketNumber = ticket.Id.ToString()[..8],
            assetCodeDisplay = asset.AssetTag
        });
    }
}
