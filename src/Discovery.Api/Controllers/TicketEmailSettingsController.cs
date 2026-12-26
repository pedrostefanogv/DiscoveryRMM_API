using System.Net;
using Asp.Versioning;
using Discovery.Api.Filters;
using Discovery.Core.Configuration;
using Discovery.Core.Entities;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services.Email;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Discovery.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/ticket-email")]
public sealed class TicketEmailSettingsController(
    DiscoveryDbContext db,
    ITicketEmailSettingsResolver resolver,
    ITicketAccessLinkService accessLinkService,
    ISecretProtector secretProtector,
    IEmailSettingsResolver primaryEmailResolver,
    IOptions<PortalOptions> portalOptions,
    ITicketEmailOutboundAiSummarizer aiSummarizer) : ControllerBase
{
    public sealed record UpdateTicketEmailConfigRequest(
        TicketEmailSettingsOverride? TicketEmail,
        EmailInboundSettingsOverride? Inbound,
        string? InboundUsername,
        string? InboundPassword,
        bool ClearInboundPassword = false);

    public sealed record TestImapRequest(
        string? Host,
        int Port = 993,
        bool UseSsl = true,
        string MailboxFolder = "INBOX",
        string? Username = null,
        string? Password = null,
        Guid? ClientId = null,
        Guid? SiteId = null);

    public sealed record PreviewAiSummaryRequest(
        string? CustomPrompt,
        Guid? SiteId = null);

    public sealed record CreateAccessLinkRequest(string? RecipientEmail);

    // ── Server Scope ──────────────────────────────────────────────────────────

    [HttpGet("settings/server")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetServerSettings(CancellationToken ct)
    {
        var server = await db.ServerConfigurations.AsNoTracking().OrderBy(s => s.Id).FirstOrDefaultAsync(ct);
        var policy = await resolver.ResolveAllAsync(null, null, ct);
        var explicitInbound = EmailInboundSettingsMerger.ParseServer(server?.EmailInboundSettingsJson);
        var primaryEmail = await primaryEmailResolver.ResolveServerAsync(ct);
        var (detectedUrl, detectedSource) = await DetectPublicBaseUrlAsync(null, ct);

        return Ok(new
        {
            ticketEmail = policy.TicketEmail,
            inbound = StripInboundSecrets(explicitInbound),
            defaultSummaryPrompt = TicketEmailSettings.DefaultOutboundSummaryPrompt,
            inboundUsernameConfigured = !string.IsNullOrWhiteSpace(server?.EmailInboundUsernameEncrypted),
            inboundPasswordConfigured = !string.IsNullOrWhiteSpace(server?.EmailInboundPasswordEncrypted),
            detectedPublicBaseUrl = detectedUrl,
            detectedPublicBaseUrlSource = detectedSource,
            primaryEmailSummary = BuildPrimaryEmailSummary(primaryEmail)
        });
    }

    [HttpPut("settings/server")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> UpdateServerSettings([FromBody] UpdateTicketEmailConfigRequest request, CancellationToken ct)
    {
        var server = await db.ServerConfigurations.OrderBy(s => s.Id).FirstOrDefaultAsync(ct);
        if (server is null)
            return NotFound(new { error = "Configuração do servidor não encontrada." });

        if (request.TicketEmail is not null)
        {
            var current = TicketEmailSettingsMerger.ParseServer(server.TicketEmailSettingsJson);
            var merged = TicketEmailSettingsMerger.Merge(current, request.TicketEmail);
            server.TicketEmailSettingsJson = TicketEmailSettingsMerger.Serialize(merged);
        }

        if (request.Inbound is not null)
        {
            var currentInbound = EmailInboundSettingsMerger.ParseServer(server.EmailInboundSettingsJson);
            var mergedInbound = EmailInboundSettingsMerger.Merge(currentInbound, request.Inbound);
            server.EmailInboundSettingsJson = EmailInboundSettingsMerger.ToPersistedJson(mergedInbound);
        }

        if (!string.IsNullOrWhiteSpace(request.InboundUsername))
            server.EmailInboundUsernameEncrypted = secretProtector.Protect(request.InboundUsername.Trim());

        if (request.ClearInboundPassword)
            server.EmailInboundPasswordEncrypted = null;
        else if (!string.IsNullOrWhiteSpace(request.InboundPassword))
            server.EmailInboundPasswordEncrypted = secretProtector.Protect(request.InboundPassword);

        await db.SaveChangesAsync(ct);
        return await GetServerSettings(ct);
    }

    // ── Client Scope (Override herdável) ──────────────────────────────────────

    [HttpGet("settings/client/{clientId:guid}")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.View, ScopeSource.FromRoute)]
    public async Task<IActionResult> GetClientSettings(Guid clientId, CancellationToken ct)
    {
        var cfg = await db.ClientConfigurations.AsNoTracking().FirstOrDefaultAsync(c => c.ClientId == clientId, ct);
        var effective = await resolver.ResolveAllAsync(clientId, null, ct);
        var primaryEmail = await primaryEmailResolver.ResolveForClientAsync(clientId, ct);
        var (detectedUrl, detectedSource) = await DetectPublicBaseUrlAsync(clientId, ct);

        return Ok(new
        {
            clientId,
            effective = new
            {
                ticketEmail = effective.TicketEmail,
                inbound = StripInboundSecrets(effective.Inbound)
            },
            overrideTicketEmail = TicketEmailSettingsMerger.ParseOverride(cfg?.TicketEmailSettingsJson),
            overrideInbound = EmailInboundSettingsMerger.ParseOverride(cfg?.EmailInboundSettingsJson),
            defaultSummaryPrompt = TicketEmailSettings.DefaultOutboundSummaryPrompt,
            inboundUsernameConfigured = !string.IsNullOrWhiteSpace(cfg?.EmailInboundUsernameEncrypted),
            inboundPasswordConfigured = !string.IsNullOrWhiteSpace(cfg?.EmailInboundPasswordEncrypted),
            detectedPublicBaseUrl = detectedUrl,
            detectedPublicBaseUrlSource = detectedSource,
            primaryEmailSummary = BuildPrimaryEmailSummary(primaryEmail)
        });
    }

    [HttpPut("settings/client/{clientId:guid}")]
    [RequirePermission(ResourceType.ClientConfig, ActionType.Edit, ScopeSource.FromRoute)]
    public async Task<IActionResult> UpdateClientSettings(Guid clientId, [FromBody] UpdateTicketEmailConfigRequest request, CancellationToken ct)
    {
        var cfg = await db.ClientConfigurations.FirstOrDefaultAsync(c => c.ClientId == clientId, ct);
        if (cfg is null)
        {
            cfg = new ClientConfiguration { Id = Guid.NewGuid(), ClientId = clientId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.ClientConfigurations.Add(cfg);
        }

        if (request.TicketEmail is not null)
            cfg.TicketEmailSettingsJson = TicketEmailSettingsMerger.SerializeOverride(request.TicketEmail);
        if (request.Inbound is not null)
            cfg.EmailInboundSettingsJson = EmailInboundSettingsMerger.SerializeOverride(request.Inbound);
        if (!string.IsNullOrWhiteSpace(request.InboundUsername))
            cfg.EmailInboundUsernameEncrypted = secretProtector.Protect(request.InboundUsername.Trim());
        if (request.ClearInboundPassword)
            cfg.EmailInboundPasswordEncrypted = null;
        else if (!string.IsNullOrWhiteSpace(request.InboundPassword))
            cfg.EmailInboundPasswordEncrypted = secretProtector.Protect(request.InboundPassword);

        cfg.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return await GetClientSettings(clientId, ct);
    }

    // ── Site Scope (Override herdável) ────────────────────────────────────────

    [HttpGet("settings/site/{siteId:guid}")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetSiteSettings(Guid siteId, CancellationToken ct)
    {
        var cfg = await db.SiteConfigurations.AsNoTracking().FirstOrDefaultAsync(s => s.SiteId == siteId, ct);
        var effective = await resolver.ResolveAllAsync(null, siteId, ct);
        var siteClientId = await db.Sites.AsNoTracking().Where(s => s.Id == siteId).Select(s => (Guid?)s.ClientId).FirstOrDefaultAsync(ct);
        var primaryEmail = await primaryEmailResolver.ResolveForSiteAsync(siteId, ct);
        var (detectedUrl, detectedSource) = await DetectPublicBaseUrlAsync(siteClientId, ct);

        return Ok(new
        {
            siteId,
            effective = new
            {
                ticketEmail = effective.TicketEmail,
                inbound = StripInboundSecrets(effective.Inbound)
            },
            overrideTicketEmail = TicketEmailSettingsMerger.ParseOverride(cfg?.TicketEmailSettingsJson),
            overrideInbound = EmailInboundSettingsMerger.ParseOverride(cfg?.EmailInboundSettingsJson),
            defaultSummaryPrompt = TicketEmailSettings.DefaultOutboundSummaryPrompt,
            inboundUsernameConfigured = !string.IsNullOrWhiteSpace(cfg?.EmailInboundUsernameEncrypted),
            inboundPasswordConfigured = !string.IsNullOrWhiteSpace(cfg?.EmailInboundPasswordEncrypted),
            detectedPublicBaseUrl = detectedUrl,
            detectedPublicBaseUrlSource = detectedSource,
            primaryEmailSummary = BuildPrimaryEmailSummary(primaryEmail)
        });
    }

    [HttpPut("settings/site/{siteId:guid}")]
    [RequirePermission(ResourceType.SiteConfig, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateSiteSettings(Guid siteId, [FromBody] UpdateTicketEmailConfigRequest request, CancellationToken ct)
    {
        var cfg = await db.SiteConfigurations.FirstOrDefaultAsync(s => s.SiteId == siteId, ct);
        if (cfg is null)
        {
            cfg = new SiteConfiguration { Id = Guid.NewGuid(), SiteId = siteId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.SiteConfigurations.Add(cfg);
        }

        if (request.TicketEmail is not null)
            cfg.TicketEmailSettingsJson = TicketEmailSettingsMerger.SerializeOverride(request.TicketEmail);
        if (request.Inbound is not null)
            cfg.EmailInboundSettingsJson = EmailInboundSettingsMerger.SerializeOverride(request.Inbound);
        if (!string.IsNullOrWhiteSpace(request.InboundUsername))
            cfg.EmailInboundUsernameEncrypted = secretProtector.Protect(request.InboundUsername.Trim());
        if (request.ClearInboundPassword)
            cfg.EmailInboundPasswordEncrypted = null;
        else if (!string.IsNullOrWhiteSpace(request.InboundPassword))
            cfg.EmailInboundPasswordEncrypted = secretProtector.Protect(request.InboundPassword);

        cfg.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return await GetSiteSettings(siteId, ct);
    }

    // ── Teste IMAP (com proteção SSRF) ────────────────────────────────────────

    [HttpPost("inbound/test")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.Edit, ScopeSource.Global)]
    public async Task<IActionResult> TestImap([FromBody] TestImapRequest request, CancellationToken ct)
    {
        var current = await resolver.ResolveInboundForScopeAsync(request.ClientId, request.SiteId, ct);
        var effective = new EmailInboundSettings
        {
            Enabled = true,
            Host = string.IsNullOrWhiteSpace(request.Host) ? current.Host : request.Host.Trim(),
            Port = request.Port > 0 ? request.Port : current.Port,
            UseSsl = request.UseSsl,
            MailboxFolder = string.IsNullOrWhiteSpace(request.MailboxFolder) ? current.MailboxFolder : request.MailboxFolder.Trim(),
            Username = string.IsNullOrWhiteSpace(request.Username) ? current.Username : request.Username.Trim(),
            Password = string.IsNullOrWhiteSpace(request.Password) ? current.Password : request.Password
        };

        if (string.IsNullOrWhiteSpace(effective.Host) || string.IsNullOrWhiteSpace(effective.Username) || string.IsNullOrWhiteSpace(effective.Password))
            return BadRequest(new { ok = false, error = "Informe host, usuário e senha IMAP (ou configure o SMTP geral acima) para testar a conexão." });

        if (IsBlockedSsrfHost(effective.Host))
            return BadRequest(new { ok = false, error = "Host IMAP bloqueado por política de segurança (endereço de metadata ou link-local não permitido)." });

        try
        {
            await ImapTicketIngestionWorker.TestConnectionAsync(effective, ct);
            return Ok(new { ok = true, message = $"Conexão IMAP validada com sucesso em {effective.Host}:{effective.Port}." });
        }
        catch (Exception ex)
        {
            return Ok(new { ok = false, error = $"Falha ao conectar no servidor IMAP ({effective.Host}:{effective.Port}): {ex.Message}" });
        }
    }

    [HttpPost("outbound/preview-summary")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> PreviewAiSummary([FromBody] PreviewAiSummaryRequest request, CancellationToken ct)
    {
        var siteId = request.SiteId;
        if (!siteId.HasValue)
        {
            siteId = await db.Sites.AsNoTracking()
                .Select(s => (Guid?)s.Id)
                .FirstOrDefaultAsync(ct);
        }

        if (!siteId.HasValue)
            return Ok(new { ok = false, error = "Cadastre ao menos um Site para testar o modelo de IA configurado." });

        var sampleUpdates = new List<TicketEmailUpdateItem>
        {
            new("comment_added", "Técnico N2", "Identificamos que o serviço de spooler travou após atualização do driver. Reiniciamos o serviço e limpamos a fila.", DateTimeOffset.UtcNow.AddMinutes(-12)),
            new("state_changed", "Técnico N2", "Status alterado para: Aguardando validação do usuário", DateTimeOffset.UtcNow.AddMinutes(-2))
        };

        var result = await aiSummarizer.SummarizeAsync(
            Guid.Empty,
            siteId,
            null,
            "Impressora do financeiro não imprime relatórios",
            sampleUpdates,
            request.CustomPrompt,
            ct);

        if (result.UsedFallback || string.IsNullOrWhiteSpace(result.Summary))
        {
            return Ok(new
            {
                ok = false,
                usedFallback = true,
                fallbackReason = result.FallbackReason,
                error = $"Não foi possível gerar o resumo ({result.FallbackReason ?? "ia_indisponivel"}). Verifique se a IA está configurada neste servidor/site."
            });
        }

        return Ok(new
        {
            ok = true,
            summary = result.Summary,
            actionRequired = result.ActionRequiredFromUser,
            usedFallback = false
        });
    }

    [HttpGet("inbound/logs")]
    [RequirePermission(ResourceType.ServerConfig, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> ListInboundLogs([FromQuery] int take = 50, [FromQuery] Guid? ticketId = null, CancellationToken ct = default)
    {
        var query = db.EmailInboundLogs.AsNoTracking();
        if (ticketId.HasValue)
            query = query.Where(l => l.TicketId == ticketId.Value);

        var items = await query
            .OrderByDescending(l => l.ProcessedAtUtc)
            .Take(Math.Clamp(take, 1, 200))
            .ToListAsync(ct);

        return Ok(new { items });
    }

    // ── Magic Links do Chamado ────────────────────────────────────────────────

    [HttpGet("tickets/{ticketId:guid}/links")]
    [RequirePermission(ResourceType.Tickets, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListTicketLinks(Guid ticketId, CancellationToken ct)
    {
        var items = await db.TicketAccessLinks.AsNoTracking()
            .Where(l => l.TicketId == ticketId)
            .OrderByDescending(l => l.CreatedAtUtc)
            .Select(l => new
            {
                l.Id,
                l.RecipientEmail,
                l.RequireOtp,
                l.AllowComment,
                l.AllowAttachments,
                l.AllowReopen,
                l.ExpiresAtUtc,
                l.RevokedAtUtc,
                l.LastAccessedAtUtc,
                l.AccessCount,
                l.CreatedAtUtc
            })
            .ToListAsync(ct);

        return Ok(new { items });
    }

    [HttpPost("tickets/{ticketId:guid}/links")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateTicketLink(Guid ticketId, [FromBody] CreateAccessLinkRequest request, CancellationToken ct)
    {
        var ticket = await db.Tickets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.DeletedAt == null, ct);
        if (ticket is null)
            return NotFound();

        var recipientEmail = request?.RecipientEmail?.Trim();
        if (string.IsNullOrWhiteSpace(recipientEmail))
        {
            if (ticket.RequesterClientUserId.HasValue)
                recipientEmail = await db.ClientUsers.AsNoTracking()
                    .Where(u => u.Id == ticket.RequesterClientUserId.Value)
                    .Select(u => u.Email)
                    .FirstOrDefaultAsync(ct);

            if (string.IsNullOrWhiteSpace(recipientEmail) && ticket.RequesterUserId.HasValue)
                recipientEmail = await db.Users.AsNoTracking()
                    .Where(u => u.Id == ticket.RequesterUserId.Value)
                    .Select(u => u.Email)
                    .FirstOrDefaultAsync(ct);
        }

        if (string.IsNullOrWhiteSpace(recipientEmail))
            return BadRequest(new { error = "O chamado não possui solicitante cadastrado com e-mail." });

        var settings = await resolver.ResolveForScopeAsync(ticket.ClientId, ticket.SiteId, ct);
        if (string.IsNullOrWhiteSpace(settings.PublicBaseUrl))
        {
            var (detected, _) = await DetectPublicBaseUrlAsync(ticket.ClientId, ct);
            if (!string.IsNullOrWhiteSpace(detected))
                settings = settings with { PublicBaseUrl = detected };
        }
        var created = await accessLinkService.CreateOrRenewAsync(ticket, recipientEmail, settings, ct);

        return Ok(new
        {
            id = created.Link.Id,
            url = created.Url,
            recipientEmail = created.Link.RecipientEmail,
            requireOtp = created.Link.RequireOtp,
            expiresAtUtc = created.Link.ExpiresAtUtc
        });
    }

    [HttpDelete("tickets/{ticketId:guid}/links/{linkId:guid}")]
    [RequirePermission(ResourceType.Tickets, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> RevokeTicketLink(Guid ticketId, Guid linkId, CancellationToken ct)
    {
        var ok = await accessLinkService.RevokeAsync(linkId, ticketId, ct);
        return ok ? Ok(new { revoked = true }) : NotFound();
    }

    private static bool IsBlockedSsrfHost(string host)
    {
        var h = host.Trim().Trim('[', ']').ToLowerInvariant();
        if (h is "169.254.169.254" or "metadata.google.internal" or "metadata" or "0.0.0.0")
            return true;

        if (IPAddress.TryParse(h, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && bytes[0] == 169 && bytes[1] == 254)
                return true;
            if (ip.IsIPv6LinkLocal || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
                return true;
        }
        return false;
    }

    private async Task<(string? Url, string Source)> DetectPublicBaseUrlAsync(Guid? clientId, CancellationToken ct)
    {
        if (clientId.HasValue)
        {
            var client = await db.Clients.AsNoTracking()
                .Where(c => c.Id == clientId.Value)
                .Select(c => new { c.PortalCustomDomain, c.PortalSlug })
                .FirstOrDefaultAsync(ct);

            if (!string.IsNullOrWhiteSpace(client?.PortalCustomDomain))
            {
                var d = client.PortalCustomDomain.Trim().TrimEnd('/');
                var url = d.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || d.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? d
                    : $"https://{d}";
                return (url, "client_custom_domain");
            }

            if (!string.IsNullOrWhiteSpace(portalOptions.Value.WildcardSuffix) && !string.IsNullOrWhiteSpace(client?.PortalSlug))
            {
                var suffix = portalOptions.Value.WildcardSuffix.Trim().TrimStart('.');
                return ($"https://{client.PortalSlug.Trim()}.{suffix}", "portal_wildcard");
            }
        }

        var requestOrigin = ResolveRequestPublicOrigin();
        var configuredPortalBase = portalOptions.Value.BaseUrl?.Trim().TrimEnd('/');

        if (!string.IsNullOrWhiteSpace(configuredPortalBase) && !IsLocalhostUrl(configuredPortalBase))
            return (configuredPortalBase, "portal_config");

        if (!string.IsNullOrWhiteSpace(requestOrigin))
            return (requestOrigin, "request_origin");

        if (!string.IsNullOrWhiteSpace(configuredPortalBase))
            return (configuredPortalBase, "portal_config");

        return (null, "none");
    }

    private string? ResolveRequestPublicOrigin()
    {
        var origin = Request.Headers.Origin.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(origin)
            && Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var originUri)
            && (originUri.Scheme is "http" or "https"))
        {
            return originUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }

        if (Request.Host.HasValue)
        {
            var scheme = Request.Headers["X-Forwarded-Proto"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(scheme))
                scheme = Request.Scheme;
            return $"{scheme}://{Request.Host.Value}".TrimEnd('/');
        }

        return null;
    }

    private static bool IsLocalhostUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        return uri.IsLoopback
            || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host == "127.0.0.1";
    }

    private static object BuildPrimaryEmailSummary(EmailSettings primary) => new
    {
        enabled = primary.Enabled,
        smtpHost = primary.Host,
        derivedImapHost = EmailInboundSettingsMerger.DeriveImapHostFromSmtp(primary.Host),
        fromAddress = primary.FromAddress,
        replyTo = !string.IsNullOrWhiteSpace(primary.ReplyTo) ? primary.ReplyTo : primary.FromAddress,
        usernameConfigured = !string.IsNullOrWhiteSpace(primary.Username) || !string.IsNullOrWhiteSpace(primary.FromAddress),
        passwordConfigured = !string.IsNullOrWhiteSpace(primary.Password)
    };

    private static object StripInboundSecrets(EmailInboundSettings s) => new
    {
        s.Enabled,
        s.UsePrimaryEmailCredentials,
        s.Host,
        s.Port,
        s.UseSsl,
        s.MailboxFolder,
        s.ProcessedFolder,
        s.PollIntervalSeconds,
        s.TimeoutSeconds,
        s.ReplyToAddress,
        s.UseSubAddressing
    };
}
