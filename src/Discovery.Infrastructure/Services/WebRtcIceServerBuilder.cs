using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Interfaces;

namespace Discovery.Infrastructure.Services;

public sealed class WebRtcIceServerBuilder : IWebRtcIceServerBuilder
{
    public IReadOnlyList<WebRtcIceServerCredential> Build(
        RemoteAccessWebRtcPolicy policy,
        Guid scopeId,
        string? ephemeralSecret,
        DateTimeOffset? nowUtc = null)
    {
        if (policy is null || !policy.Enabled)
            return [];

        var servers = new List<WebRtcIceServerCredential>();
        var ice = policy.Ice ?? new WebRtcIceOptions();

        var stun = ice.StunUrls.Where(IsStun).Select(u => u.Trim()).Distinct().ToArray();
        if (stun.Length > 0) servers.Add(new WebRtcIceServerCredential(stun, null, null));

        var turn = ice.TurnUrls.Where(IsTurn).Select(u => u.Trim()).Distinct().ToArray();
        if (turn.Length == 0) return servers;

        var configuredUser = ice.TurnUsername?.Trim();
        var configuredCredential = ice.TurnCredential;
        if (!string.IsNullOrWhiteSpace(configuredUser) && !string.IsNullOrWhiteSpace(configuredCredential))
        {
            servers.Add(new WebRtcIceServerCredential(turn, configuredUser, configuredCredential));
            return servers;
        }

        var ttl = ice.TurnCredentialTtlMinutes is > 0 and <= 1440 ? ice.TurnCredentialTtlMinutes : 60;
        var expiry = (nowUtc ?? DateTimeOffset.UtcNow).AddMinutes(ttl).ToUnixTimeSeconds();
        var username = $"{expiry}:{scopeId:N}";
        if (string.IsNullOrWhiteSpace(ephemeralSecret))
        {
            // Preserva o comportamento fail-closed do acesso remoto: sem segredo,
            // não inventamos credencial; o TURN recusa o relay.
            servers.Add(new WebRtcIceServerCredential(turn, username, string.Empty));
            return servers;
        }

        var hash = HMACSHA1.HashData(Encoding.UTF8.GetBytes(ephemeralSecret), Encoding.UTF8.GetBytes(username));
        servers.Add(new WebRtcIceServerCredential(turn, username, Convert.ToBase64String(hash)));
        return servers;
    }

    private static bool IsStun(string value) => (value ?? string.Empty).Trim().StartsWith("stun:", StringComparison.OrdinalIgnoreCase);
    private static bool IsTurn(string value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("turns:", StringComparison.OrdinalIgnoreCase);
    }
}
