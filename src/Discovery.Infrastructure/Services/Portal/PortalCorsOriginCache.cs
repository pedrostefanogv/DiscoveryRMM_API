using Discovery.Core.Configuration;
using Discovery.Core.Interfaces.Portal;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Discovery.Infrastructure.Services.Portal;

public sealed class PortalCorsOriginCache(
    IServiceScopeFactory scopeFactory,
    IMemoryCache memoryCache,
    IOptions<PortalOptions> portalOptions,
    IHostEnvironment environment) : IPortalCorsOriginCache
{
    private const string CacheKey = "portal:cors:allowed_hosts";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    public async Task<bool> IsAllowedOriginAsync(string origin, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return false;

        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var originUri))
            return false;

        var isHttps = string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(originUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !(environment.IsDevelopment() && isHttp))
            return false;

        var options = portalOptions.Value;

        if (!string.IsNullOrWhiteSpace(options.BaseUrl) &&
            Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var baseUri) &&
            string.Equals(originUri.GetLeftPart(UriPartial.Authority), baseUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var allowedHosts = await GetAllowedHostsAsync(options, ct);
        return allowedHosts.Contains(originUri.Host);
    }

    public Task InvalidateAsync(CancellationToken ct = default)
    {
        memoryCache.Remove(CacheKey);
        return Task.CompletedTask;
    }

    private async Task<HashSet<string>> GetAllowedHostsAsync(PortalOptions options, CancellationToken ct)
    {
        if (memoryCache.TryGetValue(CacheKey, out HashSet<string>? cached) && cached is not null)
            return cached;

        var allowCustomDomain = options.SupportsMode("CustomDomain");
        var allowWildcard = options.SupportsMode("WildcardSubdomain") && !string.IsNullOrWhiteSpace(options.WildcardSuffix);
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (allowCustomDomain || allowWildcard)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();

            var clients = await db.Clients
                .AsNoTracking()
                .Where(c => c.IsActive && (c.PortalSlug != null || (c.PortalCustomDomain != null && c.PortalCustomDomainVerified)))
                .Select(c => new { c.PortalSlug, c.PortalCustomDomain, c.PortalCustomDomainVerified })
                .ToListAsync(ct);

            var wildcardSuffix = options.WildcardSuffix.Trim();
            if (!string.IsNullOrEmpty(wildcardSuffix) && !wildcardSuffix.StartsWith('.'))
                wildcardSuffix = "." + wildcardSuffix;

            foreach (var client in clients)
            {
                if (allowCustomDomain && client.PortalCustomDomainVerified && !string.IsNullOrWhiteSpace(client.PortalCustomDomain))
                {
                    hosts.Add(client.PortalCustomDomain.Trim().ToLowerInvariant());
                }

                if (allowWildcard && !string.IsNullOrWhiteSpace(client.PortalSlug))
                {
                    hosts.Add($"{client.PortalSlug.Trim().ToLowerInvariant()}{wildcardSuffix.ToLowerInvariant()}");
                }
            }
        }

        memoryCache.Set(CacheKey, hosts, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = CacheTtl,
            Size = 1
        });
        return hosts;
    }
}
