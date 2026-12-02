using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.RemoteSessions.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;

namespace Discovery.Api.Services;

/// <summary>
/// Helper compartilhado para resolver política de Proxy LAN e WebRTC (com ICE/TURN
/// efêmero por sessão) fora do StartRemoteSessionCommandHandler (ex.: router/exchange).
/// </summary>
public static class RemoteSessionPolicyHelper
{
    public static async Task<RemoteProxyPolicy> ResolveProxyPolicyAsync(
        Guid siteId,
        RemoteAccessOptions options,
        IConfigurationResolver? configurationResolver,
        ILogger logger)
    {
        if (configurationResolver is not null && siteId != Guid.Empty)
        {
            try
            {
                var json = await configurationResolver.GetEffectiveValueAsync<string>(
                    "Site", nameof(ServerConfiguration.RemoteProxyPolicyJson), siteId);

                if (!RemoteProxyPolicy.IsUnconfigured(json))
                    return RemoteProxyPolicy.Parse(json);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "[RemoteSession] Falha ao resolver RemoteProxyPolicyJson do site {SiteId}; aplicando bloqueio total.",
                    siteId);
                return RemoteProxyPolicy.BlockAll();
            }
        }

        return new RemoteProxyPolicy
        {
            Mode = RemoteProxyPolicy.ModeAllowlist,
            Entries = [.. (options.Proxy.DefaultAllowlist ?? []).Select(cidr => new RemoteProxyEntry { Cidr = cidr })],
            AllowedPorts = options.Proxy.AllowedPorts ?? [],
            MaxResponseBytes = options.Proxy.MaxResponseBytes,
            AllowLoopback = options.Proxy.AllowLoopback
        };
    }

    public static async Task<RemoteAccessWebRtcPolicy> ResolveWebRtcPolicyAsync(
        Guid siteId,
        RemoteAccessOptions options,
        IConfigurationResolver? configurationResolver,
        ILogger logger)
    {
        bool? enabledFlag = null;
        if (configurationResolver is not null && siteId != Guid.Empty)
        {
            try
            {
                var json = await configurationResolver.GetEffectiveValueAsync<string>(
                    "Site", nameof(ServerConfiguration.RemoteAccessWebRtcPolicyJson), siteId);

                enabledFlag = await configurationResolver.GetEffectiveValueAsync<bool>(
                    "Site", nameof(ServerConfiguration.RemoteAccessWebRtcEnabled), siteId);

                if (enabledFlag is false && !RemoteAccessWebRtcPolicy.IsUnconfigured(json))
                {
                    var disabled = RemoteAccessWebRtcPolicy.Parse(json);
                    return new RemoteAccessWebRtcPolicy
                    {
                        Enabled = false,
                        Kinds = disabled.Kinds,
                        Ice = disabled.Ice,
                        FallbackToNats = disabled.FallbackToNats
                    };
                }

                if (!RemoteAccessWebRtcPolicy.IsUnconfigured(json))
                    return RemoteAccessWebRtcPolicy.Parse(json);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "[RemoteSession] Falha ao resolver RemoteAccessWebRtcPolicyJson do site {SiteId}; mantendo WebRTC desligado.",
                    siteId);
                return RemoteAccessWebRtcPolicy.Disabled();
            }
        }

        var bootstrap = options.WebRtc;
        if (enabledFlag is not false && bootstrap.Enabled)
        {
            var defaultIce = new WebRtcIceOptions();
            var stunUrls = bootstrap.StunUrls.Length > 0
                ? [.. bootstrap.StunUrls]
                : defaultIce.StunUrls;
            return new RemoteAccessWebRtcPolicy
            {
                Enabled = true,
                Kinds = [.. new RemoteAccessWebRtcPolicy().EffectiveKinds],
                FallbackToNats = true,
                Ice = new WebRtcIceOptions
                {
                    StunUrls = stunUrls,
                    TurnUrls = [.. bootstrap.TurnUrls],
                    TurnUsername = bootstrap.TurnUsername ?? string.Empty,
                    TurnCredential = bootstrap.TurnCredential ?? string.Empty,
                    TurnCredentialTtlMinutes = bootstrap.TurnCredentialTtlMinutes > 0 ? bootstrap.TurnCredentialTtlMinutes : 60,
                    FailedTimeoutSeconds = bootstrap.IceTimeoutSeconds > 0 ? bootstrap.IceTimeoutSeconds : 15
                }
            };
        }

        return RemoteAccessWebRtcPolicy.Disabled();
    }

    public static IReadOnlyList<RemoteSessionIceServerDto> BuildWebRtcIceServers(
        RemoteAccessWebRtcPolicy policy,
        Guid sessionId,
        RemoteAccessOptions options,
        ILogger logger)
    {
        var iceServers = new List<RemoteSessionIceServerDto>();

        var stun = policy.Ice.StunUrls
            .Where(u => !string.IsNullOrWhiteSpace(u) && u.Trim().StartsWith("stun:", StringComparison.OrdinalIgnoreCase))
            .Select(u => u.Trim())
            .Distinct()
            .ToArray();

        if (stun.Length > 0)
            iceServers.Add(new RemoteSessionIceServerDto(stun));

        var turn = policy.Ice.TurnUrls
            .Where(u => !string.IsNullOrWhiteSpace(u)
                        && (u.Trim().StartsWith("turn:", StringComparison.OrdinalIgnoreCase)
                            || u.Trim().StartsWith("turns:", StringComparison.OrdinalIgnoreCase)))
            .Select(u => u.Trim())
            .Distinct()
            .ToArray();

        if (turn.Length > 0)
        {
            var (username, credential) = ResolveTurnCredential(policy.Ice, sessionId, options, logger);
            iceServers.Add(new RemoteSessionIceServerDto(turn, username, credential));
        }

        return iceServers;
    }

    private static (string Username, string Credential) ResolveTurnCredential(
        WebRtcIceOptions ice,
        Guid sessionId,
        RemoteAccessOptions options,
        ILogger logger)
    {
        var configuredUser = ice.TurnUsername?.Trim();
        var configuredCredential = ice.TurnCredential;

        if (!string.IsNullOrWhiteSpace(configuredUser) && !string.IsNullOrWhiteSpace(configuredCredential))
            return (configuredUser, configuredCredential);

        var ttlMinutes = ice.TurnCredentialTtlMinutes > 0 ? ice.TurnCredentialTtlMinutes : 60;
        var expiry = DateTimeOffset.UtcNow.AddMinutes(ttlMinutes).ToUnixTimeSeconds();
        var username = $"{expiry}:{sessionId:N}";

        var key = options.Nats.JwtSigningKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            logger.LogWarning(
                "[RemoteSession] TURN configurado sem usuário/credencial fixos e sem segredo de servidor; "
                + "a credencial efêmera não pôde ser emitida.");
            return (username, string.Empty);
        }

        var hash = HMACSHA1.HashData(
            Encoding.UTF8.GetBytes(key),
            Encoding.UTF8.GetBytes(username));

        return (username, Convert.ToBase64String(hash));
    }
}
