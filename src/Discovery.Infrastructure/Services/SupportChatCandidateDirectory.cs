using Discovery.Core.Cqrs.Tickets.Chat.Dtos;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services;

/// <inheritdoc />
public sealed class SupportChatCandidateDirectory(DiscoveryDbContext db) : ISupportChatCandidateDirectory
{
    public async Task<IReadOnlyList<SupportChatCandidateDto>> FindEligibleAsync(
        Guid clientId,
        Guid? siteId,
        string? query,
        int limit,
        Guid? excludeUserId = null,
        CancellationToken ct = default)
    {
        var take = Math.Clamp(limit, 1, 50);
        var needle = query?.Trim().ToLowerInvariant();
        var hasSite = siteId.HasValue;
        var site = siteId ?? Guid.Empty;
        var excluded = excludeUserId ?? Guid.Empty;

        // Elegibilidade = SupportChat.Edit efetivo no escopo do chat, pela mesma
        // cadeia user → grupo → role → permissão usada pelo PermissionService.
        // Não consulta Users.View e não carrega PasswordHash/Salt neste caminho.
        var eligibleUserIds = from membership in db.UserGroupMemberships
            join groupEntity in db.UserGroups on membership.GroupId equals groupEntity.Id
            join groupRole in db.UserGroupRoles on membership.GroupId equals groupRole.GroupId
            join role in db.Roles on groupRole.RoleId equals role.Id
            join rolePermission in db.RolePermissions on role.Id equals rolePermission.RoleId
            join permission in db.Permissions on rolePermission.PermissionId equals permission.Id
            where groupEntity.IsActive && role.IsActive
                && permission.ResourceType == ResourceType.SupportChat
                && permission.ActionType == ActionType.Edit
                && (groupRole.ScopeLevel == ScopeLevel.Global
                    || (groupRole.ScopeLevel == ScopeLevel.Client && groupRole.ScopeId == clientId)
                    || (hasSite && groupRole.ScopeLevel == ScopeLevel.Site && groupRole.ScopeId == site))
            select membership.UserId;

        var users = db.Users.AsNoTracking()
            .Where(u => u.IsActive && eligibleUserIds.Contains(u.Id))
            .Where(u => excludeUserId == null || u.Id != excluded);

        if (!string.IsNullOrEmpty(needle))
            users = users.Where(u => u.FullName.ToLower().Contains(needle)
                || u.Login.ToLower().Contains(needle) || u.Email.ToLower().Contains(needle));

        var rows = await users
            .OrderBy(u => u.FullName).ThenBy(u => u.Login)
            .Take(take)
            .Select(u => new { u.Id, u.FullName, u.Login, u.Email })
            .ToListAsync(ct);

        return rows.Select(u => new SupportChatCandidateDto(
            u.Id,
            string.IsNullOrWhiteSpace(u.FullName) ? u.Login : u.FullName,
            u.Email,
            u.Login)).ToList();
    }

    public async Task<bool> IsEligibleAsync(
        Guid userId,
        Guid clientId,
        Guid? siteId,
        CancellationToken ct = default)
    {
        if (userId == Guid.Empty) return false;
        var hasSite = siteId.HasValue;
        var site = siteId ?? Guid.Empty;

        var userActive = await db.Users.AsNoTracking()
            .AnyAsync(u => u.Id == userId && u.IsActive, ct);
        if (!userActive) return false;

        return await (from membership in db.UserGroupMemberships
            join groupEntity in db.UserGroups on membership.GroupId equals groupEntity.Id
            join groupRole in db.UserGroupRoles on membership.GroupId equals groupRole.GroupId
            join role in db.Roles on groupRole.RoleId equals role.Id
            join rolePermission in db.RolePermissions on role.Id equals rolePermission.RoleId
            join permission in db.Permissions on rolePermission.PermissionId equals permission.Id
            where membership.UserId == userId
                && groupEntity.IsActive && role.IsActive
                && permission.ResourceType == ResourceType.SupportChat
                && permission.ActionType == ActionType.Edit
                && (groupRole.ScopeLevel == ScopeLevel.Global
                    || (groupRole.ScopeLevel == ScopeLevel.Client && groupRole.ScopeId == clientId)
                    || (hasSite && groupRole.ScopeLevel == ScopeLevel.Site && groupRole.ScopeId == site))
            select membership.UserId).AnyAsync(ct);
    }
}
