namespace Discovery.Core.Interfaces.Portal;

public interface IPortalCorsOriginCache
{
    Task<bool> IsAllowedOriginAsync(string origin, CancellationToken ct = default);
    Task InvalidateAsync(CancellationToken ct = default);
}
