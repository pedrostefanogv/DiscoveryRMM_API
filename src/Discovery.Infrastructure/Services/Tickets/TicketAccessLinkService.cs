using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Discovery.Infrastructure.Services.Tickets;

public sealed class TicketAccessLinkService(
    DiscoveryDbContext db,
    IEmailOutboxService outbox,
    IEmailTemplateRenderer templateRenderer,
    ILogger<TicketAccessLinkService> logger) : ITicketAccessLinkService
{
    private const int MaxOtpAttempts = 5;
    private static readonly TimeSpan OtpTtl = TimeSpan.FromMinutes(5);

    public string HashToken(string rawToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken ?? string.Empty));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public async Task<TicketAccessLinkCreated> CreateOrRenewAsync(
        Ticket ticket,
        string recipientEmail,
        TicketEmailSettings settings,
        CancellationToken ct = default)
    {
        var normalizedEmail = recipientEmail.Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddDays(Math.Clamp(settings.MagicLinkTtlDays, 1, 90));

        // Revoga links anteriores ativos para o mesmo chamado+destinatário
        // (mantém 1 token válido por destinatário para minimizar superfície).
        var existing = await db.TicketAccessLinks
            .Where(l => l.TicketId == ticket.Id
                && l.RecipientEmail == normalizedEmail
                && l.RevokedAtUtc == null)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var old in existing)
            old.RevokedAtUtc = now;

        var rawToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var link = new TicketAccessLink
        {
            Id = Guid.NewGuid(),
            TicketId = ticket.Id,
            ClientId = ticket.ClientId,
            RecipientEmail = normalizedEmail,
            TokenHash = HashToken(rawToken),
            RequireOtp = settings.MagicLinkRequireOtp,
            AllowComment = settings.MagicLinkAllowComment,
            AllowAttachments = settings.MagicLinkAllowAttachments,
            AllowReopen = settings.MagicLinkAllowReopen,
            ExpiresAtUtc = expiresAt,
            CreatedAtUtc = now
        };

        db.TicketAccessLinks.Add(link);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var baseUrl = string.IsNullOrWhiteSpace(settings.PublicBaseUrl)
            ? string.Empty
            : settings.PublicBaseUrl.Trim().TrimEnd('/');
        var url = string.IsNullOrEmpty(baseUrl)
            ? $"/public/tickets/{rawToken}"
            : $"{baseUrl}/public/tickets/{rawToken}";

        return new TicketAccessLinkCreated(link, rawToken, url);
    }

    public async Task<TicketAccessLink?> ValidateTokenAsync(string rawToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length < 16)
            return null;

        var hash = HashToken(rawToken.Trim());
        var link = await db.TicketAccessLinks
            .FirstOrDefaultAsync(l => l.TokenHash == hash, ct)
            .ConfigureAwait(false);

        if (link is null || link.RevokedAtUtc.HasValue || link.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return null;

        return link;
    }

    public async Task<bool> RevokeAsync(Guid linkId, Guid ticketId, CancellationToken ct = default)
    {
        var link = await db.TicketAccessLinks
            .FirstOrDefaultAsync(l => l.Id == linkId && l.TicketId == ticketId, ct)
            .ConfigureAwait(false);

        if (link is null)
            return false;

        if (!link.RevokedAtUtc.HasValue)
        {
            link.RevokedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<bool> RequestOtpAsync(string rawToken, string? email = null, CancellationToken ct = default)
    {
        var link = await ValidateTokenAsync(rawToken, ct).ConfigureAwait(false);
        if (link is null)
            return false;

        if (email is not null)
        {
            var normalizedInput = email.Trim().ToLowerInvariant();
            var normalizedExpected = link.RecipientEmail.Trim().ToLowerInvariant();
            var inputHash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedInput));
            var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedExpected));
            if (!CryptographicOperations.FixedTimeEquals(inputHash, expectedHash))
            {
                logger.LogInformation("Solicitação de OTP ignorada no chamado {TicketId}: e-mail informado não corresponde ao vínculo do link.", link.TicketId);
                return false;
            }
        }

        var ticket = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == link.TicketId && t.DeletedAt == null, ct)
            .ConfigureAwait(false);
        if (ticket is null)
            return false;

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        link.OtpCodeHash = HashToken($"{link.Id}:{code}");
        link.OtpExpiresAtUtc = DateTimeOffset.UtcNow.Add(OtpTtl);
        link.OtpAttempts = 0;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var shortId = ticket.Id.ToString("N")[..8].ToUpperInvariant();
        var template = new EmailTemplate(
            Subject: "Código de verificação - Chamado #{{shortId}}",
            HtmlTemplate: """
                <p>Use o código abaixo para acessar o chamado <strong>#{{shortId}}</strong> ({{title}}):</p>
                <p style="font-size:24px;font-weight:700;letter-spacing:4px;margin:16px 0;">{{code}}</p>
                <p style="color:#59636e;font-size:12px;">Este código expira em 5 minutos.</p>
                """,
            TextTemplate: "Código de verificação para acessar o chamado #{{shortId}} ({{title}}): {{code}}\nEste código expira em 5 minutos.");

        var data = new Dictionary<string, object?>
        {
            ["shortId"] = shortId,
            ["title"] = ticket.Title,
            ["code"] = code
        };

        var (html, text) = templateRenderer.RenderAsync(template, data, ct);
        await outbox.EnqueueForTicketAsync(
            new EmailMessage(
                To: link.RecipientEmail,
                Subject: $"Código de verificação - Chamado #{shortId}",
                HtmlBody: html,
                TextBody: text),
            ticket.Id,
            ticket.ClientId,
            ticket.SiteId,
            source: "ticket_access_otp",
            ct: ct).ConfigureAwait(false);

        logger.LogInformation("OTP solicitado para link de acesso do chamado {TicketId}", ticket.Id);
        return true;
    }

    public async Task<bool> VerifyOtpAsync(string rawToken, string code, CancellationToken ct = default)
    {
        var link = await ValidateTokenAsync(rawToken, ct).ConfigureAwait(false);
        if (link is null || string.IsNullOrWhiteSpace(code))
            return false;

        if (!link.OtpExpiresAtUtc.HasValue || link.OtpExpiresAtUtc.Value <= DateTimeOffset.UtcNow || string.IsNullOrWhiteSpace(link.OtpCodeHash))
            return false;

        if (link.OtpAttempts >= MaxOtpAttempts)
            return false;

        var expected = Encoding.UTF8.GetBytes(link.OtpCodeHash);
        var actual = Encoding.UTF8.GetBytes(HashToken($"{link.Id}:{code.Trim()}"));
        var valid = CryptographicOperations.FixedTimeEquals(expected, actual);

        if (!valid)
        {
            link.OtpAttempts++;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return false;
        }

        link.OtpCodeHash = null;
        link.OtpExpiresAtUtc = null;
        link.OtpAttempts = 0;
        link.LastAccessedAtUtc = DateTimeOffset.UtcNow;
        link.AccessCount++;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }
}
