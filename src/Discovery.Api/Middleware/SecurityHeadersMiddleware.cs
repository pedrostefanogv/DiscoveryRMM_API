using System.Security.Cryptography;

namespace Discovery.Api.Middleware;

/// <summary>
/// Adiciona headers HTTP defensivos para reduzir superfície de ataque no browser.
/// </summary>
public class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IConfiguration configuration)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var isDocsPath = path.StartsWith("/scalar", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase);
        var cspEnabled = !isDocsPath && configuration.GetValue("Security:Headers:EnableCsp", true);
        var cspNonce = cspEnabled
            ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            : null;

        if (cspNonce is not null)
        {
            context.Items["CspNonce"] = cspNonce;
        }

        context.Response.OnStarting(() =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";

            if (cspEnabled && cspNonce is not null)
            {
                var formActionDirective = " form-action 'none';";
                if (IsAgentAuthorizePath(path)
                    && context.Items.TryGetValue("PortalCspFormActionOrigin", out var formActionObj)
                    && formActionObj is string formActionOrigin
                    && IsValidHttpsOrigin(formActionOrigin))
                {
                    formActionDirective = $" form-action {formActionOrigin};";
                }

                context.Response.Headers["Content-Security-Policy"] =
                    "default-src 'none';" +
                    " base-uri 'none';" +
                    " frame-ancestors 'none';" +
                    formActionDirective +
                    " connect-src 'self' ws: wss:;" +
                    $" script-src 'nonce-{cspNonce}';" +
                    " style-src 'self' 'unsafe-inline';" +
                    " img-src 'self' data: blob:;" +
                    " font-src 'self';";
            }

            context.Response.Headers.Remove("Server");
            return Task.CompletedTask;
        });

        await _next(context);
    }

    private static bool IsAgentAuthorizePath(string path)
        => path.Equals("/api/v1/portal-auth/agent/authorize", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidHttpsOrigin(string? origin)
        => !string.IsNullOrWhiteSpace(origin)
            && Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.GetLeftPart(UriPartial.Authority), origin, StringComparison.Ordinal);
}

public static class SecurityHeadersMiddlewareExtensions
{
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app)
        => app.UseMiddleware<SecurityHeadersMiddleware>();
}
