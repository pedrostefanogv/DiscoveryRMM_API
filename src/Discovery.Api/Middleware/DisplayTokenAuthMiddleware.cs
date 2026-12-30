using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Entities;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Api.Middleware;

/// <summary>
/// Middleware de isolamento estrutural para TVs / Wallboards.
/// - Atua EXCLUSIVAMENTE em /api/v1/displays/me*
/// - Lê o token opaco em X-Display-Token (ou Authorization: Display &lt;token&gt;)
/// - Valida SHA-256(token) no PostgreSQL: status == 'active', expires_at &gt; now,
///   E autorizador ainda ativo (fail-closed!)
/// - Grava APENAS HttpContext.Items["DisplayDeviceId"] e ["DisplayDevice"]
///   (NUNCA popula UserId, AgentId ou ClientUserId).
/// </summary>
public sealed class DisplayTokenAuthMiddleware(RequestDelegate next)
{
    public const string DisplayTokenHeader = "X-Display-Token";
    public const string DisplayDeviceIdItemKey = "DisplayDeviceId";
    public const string DisplayDeviceItemKey = "DisplayDevice";

    public async Task InvokeAsync(HttpContext context, DiscoveryDbContext db)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/api/v1/displays/me", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var rawToken = ExtractDisplayToken(context.Request);
        if (string.IsNullOrWhiteSpace(rawToken) || !rawToken.StartsWith("dtv_", StringComparison.Ordinal))
        {
            await WriteUnauthorizedAsync(context, "display_token_missing", "Token de exibição ausente ou inválido.");
            return;
        }

        var tokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        var device = await db.DisplayDevices
            .FirstOrDefaultAsync(d => d.TokenHash == tokenHash, context.RequestAborted);

        if (device is null || device.ArchivedAt.HasValue || !string.Equals(device.Status, DisplayDevice.StatusActive, StringComparison.OrdinalIgnoreCase) || device.RevokedAt.HasValue)
        {
            await WriteUnauthorizedAsync(context, "display_revoked", "Este dispositivo foi revogado ou não está mais autorizado.");
            return;
        }

        var now = DateTime.UtcNow;

        if (string.Equals(device.ExpirationMode, DisplayDevice.ExpirationModeOfflineTimeout, StringComparison.OrdinalIgnoreCase)
            && device.OfflineRevokeMinutes.HasValue)
        {
            var lastReference = device.LastSeenAt ?? device.LastPairedAt ?? device.CreatedAt;
            if (now - lastReference > TimeSpan.FromMinutes(device.OfflineRevokeMinutes.Value))
            {
                device.Status = DisplayDevice.StatusRevoked;
                device.RevokedAt = now;
                device.RevokeReason = DisplayDevice.RevokeReasonOfflineTimeout;
                device.UpdatedAt = now;
                await db.SaveChangesAsync(context.RequestAborted);
                await WriteUnauthorizedAsync(context, "display_revoked_offline", "O acesso desta TV foi revogado por inatividade (tempo offline excedido).");
                return;
            }
        }

        if (device.ExpiresAt <= now)
        {
            device.Status = DisplayDevice.StatusExpired;
            device.UpdatedAt = now;
            await db.SaveChangesAsync(context.RequestAborted);
            await WriteUnauthorizedAsync(context, "display_expired", "O prazo de autorização deste dispositivo expirou.");
            return;
        }

        // Fail-closed: se o usuário autorizador foi desativado, derruba o acesso imediatamente.
        var authorizerActive = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == device.AuthorizedByUserId)
            .Select(u => u.IsActive)
            .FirstOrDefaultAsync(context.RequestAborted);

        if (!authorizerActive)
        {
            await WriteUnauthorizedAsync(context, "display_authorizer_inactive", "O autorizador deste dispositivo não está mais ativo.");
            return;
        }

        context.Items[DisplayDeviceIdItemKey] = device.Id;
        context.Items[DisplayDeviceItemKey] = device;
        context.Response.Headers.CacheControl = "no-store, private";

        await next(context);
    }

    private static string? ExtractDisplayToken(HttpRequest request)
    {
        if (request.Headers.TryGetValue(DisplayTokenHeader, out var headerVal))
        {
            var token = headerVal.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(token))
                return token;
        }

        if (request.Headers.TryGetValue("Authorization", out var authVal))
        {
            var auth = authVal.ToString().Trim();
            if (auth.StartsWith("Display ", StringComparison.OrdinalIgnoreCase))
                return auth["Display ".Length..].Trim();
        }

        return null;
    }

    private static async Task WriteUnauthorizedAsync(HttpContext context, string code, string message)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store, private";
        await context.Response.WriteAsJsonAsync(new { error = code, message });
    }
}

public static class DisplayTokenAuthMiddlewareExtensions
{
    public static IApplicationBuilder UseDisplayTokenAuth(this IApplicationBuilder app)
        => app.UseMiddleware<DisplayTokenAuthMiddleware>();
}
