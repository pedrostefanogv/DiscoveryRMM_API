using Discovery.Core.Interfaces.Identity;

namespace Discovery.Infrastructure.Services;

public sealed record ResolvedAuditActor(string? FullName, string? Login, string? Email);

/// <summary>
/// Resolve nome, login e e-mail dos atores gravados nas trilhas de auditoria
/// (normalmente no formato "user:&lt;guid&gt;") em lote, evitando consultas N+1.
/// </summary>
public static class AuditActorResolver
{
    private const string UserPrefix = "user:";

    public static Guid? ParseUserId(string? changedBy)
    {
        if (string.IsNullOrWhiteSpace(changedBy))
            return null;

        var trimmed = changedBy.Trim();
        if (trimmed.StartsWith(UserPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = trimmed[UserPrefix.Length..].Trim();
            return Guid.TryParse(suffix, out var prefixedId) && prefixedId != Guid.Empty
                ? prefixedId
                : null;
        }

        return Guid.TryParse(trimmed, out var rawId) && rawId != Guid.Empty
            ? rawId
            : null;
    }

    public static async Task<IReadOnlyDictionary<Guid, ResolvedAuditActor>> ResolveUsersAsync(
        IUserRepository? userRepository,
        IEnumerable<string?> changedByValues,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        if (userRepository is null)
            return new Dictionary<Guid, ResolvedAuditActor>();

        var userIds = changedByValues
            .Select(ParseUserId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        if (userIds.Length == 0)
            return new Dictionary<Guid, ResolvedAuditActor>();

        try
        {
            var users = await userRepository.GetByIdsAsync(userIds);
            var map = new Dictionary<Guid, ResolvedAuditActor>(users.Count);
            foreach (var user in users)
            {
                map[user.Id] = new ResolvedAuditActor(
                    Normalize(user.FullName),
                    Normalize(user.Login),
                    Normalize(user.Email));
            }
            return map;
        }
        catch
        {
            // Enriquecimento é fail-open: nunca impedir a visualização da auditoria.
            return new Dictionary<Guid, ResolvedAuditActor>();
        }
    }

    private static string? Normalize(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
