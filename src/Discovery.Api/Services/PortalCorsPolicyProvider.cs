using Discovery.Core.Interfaces.Portal;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;

namespace Discovery.Api.Services;

/// <summary>
/// Provedor assíncrono de política CORS para suportar origens dinâmicas do Portal
/// (CustomDomain verificado e WildcardSubdomain) sem bloqueio síncrono de threadpool.
/// </summary>
public sealed class PortalCorsPolicyProvider : ICorsPolicyProvider
{
    private readonly DefaultCorsPolicyProvider _fallback;
    private readonly IPortalCorsOriginCache _portalCorsOriginCache;
    private readonly HashSet<string> _staticAllowedOrigins;
    private readonly bool _allowAnyOriginInDev;

    public PortalCorsPolicyProvider(
        IOptions<CorsOptions> corsOptions,
        IPortalCorsOriginCache portalCorsOriginCache,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        _fallback = new DefaultCorsPolicyProvider(corsOptions);
        _portalCorsOriginCache = portalCorsOriginCache;

        var configured = configuration.GetSection("Security:Cors:AllowedOrigins").Get<string[]>() ?? [];
        _staticAllowedOrigins = new HashSet<string>(
            configured.Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim().TrimEnd('/')),
            StringComparer.OrdinalIgnoreCase);

        var allowWildcardInDev = configuration.GetValue("Security:Cors:AllowWildcardInDevelopment", true);
        _allowAnyOriginInDev = environment.IsDevelopment() && allowWildcardInDev;
    }

    public async Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        var effectivePolicyName = policyName ?? "DefaultApi";
        if (!string.Equals(effectivePolicyName, "DefaultApi", StringComparison.OrdinalIgnoreCase))
            return await _fallback.GetPolicyAsync(context, policyName);

        if (_allowAnyOriginInDev)
            return await _fallback.GetPolicyAsync(context, effectivePolicyName);

        var origin = context.Request.Headers.Origin.FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(origin))
            return await _fallback.GetPolicyAsync(context, effectivePolicyName);

        var normalizedOrigin = origin.TrimEnd('/');
        if (_staticAllowedOrigins.Contains(normalizedOrigin)
            || await _portalCorsOriginCache.IsAllowedOriginAsync(origin, context.RequestAborted))
        {
            var builder = new CorsPolicyBuilder()
                .WithOrigins(origin)
                .AllowAnyMethod()
                .AllowAnyHeader();
            return builder.Build();
        }

        return await _fallback.GetPolicyAsync(context, effectivePolicyName);
    }
}
