using Discovery.Api.Filters;
using Discovery.Core.DTOs.Portal;
using Discovery.Core.Entities.Security;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces.Portal;
using Discovery.Core.Interfaces.Security;
using Discovery.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/clients/{clientId:guid}/portal-users")]
public class ClientUsersController(
    IClientUserRepository clientUserRepo,
    IClientUserSessionRepository sessionRepo,
    IAuthAuditLogRepository auditLogRepo,
    DiscoveryDbContext db) : ControllerBase
{
    private Guid? CurrentUserId => HttpContext.Items["UserId"] as Guid?;
    private string Username => HttpContext.Items["Username"] as string ?? "api";
    private string? RemoteIp => HttpContext.Connection.RemoteIpAddress?.ToString();
    private string? UserAgent => Request.Headers.UserAgent.FirstOrDefault();

    [HttpGet]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> List(
        Guid clientId,
        [FromQuery] string? search = null,
        [FromQuery] bool? isActive = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var clientExists = await db.Clients.AsNoTracking().AnyAsync(c => c.Id == clientId, ct);
        if (!clientExists)
            return NotFound(new { error = "Cliente não encontrado." });

        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, 200);
        var (items, total) = await clientUserRepo.ListByClientAsync(clientId, search, isActive, safePage, safePageSize, ct);

        var dtos = items.Select(u => new ClientUserAdminDto(
            Id: u.Id,
            ClientId: u.ClientId,
            DefaultSiteId: u.DefaultSiteId,
            PortalRole: u.PortalRole,
            Email: u.Email,
            FullName: u.FullName,
            DepartmentName: u.DepartmentName,
            Phone: u.Phone,
            JobTitle: u.JobTitle,
            AdSid: u.AdSid,
            AdUpn: u.AdUpn,
            IsActive: u.IsActive,
            CreatedAt: u.CreatedAt,
            UpdatedAt: u.UpdatedAt,
            LastLoginAt: u.LastLoginAt)).ToList();

        return Ok(new PagedClientUsersResponseDto(dtos, total, safePage, safePageSize));
    }

    [HttpPatch("{clientUserId:guid}/status")]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> UpdateStatus(
        Guid clientId,
        Guid clientUserId,
        [FromBody] UpdateClientUserStatusRequestDto request,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(clientUserId, clientId, ct);
        if (user is null)
            return NotFound(new { error = "Usuário do portal não encontrado." });

        var previousActive = user.IsActive;
        user.IsActive = request.IsActive;
        await clientUserRepo.UpdateAsync(user, ct);

        var revokedCount = 0;
        if (!request.IsActive)
        {
            revokedCount = await sessionRepo.RevokeAllByClientUserIdAsync(clientUserId, ct);
        }

        await auditLogRepo.AddAsync(new AuthAuditLog
        {
            Id = IdGenerator.NewId(),
            UserId = null,
            ClientUserId = user.Id,
            ClientId = clientId,
            ActorUserId = CurrentUserId,
            ActorLogin = Username,
            TargetType = "ClientUser",
            TargetId = user.Id,
            EventType = "portal.client_user.status_changed",
            Success = true,
            IpAddress = RemoteIp,
            UserAgent = UserAgent,
            BeforeState = $"{{\"isActive\":{previousActive.ToString().ToLowerInvariant()}}}",
            AfterState = $"{{\"isActive\":{request.IsActive.ToString().ToLowerInvariant()},\"revokedSessions\":{revokedCount}}}",
            Detail = $"Status do usuário '{user.Email}' alterado para IsActive={request.IsActive}.",
            OccurredAt = DateTime.UtcNow
        });

        return Ok(new
        {
            id = user.Id,
            clientId = user.ClientId,
            isActive = user.IsActive,
            revokedSessions = revokedCount
        });
    }

    [HttpPost("{clientUserId:guid}/revoke-sessions")]
    [RequirePermission(ResourceType.ClientPortalSso, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> RevokeSessions(
        Guid clientId,
        Guid clientUserId,
        CancellationToken ct = default)
    {
        var user = await clientUserRepo.GetByIdForClientAsync(clientUserId, clientId, ct);
        if (user is null)
            return NotFound(new { error = "Usuário do portal não encontrado." });

        var revokedCount = await sessionRepo.RevokeAllByClientUserIdAsync(clientUserId, ct);

        await auditLogRepo.AddAsync(new AuthAuditLog
        {
            Id = IdGenerator.NewId(),
            UserId = null,
            ClientUserId = user.Id,
            ClientId = clientId,
            ActorUserId = CurrentUserId,
            ActorLogin = Username,
            TargetType = "ClientUser",
            TargetId = user.Id,
            EventType = "portal.client_user.sessions_revoked",
            Success = true,
            IpAddress = RemoteIp,
            UserAgent = UserAgent,
            Detail = $"Revogadas {revokedCount} sessão(ões) ativa(s) para '{user.Email}'.",
            OccurredAt = DateTime.UtcNow
        });

        return Ok(new
        {
            clientUserId = user.Id,
            revokedSessions = revokedCount
        });
    }
}
