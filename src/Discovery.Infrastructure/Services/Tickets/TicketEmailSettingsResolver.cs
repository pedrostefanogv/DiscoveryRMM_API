using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Discovery.Infrastructure.Services.Tickets;

/// <summary>
/// Resolve TicketEmailSettings e EmailInboundSettings seguindo a hierarquia
/// Server → Client → Site, descriptografando segredos IMAP via ISecretProtector.
/// </summary>
public sealed class TicketEmailSettingsResolver(
    DiscoveryDbContext db,
    ISecretProtector secretProtector) : ITicketEmailSettingsResolver
{
    public async Task<TicketEmailSettings> ResolveForScopeAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
        => (await ResolveAllAsync(clientId, siteId, ct).ConfigureAwait(false)).TicketEmail;

    public async Task<EmailInboundSettings> ResolveInboundForScopeAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
        => (await ResolveAllAsync(clientId, siteId, ct).ConfigureAwait(false)).Inbound;

    public async Task<ResolvedTicketEmailPolicy> ResolveAllAsync(Guid? clientId, Guid? siteId, CancellationToken ct = default)
    {
        var server = await db.ServerConfigurations.AsNoTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var ticketSettings = TicketEmailSettingsMerger.ParseServer(server?.TicketEmailSettingsJson);
        var inboundSettings = EmailInboundSettingsMerger.ParseServer(server?.EmailInboundSettingsJson) with
        {
            Username = UnprotectSafe(server?.EmailInboundUsernameEncrypted),
            Password = UnprotectSafe(server?.EmailInboundPasswordEncrypted)
        };

        Guid? effectiveClientId = clientId;
        if (!effectiveClientId.HasValue && siteId.HasValue)
        {
            effectiveClientId = await db.Sites.AsNoTracking()
                .Where(s => s.Id == siteId.Value)
                .Select(s => (Guid?)s.ClientId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        if (effectiveClientId.HasValue)
        {
            var clientCfg = await db.ClientConfigurations.AsNoTracking()
                .FirstOrDefaultAsync(c => c.ClientId == effectiveClientId.Value, ct)
                .ConfigureAwait(false);

            if (clientCfg is not null)
            {
                ticketSettings = TicketEmailSettingsMerger.Merge(
                    ticketSettings,
                    TicketEmailSettingsMerger.ParseOverride(clientCfg.TicketEmailSettingsJson));

                var clientInbound = EmailInboundSettingsMerger.ParseOverride(clientCfg.EmailInboundSettingsJson);
                inboundSettings = EmailInboundSettingsMerger.Merge(inboundSettings, clientInbound) with
                {
                    Username = UnprotectSafe(clientCfg.EmailInboundUsernameEncrypted) ?? inboundSettings.Username,
                    Password = UnprotectSafe(clientCfg.EmailInboundPasswordEncrypted) ?? inboundSettings.Password
                };
            }
        }

        if (siteId.HasValue)
        {
            var siteCfg = await db.SiteConfigurations.AsNoTracking()
                .FirstOrDefaultAsync(s => s.SiteId == siteId.Value, ct)
                .ConfigureAwait(false);

            if (siteCfg is not null)
            {
                ticketSettings = TicketEmailSettingsMerger.Merge(
                    ticketSettings,
                    TicketEmailSettingsMerger.ParseOverride(siteCfg.TicketEmailSettingsJson));

                var siteInbound = EmailInboundSettingsMerger.ParseOverride(siteCfg.EmailInboundSettingsJson);
                inboundSettings = EmailInboundSettingsMerger.Merge(inboundSettings, siteInbound) with
                {
                    Username = UnprotectSafe(siteCfg.EmailInboundUsernameEncrypted) ?? inboundSettings.Username,
                    Password = UnprotectSafe(siteCfg.EmailInboundPasswordEncrypted) ?? inboundSettings.Password
                };
            }
        }

        return new ResolvedTicketEmailPolicy(ticketSettings, inboundSettings);
    }

    private string? UnprotectSafe(string? encrypted)
    {
        if (string.IsNullOrWhiteSpace(encrypted))
            return null;
        try
        {
            var value = secretProtector.Unprotect(encrypted);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch
        {
            return null;
        }
    }
}
