using System.Security.Cryptography;
using System.Text;
using Discovery.Core.Configuration;
using Discovery.Core.Cqrs.RemoteSessions.Commands;
using Discovery.Core.Entities;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Services;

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
        var needsEphemeral = policy.Ice.TurnUrls.Any(u => !string.IsNullOrWhiteSpace(u))
            && (string.IsNullOrWhiteSpace(policy.Ice.TurnUsername) || string.IsNullOrWhiteSpace(policy.Ice.TurnCredential));
        if (needsEphemeral && string.IsNullOrWhiteSpace(options.Nats.JwtSigningKey))
            logger.LogWarning("[RemoteSession] TURN configurado sem usuário/credencial fixos e sem segredo de servidor; a credencial efêmera não pôde ser emitida.");

        return new WebRtcIceServerBuilder()
            .Build(policy, sessionId, options.Nats.JwtSigningKey)
            .Select(s => new RemoteSessionIceServerDto(s.Urls.ToArray(), s.Username, s.Credential))
            .ToList();
    }
}
